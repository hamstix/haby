using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

using GroupProofs = System.Collections.Generic.Dictionary<(System.Guid Deployment, long Generation, string Group), Haby.Persistence.PostgreSql.ResourceObservationReceiptIntegrity.VerifiedDirectGroup>;

namespace Haby.Persistence.PostgreSql;

// Catalog identity, not stage counts or a caller-provided receipt, authorizes internal work.
internal static partial class InternalGenerationAuthority
{
    internal static async Task<DeploymentGenerationRow> RequireAsync(ManifestCatalogDbContext db, DurablePlanCommit accepted, CancellationToken token)
        => await RequireCoreAsync(db, accepted, false, token);

    // Preparation/submission capability only. Initial retirement and public lifecycle
    // callers deliberately keep RequireAsync, which does not admit successors.
    internal static Task<DeploymentGenerationRow> RequireStageAsync(ManifestCatalogDbContext db, DurablePlanCommit accepted, CancellationToken token) =>
        WithConnectionAsync(db, () => RequireCoreAsync(db, accepted, false, token, true), token);

    // Release evidence spans accepted source, Applied roster and independent action
    // queries. Keep ambient execution locks and never carry this read scope into I/O.
    internal static async Task<T> WithReleaseSnapshotAsync<T>(ManifestCatalogDbContext db, Func<Task<T>> read,
        CancellationToken token)
    {
        if (db.Database.CurrentTransaction is not null) return await read();
        await using var snapshot = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        return await read();
    }

    // Linked proof reads share one bounded catalog connection. No transaction or
    // connection scope crosses adapter I/O; nested callers balance their own opens.
    private static async Task<DeploymentGenerationRow> WithConnectionAsync(ManifestCatalogDbContext db,
        Func<Task<DeploymentGenerationRow>> read, CancellationToken token)
    {
        await db.Database.OpenConnectionAsync(token);
        try { return await read(); }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    internal static Task<DeploymentGenerationRow> RequireStageReadAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token, GroupProofs? groupProofs = null) =>
        WithConnectionAsync(db, () => DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate is null
            ? RequireReadAsync(db, source, token, groupProofs) : RequireUpdateReadAsync(db, source, token, groupProofs), token);

