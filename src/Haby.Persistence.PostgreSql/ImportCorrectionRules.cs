using Haby.Application;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

/// <summary>Catalog-only checks. Mutation callers own the import gate and transaction.</summary>
internal static class ImportCorrectionRules
{
    internal static async Task<bool> HasOnlyUnconfirmedImportObservationsAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, CancellationToken token)
    {
        var deployment = source.DeploymentId;
        var generation = source.Generation;
        if (await db.ResourceObservationReceipts.AsNoTracking().AnyAsync(x => x.Deployment == deployment, token) ||
            await db.OperationOutputs.AsNoTracking().AnyAsync(x => x.DeploymentId == deployment, token)) return false;
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        if (graph.Baseline is not null || graph.ReusedResources.Count != 0 || graph.RetainedResources.Count != 0 || graph.Nodes.Count == 0 ||
            graph.Nodes.Any(x => x.Action.Admission.Mode != ResourceAcquisitionMode.ImportUseAndRetain)) return false;
        var managed = await db.CurrentResourceManagement.AsNoTracking().Where(x => x.Deployment == deployment).ToArrayAsync(token);
        if (!graph.Nodes.Select(x => x.ResourceId.Value).ToHashSet(StringComparer.Ordinal).SetEquals(managed.Select(x => x.Resource)) ||
            managed.Any(x => x.SourceGeneration != generation || x.Origin != ResourceOrigin.Imported || x.Authority != ResourceLifecycleAuthority.UseAndRetain)) return false;
        var operations = await db.DurableOperations.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == generation).ToArrayAsync(token);
        if (!graph.Nodes.Select(x => x.Id.Value).ToHashSet(StringComparer.Ordinal).SetEquals(operations.Select(x => x.OperationId)) ||
            operations.Any(x => x.State is not (nameof(DurableOperationState.Pending) or nameof(DurableOperationState.Failed)) ||
                x.ReasonCode == nameof(DurableOperationReason.UncertainAfterDispatch))) return false;
        return !await db.DurableOperationAttempts.AsNoTracking().AnyAsync(x => x.DeploymentId == deployment && x.Generation == generation &&
            (x.FinishedAt == null || x.Outcome == nameof(DurableAttemptOutcome.Uncertain) || x.Outcome == nameof(DurableAttemptOutcome.Succeeded)), token);
    }

    internal static bool MatchesProtectedReplacementGroup(ResourceAcquisitionIntent previous, ResourceAcquisitionIntent requested)
    {
        if (previous.WorkloadAdoption is not null || requested.WorkloadAdoption is not null ||
            requested.Resources.Count == 0 || requested.Resources.Any(x => x.Mode != ResourceAcquisitionMode.ImportUseAndRetain) ||
            requested.Resources.Select(x => x.ImportGroupId).Distinct().ToArray() is not [Guid requestedId] ||
            requested.Resources.Count(x => x.Credential is not null) != 1)
            return false;
        var prior = previous.Resources.Where(x => requested.Resources.Any(member => member.Resource == x.Resource)).ToArray();
        if (prior.Length != requested.Resources.Count || prior.Any(x => x.Mode != ResourceAcquisitionMode.ImportUseAndRetain) ||
            prior.Select(x => x.ImportGroupId).Distinct().ToArray() is not [Guid previousId] || previousId == requestedId ||
            previous.Resources.Count(x => x.ImportGroupId == previousId) != prior.Length ||
            prior.Count(x => x.Credential is not null) != 1)
            return false;
        return prior.Zip(requested.Resources).All(pair =>
            Equals(pair.First with { ImportGroupId = null, Credential = null }, pair.Second with { ImportGroupId = null, Credential = null }) &&
            (pair.First.Credential is null) == (pair.Second.Credential is null));
    }

    internal static async Task<DeploymentGenerationRow?> CaptureMixedDirectReplacementAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, DeploymentPlanningProposal proposal, CancellationToken token)
    {
        if (owner.AppliedGeneration is not { } applied || proposal.ExpectedGeneration != owner.DesiredGeneration ||
            owner.DesiredGeneration != applied + 1 || proposal.AcquisitionIntentJson is null ||
            await PostgreSqlDeploymentExecutionAdmission.HasActiveAsync(db, owner.Id, token)) return null;
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == owner.Id &&
            x.Generation == owner.DesiredGeneration && x.EnvironmentRecordId == owner.EnvironmentRecordId &&
            x.ApplicationRecordId == owner.ApplicationRecordId && x.RevisionNumber == proposal.RevisionNumber, token);
        if (source is not { InternalEffects: false, ChangeSetId: null }) return null;
        var plan = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == source.PlanId, token);
        if (plan is not { ChangeSetId: null, InternalEffects: false, DirectReplacementFingerprint: null } ||
            plan.Fingerprint != source.Fingerprint || plan.GraphJson != source.GraphJson ||
            plan.ProviderInputsJson != source.ProviderInputsJson || plan.ConfigurationJson != source.ConfigurationJson ||
            !await db.DeploymentPlanCommits.AsNoTracking().AnyAsync(x => x.PlanId == source.PlanId &&
                x.DeploymentId == source.DeploymentId && x.Generation == source.Generation && x.ActorId == source.ActorId &&
                x.CommittedAt == source.AcceptedAt, token)) return null;
        var inputs = source.Inputs();
        var target = ResourceAcquisitionIntentCodec.Decode(proposal.AcquisitionIntentJson);
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        if (graph.Baseline?.Generation != applied || graph.RetainedResources.Count != 0 ||
            DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint ||
            !inputs.Acquisitions.Resources.Select(x => x.Resource).SequenceEqual(target.Resources.Select(x => x.Resource)) ||
            !await PostgreSqlDurableDeploymentPlanner.HasAppliedBaselineProofAsync(db, owner.Id, applied, token)) return null;
        var changed = new ResourceAcquisitionIntent(target.Resources.Where(x => x != inputs.Acquisitions.Resource(x.Resource)), target.WorkloadAdoption);
        if (!MatchesProtectedReplacementGroup(inputs.Acquisitions, changed)) return null;
        var failed = graph.Nodes.Where(x => changed.Resources.Any(member => member.Resource == x.ResourceId)).Select(x => x.Id.Value).ToArray();
        if (graph.ObservationGroups.ToArray() is not { Length: 2 } groups ||
            groups.Any(x => x.Mode != ResourceAcquisitionMode.ImportUseAndRetain) ||
            groups.SingleOrDefault(x => x.Operations.Select(operation => operation.Value).ToHashSet().SetEquals(failed)) is not { } failedGroup ||
            graph.Nodes.Any(x => x.Action.Admission.Mode != ResourceAcquisitionMode.ImportUseAndRetain) ||
            await db.ActionIntents.AsNoTracking().AnyAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation, token) ||
            await db.GenerationStageCheckpoints.AsNoTracking().AnyAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation, token) ||
            await db.ResourceObservationReceipts.AsNoTracking().AnyAsync(x => x.Deployment == source.DeploymentId && x.Generation == source.Generation &&
                x.Group == failedGroup.Id, token)) return null;
        var operations = db.DurableOperations.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId &&
            x.Generation == source.Generation && failed.Contains(x.OperationId));
        if (await operations.CountAsync(token) != failed.Length ||
            !await operations.AnyAsync(x => x.State == nameof(DurableOperationState.Failed), token) ||
            await operations.AnyAsync(x => x.State != nameof(DurableOperationState.Pending) && x.State != nameof(DurableOperationState.Failed) ||
                x.ReasonCode == nameof(DurableOperationReason.UncertainAfterDispatch), token) ||
            await db.DurableOperationAttempts.AsNoTracking().AnyAsync(x => x.DeploymentId == source.DeploymentId &&
                x.Generation == source.Generation && failed.Contains(x.OperationId) &&
                (x.FinishedAt == null || x.Outcome == nameof(DurableAttemptOutcome.Uncertain) || x.Outcome == nameof(DurableAttemptOutcome.Succeeded)), token) ||
            await db.OperationOutputs.AsNoTracking().AnyAsync(x => x.DeploymentId == source.DeploymentId &&
                x.Generation == source.Generation && failed.Contains(x.OperationId), token)) return null;

        var owners = await PostgreSqlDurableDeploymentPlanner.ReadPrivateCandidateOwnersAsync(db, source.PlanId, inputs, graph, token);
        if (owners is not { Length: 2 }) return null;
        var failedOwner = owners.SingleOrDefault(x => x.Resource == changed.Resources.Single(y => y.Credential is not null).Resource.Value);
        if (failedOwner is null || !await db.ProtectedCredentialOwners.AsNoTracking().AnyAsync(x =>
            x.Environment == failedOwner.Environment && x.Application == failedOwner.Application &&
            x.Resource == failedOwner.Resource && x.Request == failedOwner.Request && x.Stage == failedOwner.Stage, token)) return null;
        var privateStage = await db.ProtectedApplicationCredentials.AsNoTracking().Where(x => x.Id == failedOwner.Stage && x.ConfirmedReceipt == null)
            .Select(x => new { x.Secret, x.Version }).SingleOrDefaultAsync(token);
        if (privateStage is null || await db.Secrets.AsNoTracking().AnyAsync(x => x.Id == privateStage.Secret, token) ||
            await db.SecretVersions.AsNoTracking().AnyAsync(x => x.Id == privateStage.Version, token)) return null;
        var siblings = groups.Single(x => x.Id != failedGroup.Id).Operations;
        foreach (var resource in graph.Nodes.Where(x => siblings.Contains(x.Id)).Select(x => x.ResourceId).Distinct())
        {
            var head = await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Deployment == source.DeploymentId && x.SourceGeneration == source.Generation && x.Resource == resource.Value, token);
            if (head is null || await ResourceContinuity.ConfirmedImportGroupEvidenceAsync(db, source, head, token) is null) return null;
        }
        return source;
    }

    // Used only under the deployment admission lock. The initial resource-only shape has no
    // earlier Applied baseline and no independent groups whose authority could be changed.
    internal static async Task<DeploymentGenerationRow?> CaptureDirectReplacementAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, DeploymentPlanningProposal proposal, CancellationToken token)
    {
        if (owner.AppliedGeneration is not null || proposal.ExpectedGeneration != owner.DesiredGeneration ||
            proposal.AcquisitionIntentJson is null ||
            await PostgreSqlDeploymentExecutionAdmission.HasActiveAsync(db, owner.Id, token)) return null;
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.DeploymentId == owner.Id && x.Generation == owner.DesiredGeneration, token);
        if (source is not { InternalEffects: false, ChangeSetId: null } || source.RevisionNumber != proposal.RevisionNumber ||
            source.EnvironmentRecordId != owner.EnvironmentRecordId || source.ApplicationRecordId != owner.ApplicationRecordId)
            return null;
        var plan = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == source.PlanId, token);
        if (plan is not { ChangeSetId: null, InternalEffects: false } || plan.Fingerprint != source.Fingerprint ||
            plan.EnvironmentRecordId != source.EnvironmentRecordId || plan.ApplicationRecordId != source.ApplicationRecordId ||
            plan.EnvironmentKey != source.EnvironmentKey || plan.RevisionNumber != source.RevisionNumber ||
            plan.SnapshotFormatVersion != source.SnapshotFormatVersion ||
            plan.GraphJson != source.GraphJson || plan.ProviderInputsJson != source.ProviderInputsJson ||
            plan.ConfigurationJson != source.ConfigurationJson ||
            !await db.DeploymentPlanCommits.AsNoTracking().AnyAsync(x => x.PlanId == plan.Id &&
                x.DeploymentId == source.DeploymentId && x.Generation == source.Generation &&
                x.ActorId == source.ActorId && x.CommittedAt == source.AcceptedAt, token)) return null;

        var previous = source.Inputs();
        var target = ResourceAcquisitionIntentCodec.Decode(proposal.AcquisitionIntentJson);
        var oldGroup = previous.Acquisitions.Resources;
        var newGroup = target.Resources;
        if (previous.Import is not null || previous.Acquisitions.WorkloadAdoption is not null || target.WorkloadAdoption is not null ||
            oldGroup.Count == 0 || oldGroup.Count != newGroup.Count) return null;
        var oldGroupId = oldGroup[0].ImportGroupId;
        var newGroupId = newGroup[0].ImportGroupId;
        if (oldGroupId is null || newGroupId is null || oldGroupId == newGroupId ||
            oldGroup.Any(x => x.Mode != ResourceAcquisitionMode.ImportUseAndRetain || x.ImportGroupId != oldGroupId) ||
            newGroup.Any(x => x.Mode != ResourceAcquisitionMode.ImportUseAndRetain || x.ImportGroupId != newGroupId))
            return null;
        for (var index = 0; index < oldGroup.Count; index++)
            if (!Equals(oldGroup[index] with { ImportGroupId = null, Credential = null },
                newGroup[index] with { ImportGroupId = null, Credential = null })) return null;
        if (oldGroup.Where(x => x.Credential is not null).ToArray() is not [var prior] ||
            newGroup.Where(x => x.Credential is not null).ToArray() is not [var successor] ||
            prior.Credential is not { } oldReference || successor.Credential is not { } newReference ||
            prior.Resource != successor.Resource || oldReference.Id == newReference.Id)
            return null;

        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        var candidates = await PostgreSqlDurableDeploymentPlanner.ReadPrivateCandidateOwnersAsync(db, source.PlanId, previous, graph, token);
        if (DurableOperationGraphCodec.Fingerprint(previous, graph) != source.Fingerprint ||
            candidates is not [var candidate] || candidate.Request != oldGroupId || candidate.Stage != oldReference.Id ||
            candidate.Resource != prior.Resource.Value) return null;
        var resource = prior.Resource.Value;
        var stage = await db.ProtectedApplicationCredentials.AsNoTracking().Where(x => x.Id == oldReference.Id &&
            x.Request == oldGroupId && x.CandidatePlan == source.PlanId && x.Environment == owner.EnvironmentRecordId &&
            x.Application == owner.ApplicationRecordId && x.Resource == resource && x.ConfirmedReceipt == null)
            .Select(x => new { x.Secret, x.Version }).SingleOrDefaultAsync(token);
        if (stage is null || stage.Secret != Guid.Parse(oldReference.Reference.SecretId.ToString()) ||
            stage.Version != Guid.Parse(oldReference.Reference.SecretVersionId.ToString()) ||
            await db.Secrets.AsNoTracking().AnyAsync(x => x.Id == stage.Secret, token) ||
            await db.SecretVersions.AsNoTracking().AnyAsync(x => x.Id == stage.Version, token) ||
            !await db.ProtectedCredentialOwners.AsNoTracking().AnyAsync(x => x.Environment == owner.EnvironmentRecordId &&
                x.Application == owner.ApplicationRecordId && x.Resource == resource && x.Stage == oldReference.Id &&
                x.Request == oldGroupId, token) ||
            await db.ActionIntents.AsNoTracking().AnyAsync(x => x.DeploymentId == owner.Id && x.Generation == source.Generation, token) ||
            await db.GenerationStageCheckpoints.AsNoTracking().AnyAsync(x => x.DeploymentId == owner.Id && x.Generation == source.Generation, token))
            return null;
        return await HasOnlyUnconfirmedImportObservationsAsync(db, source, token) ? source : null;
    }
}
