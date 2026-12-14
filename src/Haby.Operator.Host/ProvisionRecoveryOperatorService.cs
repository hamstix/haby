using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    public override Task<ProvisionRecoveryReply> InspectProvisionRecovery(OperationRequest request, ServerCallContext context) =>
        ProvisionRecoveryCall(request, null, retry: false, context);

    public override Task<ProvisionRecoveryReply> AcceptProvisionRecovery(ProvisionRecoveryDecisionRequest request, ServerCallContext context) =>
        ProvisionRecoveryCall(request.Key, request, retry: false, context);

    public override Task<ProvisionRecoveryReply> AuthorizeProvisionRetry(ProvisionRecoveryDecisionRequest request, ServerCallContext context) =>
        ProvisionRecoveryCall(request.Key, request, retry: true, context);

    private async Task<ProvisionRecoveryReply> ProvisionRecoveryCall(OperationRequest? request,
        ProvisionRecoveryDecisionRequest? decision, bool retry, ServerCallContext context)
    {
        var token = context.CancellationToken;
        token.ThrowIfCancellationRequested();
        if (request is null || OperationKey(request, out var key) != OperationStatus.Unspecified)
            return new() { Status = ProvisionRecoveryOutcome.InvalidRequest };
        if (decision is null)
            return ProvisionReply(await OperationCall(() => provisionRecovery.InspectAsync(key!, token), context));
        if (!Guid.TryParseExact(decision.ExpectedAttemptId, "D", out var attempt) || attempt == Guid.Empty)
            return new() { Status = ProvisionRecoveryOutcome.InvalidRequest };
        ProvisionRecoveryBasis? basis = decision.Basis switch
        {
            ProvisionDecisionBasis.ProviderConfirmed when !retry => ProvisionRecoveryBasis.ProviderConfirmed,
            ProvisionDecisionBasis.OperatorAccepted when !retry => ProvisionRecoveryBasis.OperatorAccepted,
            ProvisionDecisionBasis.RetryAuthorized when retry => ProvisionRecoveryBasis.RetryAuthorized,
            _ => null
        };
        if (basis is null) return new() { Status = ProvisionRecoveryOutcome.InvalidRequest };
        EnvironmentRecordId environment;
        try { environment = EnvironmentRecordId.Parse(decision.EnvironmentRecordId); }
        catch (ArgumentException) { return new() { Status = ProvisionRecoveryOutcome.InvalidRequest }; }
        return await OperationCall(async () =>
        {
            var execution = await executionAdmission.FindAsync(key!.DeploymentId, key.Generation, token);
            if (execution is null) return new ProvisionRecoveryReply { Status = ProvisionRecoveryOutcome.Rejected };
            using var scope = new DeploymentExecutionScope(key.DeploymentId, key.Generation, execution.Id);
            var result = await provisionRecovery.DecideAsync(new(key, environment, attempt, decision.ObservationId,
                basis.Value, decision.Acknowledged, decision.Note, Actor), token);
            return ProvisionReply(result);
        }, context);
    }

    private static ProvisionRecoveryReply ProvisionReply(ProvisionRecoveryResult value)
    {
        var reply = new ProvisionRecoveryReply
        {
            Status = value.Status switch
            {
                ProvisionRecoveryStatus.Found => ProvisionRecoveryOutcome.Found,
                ProvisionRecoveryStatus.Recorded => ProvisionRecoveryOutcome.Recorded,
                ProvisionRecoveryStatus.AlreadyRecorded => ProvisionRecoveryOutcome.AlreadyRecorded,
                ProvisionRecoveryStatus.Rejected => ProvisionRecoveryOutcome.Rejected,
                ProvisionRecoveryStatus.OperationNotFound => ProvisionRecoveryOutcome.OperationNotFound,
                ProvisionRecoveryStatus.Unsupported => ProvisionRecoveryOutcome.Unsupported,
                _ => throw new InvalidOperationException("Unknown Provision recovery status.")
            }
        };
        if (value.Preview is { } preview)
        {
            reply.Inspection = new()
            {
                Operation = Summary(preview.Operation),
                State = preview.State switch
                {
                    ProvisionObservationState.Confirmed => ProvisionInspectionState.Confirmed,
                    ProvisionObservationState.Exists => ProvisionInspectionState.Exists,
                    ProvisionObservationState.Absent => ProvisionInspectionState.Absent,
                    ProvisionObservationState.Conflict => ProvisionInspectionState.Conflict,
                    ProvisionObservationState.Unknown => ProvisionInspectionState.Unknown,
                    _ => throw new InvalidOperationException("Unknown Provision inspection state.")
                },
                PermittedDecision = preview.PermittedDecision is { } permitted ? DecisionBasis(permitted) : ProvisionDecisionBasis.Unspecified
            };
            if (preview.AttemptId is { } attempt) reply.Inspection.AttemptId = attempt.ToString("D");
            if (preview.Target is { } target) reply.Inspection.TargetIdentity = target;
            if (preview.ObservationId is { Length: > 0 } stamp) reply.Inspection.ObservationId = stamp;
        }
        if (value.Receipt is { } receipt)
        {
            reply.Receipt = new()
            {
                DecisionId = receipt.Id.ToString("D"),
                Key = new() { DeploymentId = receipt.Key.DeploymentId.ToString(), Generation = receipt.Key.Generation.Value, OperationId = receipt.Key.OperationId.Value },
                AttemptId = receipt.AttemptId.ToString("D"),
                Basis = DecisionBasis(receipt.Basis),
                TechnicalActor = receipt.Actor,
                DecidedAtUtc = Utc(receipt.DecidedAt)
            };
            if (receipt.Target is { } identity) reply.Receipt.TargetIdentity = identity;
            if (receipt.AppliedGeneration is { } applied) reply.Receipt.AppliedGenerationAtDecision = applied;
        }
        return reply;
    }

    private static ProvisionDecisionBasis DecisionBasis(ProvisionRecoveryBasis value) => value switch
    {
        ProvisionRecoveryBasis.ProviderConfirmed => ProvisionDecisionBasis.ProviderConfirmed,
        ProvisionRecoveryBasis.OperatorAccepted => ProvisionDecisionBasis.OperatorAccepted,
        ProvisionRecoveryBasis.RetryAuthorized => ProvisionDecisionBasis.RetryAuthorized,
        _ => throw new InvalidOperationException("Unknown Provision recovery basis.")
    };
}
