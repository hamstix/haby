using Haby.Application;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static class AcquisitionAdmissionAuthority
{
    internal static async Task<bool> OwnsInputsAsync(ManifestCatalogDbContext db, Guid environment, Guid application,
        ResourceObservationInputs intent, CancellationToken token)
    {
        var credentials = intent.Resources.Where(x => x.Credential is not null).ToArray();
        foreach (var item in credentials)
        {
            var reference = item.Credential!;
            var stage = await PostgreSqlDurableDeploymentPlanner.ReadRequestCredentialAsync(db, reference.Id, token);
            if (stage is null || stage.Environment != environment || stage.Application != application || stage.Resource != item.Resource.Value ||
                stage.Secret != Guid.Parse(reference.Reference.SecretId.ToString()) || stage.Version != Guid.Parse(reference.Reference.SecretVersionId.ToString()) ||
                !await db.ProtectedCredentialOwners.AsNoTracking().AnyAsync(x => x.Environment == environment && x.Application == application &&
                    x.Resource == item.Resource.Value && x.Stage == stage.Id && x.Request == stage.Request, token)) return false;
        }
        return true;
    }

    internal static bool HasCredentiallessRequest(IEnumerable<ResourceAcquisitionRequest> imported) =>
        imported.Where(x => x.GroupId is not null)
            .GroupBy(x => x.GroupId).Any(group => group.All(x => x.Credential is null));

    // Callers requiring effects hold the exact acquisition gate and require the current desired generation.
    internal static async Task<bool> HasCurrentCredentiallessAuthorityAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, DurablePlanningInputs inputs, CancellationToken token) =>
        await ReadCurrentObservationOwnersAsync(db, source, inputs, token) is not null;

    internal static async Task<ProtectedCredentialOwnerRow[]?> ReadCurrentObservationOwnersAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, DurablePlanningInputs inputs, CancellationToken token)
    {
        if (!await db.ApplicationDeployments.AsNoTracking().AnyAsync(x => x.Id == source.DeploymentId &&
            x.DesiredGeneration == source.Generation, token)) return null;
        var plan = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == source.PlanId, token);
        if (plan is not { DirectExpectedGeneration: { } prior } || prior != source.Generation - 1 ||
            plan.InternalEffects != source.InternalEffects || plan.EnvironmentRecordId != source.EnvironmentRecordId ||
            plan.ApplicationRecordId != source.ApplicationRecordId || plan.RevisionNumber != source.RevisionNumber ||
            plan.EnvironmentKey != source.EnvironmentKey || plan.SnapshotFormatVersion != source.SnapshotFormatVersion ||
            plan.Fingerprint != source.Fingerprint || plan.GraphJson != source.GraphJson ||
            plan.ProviderInputsJson != source.ProviderInputsJson || plan.ConfigurationJson != source.ConfigurationJson ||
            !await db.DeploymentPlanCommits.AsNoTracking().AnyAsync(x => x.PlanId == plan.Id &&
                x.DeploymentId == source.DeploymentId && x.Generation == source.Generation &&
                x.ActorId == source.ActorId && x.CommittedAt == source.AcceptedAt, token)) return null;
        return await PostgreSqlDurableDeploymentPlanner.ReadPrivateCandidateOwnersAsync(db, plan.Id, inputs, DurableOperationGraphCodec.Decode(source.GraphJson), token);
    }

    internal static async Task<bool> BeforeExecutionAsync(ManifestCatalogDbContext db, Guid deployment, long generation, OperationId operation, CancellationToken token)
    {
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == generation, token);
        if (source is null) return false;
        var inputs = source.Inputs();
        var graph = source.InternalEffects ? DurableOperationGraphCodec.Decode(source.GraphJson) : null;
        var stagedAcquisition = graph is not null && (InternalResourceStage.IsInitialObservedAcquisition(inputs, graph) ||
            InternalResourceStage.HasReferenceReintroductions(inputs, graph));
        var protectedProvision = graph is not null && InternalResourceStage.ProvisionsAlongsideAdoption(inputs, graph);
        var stagedResource = (stagedAcquisition || protectedProvision) && graph!.Nodes.Any(x => x.Id == operation);
        // Resource observation acceptance owns these same locks in this order.
        if (stagedResource) await AcquisitionMutationGate.LockAsync(db, source.EnvironmentRecordId, source.ApplicationRecordId, token);
        if (source.InternalEffects)
        {
            await DurableAggregateCompletion.LockAsync(db, deployment, token);
            _ = await InternalGenerationAuthority.RequireStageAsync(db, source, token);
            // Workload transitions already own the deployment lock and require
            // the Workload-scoped observation permit at their dispatch barrier.
            if (protectedProvision && (DeploymentExecutionScope.Current is null ||
                !await PostgreSqlDeploymentExecutionAdmission.AllowsMutationAsync(db, deployment, generation, token))) return false;
            if ((stagedAcquisition || protectedProvision) && !stagedResource)
                return await db.ActionIntents.AsNoTracking().AnyAsync(x => x.DeploymentId == deployment &&
                    x.Generation == generation && x.OperationId == operation.Value && x.SubjectKind == "Workload", token);
        }
        if (inputs.Acquisitions.Resources.Any(x => x.Mode != ResourceAcquisitionMode.Provision))
        {
            if (source.InternalEffects && !stagedAcquisition)
            {
                if (protectedProvision)
                    return stagedResource && await ResourceContinuity.ValidateAsync(db, deployment, graph!, token);
                if (graph!.Nodes.Count != 0 ||
                    graph.ReusedResources.Count != inputs.Providers.Declaration.Spec.Resources.Count) return false;
                if (graph.RetainedResources.Count != 0 &&
                    (!InternalResourceStage.ProvisionedRelease(inputs, graph) ||
                     !await db.ActionIntents.AsNoTracking().AnyAsync(row => row.DeploymentId == deployment &&
                         row.Generation == generation && row.OperationId == operation.Value && row.SubjectKind == "Workload", token)))
                    return false;
                await AcquisitionMutationGate.LockAsync(db, source.EnvironmentRecordId, source.ApplicationRecordId, token);
                return await db.ApplicationDeployments.AsNoTracking().AnyAsync(x => x.Id == deployment && x.DesiredGeneration == generation, token) &&
                    await ResourceContinuity.ValidateAsync(db, deployment, graph, token);
            }
            if (!stagedAcquisition) await AcquisitionMutationGate.LockAsync(db, source.EnvironmentRecordId, source.ApplicationRecordId, token);
            if (!await db.ApplicationDeployments.AsNoTracking().AnyAsync(x => x.Id == deployment && x.DesiredGeneration == generation, token)) return false;
            foreach (var managed in await db.ResourceManagement.AsNoTracking().Where(x => x.Deployment == deployment && x.SourceGeneration == generation).ToArrayAsync(token))
                if (!ResourceContinuity.HasAcquisitionAuthority(managed, inputs) || !await ResourceObservationReceiptIntegrity.IsActiveAsync(db, managed.Id, token)) return false;
        }
        var imported = inputs.Acquisitions.Resources.Where(x => x.GroupId is not null).ToArray();
        if (!source.InternalEffects && imported.Length != 0)
        {
            // Commit uses this gate to replace an unconfirmed Import and its owner atomically.
            await AcquisitionMutationGate.LockAsync(db, source.EnvironmentRecordId, source.ApplicationRecordId, token);
            if (!await db.ApplicationDeployments.AsNoTracking().AnyAsync(x => x.Id == deployment && x.DesiredGeneration == generation, token))
                return false;
            if (HasCredentiallessRequest(imported) && !await HasCurrentCredentiallessAuthorityAsync(db, source, inputs, token))
                return false;
        }
        return imported.Length == 0 || await OwnsInputsAsync(db, source.EnvironmentRecordId, source.ApplicationRecordId,
            new(imported.Select(x => new ResourceObservationMemberInput(x.Resource, x.Input!, x.Credential))), token);
    }
}
