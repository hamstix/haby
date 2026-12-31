using System.Text.Json;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    /// <summary>Trusted transition completion; public observation enters the same qualified path.</summary>
    internal async ValueTask<RolloutResult> WaitUpdateAsync(DurablePlanCommit accepted, string request, string actor,
        RolloutOptions options, RecipientObservationOptions recipients, CancellationToken token)
    {
        options.Validate(); recipients.Validate(); PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        _ = OperationId.Create(request);
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var source = await InternalGenerationAuthority.RequireStageReadAsync(db, accepted, token);
            _ = UpdateRetirementCompletion.Inputs(source);
        }
        var started = clock.GetTimestamp();
        using var bounded = CancellationTokenSource.CreateLinkedTokenSource(token);
        bounded.CancelAfter(TimeSpan.FromMilliseconds(options.RequestMilliseconds));
        return await serialization.RunAsync(RolloutKey(accepted), () => ObserveRolloutCoreAsync(accepted, request, options,
            started, token, bounded.Token, actor, updateWait: true, recipientOptions: recipients), bounded.Token);
    }

    private void Trace(UpdateCompletionStage stage, UpdateCompletionPredicate predicate = UpdateCompletionPredicate.Unknown) =>
        UpdateCompletionDiagnostics.Emit(updateDiagnostic, stage, predicate);

    private async Task<RolloutResult> CompleteUpdateGuardedAsync(ObservationCall call, RolloutResult result,
        RolloutOptions rollout, RecipientObservationOptions options, CancellationToken token)
    {
        try { return await CompleteUpdateAsync(call, result, rollout, options, token); }
        catch (InvalidDataException error)
        {
            Trace(UpdateCompletionStage.PrerequisiteIncomplete, UpdateCompletionDiagnostics.Predicate(error));
            await using var db = await contexts.CreateDbContextAsync(token);
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await DurableAggregateCompletion.LockAsync(db, call.Set.Source.DeploymentId, token);
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == call.Set.Source.DeploymentId, token);
            result = result with { AppliedGeneration = owner.AppliedGeneration, CompletionReason = "prerequisite-incomplete" };
            Trace(UpdateCompletionStage.CloseRequest);
            await CloseRequestAsync(db, call.Request, result, token); token.ThrowIfCancellationRequested();
            await tx.CommitAsync(CancellationToken.None); return result;
        }
    }

    private sealed class DependencyReads(int remaining) : IReadinessReadAdmission
    {
        internal int Remaining => remaining;
        public ValueTask<RolloutObservation> RunAsync(Func<CancellationToken, ValueTask<RolloutObservation>> read, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (Interlocked.Decrement(ref remaining) < 0) throw new RolloutBatchExhaustedException();
            return read(token);
        }
    }

    private async Task<RolloutResult> CompleteUpdateAsync(ObservationCall call, RolloutResult result,
        RolloutOptions rollout, RecipientObservationOptions options, CancellationToken token)
    {
        Trace(UpdateCompletionStage.Begin);
        var source = call.Set.Source;
        var inventory = UpdateRetirementCompletion.Inputs(source);
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        var inputs = source.Inputs();
        var observations = new List<RetirementRecipient>();
        var remainingCalls = options.MaximumCalls;
        long retainedEvidenceBytes = 0;
        Trace(UpdateCompletionStage.Recipients);
        foreach (var member in call.Set.Members)
        {
            if (member.Loaded.Handler is not IInternalRecipientObserver observer) return await CloseUpdateAsync(result with { CompletionReason = "recipient-evidence-incomplete" });
            var observationCalls = observer.ObservationCalls(member.Loaded.Intent.Payload);
            if (observationCalls < 1 || observationCalls > remainingCalls)
                return await CloseUpdateAsync(result with { CompletionReason = "recipient-evidence-incomplete" });
            remainingCalls -= observationCalls;
            using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
            read.CancelAfter(TimeSpan.FromMilliseconds(rollout.ReadTimeoutMilliseconds));
            RecipientObservation observed;
            try { observed = await observer.ObserveRecipientsAsync(member.Loaded.Context, member.Loaded.Intent.Payload, member.Receipt, options, read.Token); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            { return await CloseUpdateAsync(result with { CompletionReason = "recipient-evidence-incomplete" }); }
            if (!observed.Absent || !observer.ValidateRecipients(member.Loaded.Intent.Payload, member.Receipt, observed))
                return await CloseUpdateAsync(result with { CompletionReason = observed.Code == "old-recipients-present" ? "old-recipients-present" : "recipient-evidence-incomplete" });
            if (observed.Evidence is null) return await CloseUpdateAsync(result with { CompletionReason = "recipient-evidence-incomplete" });
            retainedEvidenceBytes += System.Text.Encoding.UTF8.GetByteCount(observed.Evidence.Json);
            if (retainedEvidenceBytes > 2097152) return await CloseUpdateAsync(result with { CompletionReason = "recipient-evidence-incomplete" });
            observations.Add(new(member.Subject, observed));
        }
        if (graph.WorkloadUpdate?.Document.Release is { Removed.Length: > 0 })
        {
            WithdrawalVacancy[] withdrawals;
            await using (var snapshot = await contexts.CreateDbContextAsync(token))
            {
                await using var tx = await snapshot.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
                withdrawals = await ReadWithdrawalVacanciesAsync(snapshot, source,
                    call.Set.Checkpoint ?? throw new InvalidDataException("Submission checkpoint missing."), token);
                await tx.RollbackAsync(token);
            }
            foreach (var vacancy in withdrawals)
            {
                var calls = vacancy.Handler.VacancyCalls(vacancy.Context.Deletion!.Step, options);
                if (calls < 1 || calls > remainingCalls)
                    return await CloseUpdateAsync(result with { CompletionReason = "recipient-evidence-incomplete" });
                remainingCalls -= calls;
                using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
                read.CancelAfter(TimeSpan.FromMilliseconds(rollout.ReadTimeoutMilliseconds));
                InternalActionResult observed;
                try { observed = await vacancy.Handler.ObserveAsync(vacancy.Context, vacancy.Intent, read.Token); }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                { return await CloseUpdateAsync(result with { CompletionReason = "recipient-evidence-incomplete" }); }
                if (read.IsCancellationRequested || observed is not { Outcome: InternalActionOutcome.Confirmed, Receipt: { } receipt } ||
                    !vacancy.Handler.ValidateReceipt(vacancy.Context, vacancy.Intent, receipt, true))
                    return await CloseUpdateAsync(result with { CompletionReason = "recipient-evidence-incomplete" });
                retainedEvidenceBytes += System.Text.Encoding.UTF8.GetByteCount(vacancy.Expected.Observation.Evidence!.Json);
                if (retainedEvidenceBytes > 2097152) return await CloseUpdateAsync(result with { CompletionReason = "recipient-evidence-incomplete" });
                observations.Add(vacancy.Expected);
            }
        }
        var inactive = UpdateRetirementCompletion.InactiveRetainedWorkloads(source);
        var matchedScales = graph.WorkloadUpdate!.Document.Members.Where(member => member.RetainsDeployment &&
            (member.Maintenance?.StopReference is not null ||
                member.Maintenance is { StopReference: null, EffectiveReplicas: > 0 } scale && member.RetainedReplicas?.Request == scale.Request));
        foreach (var member in inactive.Concat(matchedScales))
        {
            const int maintenanceObservationCalls = 7;
            if (remainingCalls < maintenanceObservationCalls)
                return await CloseUpdateAsync(result with { Ready = false, CompletionReason = "recipient-evidence-incomplete" });
            var admission = new DependencyReads(remainingCalls - maintenanceObservationCalls);
            using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
            read.CancelAfter(TimeSpan.FromMilliseconds(rollout.ReadTimeoutMilliseconds));
            try
            {
                if (!await VerifyRetainedMaintenanceAsync(source, member, admission, read.Token))
                    return await CloseUpdateAsync(result with { Ready = false, CompletionReason = "recipient-evidence-incomplete" });
            }
            catch (RolloutBatchExhaustedException)
            { return await CloseUpdateAsync(result with { Ready = false, CompletionReason = "recipient-evidence-incomplete" }); }
            remainingCalls = admission.Remaining;
        }
        var appliedReason = inactive.Length == 0 ? "applied" : "applied-with-inactive-workload";
        if (!await ObserveConfirmedCompanionsAsync(source, remainingCalls, rollout.ReadTimeoutMilliseconds, token))
            return await CloseUpdateAsync(result with { Ready = false, CompletionReason = "prerequisite-incomplete" });
        // The ordinary completed observation has no retirement work to start or
        // resume. Its final locked decision verifies every completion prerequisite.
        var ordinaryNoRetirement = graph.WorkloadUpdate!.Document is
        { Applied: not null, ReplacedDesiredGeneration: null, SupersededIncomplete: null, ReferenceReintroductions: null } &&
            inventory.ObsoletePublications.Length == 0 && inventory.ReferenceRetirements.Length == 0 &&
            graph.Baseline is { ConfirmedImportGeneration: null } && graph.Nodes.Count == 0 && graph.RetainedResources.Count == 0 &&
            graph.ReusedResources.All(item => !item.Reintroduced) && inputs.Configuration!.Connections.All(item => item.Replacement is null) &&
            call.Set.Checkpoint is not null && result.SavedReady is not null && result.Ready && call.Set.Members.Length == inventory.MemberCount;
        if (!ordinaryNoRetirement)
        {
            using var reuse = await VerifyReuseAsync(new(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()),
                DeploymentGeneration.Create(source.Generation), OperationId.Create("reuse-update")), token, historical: true);
            RequireReuse(reuse);
            await using (var db = await contexts.CreateDbContextAsync(token))
            {
                await using var tx = await db.Database.BeginTransactionAsync(token);
                var (current, _) = await RequireUpdateClosureAsync(db, call, observations, token, reuse);
                Trace(UpdateCompletionStage.FreshSamples);
                var fresh = await FreshUpdateProofAsync(db, call, current, token);
                var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == source.DeploymentId, token);
                if (owner.AppliedGeneration == source.Generation)
                {
                    var proof = await InitialRetirementCompletion.RequireProofAsync(db, source, token);
                    result = result with { Applied = true, Retirement = proof.Id, AppliedGeneration = source.Generation, CompletionReason = appliedReason };
                    Trace(UpdateCompletionStage.CloseRequest);
                    await CloseRequestAsync(db, call.Request, result, token); await db.SaveChangesAsync(token); token.ThrowIfCancellationRequested();
                    await tx.CommitAsync(CancellationToken.None); return result;
                }
                if (inventory.ReferenceRetirements.Length > 0 &&
                    !await ReferenceRetirementAuthority.CanCloseAsync(db, source, inventory.ReferenceRetirements, Now(), token))
                    return await BlockReferenceRetirementAsync(db, tx, owner.AppliedGeneration);
                if (inventory.ObsoletePublications.Length > 0 && !await db.GenerationStageCheckpoints.AnyAsync(x => x.DeploymentId == source.DeploymentId &&
                    x.Generation == source.Generation && x.Stage == UpdateRetirementCompletion.Started, token))
                {
                    var start = new RetirementStart(1, source.DeploymentId, source.Generation, inventory.Fingerprint, fresh, call.Request.Request, observations.ToArray());
                    Trace(UpdateCompletionStage.RetirementStart);
                    await CheckpointAsync(db, source, UpdateRetirementCompletion.Started,
                        JsonSerializer.Serialize(start, UpdateCompletionMetadata.Default.RetirementStart), token);
                    await db.SaveChangesAsync(token); token.ThrowIfCancellationRequested(); await tx.CommitAsync(CancellationToken.None);
                }
            }
            if (inventory.ObsoletePublications.Length > 0) fault?.Invoke(InternalActionFault.AfterRetirementStart);
            foreach (var obsolete in inventory.IncrementalPublications)
            {
                token.ThrowIfCancellationRequested();
                await using var db = await contexts.CreateDbContextAsync(token);
                await using var tx = await db.Database.BeginTransactionAsync(token);
                var (_, target) = await RequireUpdateClosureAsync(db, call, observations, token, reuse, obsolete);
                Trace(UpdateCompletionStage.Revoke);
                await RetirePermissionAsync(db, source, target ?? throw new InvalidDataException("Obsolete permission missing."), JsonSerializer.Deserialize(call.Request.InputJson, RolloutMetadata.Default.RolloutRequest)!.Actor, token);
                await db.SaveChangesAsync(token); token.ThrowIfCancellationRequested(); await tx.CommitAsync(CancellationToken.None);
                fault?.Invoke(InternalActionFault.AfterRetirementPermission);
            }
        }
        fault?.Invoke(InternalActionFault.BeforeUpdateApplied);
        using var finalReuse = await VerifyReuseAsync(new(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()),
            DeploymentGeneration.Create(source.Generation), OperationId.Create("reuse-update-applied")), token, historical: true);
        RequireReuse(finalReuse);
        var retainedObservation = await RetainedWorkloadObservation.ObserveAsync(contexts, inputs, graph, handlers, typedCodecs, accepted: true, token);
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var (current, _) = await RequireUpdateClosureAsync(db, call, observations, token, finalReuse);
            Trace(UpdateCompletionStage.FreshSamples);
            var fresh = await FreshUpdateProofAsync(db, call, current, token);
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == source.DeploymentId, token);
            if (owner.AppliedGeneration == source.Generation)
            {
                var existing = await InitialRetirementCompletion.RequireProofAsync(db, source, token);
                result = result with { Applied = true, Retirement = existing.Id, AppliedGeneration = source.Generation, CompletionReason = appliedReason };
                Trace(UpdateCompletionStage.CloseRequest);
                await CloseRequestAsync(db, call.Request, result, token); await db.SaveChangesAsync(token); token.ThrowIfCancellationRequested();
                await tx.CommitAsync(CancellationToken.None); return result;
            }
            if (owner.AppliedGeneration != inventory.PriorApplied) throw new InvalidDataException("Update expected Applied changed.");
            await RetainedWorkloadObservation.RequireRuntimeMatchAsync(db, retainedObservation, owner, inputs, graph, token);
            if (inventory.ReferenceRetirements.Length > 0 &&
                !await ReferenceRetirementAuthority.CanCloseAsync(db, source, inventory.ReferenceRetirements, Now(), token))
                return await BlockReferenceRetirementAsync(db, tx, owner.AppliedGeneration);
            var resourceProof = await DurableAggregateCompletion.ReadAsync(db, source, token, internalResourceStage: true)
                ?? throw new InvalidDataException("Exact Resource-stage evidence unavailable.");
            var resources = await DurableAggregateCompletion.ReadExactResourceCheckpointAsync(db, resourceProof, token)
                ?? throw new InvalidDataException("Exact Resource checkpoint unavailable.");
            var submitted = await db.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.Id == current.Checkpoint, token);
            var ready = await db.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.Id == result.SavedReady, token);
            WithdrawalBoundary? withdrawal = null;
            if (graph.WorkloadUpdate!.Document.Release is { Removed.Length: > 0 })
            {
                var actor = JsonSerializer.Deserialize(call.Request.InputJson, RolloutMetadata.Default.RolloutRequest)!.Actor;
                withdrawal = await RevokeWithdrawalAccessAsync(db, source, actor, token);
                await RemoveWithdrawnMembersAsync(db, source, withdrawal, token);
            }
            Trace(UpdateCompletionStage.Publications);
            var publications = await InitialRetirementCompletion.PublicationsAsync(db, source, token);
            if (graph.HasIncompleteSupersession) await CaptureCorrectiveCompletionObjectsAsync(db, current, token);
            else await UpdateRetirementCompletion.CaptureObjectsAsync(db, source, Now(), token);
            var proof = new InitialCompletionProof(1, Guid.CreateVersion7(), source.DeploymentId, source.Generation, source.PlanId,
                source.Fingerprint, inventory.Fingerprint, inventory.PriorApplied, resources.Id, resources.EvidenceFingerprint,
                submitted.Id, submitted.EvidenceFingerprint, ready.Id, ready.EvidenceFingerprint, fresh, call.Request.Request,
                JsonSerializer.Deserialize(call.Request.InputJson, RolloutMetadata.Default.RolloutRequest)!.Actor, Now(),
                await CatalogHash(), await SampleHash(), publications, observations.ToArray());
            async Task<string> CatalogHash()
            {
                Trace(UpdateCompletionStage.CatalogHash);
                return await InitialRetirementCompletion.CatalogHashAsync(db, source, publications, token);
            }
            async Task<string> SampleHash()
            {
                Trace(UpdateCompletionStage.SamplesHash);
                return await InitialRetirementCompletion.SamplesHashAsync(db, fresh, token);
            }
            var json = JsonSerializer.Serialize(proof, InitialCompletionMetadata.Default.InitialCompletionProof);
            if (System.Text.Encoding.UTF8.GetByteCount(json) > 2097152) throw new InvalidDataException("Update completion exceeds checkpoint bound.");
            await ReleaseSupersededScalesAsync(db, current, graph.WorkloadUpdate!.Document, token);
            var appliedMemberCount = await AppliedMemberFacts.PublishAsync(db, source, owner.AppliedGeneration, current.Members.Select(member => member.Origin).ToArray(), token, withdrawal, resources.Id);
            db.GenerationStageCheckpoints.Add(new()
            {
                Id = proof.Id,
                DeploymentId = source.DeploymentId,
                Generation = source.Generation,
                Stage = InitialRetirementCompletion.Stage,
                FormatVersion = 2,
                AppliedMemberCount = appliedMemberCount,
                InputFingerprint = source.Fingerprint,
                EvidenceJson = json,
                EvidenceFingerprint = ResourcesReadyCheckpointCodec.Hash(json),
                ConfirmedAt = proof.At
            });
            // The empty-roster trigger checks the predecessor before the owner CAS.
            if (appliedMemberCount == 0) await db.SaveChangesAsync(token);
            if (inputs.Providers.Declaration.Spec.Exports.Count > 0)
                await ApplicationExportDependencies.LockAsync(db, inputs.Environment, token);
            token.ThrowIfCancellationRequested();
            Trace(UpdateCompletionStage.AppliedCas);
            if (await db.ApplicationDeployments.Where(x => x.Id == source.DeploymentId && x.DesiredGeneration == source.Generation &&
                x.AppliedGeneration == inventory.PriorApplied && x.ConcurrencyToken == owner.ConcurrencyToken)
                .ExecuteUpdateAsync(s => s.SetProperty(x => x.AppliedGeneration, source.Generation).SetProperty(x => x.ConcurrencyToken, x => x.ConcurrencyToken + 1), token) != 1)
                throw new InvalidDataException("Update Applied compare-and-swap failed.");
            if (inventory.ReferenceRetirements.Length > 0)
                await ReferenceRetirementAuthority.CloseAsync(db, source, inventory.ReferenceRetirements, proof, ResourcesReadyCheckpointCodec.Hash(json), token);
            result = result with { Applied = true, Retirement = proof.Id, AppliedGeneration = source.Generation, CompletionReason = appliedReason };
            Trace(UpdateCompletionStage.CloseRequest);
            await CloseRequestAsync(db, call.Request, result, token); await db.SaveChangesAsync(token); token.ThrowIfCancellationRequested();
            await tx.CommitAsync(CancellationToken.None);
        }
        fault?.Invoke(InternalActionFault.AfterUpdateApplied); return result;

        async Task<RolloutResult> BlockReferenceRetirementAsync(ManifestCatalogDbContext db,
            Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction tx, long? applied)
        {
            var blocked = result with { AppliedGeneration = applied, CompletionReason = "reference-retirement-blocked" };
            await CloseRequestAsync(db, call.Request, blocked, token);
            token.ThrowIfCancellationRequested();
            await tx.CommitAsync(CancellationToken.None);
            return blocked;
        }

        async Task<RolloutResult> CloseUpdateAsync(RolloutResult unfinished)
        {
            await using var db = await contexts.CreateDbContextAsync(token);
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await DurableAggregateCompletion.LockAsync(db, source.DeploymentId, token);
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == source.DeploymentId, token);
            unfinished = unfinished with { AppliedGeneration = owner.AppliedGeneration };
            Trace(UpdateCompletionStage.CloseRequest);
            await CloseRequestAsync(db, call.Request, unfinished, token); token.ThrowIfCancellationRequested();
            await tx.CommitAsync(CancellationToken.None); return unfinished;
        }
    }

    private sealed record RevokeTarget(WorkloadUpdatePublication Publication, RuntimeConfigurationPermissionRow Permission, RuntimeIdentityBindingRow Binding, bool Retired);

    // The verified historical Scale stays on the frozen write as its preimage.
    // Only the successful Applied transaction retires its authority over future targets.
    private static async Task ReleaseSupersededScalesAsync(ManifestCatalogDbContext db, SubmittedSet current,
        WorkloadUpdateDocument document, CancellationToken token)
    {
        if (document.SupersededIncomplete is not null || document.ReplacedDesiredGeneration is not null) return;
        var superseded = document.Members.Where(item => item.RetainsDeployment &&
                item.Maintenance is { StopReference: null, EffectiveReplicas: > 0 } scale && item.RetainedReplicas?.Request == scale.Request)
            .ToDictionary(item => item.ManagedIdentity, item => item.Maintenance!);
        foreach (var member in current.Members)
        {
            var loaded = member.Loaded;
            if (loaded.Context.Update is not { Maintenance: { StopReference: null, EffectiveReplicas: > 0 } scale } update ||
                loaded.Handler is not IInternalWorkloadUpdatePlanner adapter) continue;
            var id = loaded.Context.ManagedIdentity;
            var frozen = document.Members.Single(item => item.ManagedIdentity == id);
            if (frozen.WrittenScaleSuperseded != (adapter.SupersedingReplicas(update.Delta, scale) is not null))
                throw new InvalidDataException("Replica override decision differs.");
            if (!frozen.WrittenScaleSuperseded) continue;
            if (frozen.RetainsDeployment || frozen.Maintenance != scale || frozen.Delta != update.Delta || !superseded.TryAdd(id, scale))
                throw new InvalidDataException("Replica override proof differs.");
        }
        if (document.Members.Any(member => !member.RetainsDeployment && member.WrittenScaleSuperseded &&
            !superseded.ContainsKey(member.ManagedIdentity)))
            throw new InvalidDataException("Superseding replica write is missing.");
        if (superseded.Count == 0) return;
        var ids = superseded.Keys.ToArray();
        var rows = await db.WorkloadMaintenanceMembers.Where(row => row.DeploymentId == current.Source.DeploymentId &&
            ids.Contains(row.ManagedWorkloadId) && row.CurrentReplicaBaseline && !row.ActiveHold && row.State == "Completed").ToArrayAsync(token);
        foreach (var row in rows)
        {
            if (!superseded.Remove(row.ManagedWorkloadId, out var scale) || row.RequestId != scale.Request || row.Uid != scale.Uid)
                throw new InvalidDataException("Current replica override differs.");
            row.CurrentReplicaBaseline = false;
        }
        if (superseded.Count != 0) throw new InvalidDataException("Current replica override is missing.");
    }

    private async Task<(SubmittedSet Set, RevokeTarget? Target)> RequireUpdateClosureAsync(ManifestCatalogDbContext db, ObservationCall call,
        IReadOnlyList<RetirementRecipient> observations, CancellationToken token, ResourceReuseValidationResult verification, WorkloadUpdatePublication? selected = null)
    {
        await DurableAggregateCompletion.LockAsync(db, call.Set.Source.DeploymentId, token);
        Trace(UpdateCompletionStage.ClosureSource);
        var source = await InternalGenerationAuthority.RequireStageReadAsync(db, call.Set.Source, token);
        var inventory = UpdateRetirementCompletion.Inputs(source);
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == source.DeploymentId, token);
        if (owner.DesiredGeneration != source.Generation || owner.AppliedGeneration != inventory.PriorApplied && owner.AppliedGeneration != source.Generation)
            throw new InvalidDataException("Update generation superseded.");
        if (owner.AppliedGeneration != source.Generation)
        {
            await RequireReuseTransitionAsync(db, source.DeploymentId, source.Generation, token, verification);
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            var frozen = graph.WorkloadUpdate?.Document.Members;
            if (inventory.PriorApplied is null)
            {
                // A superseded initial submission may have confirmed actions but
                // has never had an Applied owner eligible for maintenance.
                if (frozen is null || frozen.Any(member => member.Maintenance is not null) ||
                    await db.WorkloadMaintenanceRequests.AsNoTracking().AnyAsync(row => row.DeploymentId == owner.Id, token))
                    throw new InvalidDataException("Unexpected maintenance before first Applied.");
            }
            else if (frozen is not null)
            {
                if (frozen.Any(member => member.Maintenance?.StopReference is not null))
                    await RequireUpdateMaintenanceAsync(db, source, graph, token);
                else await RequireMaintenanceBaselinesAsync(db, owner.Id, inventory.PriorApplied.Value, frozen, token, release: graph.WorkloadUpdate!.Document.Release);
            }
        }
        Trace(UpdateCompletionStage.CaptureSubmitted);
        var set = await CaptureLockedUpdateAsync(db, source, token);
        if (set.Members.Length != inventory.MemberCount || set.Members.Any(x => call.Set.Members.Single(m => m.Subject == x.Subject).Attempt.Id != x.Attempt.Id))
            throw new InvalidDataException("Update attempts changed.");
        var withdrawn = await UpdateRetirementCompletion.ExpectedVacanciesAsync(db, source, inventory,
            set.Checkpoint ?? throw new InvalidDataException("Submission checkpoint missing."), token);
        if (owner.AppliedGeneration != source.Generation)
            UpdateRetirementCompletion.RequireRecipientOrder(inventory, observations, withdrawn);
        Trace(UpdateCompletionStage.ObsoleteProgress);
        // A completed withdrawal is authenticated by the sealed publication journal.
        // Deleted bindings cannot be resolved by name or by current grant state.
        var active = owner.AppliedGeneration == source.Generation ? inventory.IncrementalPublications : inventory.ObsoletePublications;
        var target = await RequireObsoleteProgressAsync(db, source, active, selected, token);
        Trace(UpdateCompletionStage.RetirementMarker);
        var marker = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
            x.Generation == source.Generation && x.Stage == UpdateRetirementCompletion.Started, token);
        if (selected is not null && marker is null) throw new InvalidDataException("Retirement not started.");
        if (marker is not null)
        {
            var start = JsonSerializer.Deserialize(marker.EvidenceJson, UpdateCompletionMetadata.Default.RetirementStart);
            if (marker.FormatVersion != 1 || marker.InputFingerprint != source.Fingerprint || marker.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(marker.EvidenceJson) ||
                start is not { Version: 1 } || start.Deployment != source.DeploymentId || start.Generation != source.Generation ||
                start.Inventory != inventory.Fingerprint ||
                start.Ready.Submitted != set.Checkpoint || !inventory.Recipients.Take(inventory.MemberCount).SequenceEqual(set.Targets))
                throw new InvalidDataException("Retirement-start mismatch.");
            UpdateRetirementCompletion.RequireRecipientOrder(inventory, start.Recipients, withdrawn);
            await InitialRetirementCompletion.RequireFreshSamplesAsync(db, source, start.Ready, start.Request, token);
            foreach (var recipient in start.Recipients.Take(inventory.MemberCount))
            {
                var member = set.Members.Single(x => x.Subject == recipient.Subject);
                if (!recipient.Observation.Absent || member.Loaded.Handler is not IInternalRecipientObserver observer ||
                    !observer.ValidateRecipients(member.Loaded.Intent.Payload, member.Receipt, recipient.Observation))
                    throw new InvalidDataException("Retirement-start recipient evidence invalid.");
            }
        }
        await RequireRetainedPublicationAuthorityAsync(db, source, token);
        Trace(UpdateCompletionStage.CurrentRuntime);
        foreach (var member in set.Members) await RequireCurrentRuntimeAsync(db, member.Loaded.Context, token, observation: true);
        Trace(UpdateCompletionStage.ConfigurationComplete);
        await (configurationPreparation ?? throw new InvalidDataException("Configuration authority required.")).RequireCompleteAsync(db, source, token, completedRead: true);
        return (set, target);
    }

    private static async Task<(Dictionary<Guid, RuntimeConfigurationPermissionRow>, Dictionary<Guid, RuntimeIdentityBindingRow>,
        Dictionary<string, RuntimePublicationReceiptRow>)> ReadPublicationsAsync(ManifestCatalogDbContext db, Guid deployment,
        WorkloadUpdatePublication[] publications, IEnumerable<string> progressKeys, CancellationToken token)
    {
        var permissionIds = publications.Select(x => x.Permission).ToArray();
        var bindingIds = publications.Select(x => x.Binding).Distinct().ToArray();
        var keys = publications.Select(x => x.Request).Concat(progressKeys).ToArray();
        var permissions = await db.RuntimeConfigurationPermissions.AsNoTracking().Where(x => permissionIds.Contains(x.Id)).ToDictionaryAsync(x => x.Id, token);
        var bindings = await db.RuntimeIdentityBindings.AsNoTracking().Where(x => bindingIds.Contains(x.Id) &&
            db.ManagedWorkloads.Any(w => w.Id == x.ManagedWorkloadId && w.DeploymentId == deployment)).ToDictionaryAsync(x => x.Id, token);
        var receipts = await db.RuntimePublicationReceipts.AsNoTracking().Where(x => keys.Contains(x.RequestKey)).ToDictionaryAsync(x => x.RequestKey, StringComparer.Ordinal, token);
        return (permissions, bindings, receipts);
    }

    private static async Task<RevokeTarget?> RequireObsoleteProgressAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        WorkloadUpdatePublication[] publications, WorkloadUpdatePublication? selected, CancellationToken token,
        List<RevokeTarget>? withdrawal = null)
    {
        if (publications.Length == 0) return null;
        RevokeTarget? target = null;
        var (permissions, bindings, receipts) = await ReadPublicationsAsync(db, source.DeploymentId, publications,
            publications.Select(item => UpdateRetirementCompletion.Key(source, item.Permission)), token);
        foreach (var obsolete in publications)
        {
            if (!permissions.TryGetValue(obsolete.Permission, out var permission) || !bindings.TryGetValue(obsolete.Binding, out var binding) ||
                !receipts.TryGetValue(obsolete.Request, out var original)) throw new InvalidDataException("Obsolete inventory incomplete.");
            var published = InternalRuntimePublication.ReadReceipt(original);
            if (permission.BindingId != obsolete.Binding || permission.RevisionId != obsolete.Revision || binding.Status != "Prepared" || binding.ConcurrencyToken != obsolete.BindingToken ||
                published.Id != obsolete.Receipt || published.Outcome != RuntimePublicationOutcome.Published || published.After?.Token != obsolete.PermissionToken ||
                ResourcesReadyCheckpointCodec.Hash(original.Payload) != obsolete.ReceiptHash) throw new InvalidDataException("Obsolete inventory changed.");
            var retired = receipts.GetValueOrDefault(UpdateRetirementCompletion.Key(source, obsolete.Permission));
            if (retired is null)
            {
                if (published.After != InternalRuntimePublication.PermissionState(permission)) throw new InvalidDataException("Unretired publication changed.");
            }
            else
            {
                var progress = InternalRuntimePublication.ReadReceipt(retired);
                if (progress.Before != published.After || progress.Outcome != RuntimePublicationOutcome.Revoked ||
                    progress.Request.Operation != RuntimePublicationOperation.RevokePermission || progress.Request.ExpectedToken != obsolete.PermissionToken ||
                    progress.Request.Binding != obsolete.Binding || progress.Request.Revision != obsolete.Revision ||
                    progress.After != InternalRuntimePublication.PermissionState(permission) || permission.Status != "Revoked")
                    throw new InvalidDataException("Retirement progress changed.");
            }
            withdrawal?.Add(new(obsolete, permission, binding, retired is not null));
            if (obsolete == selected)
                target = new(obsolete, permission, binding, retired is not null);
        }
        return target;
    }

    internal static async Task RequireRetainedPublicationAuthorityAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token)
    {
        var retained = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document.RetainedPublications ?? [];
        if (retained.Length == 0) return;
        var (permissions, bindings, receipts) = await ReadPublicationsAsync(db, source.DeploymentId, retained, [], token);
        foreach (var publication in retained)
        {
            if (!permissions.TryGetValue(publication.Permission, out var permission) || !bindings.TryGetValue(publication.Binding, out var binding) ||
                !receipts.TryGetValue(publication.Request, out var original)) throw new InvalidDataException("Retained inventory incomplete.");
            var published = InternalRuntimePublication.ReadReceipt(original);
            if (permission.BindingId != publication.Binding || permission.RevisionId != publication.Revision ||
                binding.Status != "Prepared" || binding.ConcurrencyToken != publication.BindingToken ||
                published.Id != publication.Receipt || published.Outcome != RuntimePublicationOutcome.Published ||
                published.After is not { Status: "Published" } || published.After.Token != publication.PermissionToken ||
                published.After != InternalRuntimePublication.PermissionState(permission) ||
                ResourcesReadyCheckpointCodec.Hash(original.Payload) != publication.ReceiptHash ||
                publication.OriginHash is not null && ResourcesReadyCheckpointCodec.Hash(permission.OriginPayload) != publication.OriginHash)
                throw new InvalidDataException("Retained publication evidence mismatch.");
        }
    }

    private static async Task<ReadyProof> FreshUpdateProofAsync(ManifestCatalogDbContext db, ObservationCall call, SubmittedSet set, CancellationToken token)
    {
        var samples = await db.ObservationRecords.AsNoTracking().Where(x => x.DeploymentId == set.Source.DeploymentId && x.Generation == set.Source.Generation &&
            x.Request == call.Request.Request && x.Kind == "Read" && x.Payload != null).OrderByDescending(x => x.Ordinal).Take(513).ToArrayAsync(token);
        var round = samples.Length == 0 ? 0 : samples.Max(x => x.Ordinal);
        var members = set.Members.Select(member => new ReadyMember(member.Origin, member.Attempt.Id,
            samples.Single(x => x.Subject == member.Subject && x.Ordinal == round && x.AttemptId == member.Attempt.Id).Id)).ToArray();
        var proof = new ReadyProof(1, "RolloutReady", set.Source.DeploymentId, set.Source.Generation, set.Source.Fingerprint, set.Checkpoint!.Value, members);
        await InitialRetirementCompletion.RequireFreshSamplesAsync(db, set.Source, proof, call.Request.Request, token); return proof;
    }

    internal sealed record WithdrawalBoundary(Guid Transaction, Guid Plan, string Fingerprint,
        AppliedMemberFacts.AppliedRoster Prior)
    {
        internal WorkloadRelease Require(ManifestCatalogDbContext db, DeploymentGenerationRow source)
        {
            var update = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document;
            if (db.Database.CurrentTransaction?.TransactionId != Transaction || Plan != source.PlanId ||
                source.Fingerprint != Fingerprint || source.DeploymentId != Prior.Anchor.DeploymentId ||
                update?.Release is not { Removed.Length: > 0 } release || update.Applied is null ||
                update.TargetGeneration != source.Generation || update.BaselineGeneration != Prior.Anchor.Generation ||
                update.Completion != Prior.Anchor.Id || update.CompletionHash != Prior.Anchor.EvidenceFingerprint ||
                Prior.PendingIds.Length != release.Added.Length)
                throw new InvalidDataException("Stale withdrawal boundary.");
            return release;
        }
    }

    internal static async Task RemoveWithdrawnMembersAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        WithdrawalBoundary boundary, CancellationToken token)
    {
        var release = boundary.Require(db, source);
        var ids = release.Removed.Select(member => member.ManagedIdentity).ToArray();
        var bindingIds = UpdateRetirementCompletion.Inputs(source).WithdrawnBindings.Select(binding => binding.Id).ToArray();
        var owner = source.DeploymentId;
        if (await db.WorkloadMaintenanceMembers.AnyAsync(row => ids.Contains(row.ManagedWorkloadId) &&
            (row.DeploymentId != owner || row.State != "Completed" && row.State != "Refused"), token))
            throw new InvalidDataException("Pending or foreign maintenance prevents withdrawal.");
        // Deferred guards require the same transaction to publish the complete
        // new roster and advance Applied. No journal or manifest is deleted.
        await db.RuntimeConfigurationPermissions.Where(row => bindingIds.Contains(row.BindingId) && row.Status == "Revoked")
            .ExecuteDeleteAsync(token);
        if (await db.RuntimeIdentityBindings.Where(row => bindingIds.Contains(row.Id) && ids.Contains(row.ManagedWorkloadId) &&
            row.Status == "Revoked").ExecuteDeleteAsync(token) != bindingIds.Length)
            throw new InvalidDataException("Incomplete runtime binding withdrawal.");
        await db.WorkloadMaintenanceMembers.Where(row => row.DeploymentId == owner && ids.Contains(row.ManagedWorkloadId))
            .ExecuteDeleteAsync(token);
        await db.ManagedObjectStates.Where(row => row.DeploymentId == owner && ids.Contains(row.ManagedWorkloadId))
            .ExecuteDeleteAsync(token);
        await db.OwnedObjects.Where(row => row.DeploymentId == owner && ids.Contains(row.ManagedWorkloadId))
            .ExecuteDeleteAsync(token);
        if (await db.ManagedWorkloads.Where(row => row.DeploymentId == owner && ids.Contains(row.Id))
            .ExecuteDeleteAsync(token) != ids.Length)
            throw new InvalidDataException("Incomplete managed membership withdrawal.");
    }

    // Only the locked final closure calls this, after fresh recipient proof.
    // Keep permission and binding receipts durable while the active rows go away.
    internal async Task<WithdrawalBoundary> RevokeWithdrawalAccessAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        string actor, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is null) throw Invalid();
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        await DurableAggregateCompletion.LockAsync(db, source.DeploymentId, token);
        var verified = await InternalGenerationAuthority.RequireStageReadAsync(db, source, token);
        var update = DurableOperationGraphCodec.Decode(verified.GraphJson).WorkloadUpdate?.Document ?? throw Invalid();
        if (update.Release is not { Removed.Length: > 0 } release ||
            !await db.ApplicationDeployments.AnyAsync(row => row.Id == source.DeploymentId &&
                row.AppliedGeneration == update.BaselineGeneration && row.DesiredGeneration == source.Generation, token)) throw Invalid();
        var checkpoints = await db.GenerationStageCheckpoints.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId &&
            row.Generation == source.Generation && row.InputFingerprint == source.Fingerprint && row.FormatVersion == 1 &&
            (row.Stage == "WorkloadsSubmitted" || row.Stage == "RolloutReady")).ToArrayAsync(token);
        if (checkpoints.Length != 2 || checkpoints.Any(row => row.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(row.EvidenceJson)))
            throw Invalid();
        var submitted = checkpoints.Single(row => row.Stage == "WorkloadsSubmitted");
        var ready = JsonSerializer.Deserialize(checkpoints.Single(row => row.Stage == "RolloutReady").EvidenceJson,
            RolloutMetadata.Default.ReadyProof);
        if (ready is not { Format: 1, Stage: "RolloutReady" } || ready.Submitted != submitted.Id ||
            ready.Deployment != source.DeploymentId || ready.Generation != source.Generation || ready.InputFingerprint != source.Fingerprint)
            throw Invalid();
        var origins = await ReadDeletionOriginsAsync(db, source, release, await SubmittedIntentsAsync(db, source, token), token);
        var accepted = await UpdateRetirementCompletion.WithdrawalOriginsAsync(db, source, submitted.Id, token);
        if (origins is null || !origins.SequenceEqual(accepted)) throw Invalid();

        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == source.DeploymentId, token);
        var applied = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token) ?? throw Invalid();
        if (applied.Roster is null || applied.Completion?.Id != update.Completion || applied.Source.PlanId != update.Plan ||
            applied.Source.Fingerprint != update.Fingerprint) throw Invalid();
        var boundary = new WithdrawalBoundary(db.Database.CurrentTransaction.TransactionId, verified.PlanId, verified.Fingerprint, applied.Roster);
        _ = boundary.Require(db, verified);
        var probes = new List<RemovalProbe>();
        var subjects = release.Removed.Select(item => new ProviderInput.Workload(
            ManifestLocalId.Create(item.Component), ManifestLocalId.Create(item.Workload))).ToArray();
        await ReadRemovalFactsAsync(db, applied, subjects, handlers, typedCodecs, token, probes);
        var byIdentity = probes.ToDictionary(item => item.Context.ManagedIdentity);
        foreach (var member in release.Removed)
        {
            if (!byIdentity.TryGetValue(member.ManagedIdentity, out var probe) || !probe.Facts.SequenceEqual(member.Facts) ||
                member.Maintenance != probe.Maintenance) throw Invalid();
            probe.Adapter.ValidateRemovalObservation(probe.Context.ConfirmedFact!, member.Observation);
        }
        var removed = release.Removed.Select(member => member.ManagedIdentity).ToArray();
        var frozen = update.RetainedBindings.Where(binding => removed.Contains(binding.ManagedIdentity)).ToDictionary(binding => binding.Id);
        var rows = await db.RuntimeIdentityBindings.Where(row => removed.Contains(row.ManagedWorkloadId)).Take(513).ToArrayAsync(token);
        if (rows.Length != frozen.Count || rows.Any(row => !frozen.TryGetValue(row.Id, out var saved) ||
            saved.Token != row.ConcurrencyToken || saved.ManagedIdentity != row.ManagedWorkloadId ||
            saved.Contract != row.Contract || saved.Format != row.Format || saved.Payload != row.ValidationPayload ||
            InternalRuntimePublication.BindingState(row).Status != "Prepared")) throw Invalid();
        var bindings = frozen.Keys.ToArray();
        var obsolete = update.ObsoletePublications.Where(item => frozen.ContainsKey(item.Binding)).ToArray();
        var active = await db.RuntimeConfigurationPermissions.AsNoTracking().Where(row => bindings.Contains(row.BindingId) &&
            row.Status == "Published").Select(row => row.Id).Take(513).ToArrayAsync(token);
        if (!active.ToHashSet().SetEquals(obsolete.Select(item => item.Permission))) throw Invalid();
        var withdrawals = new List<RevokeTarget>();
        await RequireObsoleteProgressAsync(db, source, obsolete, null, token, withdrawals);
        foreach (var target in withdrawals)
        {
            if (target.Retired) throw Invalid();
            await RetirePermissionAsync(db, source, target, actor, token);
        }
        foreach (var row in rows)
        {
            var key = UpdateRetirementCompletion.BindingKey(source, row.Id);
            var request = new RuntimePublicationRequest(key, RuntimePublicationOperation.RevokeBinding,
                row.Id, null, row.ConcurrencyToken, actor);
            row.Status = "Revoked";
            row.RevokedAt = Now();
            row.RevokedBy = actor;
            row.ConcurrencyToken = Guid.CreateVersion7();
            var receipt = new RuntimePublicationReceipt(Guid.CreateVersion7(), request, RuntimePublicationOutcome.Revoked,
                row.RevokedAt.Value, null, null, InternalRuntimePublication.BindingState(row));
            UpdateRetirementCompletion.RequireBindingReceipt(source, frozen[row.Id], receipt);
            db.RuntimePublicationReceipts.Add(new()
            {
                Id = receipt.Id,
                RequestKey = key,
                BindingId = row.Id,
                Payload = RuntimePublicationCodec.Encode(receipt)
            });
        }
        await db.SaveChangesAsync(token);
        return boundary;

        static InvalidDataException Invalid() => new("Current withdrawal access proof required.");
    }

    private async Task RetirePermissionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        RevokeTarget target, string actor, CancellationToken token)
    {
        // The deployment lock also serializes publication and binding changes.
        // Consume only this transaction's validated member, including on replay.
        var (obsolete, permission, binding, retired) = target;
        var bindingState = InternalRuntimePublication.BindingState(binding);
        if (bindingState.Status != "Prepared") throw new InvalidDataException("Frozen obsolete permission mismatch.");
        // Current/other active accepted preparations are checked under the same aggregate lock as preparation acceptance.
        var references = await (from r in db.WorkloadConfigurationRecipients.AsNoTracking()
                                join owner in db.ApplicationDeployments.AsNoTracking() on r.DeploymentId equals owner.Id
                                where r.RevisionId == obsolete.Revision && r.Generation <= owner.DesiredGeneration &&
                                    (r.Generation > (owner.AppliedGeneration ?? 0) || r.DeploymentId != source.DeploymentId && r.Generation == owner.AppliedGeneration)
                                select r).Take(513).ToArrayAsync(token);
        if (references.Length > 512) throw new InvalidDataException("Obsolete publication has an active live reference.");
        foreach (var reference in references)
        {
            if (reference.DeploymentId != source.DeploymentId) throw new InvalidDataException("Obsolete publication has an active live reference.");
            // An incomplete ancestor remains history, but its exact accepted handoff is
            // no longer a current preparation. Current/foreign/unlinked references still block.
            await InternalGenerationAuthority.RequireSupersededPreparationAsync(db, source, reference, token);
        }
        if (retired) return;
        if (permission.Status != "Published" || permission.ConcurrencyToken != obsolete.PermissionToken)
            throw new InvalidDataException("Current obsolete permission no longer matches inventory.");
        var key = UpdateRetirementCompletion.Key(source, obsolete.Permission);
        db.RuntimeConfigurationPermissions.Attach(permission);
        var before = InternalRuntimePublication.PermissionState(permission);
        permission.Status = "Revoked"; permission.ConcurrencyToken = Guid.CreateVersion7(); permission.ChangedAt = Now(); permission.ChangedBy = actor; permission.LastRequest = key;
        var intent = new RuntimePublicationRequest(key, RuntimePublicationOperation.RevokePermission, obsolete.Binding, obsolete.Revision, obsolete.PermissionToken, actor);
        var receipt = new RuntimePublicationReceipt(Guid.CreateVersion7(), intent, RuntimePublicationOutcome.Revoked, permission.ChangedAt, before,
            InternalRuntimePublication.PermissionState(permission), bindingState);
        db.RuntimePublicationReceipts.Add(new() { Id = receipt.Id, RequestKey = key, BindingId = obsolete.Binding, RevisionId = obsolete.Revision, Payload = RuntimePublicationCodec.Encode(receipt) });
    }
}
