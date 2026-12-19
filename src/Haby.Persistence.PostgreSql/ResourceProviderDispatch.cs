using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static class ResourceProviderDispatch
{
    internal sealed record PinnedProvider(ProviderInstanceRow Owner, ProviderConfigurationRevisionRow? Revision);

    internal static Task<PinnedProvider?> ReadPinnedProviderAsync(ManifestCatalogDbContext db, Guid provider, Guid environment,
        long revision, CancellationToken token) =>
        (from owner in db.ProviderInstances.AsNoTracking()
         where owner.Id == provider && owner.EnvironmentRecordId == environment
         join pinned in db.ProviderConfigurationRevisions.AsNoTracking().Where(row => row.RevisionNumber == revision && row.IsSealed)
             on new { Provider = owner.Id, owner.EnvironmentRecordId } equals new { Provider = pinned.ProviderInstanceId, pinned.EnvironmentRecordId } into revisions
         from pinned in revisions.DefaultIfEmpty()
         select new PinnedProvider(owner, pinned)).SingleOrDefaultAsync(token);

    // Capability refusal precedes codec decoding: a codec may itself require that capability.
    internal static async Task<IReadOnlyDictionary<ManifestLocalId, ProviderAdapterKey>> CaptureKeysAsync(
        ManifestCatalogDbContext db, DurablePlanningInputs inputs, CancellationToken token)
    {
        var result = new Dictionary<ManifestLocalId, ProviderAdapterKey>();
        foreach (var resource in inputs.Providers.Declaration.Spec.Resources.Keys)
        {
            var pin = inputs.Providers.Resource(resource);
            var id = Guid.Parse(pin.Instance.ToString());
            var environment = Guid.Parse(inputs.Environment.ToString());
            var key = await (from instance in db.ProviderInstances.AsNoTracking()
                             join revision in db.ProviderConfigurationRevisions.AsNoTracking() on instance.Id equals revision.ProviderInstanceId
                             where instance.Id == id && instance.EnvironmentRecordId == environment && revision.EnvironmentRecordId == environment &&
                                 revision.RevisionNumber == pin.Configuration.Value && revision.IsSealed && revision.ImplementationId == pin.Implementation.Value
                             select new ProviderAdapterKey(instance.ProviderKindId, revision.ConfigurationShapeId, revision.ImplementationId)).SingleOrDefaultAsync(token);
            result.Add(resource, key ?? throw new InvalidDataException("Exact Resource Provider is unavailable."));
        }
        return result;
    }

    internal static async Task<IReadOnlyDictionary<ManifestLocalId, DurableResourceProviderContext>> CaptureAsync(
        ManifestCatalogDbContext db, DurablePlanningInputs inputs, IEnumerable<IProviderConfigurationCodec> codecs, CancellationToken token, bool joinFrozen = false)
    {
        var result = new Dictionary<ManifestLocalId, DurableResourceProviderContext>();
        foreach (var resource in inputs.Providers.Declaration.Spec.Resources.Keys)
        {
            var pin = inputs.Providers.Resource(resource);
            var id = Guid.Parse(pin.Instance.ToString());
            var environment = Guid.Parse(inputs.Environment.ToString());
            var pinned = joinFrozen ? await ReadPinnedProviderAsync(db, id, environment, pin.Configuration.Value, token) : null;
            var instance = joinFrozen ? pinned?.Owner : await db.ProviderInstances.AsNoTracking().SingleOrDefaultAsync(
                x => x.Id == id && x.EnvironmentRecordId == environment, token);
            var revision = joinFrozen ? pinned?.Revision : await db.ProviderConfigurationRevisions.AsNoTracking().SingleOrDefaultAsync(
                x => x.ProviderInstanceId == id && x.EnvironmentRecordId == environment && x.RevisionNumber == pin.Configuration.Value && x.IsSealed, token);
            if (instance is null || revision is null || revision.ImplementationId != pin.Implementation.Value) throw new InvalidDataException("Exact Resource Provider is unavailable.");
            var matches = codecs.Where(x => x.ProviderKindId == instance.ProviderKindId && x.ShapeId == revision.ConfigurationShapeId && x.PayloadFormatVersion == revision.PayloadFormatVersion).ToArray();
            if (matches is not [var codec]) throw new InvalidDataException("Exact Resource configuration codec is unavailable.");
            PreparedProviderConfiguration configuration;
            try { configuration = codec.Encode(codec.Decode(revision.PayloadJson)); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Text.Json.JsonException or FormatException)
            { throw new InvalidDataException("Exact Resource configuration is unavailable."); }
            var references = await db.ProviderRevisionSecretRefs.AsNoTracking().Where(x => x.ProviderInstanceId == id && x.RevisionNumber == revision.RevisionNumber).ToArrayAsync(token);
            if (configuration.ProviderKindId != instance.ProviderKindId || configuration.ShapeId != revision.ConfigurationShapeId ||
                configuration.PayloadFormatVersion != revision.PayloadFormatVersion || configuration.SecretReferences.Count != references.Length ||
                configuration.SecretReferences.Any(r => !references.Any(x => x.Slot == r.Slot && x.SecretId.ToString() == r.Reference.SecretId.ToString() && x.SecretVersionId.ToString() == r.Reference.SecretVersionId.ToString())) ||
                configuration.PayloadJson != revision.PayloadJson || configuration.ImplementationId != pin.Implementation.Value) throw new InvalidDataException("Exact Resource configuration is inconsistent.");
            result.Add(resource, new(new(instance.ProviderKindId, revision.ConfigurationShapeId, revision.ImplementationId), configuration));
        }
        return result;
    }

    // Export selection and impact use the same validated exact revision rows in a bounded batch.
    internal static async Task<IReadOnlyDictionary<(Guid Provider, long Revision), PreparedProviderConfiguration>> CaptureSelectionAsync(
        ManifestCatalogDbContext db, EnvironmentRecordId environment, IEnumerable<(Guid Provider, long Revision)> requested,
        IEnumerable<IProviderConfigurationCodec> codecs, CancellationToken token)
    {
        var keys = requested.Distinct().ToArray();
        if (keys.Length == 0) return new Dictionary<(Guid, long), PreparedProviderConfiguration>();
        var providers = keys.Select(key => key.Provider).ToArray();
        var revisions = keys.Select(key => key.Revision).ToArray();
        var scope = Guid.Parse(environment.ToString());
        var exact = db.ProviderConfigurationRevisions.FromSqlInterpolated($"""
            SELECT revision.* FROM unnest({providers}, {revisions}) AS requested(provider_id, revision_number)
            JOIN provider_configuration_revisions AS revision ON revision.provider_instance_id = requested.provider_id
                AND revision.revision_number = requested.revision_number
            """).AsNoTracking().Where(row => row.EnvironmentRecordId == scope && row.IsSealed);
        var records = await (from revision in exact
                             join owner in db.ProviderInstances.AsNoTracking() on new { revision.ProviderInstanceId, revision.EnvironmentRecordId }
                                 equals new { ProviderInstanceId = owner.Id, owner.EnvironmentRecordId }
                             select new { revision, owner.ProviderKindId }).ToArrayAsync(token);
        var references = (await (from reference in db.ProviderRevisionSecretRefs.AsNoTracking()
                                 join revision in exact on new { reference.ProviderInstanceId, reference.RevisionNumber, reference.EnvironmentRecordId }
                                     equals new { revision.ProviderInstanceId, revision.RevisionNumber, revision.EnvironmentRecordId }
                                 select reference).ToArrayAsync(token)).ToLookup(row => (row.ProviderInstanceId, row.RevisionNumber));
        var prepared = new Dictionary<(Guid Provider, long Revision), PreparedProviderConfiguration>();
        foreach (var record in records)
        {
            var row = record.revision;
            var matches = codecs.Where(codec => codec.ProviderKindId == record.ProviderKindId && codec.ShapeId == row.ConfigurationShapeId &&
                codec.PayloadFormatVersion == row.PayloadFormatVersion).Take(2).ToArray();
            if (matches is not [var codec]) continue;
            PreparedProviderConfiguration configuration;
            try { configuration = codec.Encode(codec.Decode(row.PayloadJson)); }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException or System.Text.Json.JsonException or FormatException or InvalidDataException)
            { continue; }
            var expected = references[(row.ProviderInstanceId, row.RevisionNumber)].ToArray();
            if (configuration.ProviderKindId != record.ProviderKindId || configuration.ShapeId != row.ConfigurationShapeId ||
                configuration.PayloadFormatVersion != row.PayloadFormatVersion || configuration.ImplementationId != row.ImplementationId ||
                configuration.PayloadJson != row.PayloadJson || configuration.SecretReferences.Count != expected.Length ||
                configuration.SecretReferences.Any(reference => !expected.Any(item => item.Slot == reference.Slot &&
                    item.SecretId.ToString() == reference.Reference.SecretId.ToString() && item.SecretVersionId.ToString() == reference.Reference.SecretVersionId.ToString()))) continue;
            prepared.Add((row.ProviderInstanceId, row.RevisionNumber), configuration);
        }
        return prepared;
    }

    internal static async Task<bool> ValidateCreationAsync(ManifestCatalogDbContext db, DurablePlanningInputs inputs,
        DurableOperationGraph graph, IEnumerable<IProviderConfigurationCodec> codecs, DurableActionAdmission admission, CancellationToken token, bool joinFrozen = false)
    {
        var exact = await CaptureAsync(db, inputs, codecs, token, joinFrozen);
        var context = exact.Values.First();
        return admission.ValidateCreationGraph(inputs.Configuration!.Manifest.Spec, context.Provider, inputs, context.Configuration, graph, exact);
    }
}

