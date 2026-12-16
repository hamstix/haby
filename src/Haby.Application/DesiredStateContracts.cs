using Haby.Domain;

namespace Haby.Application;

/// <summary>Read-only access to accepted immutable revisions.</summary>
public interface IManifestRevisionReader
{
    ManifestRevision? Find(ManifestRevisionRef reference);
}

/// <summary>An exact Provider selection, independent of the alias that selected it.</summary>
public sealed record ProviderResolution(string ProviderInstanceId, long ConfigurationRevision, string ImplementationId);

/// <summary>Build-time-composed checkpoint capability lookup; no Provider configuration is exposed.</summary>
public interface ICheckpointProviderCapability
{
    bool Supports(ProviderResolution selection, ResourceTypeId contract);
}

public abstract record DeploymentPrecondition
{
    private DeploymentPrecondition() { }
    public sealed record ExpectedAbsence : DeploymentPrecondition;
    public sealed record ExpectedGeneration(DeploymentGeneration Generation) : DeploymentPrecondition;
}

public enum DesiredPresence { Present, Absent }
