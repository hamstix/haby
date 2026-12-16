using System.Data;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlConfigurationDocumentStore : IDeveloperConfigurationStore
{
    async ValueTask<DeveloperAppliedSnapshot?> IDeveloperConfigurationStore.ReadAsync(DeveloperAccessGrant grant, ApplicationId application,
        IReadOnlyList<DeveloperDocumentTarget> documents, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var view = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var environment = Guid.Parse(grant.Environment.ToString());
        var owner = await (from deployment in db.ApplicationDeployments.AsNoTracking()
                           join current in db.Applications.AsNoTracking() on deployment.ApplicationRecordId equals current.Id
                           where deployment.EnvironmentRecordId == environment && current.ApplicationId == application.Value
                           select deployment).SingleOrDefaultAsync(token);
        if (owner?.AppliedGeneration is not { } generation) return null;
        var target = new ConfigurationApplicationTarget(ApplicationDeploymentId.Parse(owner.Id.ToString()), DeploymentGeneration.Create(generation));
        var source = await Source(db, target, token);
        if (source is null || source.EnvironmentRecordId != environment || source.ApplicationRecordId != owner.ApplicationRecordId ||
            source.EnvironmentKey != grant.EnvironmentKey.Value) return null;

        var frozen = Frozen(source);
        if (frozen.Manifest.ApplicationId != application) return null;
        var fingerprint = InputFingerprint(source);
        var bytes = 0L;
        var artifacts = new List<ConfigurationDeliveryArtifact>(documents.Count);
        foreach (var selection in documents)
        {
            var document = new ConfigurationDocumentTarget(target.Deployment, target.Generation, selection.Component, selection.Document);
            var definition = frozen.Layouts.SingleOrDefault(x => x.Component == selection.Component)?.Documents.SingleOrDefault(x => x.Definition.Id == selection.Document);
            if (definition is null) return null;
            var row = await Row(db, document, token);
            if (row is null) return null;
            bytes += row.Payload.Length;
            if (bytes > 4L * ConfigurationDocumentCodec.MaxBytes) throw new ConfigurationDocumentLimitException();
            var revision = Decode(row, document);
            var metadata = revision.Metadata;
            if (revision.FrozenInputs != source.ConfigurationJson || metadata.FrozenInputFingerprint != fingerprint ||
                metadata.Plan.ToString() != source.PlanId.ToString() || metadata.Revision != frozen.Revision ||
                metadata.Environment != grant.EnvironmentKey || metadata.Application != application ||
                metadata.FileName != definition.Definition.FileName) return null;
            artifacts.Add(new(revision, grant.Environment));
        }
        return new(target, artifacts);
    }

    async ValueTask<DeveloperSnapshotStatus> IDeveloperConfigurationStore.ConfirmAsync(DeveloperAccessGrant grant, ConfigurationApplicationTarget target, CancellationToken token)
    {
        var environment = Guid.Parse(grant.Environment.ToString());
        var deployment = Guid.Parse(target.Deployment.ToString());
        var now = clock.GetUtcNow();
        await using var db = await contexts.CreateDbContextAsync(token);
        var current = await db.DeveloperAccess.AsNoTracking().Where(row => row.Id == grant.Id &&
            row.EnvironmentRecordId == environment && row.ExpiresAt == grant.ExpiresAt && row.ExpiresAt > now && row.RevokedAt == null)
            .Select(_ => (bool?)db.ApplicationDeployments.Any(row => row.Id == deployment &&
                row.EnvironmentRecordId == environment && row.AppliedGeneration == target.Generation.Value)).SingleOrDefaultAsync(token);
        return current switch
        {
            true => DeveloperSnapshotStatus.Current,
            false => DeveloperSnapshotStatus.AppliedChanged,
            null => DeveloperSnapshotStatus.AccessDenied
        };
    }
}
