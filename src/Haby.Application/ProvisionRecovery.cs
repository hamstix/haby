using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Haby.Domain;

namespace Haby.Application;

public enum ProvisionObservationState { Confirmed, Exists, Absent, Conflict, Unknown }
public enum ProvisionRecoveryBasis { ProviderConfirmed, OperatorAccepted, RetryAuthorized }
public enum ProvisionRecoveryStatus { Found, Recorded, AlreadyRecorded, Rejected, OperationNotFound, Unsupported }

public sealed record ProvisionRecoveryTarget(DurableOperation Operation, AcceptedOperation Accepted, DurableOperationAttempt Attempt);

/// <summary>Adapter-owned read-only evidence. Target is a bounded, non-secret identity.
/// Confirmed requires attempt-specific proof. RetrySafe requires exclusion of a late or duplicate effect.</summary>
public sealed record ProvisionObservation(ProvisionObservationState State, string? Target = null,
    ExternalOperationOutput? Output = null, bool RetrySafe = false)
{
    public override string ToString() => State.ToString();
}

/// <summary>Register exactly one handler for a supported Provision action. Inspection must never mutate the external service.</summary>
public interface IProvisionRecoveryHandler
{
    DurableActionExecutionKey Key { get; }
    bool RequiresStandaloneOperation => false;
    bool AllowsStandaloneOutputlessAcceptance => false;
    ValueTask<ProvisionObservation> InspectAsync(ProvisionRecoveryTarget target, CancellationToken cancellationToken);
}

public sealed record ProvisionRecoveryRequest(DurableOperationKey Key, EnvironmentRecordId Environment, Guid AttemptId,
    string ObservationId, ProvisionRecoveryBasis Basis, bool Acknowledged, string Note, string Actor)
{
    public override string ToString() => nameof(ProvisionRecoveryRequest);
}

public sealed record ProvisionRecoveryReceipt(Guid Id, DurableOperationKey Key, Guid AttemptId, ProvisionRecoveryBasis Basis,
    string ObservationId, string? Target, string Actor, DateTimeOffset DecidedAt, long? AppliedGeneration);

public sealed record ProvisionRecoveryPreview(DurableOperation Operation, Guid? AttemptId,
    ProvisionObservationState State, string? Target, ProvisionRecoveryBasis? PermittedDecision, string? ObservationId);

public sealed record ProvisionRecoveryResult(ProvisionRecoveryStatus Status, ProvisionRecoveryPreview? Preview = null,
    ProvisionRecoveryReceipt? Receipt = null);

/// <summary>Host-owned decision persistence. A decision and its exact catalog transition commit together.</summary>
public interface IProvisionRecoveryJournal
{
    ValueTask<ProvisionRecoveryReceipt?> FindAsync(DurableOperationKey key, Guid attemptId, CancellationToken cancellationToken);
    ValueTask<ProvisionRecoveryResult> RecordAsync(ProvisionRecoveryRequest request, ProvisionRecoveryTarget target,
        ProvisionObservation observation, DateTimeOffset at, CancellationToken cancellationToken);
}

