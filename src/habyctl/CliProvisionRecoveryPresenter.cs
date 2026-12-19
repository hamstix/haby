using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliProvisionInspection(CliOperation Operation, string? AttemptId, string State,
    string? TargetIdentity, string? PermittedDecision, string? ObservationId);
internal sealed record CliProvisionDecision(string DecisionId, CliOperationKey Key, string AttemptId, string Basis,
    string TechnicalActor, string DecidedAtUtc, string? TargetIdentity, long? AppliedGenerationAtDecision);
internal sealed record CliProvisionRecoveryData(CliProvisionInspection? Inspection, CliProvisionDecision? Receipt);

internal static class ProvisionRecoveryPresentation
{
    internal static string Outcome(ProvisionRecoveryOutcome status) => status switch
    {
        ProvisionRecoveryOutcome.Found => "found",
        ProvisionRecoveryOutcome.Recorded => "recorded",
        ProvisionRecoveryOutcome.AlreadyRecorded => "alreadyRecorded",
        ProvisionRecoveryOutcome.Rejected => "rejected",
        ProvisionRecoveryOutcome.OperationNotFound => "operationNotFound",
        ProvisionRecoveryOutcome.Unsupported => "unsupported",
        ProvisionRecoveryOutcome.InvalidRequest => "invalidRequest",
        _ => throw new InvalidDataException("Unknown Provision recovery outcome.")
    };

    private static string? Basis(ProvisionDecisionBasis value) => value switch
    {
        ProvisionDecisionBasis.Unspecified => null,
        ProvisionDecisionBasis.ProviderConfirmed => "providerConfirmed",
        ProvisionDecisionBasis.OperatorAccepted => "operatorAccepted",
        ProvisionDecisionBasis.RetryAuthorized => "retryAuthorized",
        _ => throw new InvalidDataException("Unknown Provision recovery basis.")
    };

    internal static int Exit(ProvisionRecoveryReply reply)
    {
        _ = Outcome(reply.Status);
        if (reply.Status == ProvisionRecoveryOutcome.Found && reply.Inspection?.Operation is null ||
            reply.Status is ProvisionRecoveryOutcome.Recorded or ProvisionRecoveryOutcome.AlreadyRecorded && reply.Receipt is null)
            throw new InvalidDataException("Incomplete Provision recovery result.");
        return reply.Status is ProvisionRecoveryOutcome.Found or ProvisionRecoveryOutcome.Recorded or ProvisionRecoveryOutcome.AlreadyRecorded ? 0 : 1;
    }

    internal static CliProvisionRecoveryData Data(ProvisionRecoveryReply reply)
    {
        var inspection = reply.Inspection;
        var receipt = reply.Receipt;
        return new(inspection is null ? null : new(
            OperationPresentation.Data(new OperationReply { Status = OperationStatus.Found, Operation = inspection.Operation }).Operation!,
            inspection.HasAttemptId ? inspection.AttemptId : null, inspection.State switch
            {
                ProvisionInspectionState.Confirmed => "confirmed",
                ProvisionInspectionState.Exists => "exists",
                ProvisionInspectionState.Absent => "absent",
                ProvisionInspectionState.Conflict => "conflict",
                ProvisionInspectionState.Unknown => "unknown",
                _ => throw new InvalidDataException("Unknown Provision inspection state.")
            }, inspection.HasTargetIdentity ? inspection.TargetIdentity : null, Basis(inspection.PermittedDecision),
            inspection.HasObservationId ? inspection.ObservationId : null),
            receipt is null ? null : new(receipt.DecisionId,
                receipt.Key is { } key ? new(key.DeploymentId, key.Generation, key.OperationId)
                    : throw new InvalidDataException("Missing recovery operation identity."),
                receipt.AttemptId, Basis(receipt.Basis) ?? throw new InvalidDataException("Missing recovery basis."),
                receipt.TechnicalActor, receipt.DecidedAtUtc, receipt.HasTargetIdentity ? receipt.TargetIdentity : null,
                receipt.HasAppliedGenerationAtDecision ? receipt.AppliedGenerationAtDecision : null));
    }
}

internal sealed partial class CliJsonPresenter
{
    internal int PrintProvisionRecovery(string command, ProvisionRecoveryReply reply)
    {
        var exit = ProvisionRecoveryPresentation.Exit(reply);
        Write(command, ProvisionRecoveryPresentation.Outcome(reply.Status), ProvisionRecoveryPresentation.Data(reply), NoDiagnostics,
            CliOutputJsonContext.Default.CliEnvelopeCliProvisionRecoveryData);
        return exit;
    }
}

internal sealed partial class CliTextPresenter
{
    internal int PrintProvisionRecovery(ProvisionRecoveryReply reply)
    {
        var exit = ProvisionRecoveryPresentation.Exit(reply);
        var data = ProvisionRecoveryPresentation.Data(reply);
        _output.WriteLine(ProvisionRecoveryPresentation.Outcome(reply.Status));
        if (data.Inspection is { } inspection)
        {
            var operation = inspection.Operation;
            _output.WriteLine($"Operation: {operation.Key.DeploymentId} generation {operation.Key.Generation}; step: {operation.Key.OperationId}; Resource: {operation.ResourceId}; action: {operation.ActionContract}");
            _output.WriteLine($"State: {operation.State}; reason: {operation.Reason ?? "(none)"}");
            _output.WriteLine($"Pinned Provider: {operation.ProviderInstanceId} revision {operation.ConfigurationRevision}; implementation: {operation.ImplementationId}");
            _output.WriteLine($"Observation: {inspection.State}; target: {inspection.TargetIdentity ?? "(unavailable)"}");
            _output.WriteLine($"Environment record: {operation.EnvironmentRecordId}; Application: {operation.ApplicationRecordId}; attempt: {inspection.AttemptId ?? "(none)"}");
            _output.WriteLine($"Permitted decision: {inspection.PermittedDecision ?? "(none)"}; observation ID: {inspection.ObservationId ?? "(none)"}");
            if (inspection.PermittedDecision == "operatorAccepted")
                _output.WriteLine("Operator acceptance records provenance responsibility for compatible existing state. It dispatches no Create.");
        }
        if (data.Receipt is { } receipt)
            _output.WriteLine($"Decision: {receipt.DecisionId}; attempt: {receipt.AttemptId}; basis: {receipt.Basis}; actor: {receipt.TechnicalActor}; decided UTC: {receipt.DecidedAtUtc}");
        return exit;
    }
}
