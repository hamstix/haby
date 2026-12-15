using Haby.Domain;

namespace Haby.Application;

/// <summary>Direct original-source provenance. No recursive generation-chain lookup.</summary>
public sealed record ResourceReuse(ManifestLocalId Resource, Guid ManagementId,
    long SourceGeneration, string EvidenceFingerprint)
{
    public bool Reintroduced { get; init; }
}

public sealed record ResourceReuseBaseline(ApplicationDeploymentId Deployment, long Generation, string Fingerprint)
{
    public long? ConfirmedImportGeneration { get; init; }
}

/// <summary>Pure, exact adapter registration; common layers do not interpret Resource properties.</summary>
public interface IDurableResourceReusePolicy
{
    bool CanReuse(NormalizedManifestSpec accepted, NormalizedManifestSpec target,
        ManifestLocalId resource, DurablePlanningInputs inputs, PreparedProviderConfiguration configuration);
}

/// <summary>Explicit adapter-owned admission of a new stable key in an additive update.</summary>
public interface IDurableResourceAdditionPolicy
{
    bool CanAdd(NormalizedManifestSpec accepted, NormalizedManifestSpec target,
        ManifestLocalId resource, DurablePlanningInputs inputs, PreparedProviderConfiguration configuration);
}

/// <summary>Adapter-owned retained membership and namespace compatibility; no external effects.</summary>
public interface IDurableResourceRetentionPolicy
{
    bool CanRetain(NormalizedManifestSpec original, NormalizedManifestSpec target,
        ManifestLocalId resource, DurablePlanningInputs inputs, PreparedProviderConfiguration configuration);
}