/// <summary>Exact Provision recovery over the ordinary catalog, journal and dispatch serialization.</summary>
public sealed class ProvisionRecovery(IDurableOperationJournal journal, IExternalOperationOutputs outputs,
    IProvisionRecoveryJournal decisions, IEnumerable<IProvisionRecoveryHandler> handlers, DurableOperationSerialization serialization,
    TimeProvider clock, DurableActionRegistry registry, IEnumerable<IExternalOperationOutputContract> contracts)
{
    private static readonly Regex CredentialPattern = new(
        @"(?i)(password|passwd|pwd|secret|token|api[_-]?key|connection[_-]?string)\s*[:=]|postgres(?:ql)?://|-----BEGIN |(?:host|username|user id)\s*=.+;",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private readonly ILookup<DurableActionExecutionKey, IProvisionRecoveryHandler> adapters = handlers.ToLookup(x => x.Key);
    private readonly ILookup<DurableActionExecutionKey, IExternalOperationOutputContract> validators = contracts.ToLookup(x => x.Producer);

    public async ValueTask<ProvisionRecoveryResult> InspectAsync(DurableOperationKey key, CancellationToken cancellationToken)
    {
        var operation = await journal.FindAsync(key, cancellationToken);
        if (operation is null) return new(ProvisionRecoveryStatus.OperationNotFound);
        if (operation.AttemptId is { } recorded && await decisions.FindAsync(key, recorded, cancellationToken) is { } receipt)
            return new(ProvisionRecoveryStatus.Found, Preview(operation, receipt), receipt);
        var handler = Select(operation);
        if (handler is null) return new(ProvisionRecoveryStatus.Unsupported);
        var target = await TargetAsync(operation, cancellationToken);
        if (target is null) return new(ProvisionRecoveryStatus.Found, new(operation, null, ProvisionObservationState.Unknown, null, null, null));
        var observed = await ObserveAsync(handler, target, cancellationToken);
        return new(ProvisionRecoveryStatus.Found, Preview(target, observed));
    }

    public ValueTask<ProvisionRecoveryResult> DecideAsync(ProvisionRecoveryRequest request, CancellationToken cancellationToken) =>
        serialization.RunAsync(request.Key, () => DecideCoreAsync(request, cancellationToken), cancellationToken);

    private async ValueTask<ProvisionRecoveryResult> DecideCoreAsync(ProvisionRecoveryRequest request, CancellationToken token)
    {
        if (request.AttemptId == Guid.Empty || !Enum.IsDefined(request.Basis) || request.ObservationId.Length != 64 ||
            !request.ObservationId.All(char.IsAsciiHexDigit) || !SafeText(request.Actor, 256) ||
            request.Note.Length > 512 || request.Note.Length > 0 && !SafeText(request.Note, 512) ||
            request.Basis == ProvisionRecoveryBasis.OperatorAccepted && (!request.Acknowledged || request.Note.Length == 0))
            return new(ProvisionRecoveryStatus.Rejected);
        var operation = await journal.FindAsync(request.Key, token);
        if (operation is null) return new(ProvisionRecoveryStatus.OperationNotFound);
        if (operation.Environment != request.Environment) return new(ProvisionRecoveryStatus.Rejected);
        if (await decisions.FindAsync(request.Key, request.AttemptId, token) is { } original)
            return Replayed(request, original);
        var handler = Select(operation);
        if (handler is null) return new(ProvisionRecoveryStatus.Unsupported);
        if (operation.AttemptId != request.AttemptId || await TargetAsync(operation, token) is not { } target)
            return new(ProvisionRecoveryStatus.Rejected);
        var observation = await ObserveAsync(handler, target, token);
        var preview = Preview(target, observation);
        if (preview.PermittedDecision != request.Basis || preview.ObservationId != request.ObservationId)
            return new(ProvisionRecoveryStatus.Rejected, preview);
        return await decisions.RecordAsync(request, target, observation, clock.GetUtcNow(), token);
    }

    internal static ProvisionRecoveryResult Replayed(ProvisionRecoveryRequest request, ProvisionRecoveryReceipt receipt) =>
        request.Basis == receipt.Basis && request.ObservationId == receipt.ObservationId
            ? new(ProvisionRecoveryStatus.AlreadyRecorded, Receipt: receipt)
            : new(ProvisionRecoveryStatus.Rejected);

    private IProvisionRecoveryHandler? Select(DurableOperation operation) =>
        operation.Node.Action.Admission.Mode == ResourceAcquisitionMode.Provision &&
        registry.Find(operation.Node.Action)?.Supports(operation.Node) == true &&
        adapters[operation.Node.Action].ToArray() is [var handler] ? handler : null;

    private async ValueTask<ProvisionRecoveryTarget?> TargetAsync(DurableOperation operation, CancellationToken token)
    {
        if (operation.AttemptId is not { } attemptId || operation.DispatchedAt is null ||
            operation.State is not (DurableOperationState.Dispatching or DurableOperationState.NeedsAttention)) return null;
        var accepted = await outputs.FindAcceptedAsync(operation.Key, token);
        if (accepted is null || accepted.Node.Action != operation.Node.Action || accepted.Node.Input != operation.Node.Input ||
            accepted.Node.References != operation.Node.References || accepted.Provider.Instance != operation.ProviderInstance ||
            accepted.Provider.Configuration != operation.ConfigurationRevision ||
            accepted.Provider.Implementation.Value != operation.ImplementationId) return null;
        var attempts = await journal.FindAttemptsAsync(operation.Key, token);
        return attempts.Where(x => x.AttemptId == attemptId && x.AttemptNumber == operation.AttemptNumber &&
            x.DispatchedAt == operation.DispatchedAt && x.FinishedAt == operation.FinalizedAt &&
            (operation.State == DurableOperationState.Dispatching
                ? x.Outcome is null && x.FinishedAt is null
                : operation.Reason == DurableOperationReason.UncertainAfterDispatch && x.Outcome == DurableAttemptOutcome.Uncertain &&
                  x.FinishedAt is not null)).ToArray() is [var attempt]
            ? new(operation, accepted, attempt) : null;
    }

    private async ValueTask<ProvisionObservation> ObserveAsync(IProvisionRecoveryHandler handler,
        ProvisionRecoveryTarget target, CancellationToken token)
    {
        try
        {
            if (handler.RequiresStandaloneOperation && !target.Accepted.IsStandalone)
                return new(ProvisionObservationState.Unknown);
            var observed = await handler.InspectAsync(target, token);
            if (!Enum.IsDefined(observed.State) || observed.Target is { } identity && !SafeText(identity, 256))
                return new(ProvisionObservationState.Unknown);
            var node = target.Accepted.Node;
            if (observed.State is ProvisionObservationState.Confirmed or ProvisionObservationState.Exists)
            {
                if (observed.Output is { } output)
                {
                    if (output.Payload.Length > 65536 || !node.RequiresExternalOutput ||
                        validators[node.Action].ToArray() is not [var validator] ||
                        validator.Identity != node.RequiredOutput || validator.Identity != new ExternalOperationOutputIdentity(output.Contract, output.Key) ||
                        !validator.Validate(node, output))
                        return new(ProvisionObservationState.Conflict);
                }
                else if (node.RequiresExternalOutput && !(observed.State == ProvisionObservationState.Exists && target.Accepted.IsStandalone && handler.AllowsStandaloneOutputlessAcceptance))
                    return new(ProvisionObservationState.Unknown);
            }
            else if (observed.Output is not null) return new(ProvisionObservationState.Unknown);
            return observed;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new(ProvisionObservationState.Unknown); }
    }

    private static ProvisionRecoveryPreview Preview(ProvisionRecoveryTarget target, ProvisionObservation observed)
    {
        ProvisionRecoveryBasis? basis = observed.Target is null ? null : observed.State switch
        {
            ProvisionObservationState.Confirmed => ProvisionRecoveryBasis.ProviderConfirmed,
            ProvisionObservationState.Exists => ProvisionRecoveryBasis.OperatorAccepted,
            ProvisionObservationState.Absent when observed.RetrySafe => ProvisionRecoveryBasis.RetryAuthorized,
            _ => null
        };
        var output = observed.Output;
        var identity = basis is null ? null : Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{target.Operation.Key.DeploymentId}\n{target.Operation.Key.Generation.Value}\n{target.Operation.Key.OperationId.Value}\n" +
            $"{target.Attempt.AttemptId:D}\n{basis}\n{observed.Target}\n{output?.Contract}\n{output?.Key}\n{output?.Payload}"))).ToLowerInvariant();
        return new(target.Operation, target.Attempt.AttemptId, observed.State, observed.Target, basis, identity);
    }

    private static ProvisionRecoveryPreview Preview(DurableOperation operation, ProvisionRecoveryReceipt receipt) =>
        new(operation, receipt.AttemptId, receipt.Basis switch
        {
            ProvisionRecoveryBasis.ProviderConfirmed => ProvisionObservationState.Confirmed,
            ProvisionRecoveryBasis.OperatorAccepted => ProvisionObservationState.Exists,
            _ => ProvisionObservationState.Absent
        }, receipt.Target, receipt.ObservationId.Length == 0 ? null : receipt.Basis,
            receipt.ObservationId.Length == 0 ? null : receipt.ObservationId);

    internal static bool SafeText(string value, int maximum) => value.Length is > 0 && value.Length <= maximum &&
        !string.IsNullOrWhiteSpace(value) && !CredentialPattern.IsMatch(value) &&
        !value.Any(c => char.IsControl(c) || c is '\u061c' or '\u200e' or '\u200f' or >= '\u202a' and <= '\u202e' or >= '\u2066' and <= '\u2069');

    // The historical PostgreSQL pilot allowed acknowledging a standalone database
    // without evidence for any additional operation or output consumer.
    internal static bool IsStandalone(DurableOperationGraph graph, DurableOperationNode node) =>
        graph.Baseline is null && graph.ReusedResources.Count == 0 && graph.RetainedResources.Count == 0 &&
        graph.Nodes is [var only] && only.Id == node.Id && node.Dependencies.Count == 0 && node.OutputReferences.Count == 0;

    internal static bool IsOutputlessPostgreSql(DurableOperationGraph graph, DurableOperationNode node) =>
        IsStandalone(graph, node) && node.Action.Admission.ResourceContract == Haby.Manifest.PostgreSqlDatabaseContract.Id &&
        node.Action.Admission.ProviderKind.Value == "postgresql/v1" &&
        node.Action.Admission.ConfigurationContract.Value == "haby.postgresql.connection/v1" &&
        node.Action.Admission.ImplementationId.Value == PostgreSqlDatabaseCheckpointCapability.ImplementationId &&
        node.Action.ActionContract.Value == "postgresql.database.create/v1alpha1";
}
