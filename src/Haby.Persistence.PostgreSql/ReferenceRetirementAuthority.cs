using System.Text;
using System.Text.Json;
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
        return scope is not null && await MatchesOriginalAsync(db, old, target, token) ? scope : null;
    }

    internal static async Task<bool> MatchesOriginalAsync(ManifestCatalogDbContext db, ResourceManagementRow old,
        DurablePlanningInputs target, CancellationToken token)
    {
        var resource = ManifestLocalId.Create(old.Resource);
        var original = await DirectResourceAdmission.ReadAsync(db, old, token);
        var originalProvider = original.Inputs.Owned.Provider;
        var targetProvider = target.Providers.Resource(resource);
        var originalResource = original.Inputs.Owned.Declaration;
        var targetResource = target.Providers.Declaration.Spec.Resources[resource];
        return original.Inputs.Owned.Acquisition == target.Acquisitions.Resource(resource) && originalProvider == targetProvider &&
            originalResource.Type == targetResource.Type && originalResource.ProviderRef == targetResource.ProviderRef &&
            originalResource.DeletionPolicy == targetResource.DeletionPolicy && originalResource.Properties.Equals(targetResource.Properties);
    }

    internal static async Task<WorkloadReferenceRetirement?> CompletedRetirementAsync(ManifestCatalogDbContext db,
        ResourceManagementRow old, long applied, CancellationToken token)
    {
        if (old is not
            {
                Origin: ResourceOrigin.Referenced, Authority: ResourceLifecycleAuthority.ConsumptionOnly,
                RetirementGeneration: { } retired, RetirementCheckpoint: { } completion,
                RetirementCheckpointHash: { } hash, RetirementEvidenceFingerprint: { } evidence
            } ||
            retired <= old.SourceGeneration || retired > applied ||
            await db.ResourceManagementHeads.AnyAsync(row => row.Management == old.Id, token)) return null;
        if (!await db.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == old.Deployment &&
            row.EnvironmentRecordId == old.Environment && row.ApplicationRecordId == old.Application && row.AppliedGeneration == applied, token)) return null;
        var checkpoint = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(row =>
            row.Id == completion && row.DeploymentId == old.Deployment && row.Generation == retired &&
            row.Stage == InitialRetirementCompletion.Stage && row.FormatVersion == 2, token);
        if (checkpoint is null || checkpoint.EvidenceFingerprint != hash || hash != ResourcesReadyCheckpointCodec.Hash(checkpoint.EvidenceJson) ||
            Encoding.UTF8.GetByteCount(checkpoint.EvidenceJson) > 2_097_152) return null;
        var proof = JsonSerializer.Deserialize(checkpoint.EvidenceJson, InitialCompletionMetadata.Default.InitialCompletionProof);
        if (proof is not { Version: 1, PriorApplied: { } prior } || proof.Id != completion || proof.Deployment != old.Deployment ||
            proof.Generation != retired || proof.InputFingerprint != checkpoint.InputFingerprint || proof.At != checkpoint.ConfirmedAt ||
            prior < old.SourceGeneration || prior >= retired) return null;
        var admitted = await DirectResourceAdmission.ReadAsync(db, old, token);
        if (await admitted.ReadRetiredReferenceEvidenceAsync(db, token) != evidence) return null;
        return new(old.Resource, old.Id, old.SourceGeneration, evidence);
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
                                      select recipient).Take(513).ToArrayAsync(token);
            if (preparations.Length > 512 || preparations.Any(x => x.DeploymentId != source.DeploymentId || x.Generation == source.Generation))
                return false;
            foreach (var preparation in preparations)
                await InternalGenerationAuthority.RequireSupersededPreparationAsync(db, source, preparation, token);
        }
        return true;
    }

    // The Workload completion transaction owns the exact aggregate lock and the Applied transition.
    internal static async Task CloseAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        IReadOnlyList<WorkloadReferenceRetirement> retirements, InitialCompletionProof completion, string checkpointHash, CancellationToken token)
    {
        foreach (var retirement in retirements)
        {
            var closed = await db.ResourceManagement.Where(row => row.Id == retirement.Association && row.Deployment == source.DeploymentId &&
                row.Environment == source.EnvironmentRecordId && row.Application == source.ApplicationRecordId &&
                row.Resource == retirement.Resource && row.SourceGeneration == retirement.SourceGeneration &&
                row.Origin == ResourceOrigin.Referenced && row.Authority == ResourceLifecycleAuthority.ConsumptionOnly && row.RetirementGeneration == null)
                .ExecuteUpdateAsync(update => update.SetProperty(row => row.RetirementGeneration, source.Generation)
                    .SetProperty(row => row.RetirementCheckpoint, completion.Id)
                    .SetProperty(row => row.RetirementCheckpointHash, checkpointHash)
                    .SetProperty(row => row.RetirementEvidenceFingerprint, retirement.EvidenceFingerprint), token);
            if (closed != 1 || await db.ResourceManagementHeads.Where(row => row.Environment == source.EnvironmentRecordId &&
                row.Application == source.ApplicationRecordId && row.Resource == retirement.Resource && row.Management == retirement.Association)
                .ExecuteDeleteAsync(token) != 1)
                throw new InvalidDataException("Reference retirement association changed.");
        }
    }
}
