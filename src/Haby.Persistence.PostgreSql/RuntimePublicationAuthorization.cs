using System.Data;
using Haby.Application;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

/// <summary>Read-only coherent metadata decision. No artifact/source bodies or application material.</summary>
internal static class RuntimePublicationAuthorization
{
    internal static async Task<RuntimeMetadataAuthority?> AuthorizeAsync(IDbContextFactory<ManifestCatalogDbContext> contexts,
        Guid bindingId, Guid revisionId, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        return await AuthorizeInSnapshotAsync(db, bindingId, revisionId, token);
    }

    internal static async Task<RuntimeMetadataAuthority?> AuthorizeInSnapshotAsync(ManifestCatalogDbContext db,
        Guid bindingId, Guid revisionId, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidDataException("Runtime metadata requires a coherent catalog decision.");
        var binding = await db.RuntimeIdentityBindings.AsNoTracking().Where(x => x.Id == bindingId)
            .Select(x => new { x.Id, x.EnvironmentId, x.ManagedWorkloadId, x.ProviderId, x.Status, x.ConcurrencyToken, x.RevokedAt, x.RevokedBy })
            .SingleOrDefaultAsync(token);
        if (binding is null) return null;
        if (binding.Status != "Prepared") return null;
        if (binding.ConcurrencyToken == Guid.Empty || binding.RevokedAt is not null || binding.RevokedBy is not null)
            throw new InvalidDataException("Invalid runtime binding lifecycle.");
        var permission = await db.RuntimeConfigurationPermissions.AsNoTracking()
            .SingleOrDefaultAsync(x => x.BindingId == bindingId && x.RevisionId == revisionId, token);
        if (InternalRuntimePublication.PermissionState(permission)?.Status != "Published") return null;
        var origin = RuntimePublicationCodec.Origin(permission!.OriginPayload);
        var managed = await db.ManagedWorkloads.AsNoTracking().Where(x => x.Id == binding.ManagedWorkloadId)
            .Select(x => new { x.Id, x.EnvironmentId, x.ApplicationId, x.DeploymentId, x.Component, x.Workload, x.ProviderId }).SingleAsync(token);
        var document = await db.ConfigurationDocuments.AsNoTracking().Where(x => x.Id == revisionId)
            .Select(x => new { x.Id, x.DeploymentId, x.Generation, x.Component, x.Document, x.Fingerprint }).SingleOrDefaultAsync(token);
        var original = await db.RuntimePublicationReceipts.AsNoTracking().SingleAsync(x => x.RequestKey == permission.LastRequest, token);
        var receipt = InternalRuntimePublication.ReadReceipt(original);
        var owner = await db.ApplicationDeployments.AsNoTracking().Where(x => x.Id == origin.Deployment)
            .Select(x => new { x.EnvironmentRecordId, x.ApplicationRecordId, x.AppliedGeneration, x.DesiredGeneration }).SingleOrDefaultAsync(token);
        var recipient = await db.WorkloadConfigurationRecipients.AsNoTracking().Where(x => x.DeploymentId == origin.Deployment &&
            x.Generation == origin.Generation && x.Component == origin.Component && x.Workload == origin.Workload && x.Document == origin.Document)
            .Select(x => new { x.RevisionId, x.CheckpointId, x.InputFingerprint }).SingleOrDefaultAsync(token);
        if (document is null || owner is null || recipient is null ||
            managed.Id != origin.ManagedWorkload || managed.ProviderId != binding.ProviderId || binding.EnvironmentId != origin.Environment ||
            managed.EnvironmentId != origin.Environment || managed.ApplicationId != origin.Application || managed.DeploymentId != origin.Deployment ||
            managed.Component != origin.Component || managed.Workload != origin.Workload || document.DeploymentId != origin.Deployment ||
            document.Generation != origin.Generation || document.Component != origin.Component || document.Document != origin.Document ||
            document.Fingerprint != origin.ArtifactFingerprint || owner.ApplicationRecordId != origin.Application || owner.EnvironmentRecordId != origin.Environment ||
            recipient.RevisionId != revisionId || recipient.CheckpointId != origin.Checkpoint || recipient.InputFingerprint != origin.Fingerprint ||
            receipt.After != InternalRuntimePublication.PermissionState(permission) || receipt.Request.Binding != bindingId || receipt.Request.Revision != revisionId ||
            receipt.Request.Origin != origin || receipt.Outcome != RuntimePublicationOutcome.Published)
            throw new InvalidDataException("Runtime permission authority mismatch.");
        if (origin.Generation == owner.AppliedGeneration || origin.Generation == owner.DesiredGeneration)
        {
            if (!await db.DeploymentGenerations.AsNoTracking().AnyAsync(row => row.DeploymentId == origin.Deployment &&
                row.Generation == origin.Generation && row.ApplicationRecordId == origin.Application && row.EnvironmentRecordId == origin.Environment &&
                row.PlanId == origin.Plan && row.RevisionNumber == origin.ManifestRevision && row.Fingerprint == origin.Fingerprint, token))
                throw new InvalidDataException("Current runtime publication source differs.");
        }
        else if (!await IsRetainedAsync(db, origin, permission, binding.ConcurrencyToken, original, owner.AppliedGeneration, owner.DesiredGeneration, token))
            return null;
        token.ThrowIfCancellationRequested();
        return new(bindingId, permission.Id, revisionId, origin.Environment, origin.Application, origin.Deployment, origin.Generation,
            origin.Component, origin.Workload, origin.Document, managed.Id, binding.ProviderId, origin.Plan, origin.ManifestRevision,
            document.Fingerprint, origin.Fingerprint, origin.Checkpoint);
    }

