using System.Collections.Immutable;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

/// <summary>Transaction-owned scope synchronization, including keys with no assignment row.</summary>
internal static class ConfigurationPlanningCapture
{
    internal static async Task LockAsync(ManifestCatalogDbContext context, Guid environment,
        IEnumerable<ProfileAssignmentTarget> targets, bool shared, CancellationToken token)
    {
        // Every multi-scope reader acquires the same ordinal key order. Writers acquire
        // one exclusive key before reading/CAS, including Unchanged and first insertion.
        // Locks are transaction-scoped; caller cancellation reaches PostgreSQL lock waits.
        await context.Database.ExecuteSqlRawAsync("SET LOCAL lock_timeout = '15s'", token);
        foreach (var key in targets.Select(t => LockKey(environment, t)).Order(StringComparer.Ordinal))
            if (shared) await context.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock_shared(hashtextextended({key}, 0))", token);
            else await context.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", token);
    }

    internal static string LockKey(Guid environment, ProfileAssignmentTarget target)
    {
        var (kind, app, component) = Key(target);
        return $"haby-configuration:{environment:N}:{kind}:{app}:{component}";
    }
    private static (string Kind, string App, string Component) Key(ProfileAssignmentTarget target) => target switch
    {
        ProfileAssignmentTarget.Environment => ("environment", "", ""),
        ProfileAssignmentTarget.Application a => ("application", a.ApplicationId.Value, ""),
        ProfileAssignmentTarget.Component c => ("component", c.ApplicationId.Value, c.ComponentRef.Value),
        _ => throw new InvalidDataException("Unsupported configuration scope.")
    };

    internal static async Task<IReadOnlyList<ConfigurationPlanningScope>> ReadScopesAsync(ManifestCatalogDbContext context,
        EnvironmentMetadata environment, NormalizedApplicationManifest manifest, CancellationToken token)
    {
        var targets = ConfigurationPlanningSnapshot.Targets(manifest);
        var id = Guid.Parse(environment.RecordId.ToString());
        await LockAsync(context, id, targets, true, token);
        var result = new List<ConfigurationPlanningScope>();
        foreach (var target in targets)
        {
            var (kind, app, component) = Key(target);
            var row = await context.ProfileAssignments.AsNoTracking().SingleOrDefaultAsync(x =>
                x.EnvironmentRecordId == id && x.TargetKind == kind && x.ApplicationId == app && x.ComponentRef == component, token);
            var stored = row is null ? null : PostgreSqlProfileAssignmentStore.Rehydrate(row, environment, target);
            result.Add(new(target, stored?.Token, stored?.Declaration ?? new(target, [])));
        }
        return result;
    }

    internal static async Task<IReadOnlyList<ConfigurationPlanningScope>> ReadInspectionScopesAsync(ManifestCatalogDbContext context,
        EnvironmentMetadata environment, NormalizedApplicationManifest manifest, CancellationToken token)
    {
        var components = manifest.Spec.Components.Keys.Select(id => id.Value).ToArray();
        var application = manifest.ApplicationId.Value;
        var id = Guid.Parse(environment.RecordId.ToString());
        var rows = await context.ProfileAssignments.AsNoTracking().Where(row => row.EnvironmentRecordId == id &&
            (row.TargetKind == "environment" || row.ApplicationId == application &&
                (row.TargetKind == "application" || row.TargetKind == "component" && components.Contains(row.ComponentRef))))
            .ToArrayAsync(token);
        var index = rows.ToDictionary(row => (row.TargetKind, row.ApplicationId, row.ComponentRef));
        return MaterializeInspectionScopes(environment, manifest, index);
    }

