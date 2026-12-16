using Haby.Domain;

namespace Haby.Application;

/// <summary>Operator-owned Environment used by the in-memory planning boundary.</summary>
public sealed record EnvironmentRecord(EnvironmentRecordId RecordId, EnvironmentId Id, string DisplayName,
    long ConcurrencyToken);

public sealed record ResolvedProviderAlias(ProviderAlias Alias, ProviderResolution Resolution);

/// <summary>One exact member. Other Applications are unaffected.</summary>
public sealed record DeploymentPlanMember(ApplicationRecordId ApplicationRecordId,
    ManifestRevisionRef ManifestRevisionRef, DeploymentPrecondition Precondition);

/// <summary>Exact typed inputs captured by planning, with no live alias pointer.</summary>
public sealed class DeploymentPlanningInputs : IEquatable<DeploymentPlanningInputs>
{
    public DeploymentPlanningInputs(EnvironmentRecordId environmentRecordId, EnvironmentId environmentId,
        ManifestRevisionRef manifestRevisionRef, IEnumerable<ResolvedProviderAlias> providers)
    {
        EnvironmentRecordId = environmentRecordId ?? throw new ArgumentNullException(nameof(environmentRecordId));
        EnvironmentId = environmentId ?? throw new ArgumentNullException(nameof(environmentId));
        ManifestRevisionRef = manifestRevisionRef ?? throw new ArgumentNullException(nameof(manifestRevisionRef));
        ArgumentNullException.ThrowIfNull(providers);
        var snapshot = providers.ToArray();
        if (snapshot.Any(item => item is null || item.Alias is null || item.Resolution is null))
            throw new ArgumentException("Provider resolutions must be non-null and complete.", nameof(providers));
        Providers = Array.AsReadOnly(snapshot.OrderBy(item => item.Alias.Value, StringComparer.Ordinal).ToArray());
    }
    public EnvironmentRecordId EnvironmentRecordId { get; }
    public EnvironmentId EnvironmentId { get; }
    public ManifestRevisionRef ManifestRevisionRef { get; }
    public IReadOnlyList<ResolvedProviderAlias> Providers { get; }
    public bool Equals(DeploymentPlanningInputs? other) => other is not null &&
        EnvironmentRecordId == other.EnvironmentRecordId && EnvironmentId == other.EnvironmentId &&
        ManifestRevisionRef == other.ManifestRevisionRef && Providers.SequenceEqual(other.Providers);
    public override bool Equals(object? obj) => obj is DeploymentPlanningInputs other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        hash.Add(EnvironmentRecordId); hash.Add(EnvironmentId); hash.Add(ManifestRevisionRef);
        foreach (var provider in Providers) hash.Add(provider);
        return hash.ToHashCode();
    }
}

public sealed record DeploymentPlan(DeploymentPlanId Id,
    EnvironmentRecordId EnvironmentRecordId, DeploymentPlanMember Member,
    IReadOnlyList<ApplicationRecordId> DependencyOrder, DeploymentPlanningInputs Inputs,
    string PlanningFingerprint, DateTimeOffset CreatedAt, string ActorId);

public sealed record ApplicationDeployment(ApplicationDeploymentId Id, EnvironmentRecordId EnvironmentRecordId,
    ApplicationRecordId ApplicationRecordId, DeploymentGeneration DesiredGeneration,
    DeploymentGeneration? AppliedGeneration, long ConcurrencyToken);

/// <summary>Historical accepted desired state; Provider inputs are copied from its Plan.</summary>
public sealed record ApplicationDeploymentGeneration(ApplicationDeploymentId DeploymentId,
    DeploymentGeneration Generation, DesiredPresence Presence, ManifestRevisionRef ManifestRevisionRef,
    DeploymentPlanningInputs Inputs, DeploymentPlanId PlanId,
    DateTimeOffset AcceptedAt, string ActorId);

public sealed record CheckpointPlanCommit(DeploymentPlanId PlanId,
    DeploymentGeneration Generation, DateTimeOffset CommittedAt, string ActorId, bool NoOp);

public abstract record CheckpointPlanResult
{
    private CheckpointPlanResult() { }
    public sealed record Planned(DeploymentPlan Plan) : CheckpointPlanResult;
    public sealed record AlreadyCommitted(CheckpointPlanCommit Commit) : CheckpointPlanResult;
    public sealed record PreconditionChanged(DeploymentGeneration? ActualGeneration) : CheckpointPlanResult;
    public sealed record RevisionNotFound : CheckpointPlanResult;
    public sealed record RevisionNotOwnedByApplication : CheckpointPlanResult;
    public sealed record EnvironmentNotFound : CheckpointPlanResult;
    public sealed record ProviderAliasNotResolved(ProviderAlias Alias) : CheckpointPlanResult;
    public sealed record ProviderCapabilityMismatch(ProviderAlias Alias) : CheckpointPlanResult;
    /// <summary>A dependency outside this checkpoint's one-Application resolver; no public error code is assigned.</summary>
    public sealed record UnsupportedDependency : CheckpointPlanResult;
}

public abstract record CommitDesiredStateResult
{
    private CommitDesiredStateResult() { }
    public sealed record Committed(CheckpointPlanCommit Commit) : CommitDesiredStateResult;
    public sealed record PlanNotFound : CommitDesiredStateResult;
    public sealed record PreconditionChanged(DeploymentGeneration? ActualGeneration) : CommitDesiredStateResult;
    public sealed record PlanStale : CommitDesiredStateResult;
}