    // The full accepted current graph is protected at its existing write boundary.
    // Select only the exact retained metadata from the current Applied/Desired
    // inventory; never transfer a graph or reopen the original publication generation.
    private static async Task<bool> IsRetainedAsync(ManifestCatalogDbContext db, RuntimePublicationOrigin origin,
        RuntimeConfigurationPermissionRow permission, Guid bindingToken, RuntimePublicationReceiptRow receipt,
        long? applied, long desired, CancellationToken token)
    {
        if (origin.Generation >= desired) return false;
        var receiptHash = ResourcesReadyCheckpointCodec.Hash(receipt.Payload);
        var originHash = ResourcesReadyCheckpointCodec.Hash(permission.OriginPayload);
        var rows = await db.Database.SqlQuery<int>($"""
            SELECT 1 AS "Value" FROM application_deployment_generations AS generation
            WHERE generation.deployment_id = {origin.Deployment}
                AND generation.environment_record_id = {origin.Environment} AND generation.application_record_id = {origin.Application}
                AND generation.state_format = 1
                AND (generation.generation = {applied} OR generation.generation = {desired})
                AND (
                    (SELECT count(*) = 1 AND bool_and(item = jsonb_build_object(
                        'Permission', {permission.Id}, 'Binding', {permission.BindingId}, 'Revision', {permission.RevisionId},
                        'PermissionToken', {permission.ConcurrencyToken}, 'BindingToken', {bindingToken}, 'Request', {permission.LastRequest},
                        'Receipt', {receipt.Id}, 'ReceiptHash', {receiptHash}) OR item = jsonb_build_object(
                        'Permission', {permission.Id}, 'Binding', {permission.BindingId}, 'Revision', {permission.RevisionId},
                        'PermissionToken', {permission.ConcurrencyToken}, 'BindingToken', {bindingToken}, 'Request', {permission.LastRequest},
                        'Receipt', {receipt.Id}, 'ReceiptHash', {receiptHash}, 'OriginHash', {originHash}))
                        FROM jsonb_array_elements(generation.graph_json::jsonb -> 'WorkloadUpdate' -> 'RetainedPublications') AS item
                        WHERE item ->> 'Permission' = {permission.Id.ToString("D")})
                    OR (generation.generation = {desired} AND generation.generation IS DISTINCT FROM {applied}
                        AND jsonb_typeof(generation.graph_json::jsonb -> 'WorkloadUpdate' -> 'SupersededIncomplete') = 'object'
                        AND (SELECT count(*) = 1 AND bool_and(item = jsonb_build_object(
                            'Permission', {permission.Id}, 'Binding', {permission.BindingId}, 'Revision', {permission.RevisionId},
                            'PermissionToken', {permission.ConcurrencyToken}, 'BindingToken', {bindingToken}, 'Request', {permission.LastRequest},
                            'Receipt', {receipt.Id}, 'ReceiptHash', {receiptHash}, 'OriginHash', {originHash}))
                            FROM jsonb_array_elements(generation.graph_json::jsonb -> 'WorkloadUpdate' -> 'ObsoletePublications') AS item
                            WHERE item ->> 'Permission' = {permission.Id.ToString("D")}))
                )
            LIMIT 1
            """).ToArrayAsync(token);
        return rows.Length == 1;
    }
}