    internal static IReadOnlyList<ConfigurationPlanningScope> MaterializeInspectionScopes(EnvironmentMetadata environment,
        NormalizedApplicationManifest manifest, IReadOnlyDictionary<(string, string, string), ProfileAssignmentRow> index)
    {
        var targets = ConfigurationPlanningSnapshot.Targets(manifest);
        return [.. targets.Select(target =>
        {
            var stored = index.TryGetValue(Key(target), out var row) ? PostgreSqlProfileAssignmentStore.Rehydrate(row, environment, target) : null;
            return new ConfigurationPlanningScope(target, stored?.Token, stored?.Declaration ?? new(target, []));
        })];
    }

    internal static async Task<(ConfigurationPlanningSnapshot? Snapshot, ProfileExpansionResult Expansion)> CaptureAsync(
        ManifestCatalogDbContext context, EnvironmentMetadata environment, ManifestRevisionRef revision,
        NormalizedApplicationManifest manifest, CancellationToken token, ConfigurationRenderingCatalog rendering, IReadOnlyList<ConfigurationRenderPin>? frozenPins = null, IReadOnlyList<DurableOperationNode>? producers = null,
        IReadOnlyList<ApplicationExportSource>? exports = null,
        Func<ManifestLocalId, ApplicationExportSource?, PreparedProviderConfiguration?>? provider = null)
    {
        var (snapshot, expansion, _) = await CaptureWithParameterTokenAsync(context, environment, revision, manifest, token, rendering, frozenPins, producers, exports, provider);
        return (snapshot, expansion);
    }

    internal static async Task<(ConfigurationPlanningSnapshot? Snapshot, ProfileExpansionResult Expansion, AssignmentToken? ParameterToken)> CaptureWithParameterTokenAsync(
        ManifestCatalogDbContext context, EnvironmentMetadata environment, ManifestRevisionRef revision,
        NormalizedApplicationManifest manifest, CancellationToken token, ConfigurationRenderingCatalog rendering, IReadOnlyList<ConfigurationRenderPin>? frozenPins = null,
        IReadOnlyList<DurableOperationNode>? producers = null, IReadOnlyList<ApplicationExportSource>? exports = null,
        Func<ManifestLocalId, ApplicationExportSource?, PreparedProviderConfiguration?>? provider = null)
    {
        var (resolved, expansion, parameterToken) = await ResolveAsync(context, environment, revision, manifest, exports, token);
        var result = resolved is null ? (Snapshot: (ConfigurationPlanningSnapshot?)null, Expansion: expansion) : ConfigurationPlanningSnapshot.Bind(resolved, rendering, frozenPins, producers, provider: provider);
        if (result.Snapshot is { Exports.Count: > 0 } snapshot &&
            !await PostgreSqlConfigurationApplicationAuthorization.HasExportUsesAsync(context, environment.RecordId, snapshot, token))
            throw new InvalidDataException("Selected Application export delivery authority unavailable.");
        return (result.Snapshot, result.Expansion, parameterToken);
    }

    internal static async Task<(ConfigurationPlanningSnapshot.Resolved? Inputs, ProfileExpansionResult Expansion, AssignmentToken? ParameterToken)> ResolveAsync(
        ManifestCatalogDbContext context, EnvironmentMetadata environment, ManifestRevisionRef revision,
        NormalizedApplicationManifest manifest, IReadOnlyList<ApplicationExportSource>? exports, CancellationToken token)
    {
        var state = await PostgreSqlApplicationParameterAssignmentStore.ReadForPlanningAsync(context, environment.RecordId,
            revision.ApplicationRecordId, token);
        var parameters = ResolveParameters(manifest, environment, state);
        if (parameters.Diagnostics.Count > 0) return (null, new([], parameters.Diagnostics), state?.Token);
        var scopes = await ReadScopesAsync(context, environment, manifest, token);
        var references = scopes.SelectMany(x => x.Declaration.Decisions).OfType<ProfileDecision.Use>()
            .Select(x => x.Reference).Distinct().ToArray();
        var profiles = await PostgreSqlConfigurationProfileStore.ReadExactAsync(context, references, token);
        var names = profiles.SelectMany(x => x.Contributions).SelectMany(x => x.SecretProjections).Select(x => x.SecretRef).Distinct().ToArray();
        var secrets = new Dictionary<ProfileNamedSecretRef, SecretRef>();
        foreach (var named in names)
        {
            var row = await (from secret in context.Secrets.AsNoTracking()
                             join version in context.SecretVersions.AsNoTracking() on secret.Id equals version.SecretId
                             where secret.EnvironmentRecordId == Guid.Parse(environment.RecordId.ToString()) &&
                                   secret.Owner == "Environment" && secret.Purpose == "Configuration" &&
                                   secret.ApplicationRecordId == null && secret.ResourceLocalId == null &&
                                   secret.Name == named.Name && version.Number == named.Version
                             select new { secret.Id, Version = version.Id }).SingleOrDefaultAsync(token);
            if (row is not null) secrets.Add(named, new(SecretId.Parse(row.Id.ToString()), SecretVersionId.Parse(row.Version.ToString())));
        }
        var (inputs, expansion) = ConfigurationPlanningSnapshot.Resolve(revision, manifest, scopes, profiles, secrets, parameters.Snapshot, exports);
        return (inputs, expansion, state?.Token);
    }

