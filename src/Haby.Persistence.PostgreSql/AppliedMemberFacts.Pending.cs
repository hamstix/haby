using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static partial class AppliedMemberFacts
{
    internal static void RequirePendingBaseline(ApplicationDeploymentRow owner, DeploymentGenerationRow prior,
        GenerationStageCheckpointRow anchor, DeploymentGenerationRow desired, WorkloadAppliedBaseline baseline)
    {
        if (owner.Id != prior.DeploymentId || owner.Id != desired.DeploymentId || !prior.InternalEffects || !desired.InternalEffects ||
            prior.Presence != nameof(DesiredPresence.Present) || desired.Presence != nameof(DesiredPresence.Present) ||
            owner.EnvironmentRecordId != prior.EnvironmentRecordId || owner.EnvironmentRecordId != desired.EnvironmentRecordId ||
            owner.ApplicationRecordId != prior.ApplicationRecordId || owner.ApplicationRecordId != desired.ApplicationRecordId ||
            owner.AppliedGeneration != prior.Generation || owner.DesiredGeneration != desired.Generation ||
            prior.Generation < 1 || desired.Generation != prior.Generation + 1 || desired.PlanId == prior.PlanId ||
            baseline.Kind != WorkloadAppliedBaselineKind.Workload || baseline.Generation != prior.Generation ||
            baseline.Fingerprint != prior.Fingerprint || baseline.Plan != prior.PlanId || baseline.Completion != anchor.Id ||
            baseline.CompletionHash != anchor.EvidenceFingerprint || anchor.DeploymentId != owner.Id ||
            anchor.Generation != prior.Generation || anchor.InputFingerprint != prior.Fingerprint || anchor.Stage != InitialRetirementCompletion.Stage)
            throw InvalidPending();
    }

    private static async Task<ManagedWorkloadRow[]> SelectPriorAsync(ManifestCatalogDbContext db, DeploymentGenerationRow prior,
        GenerationStageCheckpointRow anchor, AppliedMemberFactRow[] facts, ManagedWorkloadRow[] rows,
        DeploymentGenerationRow? pending, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is null || rows.Length > 1024) throw InvalidPending();
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == prior.DeploymentId, token);
        var desired = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == owner.Id && row.Generation == owner.DesiredGeneration, token);
        if (pending is not null && (pending.DeploymentId != desired.DeploymentId || pending.Generation != desired.Generation ||
            pending.PlanId != desired.PlanId || pending.Fingerprint != desired.Fingerprint || pending.GraphJson != desired.GraphJson))
            throw InvalidPending();

        var graph = DurableOperationGraphCodec.Decode(desired.GraphJson);
        var inputs = desired.Inputs();
        if (graph.WorkloadUpdate?.Document is not { Applied: { } baseline, Release: { } release } document ||
            document.Deployment != owner.Id || document.TargetGeneration != desired.Generation ||
            graph.Baseline?.Generation != prior.Generation || graph.Baseline.Deployment.ToString() != owner.Id.ToString() ||
            graph.Baseline.Fingerprint != prior.Fingerprint || graph.Acquisitions.WorkloadAdoption is not null ||
            !await DirectResourceAdmission.IsAcceptedAsync(db, desired, inputs, graph, token)) throw InvalidPending();
        RequirePendingBaseline(owner, prior, anchor, desired, baseline);

        var expected = document.Members.Select(item => (item.ManagedIdentity, item.Component, item.Workload))
            .Concat(release.Removed.Select(item => (item.ManagedIdentity, item.Component, item.Workload))).ToHashSet();
        var installed = facts.Where(item => item.Role == PrimaryRole).Select(item => item.ManagedWorkloadId).ToArray();
        if (expected.Count != installed.Length || !expected.SetEquals(rows.Where(item => installed.Contains(item.Id))
                .Select(item => (item.Id, item.Component, item.Workload)))) throw InvalidPending();
        var selected = document.Members.Select(item => (item.Component, item.Workload))
            .Concat(release.Added.Select(item => (item.Member.Component, item.Member.Workload))).ToHashSet();
        if (!selected.SetEquals(inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>()
                .Select(subject => (subject.Component.Value, subject.Id.Value)))) throw InvalidPending();
        var additions = release.Added.Select(addition =>
        {
            var member = addition.Member;
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
            var provider = inputs.Providers.Entries[subject];
            if (member.Provider.ToString() != provider.Instance.ToString() || member.Configuration != provider.Configuration.Value ||
                provider.Placement is not { } placement) throw InvalidPending();
            return (addition, InternalPlacementInput.Decode(placement).Id);
        }).ToArray();

        // Before ResourcesReady even a prepared Workload intent would be premature. Read both
        // sides independently so an orphan intent or operation cannot vanish in a join.
        const int limit = 1024 * 16;
        // Membership only uses the immutable header. Full payload validation belongs to the
        // selected action loader, never load every sibling's potentially 1 MiB intent here.
        var intents = await db.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == owner.Id &&
            row.Generation == desired.Generation && row.SubjectKind == "Workload").Take(limit + 1)
            .Select(row => new DurableActionIntentRow
            {
                DeploymentId = row.DeploymentId,
                Generation = row.Generation,
                OperationId = row.OperationId,
                RequestId = row.RequestId,
                Marker = row.Marker,
                ManagedIdentity = row.ManagedIdentity,
                FormatVersion = row.FormatVersion,
                SubjectKind = row.SubjectKind,
                Component = row.Component,
                LocalId = row.LocalId,
                SubjectContract = row.SubjectContract,
                ProviderId = row.ProviderId,
                ConfigurationRevision = row.ConfigurationRevision,
                ProviderKind = row.ProviderKind,
                ConfigurationContract = row.ConfigurationContract,
                Implementation = row.Implementation,
                ActionContract = row.ActionContract,
                ActionMember = row.ActionMember,
                InputFormat = row.InputFormat,
                OutputContract = row.OutputContract,
                ObservationRecovery = row.ObservationRecovery,
                CheckpointId = row.CheckpointId,
                InputFingerprint = row.InputFingerprint,
                PlacementId = row.PlacementId,
                CreatedAt = row.CreatedAt
            }).ToArrayAsync(token);
        var operations = await db.DurableOperations.AsNoTracking().Where(row => row.DeploymentId == owner.Id &&
            row.Generation == desired.Generation && row.OperationId.StartsWith("effect-")).Take(limit + 1).ToArrayAsync(token);
        if (intents.Length > limit || operations.Length > limit) throw InvalidPending();
        var checkpoint = await DurableAggregateCompletion.ReadStoredCheckpointAsync(db, desired, token);
        if (checkpoint is null && (rows.Length != installed.Length || intents.Length != 0 || operations.Length != 0)) throw InvalidPending();
        var priorRows = InternalDurableActions.SelectAppliedMembers(desired, checkpoint?.Proof.Id ?? Guid.Empty,
            additions, installed, rows, intents, operations);
        if (pending is not null && rows.Length != priorRows.Length)
            await InternalDurableActions.RequirePendingObjectsAsync(db, desired, release, rows.Where(row => !installed.Contains(row.Id))
                .Select(row => row.Id).ToArray(), intents, operations, token);
        return priorRows;
    }

    private static InvalidDataException InvalidPending() => new("Current release addition authority unavailable.");
}
