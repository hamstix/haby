using System.Data;
using Haby.Application;
using Microsoft.EntityFrameworkCore;
using Haby.Domain;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    // Called only inside the serialized Submit invocation. Recovery never advances
    // another role. A later fresh pass has its own readiness and admission fences.
    internal async Task<WorkloadSubmissionStep> WithdrawAsync(WorkloadSubmitInvocation submission, string actor,
        bool recoverOnly, CancellationToken token)
    {
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        if (submission.Graph.WorkloadUpdate?.Document.Release is not { Removed.Length: > 0 } release) throw Invalid();
        var remaining = release.Deletions().Count();
        var budget = new WithdrawalBudget(clock);
        while (true)
        {
            token.ThrowIfCancellationRequested();
            PendingDeletion pending;
            RolloutOrigin[] observed = [];
            WithdrawalTarget[] targets = [];
            await using (var db = await contexts.CreateDbContextAsync(token))
            await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token))
            {
                var source = await submission.RequireSourceAsync(db, token);
                await WorkloadSubmitInvocation.RequireReleaseExecutionAsync(db, source, submission.Graph, token);
                var next = await ReadPendingDeletionAsync(db, source, token);
                if (next is null)
                {
                    if (recoverOnly) return new();
                    if (!await submission.HasCurrentAuthorityAsync(db, typedCodecs, token) ||
                        (await InspectSubmittedAsync(db, source, true, token, submission: submission, authorizeRetained: true)).Checkpoint is not { } checkpoint)
                        throw Invalid();
                    await SaveWithdrawalCheckpointAsync(db, source, checkpoint, token);
                    await tx.CommitAsync(CancellationToken.None);
                    return new();
                }
                if (remaining-- <= 0) throw Invalid();
                pending = next;
                if (pending.Tip is null)
                {
                    if (recoverOnly) return new();
                    if (!await submission.HasCurrentAuthorityAsync(db, typedCodecs, token)) throw Invalid();
                    (observed, targets) = await CaptureWithdrawalCohortAsync(db, submission, null, token);
                }
            }

            var subject = Logical(pending.Context.Deletion!.Step.Subject);
            if (pending.Tip is { } marked)
            {
                var loaded = new Loaded(pending.Intent!, marked, pending.Context, pending.Handler);
                var result = await pending.Handler.ObserveAsync(pending.Context, pending.Payload, token);
                if (marked.State == nameof(DurableOperationState.Dispatching) && result.Outcome != InternalActionOutcome.Confirmed)
                    return new("dispatch-pending", subject, true);
                var recovered = await ConfirmSubmitActionAsync(submission, loaded, result, token, observationActor: actor);
                if (recovered.Outcome != InternalActionOutcome.Confirmed) return new(recovered.Code, subject, true);
                if (recoverOnly) return new();
                continue;
            }

            if (!await budget.ReadyAsync(targets, token)) return new("release-readiness-pending", subject);
            Loaded dispatched;
            await using (var db = await contexts.CreateDbContextAsync(token))
            await using (var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token))
            {
                await DurableAggregateCompletion.LockAsync(db, submission.Source.DeploymentId, token);
                var source = await submission.RequireSourceAsync(db, token);
                var current = await ReadPendingDeletionAsync(db, source, token, pending.Context.Marker) ?? throw Invalid();
                RequireSameWithdrawal(pending, current);
                var rebound = await CaptureWithdrawalCohortAsync(db, submission, observed, token);
                if (!budget.Active(targets) || !budget.Active(rebound.Targets)) return new("release-readiness-pending", subject);
                var (intent, operation) = PrepareDeletionJournal(current, source, submission.ResourceProof, Now(), actor);
                db.DurableOperations.Add(operation);
                db.ActionIntents.Add(intent);
                await db.SaveChangesAsync(token);
                var attempt = await DurableOperationTransitions.AdmitSubmitActionAsync(db, current.Context.Key,
                    submission, Now(), actor, typedCodecs, token) ?? throw Invalid();
                if (!budget.Active(targets) || !budget.Active(rebound.Targets)) return new("release-readiness-pending", subject);
                dispatched = new(intent, attempt, current.Context, current.Handler);
                fault?.Invoke(InternalActionFault.BeforeMarkerCommit);
                token.ThrowIfCancellationRequested();
                await tx.CommitAsync(CancellationToken.None);
            }
            fault?.Invoke(InternalActionFault.AfterMarkerCommit);
            var outcome = await dispatched.Handler.ExecuteAsync(dispatched.Context, dispatched.Intent.Payload, token);
            fault?.Invoke(InternalActionFault.AfterExternalResult);
            var confirmed = await ConfirmSubmitActionAsync(submission, dispatched, outcome, token);
            if (confirmed.Outcome != InternalActionOutcome.Confirmed) return new(confirmed.Code, subject, true);
        }

        static InvalidDataException Invalid() => new("Current release withdrawal refused.");
    }

    // CheckpointAsync stages an insert, whereas execution release is an immediate
    // update. Commit neither until both are visible in this transaction.
    internal static async Task SaveWithdrawalCheckpointAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        Guid checkpoint, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidDataException("A submission transaction is required.");
        await db.SaveChangesAsync(token);
        if (!await db.GenerationStageCheckpoints.AsNoTracking().AnyAsync(row => row.Id == checkpoint &&
            row.DeploymentId == source.DeploymentId && row.Generation == source.Generation && row.Stage == "WorkloadsSubmitted" &&
            row.InputFingerprint == source.Fingerprint && db.DeploymentExecutions.Any(execution =>
                execution.DeploymentId == row.DeploymentId && execution.Generation == row.Generation && execution.ReleasedAt != null), token))
            throw new InvalidDataException("Submitted release checkpoint or execution release unavailable.");
        token.ThrowIfCancellationRequested();
    }

    internal static void RequireSameWithdrawal(PendingDeletion captured, PendingDeletion current)
    {
        var before = captured.Context;
        var after = current.Context;
        if (!ReferenceEquals(current.Handler, captured.Handler) || current.Payload != captured.Payload ||
            before.Key != after.Key || before.Marker != after.Marker || before.ManagedIdentity != after.ManagedIdentity ||
            before.ActionMember != after.ActionMember || before.Subject != after.Subject ||
            before.InstallationId == Guid.Empty || before.InstallationId != after.InstallationId ||
            before.ApplicationVersion != after.ApplicationVersion || before.Placement != after.Placement ||
            ExactProviderResolutionSetCodec.Encode(before.Inputs.Providers) != ExactProviderResolutionSetCodec.Encode(after.Inputs.Providers) ||
            before.Configuration with { SecretReferences = after.Configuration.SecretReferences } != after.Configuration ||
            !before.Configuration.SecretReferences.SequenceEqual(after.Configuration.SecretReferences) ||
            before.Deletion is not { } previous || after.Deletion is not { } next ||
            !previous.Predecessors.SequenceEqual(next.Predecessors) || previous.Original.Key != next.Original.Key ||
            previous.Original.Marker != next.Original.Marker || (captured.Tip is null) != (current.Tip is null) ||
            current.Tip?.CurrentAttemptId != captured.Tip?.CurrentAttemptId ||
            current.Tip?.DispatchedAt != captured.Tip?.DispatchedAt ||
            captured.Tip is null && (captured.Intent is not null || current.Intent is not null) ||
            captured.Tip is not null && (captured.Intent is null || current.Intent is null ||
                !SameConfirmationIntent(captured.Intent, current.Intent) ||
                captured.Tip.State == nameof(DurableOperationState.NeedsAttention) && current.Tip!.State != captured.Tip.State))
            throw new InvalidDataException("Release withdrawal changed during observation.");
    }

    internal sealed record WithdrawalTarget(IInternalReadinessHandler Handler, InternalActionContext Context, string Intent,
        string Receipt, bool Held, DateTimeOffset Deadline, bool Expired);

    internal sealed class WithdrawalBudget(TimeProvider time)
    {
        private readonly DependencyReads reads = new(new RecipientObservationOptions().MaximumCalls);

        internal bool Active(WithdrawalTarget[] targets) =>
            targets.All(item => !RolloutDeadlines.Expired(time.GetUtcNow(), item.Deadline, item.Expired));

        internal async Task<bool> ReadyAsync(WithdrawalTarget[] targets, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (!Active(targets)) return false;
            foreach (var target in targets)
            {
                token.ThrowIfCancellationRequested();
                if (time.GetUtcNow() >= target.Deadline) return false;
                RolloutObservation sample;
                try
                {
                    sample = await target.Handler.ReadinessAsync(target.Context, target.Intent, target.Receipt, reads, token);
                }
                catch (RolloutBatchExhaustedException) { return false; }
                token.ThrowIfCancellationRequested();
                if (!target.Handler.ValidateObservation(target.Intent, target.Receipt, sample))
                    throw new InvalidDataException("Release readiness evidence unavailable.");
                if (sample.Temporary || sample.Outcome != (target.Held ? RolloutOutcome.Suspended : RolloutOutcome.Ready)) return false;
            }
            return Active(targets);
        }
    }

    private async Task<(RolloutOrigin[] Origins, WithdrawalTarget[] Targets)> CaptureWithdrawalCohortAsync(
        ManifestCatalogDbContext db, WorkloadSubmitInvocation submission, RolloutOrigin[]? observed, CancellationToken token)
    {
        var source = await submission.RequireSourceAsync(db, token);
        var update = submission.Graph.WorkloadUpdate?.Document ?? throw new InvalidDataException("Release transition required.");
        var set = await InspectSubmittedAsync(db, source, false, token, submission: submission);
        var origins = set.Members.Select(row => row.Origin).ToArray();
        RequireWithdrawalCohort(update, origins, observed);
        if (!await CompanionsConfirmedAsync(db, source, token, submission))
            throw new InvalidDataException("Release companion confirmations unavailable.");
        var targets = new List<WithdrawalTarget>();
        foreach (var member in set.Members)
        {
            var loaded = member.Loaded;
            if (loaded.Handler is not IInternalReadinessHandler handler) throw new InvalidDataException("Release readiness handler unavailable.");
            // These are already-confirmed writes. Verify the resulting projection, not the
            // pre-write object used by admission, before observing current readiness.
            await RequireWithdrawalProjectionAsync(db, loaded, member.Receipt, token);
            await RequireCurrentRuntimeAsync(db, loaded.Context, token, observation: true);
            targets.Add(new(handler, loaded.Context, loaded.Intent.Payload, member.Receipt,
                loaded.Context.Update?.Maintenance?.StopReference is not null, member.Attempt.Deadline, member.Expired));
        }
        return (origins, targets.ToArray());
    }

    private static async Task RequireWithdrawalProjectionAsync(ManifestCatalogDbContext db, Loaded loaded,
        string receipt, CancellationToken token)
    {
        var intent = loaded.Intent;
        var value = loaded.Handler.ObjectConfirmation(loaded.Context, intent.Payload, receipt);
        if (value is null || intent.ManagedIdentity != loaded.Context.ManagedIdentity) throw Invalid();
        var state = await db.ManagedObjectStates.AsNoTracking().SingleOrDefaultAsync(row =>
            row.ManagedWorkloadId == intent.ManagedIdentity && row.Role == value.Role, token);
        if (loaded.Handler.UpdatesObject)
        {
            var prior = loaded.Context.Update?.Original.Key ?? throw Invalid();
            if (state is null || state.DeploymentId != intent.DeploymentId || state.Generation != intent.Generation ||
                state.OperationId != intent.OperationId || state.OriginGeneration != prior.Generation.Value ||
                state.OriginOperation != prior.OperationId.Value || state.Contract != value.Contract ||
                state.Format != value.Format || state.Payload != value.Payload) throw Invalid();
        }
        else if (state is not null || !await db.OwnedObjects.AsNoTracking().AnyAsync(row =>
            row.ManagedWorkloadId == intent.ManagedIdentity && row.Role == value.Role && row.DeploymentId == intent.DeploymentId &&
            row.Generation == intent.Generation && row.OperationId == intent.OperationId && row.Contract == value.Contract &&
            row.Format == value.Format && row.Payload == value.Payload, token)) throw Invalid();

        static InvalidDataException Invalid() => new("Release target confirmation differs from current ownership.");
    }

    // New controllers must be confirmed before withdrawal. The final WorkloadsSubmitted
    // checkpoint cannot serve as this prerequisite because it also covers the deletions.
    internal static void RequireWithdrawalCohort(WorkloadUpdateDocument update, RolloutOrigin[] current, RolloutOrigin[]? observed)
    {
        if (update.Release is not { Removed.Length: > 0 } release ||
            observed is not null && !current.SequenceEqual(observed)) throw Invalid();
        var prior = update.Members.Select(row => row.ManagedIdentity).Concat(release.Removed.Select(row => row.ManagedIdentity)).ToHashSet();
        var managed = new HashSet<Guid>();
        var attempts = new HashSet<Guid>();
        var expected = InitialRetirementCompletion.CompletionMembers(update)
            .Select(row => new ProviderInput.Workload(ManifestLocalId.Create(row.Component), ManifestLocalId.Create(row.Workload)))
            .OrderBy(Logical, StringComparer.Ordinal).ToArray();
        if (current.Length != expected.Length) throw Invalid();
        var shared = update.Members.ToDictionary(row => (row.Component, row.Workload));
        for (var index = 0; index < current.Length; index++)
        {
            var subject = expected[index];
            var receipt = current[index];
            if (receipt.Subject != Logical(subject) || receipt.Operation != "effect-" + DeploymentRequest(subject) ||
                receipt.Managed == Guid.Empty || !managed.Add(receipt.Managed) || receipt.DispatchAttempt == Guid.Empty ||
                !attempts.Add(receipt.DispatchAttempt) || receipt.Confirmation == Guid.Empty ||
                !InitialRetirementInventory.Hash(receipt.ReceiptHash) || string.IsNullOrWhiteSpace(receipt.ReceiptContract)) throw Invalid();
            if (shared.TryGetValue((subject.Component.Value, subject.Id.Value), out var member))
            {
                if (member.ManagedIdentity != receipt.Managed) throw Invalid();
            }
            else if (prior.Contains(receipt.Managed) || release.Addition(subject) is null) throw Invalid();
        }

        static InvalidDataException Invalid() => new("Current release target confirmations differ.");
    }
}
