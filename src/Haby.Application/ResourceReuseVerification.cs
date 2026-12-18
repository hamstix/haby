using Haby.Domain;

namespace Haby.Application;

public enum ResourceReuseValidationStatus { Confirmed, Conflict, InputUnavailable, Connectivity }

/// <summary>One execution invocation's verification scope, never a health cache or persisted receipt.
/// Dispose it after that invocation's consequential transition or refusal.</summary>
public sealed class ResourceReuseValidationResult(ResourceReuseValidationStatus status, IDisposable? scope = null) : IDisposable
{
    public ResourceReuseValidationStatus Status { get; } = status;
    internal IDisposable? Scope => scope;
    public DurableExecutionOutcome FailureOutcome => Status switch
    {
        ResourceReuseValidationStatus.Conflict => DurableExecutionOutcome.Failed,
        ResourceReuseValidationStatus.Connectivity => DurableExecutionOutcome.RetryableFailure,
        _ => DurableExecutionOutcome.InputUnavailable
    };
    public void Dispose() => scope?.Dispose();
    public override string ToString() => Status.ToString();
}

/// <summary>Explicit exact-type/mode capability. Called outside catalog transactions before later use.
/// Historical import receipts and normal delivery do not acquire a continuous health requirement.</summary>
public interface IDurableResourceReuseVerifier
{
    DurableActionAdmissionKey Key { get; }
    ValueTask<ResourceReuseValidationStatus> VerifyAsync(AcceptedOperation original, ResourceObservationReceipt receipt,
        CancellationToken cancellationToken);

    bool Supports(DurableActionAdmissionKey admission) => Key == admission;

    bool SupportsProviderRevision(DurableActionAdmissionKey admission) => false;

    /// <summary>Reobserve exact historical evidence through a different, explicitly selected revision.</summary>
    ValueTask<ResourceReuseValidationStatus> VerifyProviderRevisionAsync(IReadOnlyList<AcceptedOperation> members,
        ResourceObservationReceipt receipt, ExactProviderResolution target, CancellationToken cancellationToken,
        SecretRef? credential = null, SecretMaterial? candidate = null) =>
        ValueTask.FromResult(ResourceReuseValidationStatus.InputUnavailable);

    /// <summary>Observe one exact declared group together. A single-member adapter does not authorize a larger group.</summary>
    ValueTask<ResourceReuseValidationStatus> VerifyGroupAsync(IReadOnlyList<AcceptedOperation> members,
        ResourceObservationReceipt receipt, CancellationToken cancellationToken) => members is [var member] && Supports(member.Node.Action.Admission)
        ? VerifyAsync(member, receipt, cancellationToken) : ValueTask.FromResult(ResourceReuseValidationStatus.InputUnavailable);
}
