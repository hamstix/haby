using Haby.Domain;

namespace Haby.Application;

/// <summary>Exact non-secret inputs; aliases retain selection provenance under each declaration key.</summary>
public sealed record DurablePlanningInputs(EnvironmentRecordId Environment, EnvironmentId EnvironmentKey,
    ManifestRevisionRef Revision, ExactProviderResolutionSet Providers)
{
    public ConfigurationPlanningSnapshot? Configuration { get; init; }
    private ResourceImportIntent? import;
    public ResourceAcquisitionIntent Acquisitions { get; init; } = ResourceAcquisitionIntent.Provision(Providers.Declaration.Spec.Resources.Keys);
    public ResourceImportIntent? Import
    {
        get => import;
        init { import = value; if (value is not null) Acquisitions = ResourceAcquisitionIntent.Import(value); }
    }

    internal bool SameProvidersApartFromImportedRevisions(DurablePlanningInputs target) =>
        Environment == target.Environment && EnvironmentKey == target.EnvironmentKey && Revision == target.Revision &&
        Providers.Entries.Count == target.Providers.Entries.Count && Providers.Entries.All(pair =>
            target.Providers.Entries.TryGetValue(pair.Key, out var selected) && (selected == pair.Value ||
                pair.Key is ProviderInput.Resource resource && Acquisitions.Resource(resource.Id).Mode == ResourceAcquisitionMode.ImportUseAndRetain &&
                selected == pair.Value with { Configuration = selected.Configuration }));

    public void Validate()
    {
        Acquisitions.Validate(Providers.Declaration.Spec);
        if (Import is not null && !Acquisitions.Equals(ResourceAcquisitionIntent.Import(Import)))
            throw new InvalidDataException("Import intake differs from acquisition set.");
        if (Providers.Environment != Environment || Configuration is { } frozen &&
            (frozen.Revision != Revision || !frozen.Manifest.Equals(Providers.Declaration) ||
                frozen.Exports.Any(source => source.Delivery.Environment != Environment)))
            throw new InvalidDataException("Durable Provider inputs do not match the accepted declaration.");
        foreach (var entry in Providers.Entries.Values.Where(x => x.Input is ProviderInput.Resource))
            _ = entry.ResourceNaming();
    }
}

/// <summary>A Plan is an immutable proposal for one deployment.</summary>
public sealed record DurablePlan(DeploymentPlanId Id,
    DurablePlanningInputs Inputs, string Fingerprint, DateTimeOffset CreatedAt,
    DateTimeOffset ExpiresAt, string ActorId)
{
    public DurableOperationGraph Graph { get; init; } = null!;
    public DeploymentPrecondition? Precondition { get; init; }
}

public enum DurablePlanStatus
{
    Planned, InvalidInput, EnvironmentNotFound, PlanStale, RevisionNotFound, AliasNotResolved,
    ProviderRevisionUnavailable, ProviderCapabilityMismatch, UnsupportedShape, ConfigurationRefused, PlanInputUnavailable, ImportNotSupported, ReferenceNotSupported,
    DeploymentPending, NoAppliedDeployment
}

public sealed record DurablePlanResult(DurablePlanStatus Status, DurablePlan? Plan = null, ProfileExpansionResult? ConfigurationReport = null)
{
    internal WorkloadUpdateRefusal? UpdateRefusal { get; init; }
}

public enum DurablePlanCurrentStatus
{
    Current, PlanNotFound, Expired, PlanStale, PlanInputUnavailable
}

public interface IDurableDeploymentPlanner
{
    ValueTask<DurablePlan?> FindPlanAsync(DeploymentPlanId id, CancellationToken cancellationToken);
    ValueTask<DurablePlanCurrentStatus> CheckPlanAsync(DeploymentPlanId id, CancellationToken cancellationToken);
}

/// <summary>An immutable desired generation and its exact non-secret Plan inputs.</summary>
public sealed record DurableDesiredGeneration(ApplicationDeploymentId DeploymentId,
    DeploymentGeneration Generation, DesiredPresence Presence, DurablePlanningInputs Inputs, DeploymentPlanId PlanId,
    DateTimeOffset AcceptedAt, string ActorId)
{
    public DurableOperationGraph Graph { get; init; } = null!;
}

public sealed record DurablePlanCommit(DeploymentPlanId PlanId,
    ApplicationDeploymentId DeploymentId, DeploymentGeneration Generation, DateTimeOffset CommittedAt,
    string ActorId);

public enum PlanCommitStaleReason { DeploymentPreconditionChanged, FrozenInputsChanged }

public abstract record DurableCommitResult
{
    private DurableCommitResult() { }
    public sealed record Committed(DurablePlanCommit Commit) : DurableCommitResult;
    public sealed record PlanNotFound : DurableCommitResult;
    public sealed record Expired : DurableCommitResult;
    public sealed record PlanStale(PlanCommitStaleReason Reason) : DurableCommitResult;
    public sealed record ExecutionInProgress : DurableCommitResult;
    public sealed record PlanInputUnavailable : DurableCommitResult;
    public sealed record UnsupportedPrecondition : DurableCommitResult;
    public sealed record UnsupportedShape : DurableCommitResult;
    public sealed record ExportInUse(IReadOnlyList<Haby.Domain.ApplicationId> Consumers) : DurableCommitResult;
}

/// <summary>Internal durable desired-state boundary; it does not execute Providers.</summary>
public interface IDurableDesiredStateCommitter
{
    ValueTask<DurableDesiredGeneration?> FindGenerationAsync(ApplicationDeploymentId deploymentId,
        DeploymentGeneration generation, CancellationToken cancellationToken);
}