public sealed partial class PostgreSqlDurableDeploymentPlanner
{
    private async Task<(DurablePlanStatus Status, ExactProviderResolution[] Resources, ProviderConfigurationRevisionRow? Revision)> CaptureResourceProvidersAsync(
        ManifestCatalogDbContext db, NormalizedApplicationManifest manifest, EnvironmentRecordId environment, CancellationToken token)
    {
        var entries = new List<ExactProviderResolution>();
        ProviderConfigurationRevisionRow? first = null;
        foreach (var group in manifest.Spec.Resources.GroupBy(x => x.Value.ProviderRef).OrderBy(x => x.Key.Value, StringComparer.Ordinal))
        {
            var env = Guid.Parse(environment.ToString());
            await PostgreSqlResourceNamingStore.LockAsync(db, env, group.Key.Value, true, token);
            var resolved = await aliases.ResolveAsync(environment, group.Key, token);
            if (resolved is null) return (DurablePlanStatus.AliasNotResolved, [], null);
            if (resolved.Alias != group.Key) return (DurablePlanStatus.PlanInputUnavailable, [], null);
            var revision = await db.ProviderConfigurationRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.ProviderInstanceId == Guid.Parse(resolved.Binding.InstanceId.ToString()) &&
                x.RevisionNumber == resolved.Binding.RevisionNumber.Value && x.EnvironmentRecordId == env && x.IsSealed, token);
            if (revision is null || revision.ImplementationId != resolved.ImplementationId) return (DurablePlanStatus.ProviderRevisionUnavailable, [], null);
            first ??= revision;
            ResourceNamingSnapshot naming;
            try { naming = (await PostgreSqlResourceNamingStore.CaptureAsync(db, env, group.Key.Value, token)).Snapshot; }
            catch (InvalidDataException) { return (DurablePlanStatus.PlanInputUnavailable, [], null); }
            entries.AddRange(group.Select(x => new ExactProviderResolution(new ProviderInput.Resource(x.Key), environment, group.Key,
                resolved.Binding.InstanceId, resolved.Binding.RevisionNumber, ProviderImplementationId.Create(resolved.ImplementationId), ResourceNamingCodec.Exact(naming))));
        }
        return (DurablePlanStatus.Planned, entries.ToArray(), first);
    }
}
