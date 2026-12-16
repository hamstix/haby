using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Persistence.PostgreSql;

internal static class ApplicationExportDependencies
{
    internal static async Task<bool> IsConfigurationOnlyAsync(ManifestCatalogDbContext db, ApplicationDeploymentRow deployment,
        CancellationToken token)
    {
        if (deployment.AppliedGeneration is not { } applied || applied != deployment.DesiredGeneration) return false;
        var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(
            row => row.DeploymentId == deployment.Id && row.Generation == applied, token);
        return !source.InternalEffects && source.Inputs().Providers.Declaration.Spec.Resources.Count == 0;
    }

    internal static Task LockAsync(ManifestCatalogDbContext db, EnvironmentRecordId environment, CancellationToken token)
    {
        // Adding a dependency can close a cycle through other Applications. Serialize
        // changes to the Environment's accepted export graph before checking it.
        var key = $"haby-application-exports:{environment}";
        return db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", token);
    }

    internal static async Task<IReadOnlyList<(ApplicationId Consumer, ApplicationExportSource Export)>> ReadAsync(
        ManifestCatalogDbContext db, EnvironmentRecordId environment, CancellationToken token)
    {
        var scope = Guid.Parse(environment.ToString());
        var active = await db.DeploymentGenerations.FromSqlInterpolated($"""
            SELECT generation.*
            FROM application_deployment_generations generation
            JOIN application_deployments deployment ON deployment.id = generation.deployment_id
            WHERE deployment.environment_record_id = {scope} AND generation.environment_record_id = {scope}
              AND generation.application_record_id = deployment.application_record_id
              AND generation.generation IN (deployment.desired_generation, deployment.applied_generation)
              AND jsonb_exists(generation.configuration_json::jsonb, 'exportSources')
            """).AsNoTracking().ToArrayAsync(token);
        // Keep both heads. A pending removal cannot release the old Applied consumer.
        return active.Select(row => row.Inputs()).SelectMany(inputs => inputs.Configuration!.Exports.Select(export =>
            (inputs.Providers.Declaration.ApplicationId, export))).Distinct().ToArray();
    }

    internal static bool ClosesCycle(ApplicationId consumer, IEnumerable<ApplicationId> sources,
        IEnumerable<(ApplicationId Consumer, ApplicationId Owner)> accepted)
    {
        var peers = accepted.ToLookup(row => row.Consumer, row => row.Owner);
        var visited = new HashSet<ApplicationId>();
        var paths = new Stack<ApplicationId>(sources);
        while (paths.TryPop(out var peer))
        {
            if (peer == consumer) return true;
            if (visited.Add(peer))
                foreach (var next in peers[peer]) paths.Push(next);
        }
        return false;
    }
}

public sealed partial class PostgreSqlDurableDeploymentPlanner
{
    internal async Task<DurableCommitResult?> ValidateExportCommitAsync(ManifestCatalogDbContext db, DurablePlanningInputs inputs,
        DurableOperationGraph graph, ApplicationDeploymentRow? actual, CancellationToken token)
    {
        var configuration = inputs.Configuration!;
        DurablePlanningInputs? oldOwner = null;
        if (actual?.AppliedGeneration is { } applied)
        {
            var previous = await db.DeploymentGenerations.AsNoTracking().SingleAsync(
                row => row.DeploymentId == actual.Id && row.Generation == applied, token);
            oldOwner = previous.Inputs();
        }
        var ownedExports = oldOwner?.Providers.Declaration.Spec.Exports.Count > 0;
        if (configuration.Exports.Count == 0 && !ownedExports && configuration.Manifest.Spec.Exports.Count == 0)
            return null;

        if (configuration.Exports.Count > 0 && !await db.AcquireDocumentUseGatesAsync(Guid.Parse(inputs.Environment.ToString()),
            configuration.Exports.Select(source => Guid.Parse(source.Delivery.Provider.ToString())), token))
            return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
        await ApplicationExportDependencies.LockAsync(db, inputs.Environment, token);
        if (configuration.Exports.Count > 0)
        {
            if (await CaptureExportsAsync(db, inputs.Environment, configuration.Manifest, token) is not { } current ||
                !configuration.Exports.SequenceEqual(current))
                return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
        }

        if (ownedExports)
        {
            var consumers = await ApplicationExportDependencies.ReadAsync(db, inputs.Environment, token);
            var affected = consumers.Where(use => use.Export.Revision.ApplicationRecordId == inputs.Revision.ApplicationRecordId &&
                !PostgreSqlExternalOperationOutputs.RetainsExport(inputs, graph, oldOwner!, use.Export))
                .Select(use => use.Consumer).Distinct().OrderBy(id => id.Value, StringComparer.Ordinal).ToArray();
            if (affected.Length != 0) return new DurableCommitResult.ExportInUse(affected);
        }
        return null;
    }
}
