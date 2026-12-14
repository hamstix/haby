using Haby.Application;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static class UnusedWorkloadReplacement
{
    // The caller holds the deployment lock also used by execution admission.
    // This slice accepts an empty, unexecuted Workload stage only.
    internal static async Task<DeploymentGenerationRow?> CaptureAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, CancellationToken token)
    {
        if (owner.AppliedGeneration is { } applied && applied != owner.DesiredGeneration - 1) return null;
        var id = owner.Id;
        var generation = owner.DesiredGeneration;
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.DeploymentId == id && x.Generation == generation, token);
        if (source is not { InternalEffects: true, ChangeSetId: null } ||
            source.EnvironmentRecordId != owner.EnvironmentRecordId || source.ApplicationRecordId != owner.ApplicationRecordId)
            return null;

        var plan = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == source.PlanId, token);
        var receipt = await db.DeploymentPlanCommits.AsNoTracking().SingleOrDefaultAsync(x => x.PlanId == source.PlanId, token);
        if (plan is not { ChangeSetId: null, InternalEffects: true } || receipt is not { ChangeSetId: null } ||
            plan.Fingerprint != source.Fingerprint || plan.GraphJson != source.GraphJson ||
            plan.ProviderInputsJson != source.ProviderInputsJson || plan.ConfigurationJson != source.ConfigurationJson ||
            plan.EnvironmentRecordId != source.EnvironmentRecordId || plan.ApplicationRecordId != source.ApplicationRecordId ||
            plan.RevisionNumber != source.RevisionNumber || receipt.DeploymentId != id || receipt.Generation != generation ||
            receipt.CommittedAt != source.AcceptedAt || receipt.ActorId != source.ActorId) return null;
        try
        {
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            var inputs = source.Inputs();
            if (inputs.Providers.Declaration.Spec.Resources.Count != 0 ||
                DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint) return null;
            if (owner.AppliedGeneration is { } baseline)
            {
                if (graph.WorkloadUpdate?.Document is not { ReplacedDesiredGeneration: null } update ||
                    update.BaselineGeneration != baseline || update.TargetGeneration != generation ||
                    graph.Baseline?.Generation != baseline || graph.Baseline.Fingerprint != update.Fingerprint ||
                    !await PostgreSqlDurableDeploymentPlanner.HasAppliedBaselineProofAsync(db, id, baseline, token))
                    return null;
            }
            else if (!InternalResourceStage.IsEmpty(inputs, graph) || graph.Baseline is not null ||
                graph.Retirement?.Document is not { Shape: "Initial" }) return null;
        }
        catch (InvalidDataException) { return null; }

        if (await db.Set<UnusedWorkloadSupersessionRow>().AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.DeploymentExecutions.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.DurableOperations.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.DurableOperationAttempts.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.OperationOutputs.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.ActionIntents.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.ActionObservations.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.ObservationAttempts.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.ObservationRecords.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.GenerationStageCheckpoints.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.ConfigurationDocuments.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            await db.WorkloadConfigurationRecipients.AnyAsync(x => x.DeploymentId == id && x.Generation == generation, token) ||
            owner.AppliedGeneration is null && await db.ManagedWorkloads.AnyAsync(x => x.DeploymentId == id, token) ||
            await db.ResourceManagement.AnyAsync(x => x.Deployment == id, token)) return null;
        return source;
    }

    internal static async Task<bool> IsAcceptedAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurablePlanRow plan, CancellationToken token) =>
        source.Generation > 1 && source.ChangeSetId is null && plan is { ChangeSetId: null, DirectReplacementFingerprint: not null } &&
        plan.DirectExpectedGeneration == source.Generation - 1 &&
        await (from link in db.Set<UnusedWorkloadSupersessionRow>().AsNoTracking()
               join prior in db.DeploymentGenerations.AsNoTracking() on new { link.DeploymentId, link.Generation }
                   equals new { prior.DeploymentId, prior.Generation }
               where link.DeploymentId == source.DeploymentId && link.SuccessorGeneration == source.Generation &&
                   prior.Fingerprint == plan.DirectReplacementFingerprint
               select link.Generation).AnyAsync(token);
}
