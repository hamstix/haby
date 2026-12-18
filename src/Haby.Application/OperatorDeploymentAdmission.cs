using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

/// <summary>Server admission of supported desired state. Never executes accepted work.</summary>
public interface IOperatorDeploymentAdmission
{
    ValueTask<DurablePlan?> FindPlanAsync(DeploymentPlanId plan, CancellationToken token);
    ValueTask<DurablePlanResult> CreateDirectPlanAsync(EnvironmentRecordId environment, ManifestRevisionRef revision,
        DeploymentPrecondition precondition, ResourceAcquisitionIntent? acquisitions,
        IReadOnlyList<(PreparedResourceImportGroup Binding, SecretMaterial? Material)> groups,
        IReadOnlyDictionary<ManifestLocalId, OperationContractId> management,
        ApplicationDeploymentId? correctiveDeployment, string actor, CancellationToken token,
        WorkloadAcquisitionMode? workloadMode = null);
    internal ValueTask<DurablePlanResult> CreateInstalledPlanAsync(EnvironmentRecordId environment, ApplicationId application,
        string actor, CancellationToken token, InstalledCredentialReplacement? replacement = null, ReconfigurePlanExpectation? expectation = null) =>
        ValueTask.FromResult(new DurablePlanResult(DurablePlanStatus.UnsupportedShape));
    internal ValueTask<DurablePlanResult> CreateDirectImportPlanAsync(EnvironmentRecordId environment, ManifestRevisionRef revision,
        DeploymentPrecondition precondition, ResourceAcquisitionIntent acquisitions, IReadOnlySet<ManifestLocalId> importMembers,
        Func<ManifestRevision, CancellationToken, ValueTask<DurablePlanStatus>> prepare,
        IReadOnlyList<(PreparedResourceImportGroup Binding, SecretMaterial? Material)> groups,
        IReadOnlyDictionary<ManifestLocalId, OperationContractId> management,
        string actor, CancellationToken token, WorkloadAcquisitionMode? workloadMode) =>
        ValueTask.FromResult(new DurablePlanResult(DurablePlanStatus.ImportNotSupported));
    ValueTask<DurableCommitResult> CommitPlanAsync(DeploymentPlanId plan, string actor, CancellationToken token);
    ValueTask<DurablePlanCurrentStatus> CheckPlanAsync(DeploymentPlanId plan, CancellationToken token);
    ValueTask<OperatorGenerationStage?> ReadStageAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken token);
}

internal sealed record InstalledCredentialReplacement(DeploymentGeneration Applied, ManifestLocalId Resource, SecretMaterial Material);

/// <summary>Catalog-only admission evidence; no live readiness or external health assertion.</summary>
public enum OperatorWorkloadSubmission { NotSubmitted, Unknown }
public sealed record OperatorGenerationStage(long? AppliedGeneration, OperatorWorkloadSubmission Submission);
