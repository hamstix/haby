using System.Data;
using System.Data.Common;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

/// <summary>One coherent, uncached application-use decision. Neither authentication route can override it.</summary>
public sealed class PostgreSqlConfigurationApplicationAuthorization(IDbContextFactory<ManifestCatalogDbContext> contexts,
    PostgreSqlExternalOperationOutputs outputs) : IConfigurationApplicationAuthorization
{
    public async ValueTask<bool> AuthorizeAsync(ConfigurationDeliveryArtifact artifact,
        IReadOnlyList<ConfigurationSharedCredentialUse> uses, CancellationToken token)
    {
        try
        {
            await using var db = await contexts.CreateDbContextAsync(token);
            await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
            if (!await AuthorizeDocumentAsync(db, artifact, token)) return false;
            var document = Guid.Parse(artifact.Revision.Metadata.Id.ToString());
            var saved = await db.ConfigurationSharedUses.AsNoTracking().Where(x => x.Document == document).Take(uses.Count + 1).ToArrayAsync(token);
            if (saved.Length != uses.Count || !await HasExactUsesAsync(db, artifact.Environment, uses.Select(use => use.Scope), token)) return false;
            var remaining = saved.ToDictionary(row => row.ProjectionHash, StringComparer.Ordinal);
            foreach (var use in uses)
            {
                token.ThrowIfCancellationRequested();
                if (!remaining.Remove(ResourcesReadyCheckpointCodec.Hash(use.Projection), out var exact) ||
                    ManifestCatalogDbContext.ConfigurationSharedUseIdentity.From(exact) !=
                    ManifestCatalogDbContext.ConfigurationSharedUseIdentity.From(Row(artifact, use, exact.Association)) ||
                    !await outputs.ConfirmStoredSharedDeliveryAsync(db, artifact, use, exact, token)) return false;
            }
            return uses.Count != 0 && remaining.Count == 0;
        }
        catch (InvalidDataException) { return false; }
        catch (DbException) { throw new ConfigurationDeliveryStorageException(); }
    }

    // Called only by the existing document-acceptance transaction; no inferred or unmaterialized dependencies.
    internal async Task<bool> CaptureAsync(ManifestCatalogDbContext db, ConfigurationDeliveryArtifact artifact,
        IReadOnlyList<ConfigurationSharedCredentialUse> uses, CancellationToken token)
    {
        if (uses.Count == 0) return true;
        var environment = Guid.Parse(artifact.Environment.ToString());
        if (!await db.AcquireDocumentUseGatesAsync(environment, uses.Select(x => Guid.Parse(x.Scope.Provider.ToString())), token) ||
            await SourceAsync(db, artifact, requireDocument: false, token) is null ||
            !await HasExactUsesAsync(db, artifact.Environment, uses.Select(use => use.Scope), token)) return false;
        var rows = new List<ConfigurationSharedUseRow>();
        foreach (var use in uses)
        {
            var association = await outputs.ConfirmSharedDeliveryAsync(db, artifact, use, token);
            if (association is null) return false;
            rows.Add(Row(artifact, use, association.Value));
        }
        if (rows.Select(x => x.ProjectionHash).Distinct(StringComparer.Ordinal).Count() != rows.Count) return false;
        foreach (var row in rows)
        {
            db.AuthorizeDocumentSharedUse(row);
            db.ConfigurationSharedUses.Add(row);
        }
        return true;
    }

    private static ConfigurationSharedUseRow Row(ConfigurationDeliveryArtifact artifact, ConfigurationSharedCredentialUse use, Guid association) => new()
    {
        Document = Guid.Parse(artifact.Revision.Metadata.Id.ToString()),
        ProjectionHash = ResourcesReadyCheckpointCodec.Hash(use.Projection),
        Projection = use.Projection,
        Environment = Guid.Parse(artifact.Environment.ToString()),
        Application = Guid.Parse((use.Export?.Revision.ApplicationRecordId ?? artifact.Revision.Metadata.Revision.ApplicationRecordId).ToString()),
        Resource = use.Pin.ResourceLocalId.Value,
        Association = association,
        Provider = Guid.Parse(use.Scope.Provider.ToString()),
        Revision = use.Scope.Revision.Value,
        Slot = use.Scope.Slot,
        Secret = Guid.Parse(use.Scope.Reference.SecretId.ToString()),
        Version = Guid.Parse(use.Scope.Reference.SecretVersionId.ToString()),
        Producer = use.Pin.Producer.Value,
        Attempt = use.Attempt,
        Formatter = use.Pin.Formatter?.Value ?? throw new InvalidDataException(),
        Implementation = use.Pin.FormatterImplementation?.Value ?? throw new InvalidDataException()
    };

    private static async Task<bool> AuthorizeDocumentAsync(ManifestCatalogDbContext db, ConfigurationDeliveryArtifact artifact,
        CancellationToken token)
    {
        var revision = artifact.Revision;
        var metadata = revision.Metadata;
        var deployment = Guid.Parse(metadata.Target.Deployment.ToString());
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == deployment, token);
        if (owner is null || owner.EnvironmentRecordId.ToString() != artifact.Environment.ToString() ||
            owner.ApplicationRecordId.ToString() != metadata.Revision.ApplicationRecordId.ToString() ||
            metadata.Target.Generation.Value > owner.DesiredGeneration) return false;
        if (metadata.Target.Generation.Value == owner.AppliedGeneration || metadata.Target.Generation.Value == owner.DesiredGeneration)
            return await SourceAsync(db, artifact, requireDocument: true, token) is not null;

        // The protected document and complete captured per-use identities already
        // established the original target at acceptance. No historical graph read
        // can confer a current grant, identity or Resource association.
        var payload = ConfigurationDocumentCodec.Encode(revision);
        var frozen = ConfigurationPlanningSnapshotCodec.Decode(revision.FrozenInputs, metadata.Revision);
        var id = Guid.Parse(metadata.Id.ToString());
        return ConfigurationDocumentCodec.Fingerprint(payload) == metadata.Fingerprint &&
            frozen.Manifest.ApplicationId == metadata.Application && frozen.Layouts.Any(layout => layout.Component == metadata.Target.Component &&
                layout.Documents.Any(document => document.Definition.Id == metadata.Target.Document && document.Definition.FileName == metadata.FileName)) &&
            await db.ConfigurationDocuments.AsNoTracking().AnyAsync(row => row.Id == id && row.DeploymentId == deployment &&
                row.Generation == metadata.Target.Generation.Value && row.Component == metadata.Target.Component.Value &&
                row.Document == metadata.Target.Document.Value && row.Fingerprint == metadata.Fingerprint && row.Payload == payload, token);
    }

    private static async Task<DeploymentGenerationRow?> SourceAsync(ManifestCatalogDbContext db, ConfigurationDeliveryArtifact artifact,
        bool requireDocument, CancellationToken token)
    {
        var revision = artifact.Revision;
        var metadata = revision.Metadata;
        var deployment = Guid.Parse(metadata.Target.Deployment.ToString());
        var query = db.DeploymentGenerations.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == metadata.Target.Generation.Value);
        if (await query.AnyAsync(x => x.ConfigurationJson.Length > ConfigurationDocumentCodec.MaxBytes || x.GraphJson.Length > ConfigurationDocumentCodec.MaxBytes ||
            x.ProviderInputsJson.Length > ConfigurationDocumentCodec.MaxBytes, token)) throw new ConfigurationDocumentLimitException();
        var source = await query.SingleOrDefaultAsync(token);
        if (source is null || source.EnvironmentRecordId.ToString() != artifact.Environment.ToString() ||
            source.ApplicationRecordId.ToString() != metadata.Revision.ApplicationRecordId.ToString() || source.RevisionNumber != metadata.Revision.RevisionNumber.Value ||
            source.PlanId.ToString() != metadata.Plan.ToString() || source.EnvironmentKey != metadata.Environment.Value ||
            source.ConfigurationJson != revision.FrozenInputs || PostgreSqlConfigurationDocumentStore.InputFingerprint(source) != metadata.FrozenInputFingerprint ||
            ConfigurationDocumentCodec.Fingerprint(ConfigurationDocumentCodec.Encode(revision)) != metadata.Fingerprint) return null;
        _ = source.Inputs();
        var frozen = ConfigurationPlanningSnapshotCodec.Decode(source.ConfigurationJson, metadata.Revision);
        if (frozen.Manifest.ApplicationId != metadata.Application || !frozen.Layouts.Any(x => x.Component == metadata.Target.Component &&
            x.Documents.Any(d => d.Definition.Id == metadata.Target.Document && d.Definition.FileName == metadata.FileName))) return null;
        if (requireDocument)
        {
            var id = Guid.Parse(metadata.Id.ToString());
            if (!await db.ConfigurationDocuments.AsNoTracking().AnyAsync(x => x.Id == id && x.DeploymentId == deployment &&
                x.Generation == metadata.Target.Generation.Value && x.Component == metadata.Target.Component.Value && x.Document == metadata.Target.Document.Value &&
                x.Fingerprint == metadata.Fingerprint, token)) return null;
        }
        return source;
    }

    internal static Task<bool> HasExportUsesAsync(ManifestCatalogDbContext db, EnvironmentRecordId environment,
        ConfigurationPlanningSnapshot configuration, CancellationToken token) =>
        HasExactUsesAsync(db, environment, configuration.SelectedExportDelivery(), token);

    internal static Task<bool> HasUsesAsync(ManifestCatalogDbContext db, SharedApplicationDelivery delivery, CancellationToken token) =>
        HasExactUsesAsync(db, delivery.Environment, delivery.Scopes, token);

    internal static async Task<bool> HasExactUsesAsync(ManifestCatalogDbContext db, EnvironmentRecordId environment,
        IEnumerable<SharedCredentialScope> uses, CancellationToken token)
    {
        var scopes = uses.Distinct().ToArray();
        if (scopes.Any(scope => scope.Environment != environment || scope.Use != SharedCredentialUse.ApplicationDelivery)) return false;
        if (scopes.Length == 0) return true;
        var environmentId = Guid.Parse(environment.ToString());
        foreach (var group in scopes.GroupBy(scope => (scope.Provider, scope.Revision)))
        {
            var provider = Guid.Parse(group.Key.Provider.ToString());
            var revision = group.Key.Revision.Value;
            var slots = group.Select(scope => scope.Slot).Distinct(StringComparer.Ordinal).ToArray();
            var active = await ActiveApplicationUses(db, environmentId)
                .Where(binding => binding.ProviderInstanceId == provider && binding.RevisionNumber == revision && slots.Contains(binding.Slot))
                .Select(binding => new { binding.Slot, binding.SecretId, binding.SecretVersionId }).Take(slots.Length + 1).ToArrayAsync(token);
            var exact = active.Select(binding => (binding.Slot, binding.SecretId, binding.SecretVersionId)).ToHashSet();
            if (active.Length > slots.Length || !group.All(scope => exact.Contains((scope.Slot,
                Guid.Parse(scope.Reference.SecretId.ToString()), Guid.Parse(scope.Reference.SecretVersionId.ToString()))))) return false;
        }
        return true;
    }
    internal static IQueryable<SharedCredentialBindingRow> ActiveApplicationUses(ManifestCatalogDbContext db, Guid environment) =>
        from binding in db.SharedCredentialBindings.AsNoTracking()
        join revision in db.ProviderConfigurationRevisions.AsNoTracking() on
            new { binding.ProviderInstanceId, binding.RevisionNumber, binding.EnvironmentRecordId } equals
            new { revision.ProviderInstanceId, revision.RevisionNumber, revision.EnvironmentRecordId }
        join metadata in db.Secrets.AsNoTracking() on binding.SecretId equals metadata.Id
        join materialVersion in db.SecretVersions.AsNoTracking() on binding.SecretVersionId equals materialVersion.Id
        where binding.EnvironmentRecordId == environment && binding.Use == "ApplicationDelivery" && revision.IsSealed &&
            metadata.EnvironmentRecordId == environment && metadata.Owner == "Environment" && metadata.Purpose == "SharedApplicationCredential" && metadata.Name != null &&
            metadata.ApplicationRecordId == null && metadata.ResourceLocalId == null && materialVersion.SecretId == binding.SecretId &&
            !db.SharedCredentialRevocations.Any(x => x.ProviderInstanceId == binding.ProviderInstanceId && x.RevisionNumber == binding.RevisionNumber && x.Slot == binding.Slot)
        select binding;
}
