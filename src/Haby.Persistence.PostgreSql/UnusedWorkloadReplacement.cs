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
        if (source is not { InternalEffects: true } ||
            source.EnvironmentRecordId != owner.EnvironmentRecordId || source.ApplicationRecordId != owner.ApplicationRecordId)
            return null;

        var plan = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == source.PlanId, token);
        var receipt = await db.DeploymentPlanCommits.AsNoTracking().SingleOrDefaultAsync(x => x.PlanId == source.PlanId, token);
        if (plan is not { InternalEffects: true } || receipt is null ||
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

    internal static RolloutOrigin[] DecodeSubmitted(GenerationStageCheckpointRow row, Guid deployment, long generation,
        string fingerprint, Guid submitted, string submittedHash, DateTimeOffset? releasedAt)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(row.EvidenceJson) > 2097152 || row.ConfirmedAt > releasedAt)
            throw new InvalidDataException("Submitted evidence exceeds its bound or release.");
        var value = System.Text.Json.JsonSerializer.Deserialize(row.EvidenceJson, RolloutMetadata.Default.SubmittedProof);
        if (row.Id != submitted || row.DeploymentId != deployment || row.Generation != generation || row.Stage != "WorkloadsSubmitted" || row.FormatVersion != 1 ||
            row.InputFingerprint != fingerprint || row.EvidenceFingerprint != submittedHash || ResourcesReadyCheckpointCodec.Hash(row.EvidenceJson) != submittedHash ||
            value is not { Format: 1, Stage: "WorkloadsSubmitted", Deletions: null } || value.Deployment != deployment || value.Generation != generation || value.InputFingerprint != fingerprint ||
            value.Members is not { Length: > 0 and <= 512 } || value.Members.Select(member => member.Subject).Distinct(StringComparer.Ordinal).Count() != value.Members.Length ||
            value.Members.Select(member => member.Managed).Distinct().Count() != value.Members.Length || RolloutJson.Encode(value) != row.EvidenceJson)
            throw new InvalidDataException("Exact submitted Workload supersession evidence differs.");
        return value.Members;
    }

    internal static async Task<WorkloadHandoffBoundary> CaptureHandoffAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, CancellationToken token)
    {
        var execution = await db.DeploymentExecutions.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation, token);
        var submitted = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == source.DeploymentId &&
            row.Generation == source.Generation && row.Stage == "WorkloadsSubmitted", token);
        if (await db.GenerationStageCheckpoints.AnyAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation &&
                row.Stage != "WorkloadsSubmitted" && row.Stage != "RolloutReady" && row.Stage != ResourcesReadyCheckpoint.Stage, token) ||
            await db.DurableOperations.AnyAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation &&
                row.State != "Succeeded" && row.State != "Pending", token))
            throw new InvalidDataException("Current handoff contains unsupported or uncertain progress.");
        var origins = submitted is null ? [] : DecodeSubmitted(submitted, source.DeploymentId, source.Generation, source.Fingerprint, submitted.Id, submitted.EvidenceFingerprint, execution?.ReleasedAt);
        var ready = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == source.DeploymentId &&
            row.Generation == source.Generation && row.Stage == "RolloutReady", token);
        if (ready is not null)
        {
            if (submitted is null || ready.FormatVersion != 1 || ready.InputFingerprint != source.Fingerprint ||
                System.Text.Encoding.UTF8.GetByteCount(ready.EvidenceJson) > 2097152 || ready.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(ready.EvidenceJson))
                throw new InvalidDataException("Current handoff readiness checkpoint differs.");
            var proof = System.Text.Json.JsonSerializer.Deserialize(ready.EvidenceJson, RolloutMetadata.Default.ReadyProof);
            if (proof is not { Format: 1, Stage: "RolloutReady", Members.Length: > 0 and <= 512 } || proof.Deployment != source.DeploymentId || proof.Generation != source.Generation ||
                proof.Submitted != submitted.Id || proof.InputFingerprint != source.Fingerprint || !proof.Members.Select(member => member.Origin).SequenceEqual(origins) ||
                RolloutJson.Encode(proof) != ready.EvidenceJson)
                throw new InvalidDataException("Current handoff readiness origin differs.");
            var first = await db.ObservationRecords.AsNoTracking().SingleOrDefaultAsync(row => row.Id == proof.Members[0].Observation, token);
            var request = first is null ? null : await db.ObservationRecords.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == source.DeploymentId &&
                row.Generation == source.Generation && row.Kind == "Request" && row.Request == first.Request, token);
            if (first is null || request is null || System.Text.Json.JsonSerializer.Deserialize(request.InputJson, RolloutMetadata.Default.RolloutRequest) is not { Action: "Observe" })
                throw new InvalidDataException("Current handoff readiness request differs.");
            await InitialRetirementCompletion.RequireFreshSamplesAsync(db, source, proof, first.Request, token);
        }
        return new(execution?.Id, execution?.ReleasedAt, submitted?.Id, submitted?.EvidenceFingerprint, ready?.Id, ready?.EvidenceFingerprint);
    }

    internal static async Task<bool> MatchesCurrentHandoffMembersAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        WorkloadHandoffBoundary handoff, IReadOnlyList<WorkloadUpdateMember> members, IReadOnlyList<PositiveNeverDispatchedInitial> initial, CancellationToken token)
    {
        var confirmed = members.Where(member => member.OriginGeneration == source.Generation).ToArray();
        var intents = await db.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation)
            .Take(513).ToArrayAsync(token);
        if (intents.Length != confirmed.Length || confirmed.Any(member => !intents.Any(intent => intent.OperationId == member.Operation &&
                intent.ManagedIdentity == member.ManagedIdentity && intent.Component == member.Component && intent.LocalId == member.Workload && intent.SubjectKind == "Workload" &&
                intent.ActionMember.Length == 0 && intent.ActionContract == member.ConfirmedExisting!.Action && intent.OutputContract == member.ConfirmedExisting.Contract)) ||
            await db.DurableOperations.CountAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation, token) != confirmed.Length ||
            await db.OperationOutputs.CountAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation, token) != confirmed.Length) return false;
        return handoff.Submitted is null || initial.Count == 0 && await MatchesHandoffSubmissionAsync(db, source.DeploymentId, source.Generation, source.Fingerprint, handoff, members, token);
    }

    internal static async Task<bool> MatchesHandoffSubmissionAsync(ManifestCatalogDbContext db, Guid deployment, long generation,
        string fingerprint, WorkloadHandoffBoundary handoff, IReadOnlyList<WorkloadUpdateMember> members, CancellationToken token)
    {
        if (handoff.Submitted is not { } submitted) return false;
        var row = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(item => item.Id == submitted, token);
        if (row is null) return false;
        var actual = DecodeSubmitted(row, deployment, generation, fingerprint, submitted, handoff.SubmittedHash!, handoff.ReleasedAt);
        return actual.Length == members.Count && members.All(member => member.OriginGeneration == generation &&
            actual.Any(origin => origin.Subject == "Workload/" + member.Component + "/" + member.Workload && origin.Managed == member.ManagedIdentity &&
                origin.Operation == member.Operation && origin.DispatchAttempt == member.Attempt && origin.Confirmation == member.Observation &&
                origin.ReceiptContract == member.ConfirmedExisting!.Contract && origin.ReceiptHash == member.ConfirmedExisting.ReceiptHash));
    }

    internal static async Task<bool> HasUndispatchedIntermediateAsync(ManifestCatalogDbContext db, Guid deployment, long generation, CancellationToken token) =>
        !await db.GenerationStageCheckpoints.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation, token) &&
        !await db.ActionIntents.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation, token) &&
        !await db.DurableOperations.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation, token) &&
        !await db.DurableOperationAttempts.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation, token) &&
        !await db.OperationOutputs.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation, token) &&
        !await db.ActionObservations.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation, token) &&
        !await db.ObservationAttempts.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation, token) &&
        !await db.ObservationRecords.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation, token) &&
        !await db.ConfigurationDocuments.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation, token) &&
        !await db.WorkloadConfigurationRecipients.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation, token) &&
        !await db.DeploymentExecutions.AnyAsync(row => row.DeploymentId == deployment && row.Generation == generation && row.ReleasedAt == null, token);

    internal static async Task<bool> IsAcceptedAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurablePlanRow plan, CancellationToken token)
    {
        var update = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document;
        if (update?.SupersededIncomplete is { } incomplete)
        {
            var prior = source.Generation - 1;
            if (prior != update.ReplacedDesiredGeneration || plan.DirectExpectedGeneration != prior || plan.DirectReplacementFingerprint is not null) return false;
            // The paired deferred acceptance guards bind this current exact graph to its
            // positive original target roster before Desired can be published.
            if (plan.Id != source.PlanId || plan.GraphJson != source.GraphJson || plan.Fingerprint != source.Fingerprint ||
                !await (from link in db.Set<UnusedWorkloadSupersessionRow>().AsNoTracking()
                        join generation in db.DeploymentGenerations.AsNoTracking() on new { link.DeploymentId, Generation = link.SuccessorGeneration }
                            equals new { generation.DeploymentId, generation.Generation }
                        join acceptedPlan in db.DurablePlans.AsNoTracking() on generation.PlanId equals acceptedPlan.Id
                        join committed in db.DeploymentPlanCommits.AsNoTracking() on acceptedPlan.Id equals committed.PlanId
                        where generation.DeploymentId == source.DeploymentId && generation.Generation == source.Generation && generation.PlanId == source.PlanId &&
                            generation.Fingerprint == source.Fingerprint && generation.GraphJson == source.GraphJson && generation.ProviderInputsJson == source.ProviderInputsJson &&
                            generation.ConfigurationJson == source.ConfigurationJson && generation.EnvironmentRecordId == source.EnvironmentRecordId && generation.ApplicationRecordId == source.ApplicationRecordId &&
                            generation.InternalEffects && acceptedPlan.InternalEffects && acceptedPlan.Fingerprint == generation.Fingerprint && acceptedPlan.GraphJson == generation.GraphJson &&
                            acceptedPlan.ProviderInputsJson == generation.ProviderInputsJson && acceptedPlan.ConfigurationJson == generation.ConfigurationJson &&
                            acceptedPlan.EnvironmentRecordId == generation.EnvironmentRecordId && acceptedPlan.ApplicationRecordId == generation.ApplicationRecordId &&
                            acceptedPlan.DirectExpectedGeneration == link.Generation && acceptedPlan.DirectReplacementFingerprint == null &&
                            committed.DeploymentId == generation.DeploymentId && committed.Generation == generation.Generation && committed.ActorId == generation.ActorId && committed.CommittedAt == generation.AcceptedAt
                        select link.SuccessorGeneration).AnyAsync(token) ||
                await DirectResourceAdmission.ReadIncompleteCheckpointAsync(db, source.DeploymentId, prior, incomplete, token) is null) return false;
            if (incomplete.Handoff is { } handoff)
            {
                var execution = await db.DeploymentExecutions.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == prior, token);
                DateTimeOffset? expectedRelease = handoff.Execution is null ? null : handoff.ReleasedAt ?? source.AcceptedAt;
                if (execution?.Id != handoff.Execution || execution?.ReleasedAt != expectedRelease ||
                    handoff.Submitted is not null && !await MatchesHandoffSubmissionAsync(db, source.DeploymentId, prior, incomplete.Fingerprint, handoff, update.Members, token)) return false;
            }
            var inputs = source.Inputs();
            if (!inputs.Providers.Entries.Keys.OfType<Haby.Application.ProviderInput.Workload>().Select(item => (item.Component.Value, item.Id.Value)).ToHashSet().SetEquals(
                update.Members.Select(member => (member.Component, member.Workload)).Concat(incomplete.InitialMembers.Select(member => (member.Component, member.Workload)))) ||
                update.Members.Any(member => member.ConfirmedExisting?.InitialTarget?.MatchesCurrent(inputs, member.Component, member.Workload) != true) ||
                incomplete.InitialMembers.Any(member => !member.InitialTarget.MatchesCurrent(inputs, member.Component, member.Workload))) return false;
            var original = incomplete.CheckpointGeneration;
            foreach (var member in incomplete.InitialMembers)
            {
                var target = member.InitialTarget;
                var subject = new ProviderInput.Workload(Haby.Domain.ManifestLocalId.Create(member.Component), Haby.Domain.ManifestLocalId.Create(member.Workload));
                var placement = InternalPlacementInput.Decode(inputs.Providers.Entries[subject].Placement!);
                var intents = await db.ActionIntents.AsNoTracking().Where(item => item.DeploymentId == source.DeploymentId && item.Generation == original &&
                    item.SubjectKind == "Workload" && item.Component == member.Component && item.LocalId == member.Workload &&
                    (item.ActionContract == member.Action || item.OutputContract == member.OutputContract)).Take(2).ToArrayAsync(token);
                if (member.AdmittedGeneration is null)
                {
                    if (intents.Length != 0) return false;
                }
                else
                {
                    if (intents is not [var intent] || member.AdmittedGeneration != original || intent.OperationId != member.Operation ||
                        intent.ManagedIdentity != member.ManagedIdentity || intent.SubjectContract != target.Contract || intent.ActionMember.Length != 0 ||
                        intent.ActionContract != member.Action || intent.OutputContract != member.OutputContract || intent.InputFingerprint != incomplete.CheckpointFingerprint ||
                        intent.CheckpointId != incomplete.Checkpoint || intent.ProviderId != target.Provider || intent.ConfigurationRevision != target.Configuration || intent.PlacementId != placement.Id ||
                        ResourcesReadyCheckpointCodec.Hash(intent.Payload) != member.IntentHash) return false;
                    var operation = await db.DurableOperations.AsNoTracking().SingleOrDefaultAsync(item => item.DeploymentId == source.DeploymentId && item.Generation == original && item.OperationId == member.Operation, token);
                    if (operation is null || operation.State != "Pending" || operation.AttemptNumber != 0 || operation.CurrentAttemptId is not null || operation.DispatchedAt is not null ||
                        await db.DurableOperationAttempts.AnyAsync(item => item.DeploymentId == source.DeploymentId && item.Generation == original && item.OperationId == member.Operation, token) ||
                        await db.OperationOutputs.AnyAsync(item => item.DeploymentId == source.DeploymentId && item.Generation == original && item.OperationId == member.Operation, token)) return false;
                }
                // The old positive CREATE target never acquired a physical Workload. An independently
                // prepared runtime identity may have an owned object, exactly as during capture.
                var managed = db.ManagedWorkloads.Where(item => item.DeploymentId == source.DeploymentId && item.Component == member.Component && item.Workload == member.Workload);
                if (await db.ManagedObjectStates.AnyAsync(item => item.Generation == original && managed.Any(row => row.Id == item.ManagedWorkloadId), token) ||
                    await db.OwnedObjects.AnyAsync(item => item.DeploymentId == source.DeploymentId && item.Generation == original && managed.Any(row => row.Id == item.ManagedWorkloadId) &&
                        !db.RuntimeIdentityBindings.Any(binding => binding.ManagedWorkloadId == item.ManagedWorkloadId && binding.Role == item.Role && binding.Format == item.Format &&
                            binding.EnvironmentId == source.EnvironmentRecordId && binding.ProviderId == target.Provider && binding.ConfigurationRevision == target.Configuration &&
                            db.InstallationIdentities.Any(identity => identity.Singleton == 1 && identity.Id == binding.InstallationId)), token)) return false;
            }
            return true;
        }
        return source.Generation > 1 && plan is { DirectReplacementFingerprint: not null } &&
        plan.DirectExpectedGeneration == source.Generation - 1 &&
        await (from link in db.Set<UnusedWorkloadSupersessionRow>().AsNoTracking()
               join prior in db.DeploymentGenerations.AsNoTracking() on new { link.DeploymentId, link.Generation }
                   equals new { prior.DeploymentId, prior.Generation }
               where link.DeploymentId == source.DeploymentId && link.SuccessorGeneration == source.Generation &&
                   prior.Fingerprint == plan.DirectReplacementFingerprint
               select link.Generation).AnyAsync(token);
    }
}
