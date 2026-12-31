using System.Data;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    internal Task<(WorkloadSubmitInvocation? Invocation, ResourceReuseValidationStatus Status)> CaptureSubmitAsync(
        DurablePlanCommit accepted, CancellationToken token) => WorkloadSubmitInvocation.CaptureAsync(contexts, accepted,
            resourceAdmission, resourceOutputs.ToArray(), typedCodecs, (reuseVerifiers ?? []).ToArray(), handlers, token);

    internal async ValueTask<InternalActionResult> SubmitActionAsync(WorkloadSubmitInvocation submission, ProviderInput.Workload subject,
        string action, string request, string actor, CancellationToken token, PublicationFailureTiming? identityTiming = null,
        PublicationFailureTiming? deploymentTiming = null, string actionMember = "")
    {
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        _ = OperationId.Create(request);
        var key = new DurableOperationKey(submission.Accepted.DeploymentId, submission.Accepted.Generation, OperationId.Create("effect-" + request));
        Loaded dispatched;
        await using (var db = await contexts.CreateDbContextAsync(token))
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token))
        {
            await DurableAggregateCompletion.LockAsync(db, submission.Source.DeploymentId, token);
            var source = await submission.RequireSourceAsync(db, token);
            await WorkloadSubmitInvocation.RequireReleaseExecutionAsync(db, source, submission.Graph, token);
            var prepared = await ReadOrPrepareIntentAsync(db, source, submission.ResourceProof, key, subject, action, request, actor, token, submission, actionMember);
            if (prepared.Operation is null)
            {
                // Only an existing intent can enter this branch. Marked and unresolved
                // attempts are handled by the separate observation recovery path.
                var existing = prepared.Intent;
                var state = await ReadActionStateAsync(db, key, token);
                if (state.State is not (nameof(DurableOperationState.Succeeded) or nameof(DurableOperationState.Pending) or nameof(DurableOperationState.Preparing)) ||
                    state.State != nameof(DurableOperationState.Succeeded) && state.DispatchedAt is not null)
                    return new(InternalActionOutcome.Refused, "requires-observation");
                dispatched = await LoadSubmitIntentAsync(db, submission, source, key, existing, state, token);
                if (state.State == nameof(DurableOperationState.Succeeded))
                {
                    var terminal = await TerminalAsync(db, dispatched, token);
                    if (submission.Confirmed(key) is null) submission.Remember(dispatched, terminal.Receipt!);
                    deploymentTiming?.CompleteDeployment();
                    return terminal;
                }
                if (dispatched.Context.CompanionUpdate is not null) await RequireCurrentCompanionOriginAsync(db, source, dispatched.Context, token);
                await RequireCurrentRuntimeAsync(db, dispatched.Context, token);
            }
            else
            {
                dispatched = new(prepared.Intent, prepared.Operation, prepared.Context!, prepared.Handler!);
                await db.SaveChangesAsync(token);
            }
            dispatched = await WithServiceScopeAsync(db, dispatched, token, source);
            var attempt = await DurableOperationTransitions.AdmitSubmitActionAsync(db, key, submission, Now(), actor, typedCodecs, token)
                ?? throw new InvalidDataException("Workload Submit dispatch admission refused.");
            dispatched = dispatched with { Operation = attempt };
            fault?.Invoke(InternalActionFault.BeforeMarkerCommit);
            token.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None);
        }

        deploymentTiming?.CompleteDeployment();
        fault?.Invoke(InternalActionFault.AfterMarkerCommit);
        deploymentTiming?.EnterDeployment(SubmissionDeploymentBoundary.Handler);
        InternalActionResult result;
        using (identityTiming?.Measure(SubmissionPrefixTimingStage.IdentityProvider))
            result = await dispatched.Handler.ExecuteAsync(dispatched.Context, dispatched.Intent.Payload, token);
        deploymentTiming?.CompleteDeployment();
        fault?.Invoke(InternalActionFault.AfterExternalResult);
        deploymentTiming?.EnterDeployment(SubmissionDeploymentBoundary.Confirmation);
        var confirmation = await ConfirmSubmitActionAsync(submission, dispatched, result, token);
        deploymentTiming?.CompleteDeployment();
        return confirmation;
    }

    internal async ValueTask<InternalActionResult> ObserveSubmitActionAsync(WorkloadSubmitInvocation submission, DurableOperationKey key,
        string actor, CancellationToken token)
    {
        Loaded loaded;
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var source = await submission.RequireSourceAsync(db, token);
            var intent = await db.ActionIntents.AsNoTracking().SingleAsync(row => row.DeploymentId == source.DeploymentId &&
                row.Generation == key.Generation.Value && row.OperationId == key.OperationId.Value, token);
            var state = await ReadActionStateAsync(db, key, token);
            loaded = await LoadSubmitIntentAsync(db, submission, source, key, intent, state, token);
            if (state.State == nameof(DurableOperationState.Succeeded)) return await TerminalAsync(db, loaded, token);
            if (state.State is not (nameof(DurableOperationState.Dispatching) or nameof(DurableOperationState.NeedsAttention)))
                return new(InternalActionOutcome.NotConfirmed, "not-dispatched");
            if (!loaded.Handler.ObservationRecovery) return new(InternalActionOutcome.NotConfirmed, "manual-recovery-required");
            loaded = await WithServiceScopeAsync(db, loaded, token, source);
        }
        var result = await loaded.Handler.ObserveAsync(loaded.Context, loaded.Intent.Payload, token);
        if (loaded.Operation.State == nameof(DurableOperationState.Dispatching) && result.Outcome != InternalActionOutcome.Confirmed)
            return new(InternalActionOutcome.NotConfirmed, "dispatch-pending");
        return await ConfirmSubmitActionAsync(submission, loaded, result, token, observationActor: actor);
    }

    private sealed record SubmitDependencySource(DurablePlanningInputs Inputs, DurableOperationGraph Graph, Guid Checkpoint);

    private async Task<SubmitDependencySource> ReadSubmitDependencySourceAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, DurableOperationGraph graph, CancellationToken token)
    {
        var commit = await db.DeploymentPlanCommits.AsNoTracking().SingleAsync(row => row.PlanId == source.PlanId, token);
        var accepted = new DurablePlanCommit(DeploymentPlanId.Parse(source.PlanId.ToString()),
            ApplicationDeploymentId.Parse(source.DeploymentId.ToString()), DeploymentGeneration.Create(source.Generation),
            commit.CommittedAt, commit.ActorId);
        var exact = await InternalGenerationAuthority.RequireStageReadAsync(db, accepted, token);
        if (exact.GraphJson != source.GraphJson || exact.Fingerprint != source.Fingerprint || exact.PlanId != source.PlanId)
            throw new InvalidDataException("Retained Workload Submit dependency source changed.");
        var proof = await DurableAggregateCompletion.ReadAsync(db, exact, token, true, true)
            ?? throw new InvalidDataException("Retained Workload Submit resource proof unavailable.");
        var metadata = await DurableAggregateCompletion.InspectMetadataAsync(db, source.DeploymentId, source.Generation,
            resourceOutputs, typedCodecs, token, resourceAdmission, internalResourceStage: true, completedRead: true);
        if (metadata is null || !await DurableAggregateCompletion.CheckCredentialMetadataAsync(db, metadata, token))
            throw new InvalidDataException("Retained Workload Submit resource metadata unavailable.");
        return new(source.Inputs(), graph, proof.Id);
    }

    private async Task<IReadOnlyDictionary<string, string>> SubmitDependencyReceiptsAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, WorkloadSubmitInvocation submission, ProviderInput.Workload subject, string role,
        CancellationToken token, SubmitDependencySource? dependencySource)
    {
        var graph = dependencySource?.Graph ?? submission.Graph;
        var addition = ReleaseDependencies.For(graph.WorkloadUpdate?.Document.Release, subject);
        var roster = addition?.Local ?? graph.Acquisitions.WorkloadDependencies ?? throw new InvalidDataException("Adoption roster missing.");
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var member in addition?.Cohort ?? roster.Members)
        {
            var owner = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
            foreach (var dependency in member.Objects.Where(item => item.Action == AdoptionObjectAction.Adopt && WorkloadAdoptionAction.IsDependency(item.Role)))
            {
                var receipt = await ReadSubmitDependencyAsync(db, source, submission, owner, dependency.Role, null, token, dependencySource);
                if (owner == subject) receipts.Add(dependency.Role, receipt);
            }
        }
        var selected = roster.RequireMember(subject).Member;
        // Rehydrate each sibling with the already verified Adopt tier only. Never
        // recursively traverse earlier Create siblings while validating a receipt.
        var adopted = new Dictionary<string, string>(receipts, StringComparer.Ordinal);
        foreach (var dependency in WorkloadAdoptionAction.CreatedDependencies(selected, role))
        {
            var receipt = await ReadSubmitDependencyAsync(db, source, submission, subject, dependency.Role, adopted, token, dependencySource);
            receipts.Add(dependency.Role, receipt);
        }
        if (role == "target" && WorkloadAdoptionAction.Replaces(selected))
        {
            var removed = await ReadSubmitDependencyAsync(db, source, submission, subject, WorkloadAdoptionAction.Delete,
                new Dictionary<string, string>(receipts), token, dependencySource);
            receipts.Add(WorkloadAdoptionAction.Delete, removed);
        }
        return receipts;
    }

    private async Task<string> ReadSubmitDependencyAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        WorkloadSubmitInvocation submission, ProviderInput.Workload subject, string role, IReadOnlyDictionary<string, string>? dependencies,
        CancellationToken token, SubmitDependencySource? dependencySource)
    {
        var handler = await AdoptionSubmissionActionAsync(db, source, subject, role, token, dependencySource?.Inputs ?? submission.Inputs);
        var member = WorkloadAdoptionAction.Member(role);
        var choices = await db.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId &&
            row.Generation == source.Generation && row.SubjectKind == "Workload" && row.Component == subject.Component.Value &&
            row.LocalId == subject.Id.Value && row.ActionContract == handler.Contract.Action && row.ActionMember == member).Take(2).ToArrayAsync(token);
        if (choices is not [var intent]) throw new InvalidDataException("Exact Workload Submit dependency unavailable.");
        var key = new DurableOperationKey(submission.Accepted.DeploymentId, DeploymentGeneration.Create(source.Generation), OperationId.Create(intent.OperationId));
        var state = await ReadActionStateAsync(db, key, token);
        if (state.State != nameof(DurableOperationState.Succeeded) || state.CurrentAttemptId is null)
            throw new InvalidDataException("Workload Submit dependency has not confirmed.");
        if (submission.Confirmed(key) is { } known)
        {
            var action = known.Action;
            if (!SameConfirmationIntent(intent, action.Intent) || state.CurrentAttemptId != action.Operation.CurrentAttemptId ||
                state.AttemptNumber != action.Operation.AttemptNumber || state.DispatchedAt != action.Operation.DispatchedAt ||
                state.FinalizedAt != action.Operation.FinalizedAt)
                throw new InvalidDataException("Workload Submit dependency changed.");
            return known.Receipt;
        }
        RequireActionIntent(intent, source, dependencySource?.Checkpoint ?? submission.ResourceProof.Id);
        // Earlier tiers have been verified already. The exact dependency's context
        // is assembled from those receipts, never by loading its predecessors again.
        var exact = await ContextAsync(db, source, key, subject, intent.ActionContract, intent.Marker, intent.ManagedIdentity, token,
            completedRead: dependencySource is not null, joinFrozen: true, submission: submission,
            verifiedDependencies: dependencies ?? new Dictionary<string, string>(StringComparer.Ordinal), dependencySource: dependencySource, actionMember: intent.ActionMember);
        if (!ReferenceEquals(exact.Handler, handler) ||
            (await ManagedAsync(db, source, subject, exact.Context, handler, false, token)).Id != intent.ManagedIdentity)
            throw new InvalidDataException("Workload Submit dependency ownership mismatch.");
        if (dependencySource is not null)
        {
            if (handler.RequiresPreparedConfiguration && exact.Configuration is null)
                await (configurationPreparation ?? throw new InvalidDataException("Configuration authority required.")).RequireCompleteAsync(db, source, token, true);
        }
        RequireActionContract(intent, exact.Context, handler);
        var loaded = new Loaded(intent, state, exact.Context, handler);
        var result = await TerminalAsync(db, loaded, token);
        submission.Remember(loaded, result.Receipt!);
        return result.Receipt!;
    }

    private async Task<Loaded> LoadSubmitIntentAsync(ManifestCatalogDbContext db, WorkloadSubmitInvocation submission,
        DeploymentGenerationRow source, DurableOperationKey key, DurableActionIntentRow intent, DurableOperationRow state, CancellationToken token)
    {
        RequireActionIntent(intent, source, submission.ResourceProof.Id);
        var exact = await ContextAsync(db, source, key, Subject(intent), intent.ActionContract, intent.Marker, intent.ManagedIdentity,
            token, joinFrozen: true, submission: submission, actionMember: intent.ActionMember);
        if (exact.Context.Subject is not ProviderInput.Workload workload)
            throw new InvalidDataException("Workload Submit intent requires a Workload.");
        var stable = await ManagedAsync(db, source, workload, exact.Context, exact.Handler, false, token);
        if (stable.Id != intent.ManagedIdentity)
            throw new InvalidDataException("Workload Submit intent lost its exact managed identity.");
        if (submission.Graph.WorkloadUpdate?.Document.Release?.Addition(workload) is { } addition)
        {
            var frozen = submission.Inputs.Providers.Entries[workload].Placement ?? throw new InvalidDataException("Addition placement unavailable.");
            RequireAdditionAdmission(source, submission.ResourceProof.Id, addition, workload,
                InternalPlacementInput.Decode(frozen).Id, stable, intent, state);
        }
        RequireActionContract(intent, exact.Context, exact.Handler);
        return new(intent, state, exact.Context, exact.Handler);
    }

    private async Task<Loaded?> ReadSubmitTargetAsync(ManifestCatalogDbContext db, WorkloadSubmitInvocation submission,
        DeploymentGenerationRow source, DurableOperationKey key, DurableActionIntentRow intent, Loaded? provisional, CancellationToken token)
    {
        var state = await ReadActionStateAsync(db, key, token);
        if (state.State != nameof(DurableOperationState.Succeeded)) return null;
        var known = provisional?.Context.Key == key ? provisional : submission.Confirmed(key)?.Action;
        if (known is not null)
        {
            if (!SameConfirmationIntent(intent, known.Intent) || state.CurrentAttemptId != known.Operation.CurrentAttemptId ||
                state.AttemptNumber != known.Operation.AttemptNumber || state.DispatchedAt != known.Operation.DispatchedAt ||
                state.FinalizedAt != known.Operation.FinalizedAt)
                throw new InvalidDataException("Confirmed Workload Submit target changed.");
            return known with { Intent = intent, Operation = state };
        }
        var loaded = await LoadSubmitIntentAsync(db, submission, source, key, intent, state, token);
        return loaded.Handler is IInternalReadinessHandler ? loaded : throw new InvalidDataException("Workload Submit target handler differs.");
    }

    private async Task<Loaded> RebindSubmitConfirmationAsync(ManifestCatalogDbContext db, WorkloadSubmitInvocation submission,
        Loaded dispatched, CancellationToken token)
    {
        var source = await submission.RequireSourceAsync(db, token);
        var intent = dispatched.Intent;
        var captured = dispatched.Context;
        if (dispatched.Handler is IInternalDeletionHandler deletion)
        {
            var pending = await ReadPendingDeletionAsync(db, source, token) ??
                throw new InvalidDataException("Release deletion no longer pending.");
            RequireSameWithdrawal(new(captured, deletion, intent.Payload, dispatched.Operation, intent), pending);
            return dispatched with { Context = pending.Context };
        }
        var (current, handler) = await ReadActionContextPinsAsync(db, source, captured.Key, Subject(intent), intent.ActionContract,
            intent.Marker, intent.ManagedIdentity, submission.Inputs, submission.Graph, token, joinFrozen: true, requireInstallation: true, actionMember: intent.ActionMember);
        if (captured.ActionMember != intent.ActionMember || !WorkloadCompanionUpdate.Same(current.CompanionUpdate, captured.CompanionUpdate) || !ReferenceEquals(handler, dispatched.Handler) || current.Subject is not ProviderInput.Workload workload ||
            current.Configuration.PayloadJson != captured.Configuration.PayloadJson || current.ApplicationVersion != captured.ApplicationVersion ||
            current.Placement != captured.Placement || handler.RequiresInstallationIdentity && current.InstallationId != captured.InstallationId ||
            (await ManagedAsync(db, source, workload, captured, handler, false, token)).Id != intent.ManagedIdentity)
            throw new InvalidDataException("Workload Submit confirmation authority changed.");
        if (handler.RequiresPreparedConfiguration)
            await RequireConfigurationAsync(db, source, token);
        return dispatched with
        {
            Context = captured with { Configuration = current.Configuration, Placement = current.Placement }
        };
    }

    private async Task<InternalActionResult> ConfirmSubmitActionAsync(WorkloadSubmitInvocation submission, Loaded dispatched,
        InternalActionResult result, CancellationToken token, string? observationActor = null)
    {
        var key = dispatched.Context.Key;
        var observation = observationActor is not null;
        var confirmedResult = result.Outcome == InternalActionOutcome.Confirmed;
        if (observation && result.Outcome is not (InternalActionOutcome.Confirmed or InternalActionOutcome.Unavailable or InternalActionOutcome.NotConfirmed or InternalActionOutcome.Refused))
            throw new InvalidDataException("Invalid Workload observation outcome.");
        if (result.Code.Length is 0 or > 128 || result.Code.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
            throw new InvalidDataException("Invalid bounded action outcome.");
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await DurableAggregateCompletion.LockAsync(db, submission.Source.DeploymentId, token);
        await WorkloadSubmitInvocation.RequireReleaseExecutionAsync(db, submission.Source, submission.Graph, token);
        var intent = await db.ActionIntents.AsNoTracking().SingleAsync(row => row.DeploymentId == dispatched.Intent.DeploymentId &&
            row.Generation == key.Generation.Value && row.OperationId == key.OperationId.Value, token);
        var current = await ReadActionStateAsync(db, key, token);
        if (!SameConfirmationIntent(intent, dispatched.Intent) || current.CurrentAttemptId != dispatched.Operation.CurrentAttemptId ||
            current.AttemptNumber != dispatched.Operation.AttemptNumber || current.DispatchedAt != dispatched.Operation.DispatchedAt)
            throw new InvalidDataException("Stale Workload Submit result.");
        var loaded = dispatched with { Intent = intent, Operation = current };
        if (current.State == nameof(DurableOperationState.Succeeded)) return await TerminalAsync(db, loaded, token);
        var at = Now();
        var attempt = current.CurrentAttemptId ?? throw new InvalidDataException("Workload Submit attempt missing.");
        if (observation)
        {
            if (current.State == nameof(DurableOperationState.Dispatching))
            {
                if (!confirmedResult || !await DurableOperationTransitions.RecoverAsync(db, key, at, token))
                    throw new InvalidDataException("Marked Workload Submit observation no longer authorizes confirmation.");
                current = await ReadActionStateAsync(db, key, token);
                loaded = loaded with { Operation = current };
            }
            if (current.State != nameof(DurableOperationState.NeedsAttention) || !await db.DurableOperationAttempts.AsNoTracking().AnyAsync(row =>
                row.DeploymentId == intent.DeploymentId && row.Generation == key.Generation.Value && row.OperationId == key.OperationId.Value &&
                row.AttemptId == attempt && row.Outcome == nameof(DurableAttemptOutcome.Uncertain), token))
                throw new InvalidDataException("Workload Submit observation is not bound to an uncertain attempt.");
        }
        else if (!SameDispatchedAttempt(current, dispatched.Operation)) throw new InvalidDataException("Workload Submit attempt changed.");

        if (!confirmedResult)
        {
            if (observation)
            {
                await RecordActionObservationAsync(db, key, intent, attempt, result, at, observationActor, token);
                await db.SaveChangesAsync(token);
            }
            else _ = await DurableOperationTransitions.RecoverAsync(db, key, at, token);
            await transaction.CommitAsync(CancellationToken.None);
            return result with { Receipt = null };
        }
        loaded = await RebindSubmitConfirmationAsync(db, submission, loaded, token);
        if (result.Receipt is not { Length: > 0 and <= 1_048_576 } receipt ||
            System.Text.Encoding.UTF8.GetByteCount(receipt) > 1_048_576 ||
            !loaded.Handler.ValidateReceipt(loaded.Context, loaded.Intent.Payload, receipt, observation))
            throw new InvalidDataException("Workload Submit receipt refused.");
        // Observation records the original marked effect. Only a new action result
        // depends on current runtime permission here. Readiness and delivery check it independently.
        if (!observation) await RequireCurrentRuntimeAsync(db, loaded.Context, token);
        if (loaded.Context.CompanionUpdate is not null) await RequireCurrentCompanionOriginAsync(db, submission.Source, loaded.Context, token, observation);
        if (!await DurableOperationTransitions.ConfirmSubmitActionAsync(db, key, attempt, submission, at, observation, typedCodecs, token))
            throw new InvalidDataException("Workload Submit confirmation refused.");
        if (observation) await RecordActionObservationAsync(db, key, intent, attempt, result, at, observationActor, token);
        await WriteConfirmedEffectAsync(db, loaded, receipt, token);
        await db.SaveChangesAsync(token);
        var confirmed = loaded with { Operation = await ReadActionStateAsync(db, key, token) };
        if (loaded.Handler is IInternalReadinessHandler)
        {
            _ = await InspectSubmittedAsync(db, submission.Source, true, token, submission: submission, provisional: confirmed);
            await db.SaveChangesAsync(token);
        }
        fault?.Invoke(InternalActionFault.BeforeCompletionCommit);
        token.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        submission.Remember(confirmed, receipt);
        fault?.Invoke(InternalActionFault.AfterCompletionCommit);
        return new(InternalActionOutcome.Confirmed, "confirmed", receipt);
    }
}