    internal static async Task<bool> IsCurrentAsync(ManifestCatalogDbContext context, EnvironmentMetadata environment,
        ConfigurationPlanningSnapshot.Resolved inputs, AssignmentToken? parameterToken, CancellationToken token)
    {
        // Assignment locks use the same order as capture, with immutable Profile revisions and named Secret versions.
        var state = await PostgreSqlApplicationParameterAssignmentStore.ReadForPlanningAsync(context, environment.RecordId,
            inputs.Revision.ApplicationRecordId, token);
        var scopes = await ReadScopesAsync(context, environment, inputs.Manifest, token);
        if (!SameScopes(scopes, inputs.Scopes)) return false;
        if (state?.Token == parameterToken) return true;
        var (current, diagnostics) = ResolveParameters(inputs.Manifest, environment, state);
        return diagnostics.Count == 0 && (current is null ? inputs.Parameters is null : inputs.Parameters is { } prior &&
            current.Environment == prior.Environment && current.Values.SequenceEqual(prior.Values) &&
            current.Dependencies.Count == prior.Dependencies.Count && current.Dependencies.All(x =>
                prior.Dependencies.TryGetValue(x.Key, out var value) && x.Value.Equals(value)));
    }

    private static (ParameterPlanningSnapshot? Snapshot, IReadOnlyList<ProfileExpansionDiagnostic> Diagnostics) ResolveParameters(
        NormalizedApplicationManifest manifest, EnvironmentMetadata environment, ApplicationParameterAssignmentState? state) =>
        ParameterPlanningSnapshot.Resolve(manifest, environment.Name,
            state?.Values ?? ImmutableDictionary<ApplicationParameterKey, ConfigurationValue>.Empty);

    internal static bool ParametersChanged(ParameterPlanningSnapshot? frozen, ConfigurationPlanningSnapshot? current,
        ProfileExpansionResult expansion)
    {
        if (expansion.Diagnostics.Any(x => x.Code is "parameter.assignment.incompatible" or "parameter.value.required"))
            return true;
        if (current is null) return false;
        var observed = current.Parameters;
        if (frozen is null || observed is null) return frozen is not null || observed is not null;
        return frozen.Environment != observed.Environment || frozen.Dependencies.Count != observed.Dependencies.Count ||
            frozen.Dependencies.Any(x => !observed.Dependencies.TryGetValue(x.Key, out var value) || !x.Value.Equals(value));
    }

    internal static bool SameScopes(IReadOnlyList<ConfigurationPlanningScope> left, IReadOnlyList<ConfigurationPlanningScope> right) =>
        left.Count == right.Count && left.Zip(right).All(x => x.First.Target == x.Second.Target &&
            x.First.Token == x.Second.Token && x.First.Declaration.Equals(x.Second.Declaration));
}