    internal static async Task<DeploymentGenerationRow> RequireStageReadAsync(ManifestCatalogDbContext db, DurablePlanCommit accepted, CancellationToken token)
    {
        var id = Guid.Parse(accepted.DeploymentId.ToString());
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == id && x.Generation == accepted.Generation.Value, token)
            ?? throw new InvalidDataException("Accepted internal generation unavailable.");
        if (source.PlanId.ToString() != accepted.PlanId.ToString() || source.AcceptedAt != accepted.CommittedAt || source.ActorId != accepted.ActorId) throw new InvalidDataException("Stage read receipt mismatch.");
        return await WithConnectionAsync(db, () => DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate is null
            ? RequireReadAsync(db, accepted, token) : RequireUpdateReadAsync(db, source, token), token);
    }

    internal static async Task<DeploymentGenerationRow> RequireStageAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token)
    {
        var verified = await RequireStageAsync(db, SourceReceipt(source), token);
        if (verified.PlanId != source.PlanId || verified.Fingerprint != source.Fingerprint || verified.GraphJson != source.GraphJson ||
            verified.ConfigurationJson != source.ConfigurationJson || verified.ProviderInputsJson != source.ProviderInputsJson || !source.InternalEffects)
            throw new InvalidDataException("Stage source mismatch.");
        return verified;
    }

    internal static async Task<DeploymentGenerationRow> RequireReadAsync(ManifestCatalogDbContext db, DurablePlanCommit accepted, CancellationToken token, GroupProofs? groupProofs = null) =>
        (await RequireReadResultAsync(db, accepted, token, groupProofs)).Source;

    private static async Task<(long DesiredGeneration, long? AppliedGeneration, bool Completed)> ReadCompletionStatusAsync(
        ManifestCatalogDbContext db, Guid id, long generation, CancellationToken token)
    {
        var owner = await db.ApplicationDeployments.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new
            {
                x.AppliedGeneration,
                x.DesiredGeneration,
                Completed = db.GenerationStageCheckpoints.Any(stage => stage.DeploymentId == x.Id &&
                    stage.Generation == generation && stage.Stage == InitialRetirementCompletion.Stage)
            }).SingleOrDefaultAsync(token) ?? throw new InvalidDataException("Generation owner unavailable.");
        return (owner.DesiredGeneration, owner.AppliedGeneration, owner.Completed);
    }

    private static async Task<(DeploymentGenerationRow Source, InitialCompletionProof? Completion)> RequireReadResultAsync(
        ManifestCatalogDbContext db, DurablePlanCommit accepted, CancellationToken token, GroupProofs? groupProofs)
    {
        var id = Guid.Parse(accepted.DeploymentId.ToString());
        var owner = await ReadCompletionStatusAsync(db, id, accepted.Generation.Value, token);
        if (owner.AppliedGeneration is null || owner.AppliedGeneration < accepted.Generation.Value || !owner.Completed)
        {
            var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == id && x.Generation == accepted.Generation.Value, token);
            var desired = owner.DesiredGeneration;
            if (desired == source.Generation) return (!DurableOperationGraphCodec.Decode(source.GraphJson).HasIncompleteSupersession
                ? await RequireAsync(db, accepted, token) : await RequireStageAsync(db, accepted, token), null);
            await RequireAcceptedWorkloadDescendantAsync(db, source, desired, token);
            return (await RequireCoreAsync(db, accepted, true, token, true, referenceHistory: true), null);
        }
        var row = await RequireCoreAsync(db, accepted, true, token, referenceHistory: owner.AppliedGeneration > accepted.Generation.Value, groupProofs: groupProofs);
        var completion = await InitialRetirementCompletion.RequireProofAsync(db, row, token);
        return (row, completion);
    }

    // Authentication validates immutable identity provenance. Current Reference use is
    // authorized separately for the exact document before any application material read.
    internal static async Task<DeploymentGenerationRow> RequireAuthenticationStageAsync(ManifestCatalogDbContext db,
        DurablePlanCommit accepted, CancellationToken token)
    {
        var verified = await RequireCoreAsync(db, accepted, true, token, true, referenceHistory: true);
        await RequireCompletionOrCorrectiveDescendantAsync(db, verified, token);
        return verified;
    }

    internal static async Task<DeploymentGenerationRow> RequireAuthenticationStageAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, CancellationToken token)
    {
        var verified = await RequireAuthenticationStageAsync(db, SourceReceipt(source), token);
        if (verified.GraphJson != source.GraphJson || verified.Fingerprint != source.Fingerprint || verified.ConfigurationJson != source.ConfigurationJson ||
            verified.ProviderInputsJson != source.ProviderInputsJson || verified.PlanId != source.PlanId) throw new InvalidDataException("Authentication source mismatch.");
        return verified;
    }

    private static async Task<DeploymentGenerationRow> RequireCoreAsync(ManifestCatalogDbContext db, DurablePlanCommit accepted, bool readOnly, CancellationToken token,
        bool stage = false, bool referenceHistory = false, GroupProofs? groupProofs = null)
    {
        var deployment = Guid.Parse(accepted.DeploymentId.ToString());
        // Every link is an exact unique catalog identity. One joined row preserves
        // the authority checks without rereading the accepted source.
        var linked = await (from source in db.DeploymentGenerations.AsNoTracking()
                            where source.DeploymentId == deployment && source.Generation == accepted.Generation.Value
                            join candidateOwner in db.ApplicationDeployments.AsNoTracking() on source.DeploymentId equals candidateOwner.Id into owners
                            from ownerRow in owners.DefaultIfEmpty()
                            join candidatePlan in db.DurablePlans.AsNoTracking() on source.PlanId equals candidatePlan.Id into plans
                            from planRow in plans.DefaultIfEmpty()
                            join candidateCommit in db.DeploymentPlanCommits.AsNoTracking() on source.PlanId equals candidateCommit.PlanId into commits
                            from commitRow in commits.DefaultIfEmpty()
                            join candidateRevision in db.Revisions.AsNoTracking() on new { source.ApplicationRecordId, LocalRevisionNumber = source.RevisionNumber }
                                equals new { candidateRevision.ApplicationRecordId, candidateRevision.LocalRevisionNumber } into revisions
                            from revisionRow in revisions.DefaultIfEmpty()
                            select new { Source = source, Owner = ownerRow, Plan = planRow, Commit = commitRow, Revision = revisionRow })
            .SingleOrDefaultAsync(token) ?? throw new InvalidDataException("Accepted internal generation unavailable.");
        var (row, owner, plan, commit, revision) = (linked.Source, linked.Owner, linked.Plan, linked.Commit, linked.Revision);
        var inputs = row.Inputs();
        var graph = DurableOperationGraphCodec.Decode(row.GraphJson); graph.ValidateReferences(inputs);
        if (DurableOperationGraphCodec.Fingerprint(inputs, graph) != row.Fingerprint) throw new InvalidDataException("Accepted generation fingerprint mismatch.");
        var update = stage || readOnly ? graph.WorkloadUpdate?.Document : null;
        // A prior initial identity may be read while its accepted successor adds
        // Resource heads. Re-read all links together before separating those heads.
        var priorInitial = readOnly && graph.Retirement is not null && graph.Baseline is null &&
            owner?.AppliedGeneration == row.Generation && owner.DesiredGeneration == row.Generation + 1;
        if ((update?.Release is not null || priorInitial) && db.Database.CurrentTransaction is null)
            return await WithReleaseSnapshotAsync(db, () =>
                RequireCoreAsync(db, accepted, readOnly, token, stage, referenceHistory, groupProofs), token);
        var retirement = graph.Retirement?.Document;
        if (retirement is null && update is null) throw new InvalidDataException("Frozen stage authority required.");
        var priorApplied = readOnly ? retirement?.ResourceOnly?.Generation ?? update?.Applied?.Generation : owner?.AppliedGeneration;
        var direct = plan is not null &&
            !inputs.Acquisitions.Resources.Any(resource => resource.GroupId is not null || resource.Credential is not null);
        var directInitial = direct && graph.Baseline is null && retirement is not null && update is null &&
            (plan!.DirectExpectedGeneration == 0 && row.Generation == 1 || await UnusedWorkloadReplacement.IsAcceptedAsync(db, row, plan, token));
        var directProtectedUpdate = !direct && plan is not null &&
            update is { ReplacedDesiredGeneration: null } && plan.DirectExpectedGeneration == update.BaselineGeneration &&
            inputs.Acquisitions.Resources.Any(resource => resource.GroupId is not null);
        var directUpdate = directProtectedUpdate ||
            direct && update is not null && plan!.DirectExpectedGeneration == (update.ReplacedDesiredGeneration ?? update.BaselineGeneration);
        var directProtected = row.Generation == 1 &&
            plan is { DirectExpectedGeneration: 0 } &&
            graph.Baseline is null && retirement is { Shape: "Initial" } && update is null &&
            InternalResourceStage.IsInitialAcquisition(inputs, graph);
        if (directProtected)
        {
            var candidates = await PostgreSqlDurableDeploymentPlanner.ReadPrivateCandidateOwnersAsync(db, plan!.Id, inputs, graph, token);
            if (candidates is null)
                throw new InvalidDataException("Accepted Plan candidate authority unavailable.");
            foreach (var candidate in candidates)
                if (!await db.ProtectedCredentialOwners.AsNoTracking().AnyAsync(x => x.Environment == candidate.Environment &&
                    x.Application == candidate.Application && x.Resource == candidate.Resource &&
                    x.Stage == candidate.Stage && x.Request == candidate.Request, token))
                    throw new InvalidDataException("Accepted Plan candidate owner unavailable.");
        }
        var initialResources = InternalResourceStage.IsInitialWithResources(inputs, graph);
        var initial = (InternalResourceStage.IsEmpty(inputs, graph) || initialResources) && priorApplied is null &&
            (directInitial || directProtected);
        var inheritedImports = inputs.Acquisitions.Resources.Count > 0 &&
            inputs.Acquisitions.Resources.All(x => x.GroupId is not null);
        var resourceBaseline = plan is not null && graph.Baseline is { } previous &&
            plan.DirectExpectedGeneration == previous.Generation && previous.Generation == row.Generation - 1 &&
            retirement is { Shape: "ResourceBaseline" } && update is null &&
            (inheritedImports || direct && (inputs.Acquisitions.Resources.All(x => x.Mode == ResourceAcquisitionMode.Reference) ||
                inputs.Acquisitions.Resources.All(x => x.Mode == ResourceAcquisitionMode.Provision)));
        var mixed = graph.Baseline is not null && priorApplied is not null && priorApplied == graph.Baseline.Generation &&
            priorApplied < row.Generation && resourceBaseline &&
            (graph.Nodes.Count == 0 && graph.RetainedResources.Count == 0 &&
                graph.ReusedResources.Count == inputs.Configuration!.Manifest.Spec.Resources.Count && graph.ReusedResources.Count > 0 ||
             InternalResourceStage.FirstWorkloadProvision(inputs, graph) && InternalResourceStage.ProvisionedRelease(inputs, graph));
        if ((!initial && !mixed && update is null) || !row.InternalEffects || row.Presence != nameof(DesiredPresence.Present) || owner is null || (readOnly ? owner.DesiredGeneration < row.Generation : owner.DesiredGeneration != row.Generation) ||
            owner.EnvironmentRecordId != row.EnvironmentRecordId || owner.ApplicationRecordId != row.ApplicationRecordId ||
            plan is null || !plan.InternalEffects || plan.EnvironmentRecordId != row.EnvironmentRecordId ||
            plan.ApplicationRecordId != row.ApplicationRecordId || plan.RevisionNumber != row.RevisionNumber || plan.EnvironmentKey != row.EnvironmentKey ||
            plan.SnapshotFormatVersion != row.SnapshotFormatVersion || plan.Fingerprint != row.Fingerprint || plan.ProviderInputsJson != row.ProviderInputsJson || plan.ConfigurationJson != row.ConfigurationJson || plan.GraphJson != row.GraphJson ||
            !directInitial && !directProtected && !directUpdate && !resourceBaseline ||
            commit is null || commit.PlanId != row.PlanId || commit.DeploymentId != row.DeploymentId || commit.Generation != row.Generation ||
            commit.PlanId != Guid.Parse(accepted.PlanId.ToString()) ||
            commit.ActorId != accepted.ActorId || commit.CommittedAt != accepted.CommittedAt || row.AcceptedAt != commit.CommittedAt || row.ActorId != commit.ActorId)
            throw new InvalidDataException("Accepted internal authority mismatch.");
        if (update?.SupersededIncomplete is not null)
            await RequireIncompleteBaselineAsync(db, row, owner, graph, update, plan, token, readOnly);
        else if (readOnly && owner.AppliedGeneration == row.Generation && graph.Nodes.Count > 0 &&
            InternalResourceStage.ProvisionedRelease(inputs, graph))
        {
            if (!await ResourceContinuity.ValidateReleasedProvisionAsync(db, owner, graph, token))
                throw new InvalidDataException("Current Applied provision differs.");
        }
        else if (readOnly && owner.AppliedGeneration == row.Generation &&
            update is { Release: not null, ReferenceReintroductions.Length: > 0 })
        {
            _ = await AppliedMemberFacts.ReadAsync(db, row, token);
            if (!await ResourceContinuity.ValidateReleasedReferenceReintroductionAsync(db, owner, graph, token))
                throw new InvalidDataException("Current Applied Reference observation differs.");
        }
        else if (readOnly && owner.AppliedGeneration == row.Generation && update is not null &&
            (inputs.Providers.Declaration.Spec.Resources.Count == 0 || ResourceContinuity.IsOrdinaryResourceUpdate(graph) || ResourceContinuity.IsCompletedReferenceRetirement(graph)))
        {
            _ = await AppliedMemberFacts.ReadAsync(db, row, token);
            if ((inputs.Providers.Declaration.Spec.Resources.Count != 0 || graph.RetainedResources.Count != 0 ||
                    InternalResourceStage.FinalReferenceRetirement(graph)) &&
                !await ResourceContinuity.ValidateAsync(db, deployment, graph, token, groupProofs: groupProofs))
                throw new InvalidDataException("Current Applied Resource authority mismatch.");
        }
        else if (update is not null) await RequireUpdateBaselineAsync(db, row, owner, graph, update, token, readOnly, directProtectedUpdate, groupProofs);
        if (revision is null) throw new InvalidDataException("Accepted declaration unavailable.");
        var manifest = NormalizedSnapshotCodec.Decode(revision.Snapshot, revision.InputApiVersion, revision.NormalizedModelVersion, revision.ApplicationId, revision.SnapshotFormatVersion);
        if (!manifest.Equals(inputs.Configuration!.Manifest) ||
            mixed && !await ResourceContinuity.ValidateAsync(db, deployment, graph, token, referenceHistory,
                inheritedImports ? inputs.Acquisitions.Resources : null, groupProofs) ||
            initial && await db.CurrentResourceManagement.AsNoTracking().AnyAsync(x => x.Environment == row.EnvironmentRecordId && x.Application == row.ApplicationRecordId &&
                (!initialResources || x.Deployment != row.DeploymentId || x.SourceGeneration != row.Generation ||
                    !manifest.Spec.Resources.Keys.Select(resource => resource.Value).Contains(x.Resource)), token) &&
                (!readOnly || !await PendingProvisionHeadsAsync(db, owner, row, inputs, graph, token)))
            throw new InvalidDataException("Accepted declaration or original Resource provenance mismatch.");
        var pins = await db.InternalPlanInputs.AsNoTracking().Where(x => x.PlanId == row.PlanId).ToArrayAsync(token);
        if (pins.Length != inputs.Providers.Entries.Count || inputs.Providers.Entries.Values.Any(exact =>
            !pins.Any(pin => pin.Subject == (exact.Input is ProviderInput.Workload w ? "Workload/" + w.Component.Value + "/" + w.Id.Value :
                "Resource/" + ((ProviderInput.Resource)exact.Input).Id.Value) && pin.ProviderId.ToString() == exact.Instance.ToString() &&
                pin.ConfigurationRevision == exact.Configuration.Value && pin.PlacementId == (exact.Placement is { } p ? InternalPlacementInput.Decode(p).Id : (Guid?)null))))
            throw new InvalidDataException("Accepted administrative pins mismatch.");
        // Only explicitly accepted internal actions may coexist with the empty
        // Resource graph. Unattributed journal rows cannot disappear in projection.
        if (initial && await db.DurableOperations.AsNoTracking().AnyAsync(operation => operation.DeploymentId == deployment && operation.Generation == row.Generation &&
            !graph.Nodes.Select(node => node.Id.Value).Contains(operation.OperationId) &&
            !db.ActionIntents.Any(intent => intent.DeploymentId == deployment && intent.Generation == row.Generation && intent.OperationId == operation.OperationId), token))
            throw new InvalidDataException("Unexpected empty-stage operation.");
        if (initial)
        {
            var intents = await db.ActionIntents.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == row.Generation).ToArrayAsync(token);
            if (intents.Any(intent => intent.SubjectKind != "Workload" || !inputs.Providers.Entries.Values.Any(exact =>
                exact.Input is ProviderInput.Workload w && w.Component.Value == intent.Component && w.Id.Value == intent.LocalId &&
                exact.Instance.ToString() == intent.ProviderId.ToString() && exact.Configuration.Value == intent.ConfigurationRevision &&
                exact.Placement is { } placement && intent.PlacementId == InternalPlacementInput.Decode(placement).Id &&
                intent.SubjectContract == manifest.Spec.Components[w.Component].Workloads[w.Id].Type.Value &&
                intent.InputFingerprint == row.Fingerprint)))
                throw new InvalidDataException("Empty stage contains undeclared or Resource action evidence.");
        }
        return row;
    }

    // Commit installs new Resource heads before execution. They may coexist with the
    // initial Applied cohort only when this exact immediate successor owns every extra.
    private static async Task<bool> PendingProvisionHeadsAsync(ManifestCatalogDbContext db, ApplicationDeploymentRow owner,
        DeploymentGenerationRow prior, DurablePlanningInputs previous, DurableOperationGraph priorGraph, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is null || owner.AppliedGeneration != prior.Generation ||
            owner.DesiredGeneration != prior.Generation + 1) return false;
        var desired = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == owner.Id && row.Generation == owner.DesiredGeneration, token);
        var graph = DurableOperationGraphCodec.Decode(desired.GraphJson);
        var inputs = desired.Inputs();
        if (graph.WorkloadUpdate?.Document is not { Applied: { } baseline } update ||
            update.Deployment != owner.Id || update.TargetGeneration != desired.Generation ||
            graph.Baseline?.Generation != prior.Generation || graph.Baseline.Deployment.ToString() != owner.Id.ToString() ||
            graph.Baseline.Fingerprint != prior.Fingerprint || graph.Nodes.Count == 0 ||
            !InternalResourceStage.MatchesProvisionedRelease(previous, priorGraph, inputs, graph) ||
            !await DirectResourceAdmission.IsAcceptedAsync(db, desired, inputs, graph, token)) return false;
        var anchor = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(row =>
            row.DeploymentId == owner.Id && row.Generation == prior.Generation && row.Stage == InitialRetirementCompletion.Stage, token);
        if (anchor is null) return false;
        AppliedMemberFacts.RequirePendingBaseline(owner, prior, anchor, desired, baseline);
        if (!await ResourceContinuity.ValidateCurrentAdmissionsAsync(db, desired, inputs, graph, token)) return false;
        var heads = await db.CurrentResourceManagement.AsNoTracking().Where(row =>
            row.Environment == owner.EnvironmentRecordId && row.Application == owner.ApplicationRecordId)
            .Select(row => new { row.Deployment, row.SourceGeneration, row.Resource }).Take(513).ToArrayAsync(token);
        var existing = previous.Providers.Declaration.Spec.Resources.Keys.Select(id => id.Value).ToHashSet(StringComparer.Ordinal);
        var fresh = graph.Nodes.Select(node => node.ResourceId.Value).ToHashSet(StringComparer.Ordinal);
        return heads.Length <= 512 && heads.All(row => row.Deployment == owner.Id &&
            (row.SourceGeneration == prior.Generation && existing.Remove(row.Resource) ||
             row.SourceGeneration == desired.Generation && fresh.Remove(row.Resource))) &&
            existing.Count == 0 && fresh.Count == 0;
    }

    private static DurablePlanCommit SourceReceipt(DeploymentGenerationRow source) => new(DeploymentPlanId.Parse(source.PlanId.ToString()),
        ApplicationDeploymentId.Parse(source.DeploymentId.ToString()), DeploymentGeneration.Create(source.Generation), source.AcceptedAt, source.ActorId);

    internal static Task<DeploymentGenerationRow> RequireAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token) => RequireRowAsync(db, source, false, token);
    internal static Task<DeploymentGenerationRow> RequireReadAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token, GroupProofs? groupProofs = null) => RequireRowAsync(db, source, true, token, groupProofs);
    // Current Workload planning holds the owner lock for this entire decision.
    // Reuse only completion evidence actually verified by this call.
    internal static async Task<(DeploymentGenerationRow Source, InitialCompletionProof Completion)> RequireCompletedBaselineAsync(
        ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token)
    {
        var result = await RequireRowResultAsync(db, source, true, token);
        return (result.Source, result.Completion ?? await InitialRetirementCompletion.RequireProofAsync(db, result.Source, token));
    }

    private static async Task<DeploymentGenerationRow> RequireRowAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, bool readOnly, CancellationToken token, GroupProofs? groupProofs = null) =>
        (await RequireRowResultAsync(db, source, readOnly, token, groupProofs)).Source;

    private static async Task<(DeploymentGenerationRow Source, InitialCompletionProof? Completion)> RequireRowResultAsync(
        ManifestCatalogDbContext db, DeploymentGenerationRow source, bool readOnly, CancellationToken token, GroupProofs? groupProofs = null)
    {
        // RequireCoreAsync joins the exact Commit and verifies the accepted actor,
        // timestamp, deployment, generation and Plan against this source.
        var receipt = SourceReceipt(source);
        (DeploymentGenerationRow Source, InitialCompletionProof? Completion) result = readOnly
            ? await RequireReadResultAsync(db, receipt, token, groupProofs) : (await RequireAsync(db, receipt, token), null);
        var accepted = result.Source;
        if (accepted.DeploymentId != source.DeploymentId || accepted.Generation != source.Generation || accepted.PlanId != source.PlanId ||
            accepted.Fingerprint != source.Fingerprint || accepted.ProviderInputsJson != source.ProviderInputsJson ||
            accepted.ConfigurationJson != source.ConfigurationJson || accepted.GraphJson != source.GraphJson || !source.InternalEffects)
            throw new InvalidDataException("Internal source identity mismatch.");
        return result;
    }
}
