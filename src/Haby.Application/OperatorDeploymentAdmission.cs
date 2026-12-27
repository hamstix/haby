using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

/// <summary>Server admission of supported desired state. Never executes accepted work.</summary>
public interface IOperatorDeploymentAdmission
{
    internal ValueTask<OperatorTargetScope?> ResolveTargetAsync(EnvironmentId environment, ApplicationId application,
        bool review, CancellationToken token) => throw new NotSupportedException();
    ValueTask<DurablePlan?> FindPlanAsync(DeploymentPlanId plan, CancellationToken token);
    ValueTask<DesiredDeploymentLookup> LookupDesiredDeploymentAsync(EnvironmentRecordId environment, ApplicationRecordId application, CancellationToken token) =>
        ValueTask.FromResult<DesiredDeploymentLookup>(new DesiredDeploymentLookup.Unavailable());
    ValueTask<DurablePlanResult> CreateDirectPlanAsync(EnvironmentRecordId environment, ManifestRevisionRef revision,
        DeploymentPrecondition? precondition, ResourceAcquisitionIntent? acquisitions,
        IReadOnlyList<(PreparedResourceAcquisitionGroup Binding, SecretMaterial? Material)> groups,
        bool supersede, string actor, CancellationToken token,
        WorkloadAcquisitionMode? workloadMode = null, IReadOnlyList<ProviderInput.Workload>? replacements = null);
    internal ValueTask<DurablePlanResult> CreateInstalledPlanAsync(EnvironmentRecordId environment, ApplicationId application,
        string actor, CancellationToken token, InstalledCredentialSelection? replacement = null, ReconfigurePlanExpectation? expectation = null) =>
        ValueTask.FromResult(new DurablePlanResult(DurablePlanStatus.UnsupportedShape));
    internal ValueTask<DurablePlanResult> CreateDirectPreparedAcquisitionPlanAsync(EnvironmentRecordId environment, ManifestRevisionRef revision,
        DeploymentPrecondition precondition, ResourceAcquisitionIntent acquisitions, IReadOnlySet<ManifestLocalId> importMembers,
        Func<ManifestRevision, CancellationToken, ValueTask<DurablePlanStatus>> prepare,
        IReadOnlyList<(PreparedResourceAcquisitionGroup Binding, SecretMaterial? Material)> groups,
        string actor, CancellationToken token, WorkloadAcquisitionMode? workloadMode,
        IReadOnlyList<ProviderInput.Workload>? replacements) =>
        ValueTask.FromResult(new DurablePlanResult(DurablePlanStatus.UnsupportedShape));
    ValueTask<DurableCommitResult> CommitPlanAsync(DeploymentPlanId plan, string actor, CancellationToken token, string? replacementApproval = null);
    ValueTask<DurablePlanCurrentStatus> CheckPlanAsync(DeploymentPlanId plan, CancellationToken token);
    ValueTask<OperatorGenerationStage?> ReadStageAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken token);
}

/// <summary>Catalog-only desired presence under an authorized exact scope. Absence is explicit.</summary>
public abstract record DesiredDeploymentLookup
{
    private DesiredDeploymentLookup() { }
    public sealed record Absent : DesiredDeploymentLookup;
    public sealed record Present(ApplicationDeploymentId Deployment, DeploymentGeneration DesiredGeneration) : DesiredDeploymentLookup;
    public sealed record ScopeUnavailable : DesiredDeploymentLookup;
    public sealed record Unavailable : DesiredDeploymentLookup;
}

internal sealed record OperatorTargetScope(Guid Environment, Guid Application, OperatorDesiredTarget? Desired,
    IReadOnlyList<OperatorPlanChoice> Plans)
{
    internal const int MaximumChoices = 32;
}
internal sealed record OperatorDesiredTarget(Guid Deployment, long Generation, long? Applied, Guid Plan, long Revision, string Version);
internal sealed record OperatorPlanChoice(Guid Plan, long Revision, string Version, string Fingerprint,
    DateTimeOffset Created, DateTimeOffset Expires, string Actor);

internal sealed record InstalledCredentialSelection(IReadOnlyList<ManifestLocalId> Members, DurableActionPayload Input, string Slot, SecretMaterial Material);

internal sealed record InstalledCredentialReplacement(DeploymentGeneration Applied, ManifestLocalId Resource, SecretMaterial Material);

/// <summary>Catalog-only admission evidence; no live readiness or external health assertion.</summary>
public enum OperatorWorkloadSubmission { NotSubmitted, Unknown }
public sealed record OperatorGenerationStage(long? AppliedGeneration, OperatorWorkloadSubmission Submission);
