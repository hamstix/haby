using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static partial class InternalGenerationAuthority
{
    private static async Task RequireCompletionOrCorrectiveDescendantAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token)
    {
        var owner = await ReadCompletionStatusAsync(db, source.DeploymentId, source.Generation, token);
        if (owner.Completed)
        {
            if (owner.AppliedGeneration is null || owner.AppliedGeneration < source.Generation) throw new InvalidDataException("Completion has no Applied authority.");
            _ = await InitialRetirementCompletion.RequireProofAsync(db, source, token);
        }
        else if (owner.DesiredGeneration > source.Generation)
            await RequireAcceptedWorkloadDescendantAsync(db, source, owner.DesiredGeneration, token);
        else if (owner.AppliedGeneration >= source.Generation)
            throw new InvalidDataException("Applied high-water mark cannot fabricate source completion.");
    }

    private static async Task RequireIncompleteBaselineAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ApplicationDeploymentRow owner, DurableOperationGraph graph, WorkloadUpdateDocument update, DurablePlanRow plan, CancellationToken token, bool readOnly)
    {
        var pending = update.SupersededIncomplete ?? throw new InvalidDataException("Incomplete Workload origin unavailable.");
        if (update.Deployment != source.DeploymentId || update.TargetGeneration != source.Generation ||
            !await UnusedWorkloadReplacement.IsAcceptedAsync(db, source, plan, token)) throw new InvalidDataException("Incomplete Workload provenance differs.");
        if (readOnly && owner.AppliedGeneration == source.Generation)
        {
            var completed = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
            if (completed?.Source.Fingerprint != source.Fingerprint || !await ResourceContinuity.ValidateAsync(db, owner.Id, graph, token))
                throw new InvalidDataException("Incomplete successor completion differs.");
            return;
        }
        // Historical read callers independently require the exact completion or accepted
        // descendant after this immutable source/link validation. Current effect callers never enter.
        if (readOnly && owner.DesiredGeneration > source.Generation) return;
        if (owner.DesiredGeneration != source.Generation || owner.AppliedGeneration != update.Applied?.Generation)
            throw new InvalidDataException("Incomplete Workload no longer authorizes current transition.");
        var current = await DirectResourceAdmission.ReadPendingCorrectionAsync(db, owner, graph, token);
        if (current is null || current.Source.Fingerprint != source.Fingerprint || !await ResourceContinuity.VerifyPendingCorrectionResourcesAsync(db, owner, graph, current, token))
            throw new InvalidDataException("Incomplete Workload Resource authority differs.");
        var subjects = source.Inputs().Providers.Entries.Keys.OfType<ProviderInput.Workload>().ToArray();
        if (!subjects.Select(item => (item.Component.Value, item.Id.Value)).ToHashSet().SetEquals(update.Members.Select(member => (member.Component, member.Workload))
            .Concat(pending.InitialMembers.Select(member => (member.Component, member.Workload))))) throw new InvalidDataException("Incomplete member roster differs.");
        if (update.Applied is { Kind: WorkloadAppliedBaselineKind.ResourceOnly } resourceOnly)
        {
            if (await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, token) != resourceOnly)
                throw new InvalidDataException("Exact prior Resource-only handoff proof differs.");
        }
        else if (update.Applied is { } applied)
        {
            var baseline = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
            if (baseline?.Roster is not { } roster || baseline.Source.Generation != applied.Generation || baseline.Source.PlanId != applied.Plan ||
                baseline.Source.Fingerprint != applied.Fingerprint || roster.Anchor.Id != applied.Completion || roster.Anchor.EvidenceFingerprint != applied.CompletionHash ||
                roster.Facts.Count(item => item.Role == AppliedMemberFacts.PrimaryRole) != update.Members.Length || update.Members.Any(member => !roster.Facts.Any(fact =>
                    fact.Role == AppliedMemberFacts.PrimaryRole && !fact.Retired && fact.ManagedWorkloadId == member.ManagedIdentity &&
                    (member.OriginGeneration > pending.CheckpointGeneration
                        // The immutable accepted link has verified a subsequent direct terminal against
                        // its predecessor. Applied still supplies the exact independent managed identity.
                        ? member.ConfirmedExisting!.PreviousGeneration >= pending.CheckpointGeneration :
                        member.OriginGeneration == update.ReplacedDesiredGeneration || member.OriginGeneration == pending.CheckpointGeneration && pending.CheckpointGeneration < update.ReplacedDesiredGeneration
                            ? fact.FactGeneration == member.ConfirmedExisting!.PreviousGeneration && fact.OperationId == member.ConfirmedExisting.PreviousOperation :
                            fact.FactGeneration == member.OriginGeneration && fact.OperationId == member.Operation && fact.AttemptId == member.Attempt && fact.ConfirmationId == member.Observation))))
                throw new InvalidDataException("Exact prior Applied handoff roster differs.");
        }
        foreach (var member in update.Members)
            _ = await AppliedMemberFacts.ReadConfirmedExistingAsync(db, source, member, member.OriginGeneration!.Value, member.ConfirmedExisting!.OriginFingerprint ?? pending.CheckpointFingerprint, member.ConfirmedExisting.Contract, token);
    }

    // An accepted descendant preserves proof readability, never the ancestor's
    // permission to prepare, dispatch, publish, revoke or complete anything.
    internal static async Task RequireSupersededPreparationAsync(ManifestCatalogDbContext db, DeploymentGenerationRow current,
        WorkloadConfigurationRecipientRow reference, CancellationToken token)
    {
        var graph = DurableOperationGraphCodec.Decode(current.GraphJson);
        if (db.Database.CurrentTransaction is null || reference.DeploymentId != current.DeploymentId || reference.Generation >= current.Generation ||
            !graph.HasIncompleteSupersession ||
            !graph.IncompleteSupersession!.Preparations.Contains(new CorrectivePreparation(reference.Generation, reference.Component, reference.Workload,
                reference.Document, reference.RevisionId, reference.CheckpointId, reference.InputFingerprint)))
            throw new InvalidDataException("Obsolete publication has an active live reference.");
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == current.DeploymentId, token);
        if (owner is null || owner.DesiredGeneration != current.Generation || owner.AppliedGeneration != graph.WorkloadUpdate?.Document.Applied?.Generation)
            throw new InvalidDataException("Superseded generation cannot authorize current effects.");
        var accepted = await DirectResourceAdmission.ReadPendingCorrectionAsync(db, owner, graph, token);
        if (accepted is null || accepted.Source.Fingerprint != current.Fingerprint || accepted.Source.GraphJson != current.GraphJson ||
            reference.CheckpointId != accepted.Proof.Id ||
            !await db.WorkloadConfigurationRecipients.AsNoTracking().AnyAsync(row => row.DeploymentId == reference.DeploymentId &&
                row.Generation == reference.Generation && row.Component == reference.Component && row.Workload == reference.Workload &&
                row.Document == reference.Document && row.RevisionId == reference.RevisionId && row.CheckpointId == reference.CheckpointId &&
                row.InputFingerprint == reference.InputFingerprint, token))
            throw new InvalidDataException("Exact accepted superseded preparation unavailable.");
        var artifact = await db.ConfigurationDocuments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == reference.RevisionId, token);
        if (artifact is null || artifact.DeploymentId != current.DeploymentId || artifact.Generation != reference.Generation ||
            artifact.Component != reference.Component || artifact.Document != reference.Document)
            throw new InvalidDataException("Superseded preparation artifact unavailable.");
        var documentRevision = ConfigurationDocumentCodec.Decode(artifact.Payload, artifact.Fingerprint);
        if (documentRevision.Metadata.Id.ToString() != artifact.Id.ToString() ||
            documentRevision.Metadata.Target.Deployment.ToString() != current.DeploymentId.ToString() ||
            documentRevision.Metadata.Target.Generation.Value != reference.Generation ||
            documentRevision.Metadata.Target.Component.Value != reference.Component || documentRevision.Metadata.Target.Document.Value != reference.Document)
            throw new InvalidDataException("Superseded preparation artifact identity differs.");
    }
    private static async Task RequireAcceptedWorkloadDescendantAsync(ManifestCatalogDbContext db, DeploymentGenerationRow original,
        long desired, CancellationToken token)
    {
        if (desired <= original.Generation || desired - original.Generation > 256)
            throw new InvalidDataException("Bounded corrective descendant required.");
        var previous = original;
        for (var number = original.Generation + 1; number <= desired; number++)
        {
            var next = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == original.DeploymentId && x.Generation == number, token);
            var graph = DurableOperationGraphCodec.Decode(next.GraphJson);
            var plan = await db.DurablePlans.AsNoTracking().SingleAsync(x => x.Id == next.PlanId, token);
            var commit = await db.DeploymentPlanCommits.AsNoTracking().SingleAsync(x => x.PlanId == next.PlanId, token);
            var expected = plan.DirectExpectedGeneration == previous.Generation &&
                graph.WorkloadUpdate is not null;
            if (!next.InternalEffects || next.EnvironmentRecordId != original.EnvironmentRecordId || next.ApplicationRecordId != original.ApplicationRecordId ||
                graph.Nodes.Count != 0 || graph.RetainedResources.Count != 0 || graph.Baseline?.Generation != previous.Generation ||
                graph.Baseline.Fingerprint != previous.Fingerprint || graph.Baseline.Deployment.ToString() != original.DeploymentId.ToString() ||
                !expected || !plan.InternalEffects || plan.GraphJson != next.GraphJson || plan.Fingerprint != next.Fingerprint ||
                plan.EnvironmentRecordId != next.EnvironmentRecordId || plan.ApplicationRecordId != next.ApplicationRecordId || plan.RevisionNumber != next.RevisionNumber ||
                plan.ProviderInputsJson != next.ProviderInputsJson || plan.ConfigurationJson != next.ConfigurationJson ||
                commit.PlanId != next.PlanId || commit.DeploymentId != next.DeploymentId || commit.Generation != next.Generation ||
                commit.CommittedAt != next.AcceptedAt || commit.ActorId != next.ActorId ||
                DurableOperationGraphCodec.Fingerprint(next.Inputs(), graph) != next.Fingerprint)
                throw new InvalidDataException("Accepted Workload descendant provenance mismatch.");
            if (graph.IncompleteSupersession is not null)
            {
                if (!await UnusedWorkloadReplacement.IsAcceptedAsync(db, next, plan, token))
                    throw new InvalidDataException("Accepted incomplete Workload descendant differs.");
            }
            else if (graph.WorkloadUpdate?.Document is { } update)
            {
                // An ordinary successor can continue the chain only through an exact
                // completed predecessor, never by treating incomplete history as Applied.
                var completion = await db.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.DeploymentId == previous.DeploymentId &&
                    x.Generation == previous.Generation && x.Stage == InitialRetirementCompletion.Stage, token);
                if (update.Deployment != previous.DeploymentId || update.BaselineGeneration != previous.Generation ||
                    update.TargetGeneration != next.Generation || update.Plan != previous.PlanId ||
                    update.Fingerprint != previous.Fingerprint || update.Completion != completion.Id || update.CompletionHash != completion.EvidenceFingerprint ||
                    completion.InputFingerprint != previous.Fingerprint || completion.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(completion.EvidenceJson))
                    throw new InvalidDataException("Applied UPDATE descendant link mismatch.");
            }
            else throw new InvalidDataException("Accepted corrective or Applied UPDATE descendant link required.");
            previous = next;
        }
    }
}
