using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

public sealed record DeveloperAccessGrant(Guid Id, EnvironmentRecordId Environment, EnvironmentId EnvironmentKey,
    string Actor, DateTimeOffset CreatedAt, DateTimeOffset ExpiresAt, DateTimeOffset? RevokedAt, string? RevokedBy);

public sealed class DeveloperAccessCreated(DeveloperAccessGrant grant, string credential)
{
    public DeveloperAccessGrant Grant { get; } = grant;
    public string Credential { get; } = credential;
    public override string ToString() => "[Developer access created]";
}

public interface IDeveloperAccessStore
{
    ValueTask<DeveloperAccessCreated?> CreateAsync(EnvironmentId environment, string actor, DateTimeOffset expiresAt, CancellationToken token);
    ValueTask<DeveloperAccessGrant?> RevokeAsync(Guid id, string actor, CancellationToken token);
    ValueTask<DeveloperAccessGrant?> AuthorizeAsync(string credential, EnvironmentId environment, CancellationToken token);
}

internal readonly record struct DeveloperDocumentTarget(ManifestLocalId Component, ManifestLocalId Document);

internal sealed record DeveloperAppliedSnapshot(ConfigurationApplicationTarget Target, IReadOnlyList<ConfigurationDeliveryArtifact> Documents);

internal enum DeveloperSnapshotStatus { Current, AccessDenied, AppliedChanged }

internal interface IDeveloperConfigurationStore
{
    ValueTask<DeveloperAppliedSnapshot?> ReadAsync(DeveloperAccessGrant grant, ApplicationId application,
        IReadOnlyList<DeveloperDocumentTarget> documents, CancellationToken token);
    ValueTask<DeveloperSnapshotStatus> ConfirmAsync(DeveloperAccessGrant grant, ConfigurationApplicationTarget target, CancellationToken token);
}
