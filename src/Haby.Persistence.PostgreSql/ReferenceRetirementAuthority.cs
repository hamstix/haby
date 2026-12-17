using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static class ReferenceRetirementAuthority
{
    internal static Task<bool> HasUnmanagedGrantAsync(ManifestCatalogDbContext db, Guid association,
        DateTimeOffset now, CancellationToken token) =>
        (from use in db.ConfigurationSharedUses.AsNoTracking()
         join grant in db.ConfigurationAccess.AsNoTracking() on use.Document equals grant.RevisionId
         where use.Association == association && grant.RevokedAt == null && (grant.ExpiresAt == null || grant.ExpiresAt > now)
         select grant.Id).AnyAsync(token);

    internal static async Task<WorkloadReferenceRetirement?> FindClosedAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, long applied, ManifestLocalId resource, DurablePlanningInputs target, CancellationToken token)
    {
        var old = await db.ResourceManagement.AsNoTracking().Where(row => row.Deployment == owner.Id &&
            row.Environment == owner.EnvironmentRecordId && row.Application == owner.ApplicationRecordId &&
            row.Resource == resource.Value && row.SourceGeneration < applied).OrderByDescending(row => row.SourceGeneration).FirstOrDefaultAsync(token);
        if (old is not { Origin: ResourceOrigin.Referenced, Authority: ResourceLifecycleAuthority.ConsumptionOnly } ||
            await db.ResourceManagementHeads.AnyAsync(row => row.Environment == old.Environment &&
                row.Application == old.Application && row.Resource == old.Resource, token)) return null;

        var scope = await CompletedRetirementAsync(db, old, applied, token);
        if (scope is null) return null;
        var original = (await db.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == owner.Id && row.Generation == old.SourceGeneration, token)).Inputs();
        var originalProvider = original.Providers.Resource(resource);
        var targetProvider = target.Providers.Resource(resource);
        var originalResource = original.Providers.Declaration.Spec.Resources[resource];
        var targetResource = target.Providers.Declaration.Spec.Resources[resource];
        if (original.Acquisitions.Resource(resource) != target.Acquisitions.Resource(resource) || originalProvider != targetProvider ||
            originalResource.Type != targetResource.Type || originalResource.ProviderRef != targetResource.ProviderRef ||
            originalResource.DeletionPolicy != targetResource.DeletionPolicy || !originalResource.Properties.Equals(targetResource.Properties)) return null;
        return scope;
    }

    internal static async Task<WorkloadReferenceRetirement?> CompletedRetirementAsync(ManifestCatalogDbContext db,
        ResourceManagementRow old, long applied, CancellationToken token)
    {
        if (old is not { Origin: ResourceOrigin.Referenced, Authority: ResourceLifecycleAuthority.ConsumptionOnly } ||
            await db.ResourceManagementHeads.AnyAsync(row => row.Management == old.Id, token)) return null;
        var exact = "[{\"Association\":\"" + old.Id.ToString("D") + "\"}]";
        var retirement = await db.Database.SqlQuery<long>($"""
            SELECT generation AS "Value" FROM application_deployment_generations
            WHERE deployment_id = {old.Deployment} AND generation > {old.SourceGeneration} AND generation <= {applied}
                AND (graph_json::jsonb -> 'WorkloadUpdate' -> 'ReferenceRetirements') @> CAST({exact} AS jsonb)
            ORDER BY generation DESC LIMIT 1
            """).SingleOrDefaultAsync(token);
        if (retirement == 0) return null;
        var closed = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == old.Deployment && row.Generation == retirement, token);
        var proof = await UpdateRetirementCompletion.RequireProofAsync(db, closed, token);
        var scope = DurableOperationGraphCodec.Decode(closed.GraphJson).WorkloadUpdate?.Document.ReferenceRetirements?
            .SingleOrDefault(row => row.Association == old.Id && row.Resource == old.Resource && row.SourceGeneration == old.SourceGeneration);
        if (scope is null || proof.PriorApplied >= retirement) return null;
        return scope;
    }

    internal static async Task<bool> CanCloseAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        IReadOnlyList<WorkloadReferenceRetirement> retirements, DateTimeOffset now, CancellationToken token)
    {
        foreach (var retirement in retirements)
        {
            var head = await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(row =>
                row.Id == retirement.Association && row.Deployment == source.DeploymentId &&
                row.Environment == source.EnvironmentRecordId && row.Application == source.ApplicationRecordId &&
                row.Resource == retirement.Resource && row.SourceGeneration == retirement.SourceGeneration &&
                row.Origin == ResourceOrigin.Referenced && row.Authority == ResourceLifecycleAuthority.ConsumptionOnly, token);
            if (head is null || await ResourceContinuity.EvidenceAsync(db, head, token) != retirement.EvidenceFingerprint ||
                await HasUnmanagedGrantAsync(db, retirement.Association, now, token)) return false;

            var preparations = await (from use in db.ConfigurationSharedUses.AsNoTracking()
                                      join recipient in db.WorkloadConfigurationRecipients.AsNoTracking() on use.Document equals recipient.RevisionId
                                      join owner in db.ApplicationDeployments.AsNoTracking() on recipient.DeploymentId equals owner.Id
                                      where use.Association == retirement.Association && recipient.Generation <= owner.DesiredGeneration &&
                                          (recipient.Generation > (owner.AppliedGeneration ?? 0) ||
                                           recipient.DeploymentId != source.DeploymentId && recipient.Generation == owner.AppliedGeneration)
                                      select new { recipient.DeploymentId, recipient.Generation }).Distinct().Take(513).ToArrayAsync(token);
            if (preparations.Length > 512 || preparations.Any(x => x.DeploymentId != source.DeploymentId || x.Generation == source.Generation))
                return false;
            foreach (var preparation in preparations)
                await InternalGenerationAuthority.RequireSupersededPreparationAsync(db, source, preparation.Generation, token);
        }
        return true;
    }

    // The Workload completion transaction owns the exact aggregate lock and the Applied transition.
    internal static async Task CloseAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        IReadOnlyList<WorkloadReferenceRetirement> retirements, CancellationToken token)
    {
        foreach (var retirement in retirements)
            if (await db.ResourceManagementHeads.Where(row => row.Environment == source.EnvironmentRecordId &&
                row.Application == source.ApplicationRecordId && row.Resource == retirement.Resource &&
                row.Management == retirement.Association).ExecuteDeleteAsync(token) != 1)
                throw new InvalidDataException("Reference retirement association changed.");
    }
}
