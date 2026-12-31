using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    // The dependency order governs dispatch. The checkpoint retains the accepted inventory order.
    internal static WorkloadDeletion[] DeletionSchedule(WorkloadDeletion[] steps,
        Func<WorkloadDeletion, WorkloadDeletionStage> stage)
    {
        if (steps.Select(step => step.Operation).Distinct(StringComparer.Ordinal).Count() != steps.Length)
            throw new InvalidDataException("Duplicate release deletion.");
        return steps.OrderBy(step =>
        {
            var value = stage(step);
            return Enum.IsDefined(value) ? value : throw new InvalidDataException("Unknown release deletion stage.");
        })
            .ThenBy(step => step.Operation, StringComparer.Ordinal).ToArray();
    }

    private (IInternalDeletionHandler Handler, WorkloadDeletionStage Stage) ResolveDeletion(WorkloadDeletion step)
    {
        var eligible = deletionHandlers
            .Select(handler => (Handler: handler, Stage: handler.DeletionStage(step)))
            .Where(item => item.Stage.HasValue).ToArray();
        if (eligible is not [{ Handler: { ObservationRecovery: true } handler, Stage: { } stage }])
            throw new InvalidDataException("Release deletion handler unavailable.");
        return (handler, stage);
    }

    internal static bool HasDeletionIntents(DeploymentGenerationRow source, Guid checkpoint,
        WorkloadDeletion[] steps, DurableActionIntentRow[] intents)
    {
        var expected = steps.ToDictionary(step => step.Operation, StringComparer.Ordinal);
        var owners = steps.Select(step => step.Owner.ManagedIdentity).ToHashSet();
        var subjects = steps.Select(step => (step.Owner.Component, step.Owner.Workload)).ToHashSet();
        foreach (var intent in intents)
        {
            if (!expected.Remove(intent.OperationId, out var step))
            {
                if (intent.ActionMember.StartsWith("retire:", StringComparison.Ordinal) || owners.Contains(intent.ManagedIdentity) ||
                    subjects.Contains((intent.Component, intent.LocalId))) throw Invalid();
                continue;
            }
            RequireActionIntent(intent, source, checkpoint);
            if (intent.DeploymentId != source.DeploymentId || intent.Generation != source.Generation || !intent.ObservationRecovery ||
                intent.ManagedIdentity != step.Owner.ManagedIdentity || intent.ProviderId != step.Owner.Provider ||
                step.Owner.PlacementId == Guid.Empty || intent.PlacementId != step.Owner.PlacementId ||
                intent.ConfigurationRevision != step.Owner.Configuration || intent.RequestId != step.Request ||
                intent.ActionMember != step.Member || Subject(intent) != step.Subject) throw Invalid();
        }
        if (steps.Skip(steps.Length - expected.Count).Any(step => !expected.ContainsKey(step.Operation)))
            throw Invalid();
        return expected.Count == 0;
        static InvalidDataException Invalid() => new("Release deletion intent differs from the accepted target.");
    }

    internal static int ConfirmedDeletionCount(WorkloadDeletion[] schedule, IReadOnlyDictionary<string, string> states)
    {
        if (states.Count > schedule.Length) throw Invalid();
        for (var index = 0; index < states.Count; index++)
        {
            if (!states.TryGetValue(schedule[index].Operation, out var state)) throw Invalid();
            if (state == nameof(DurableOperationState.Succeeded)) continue;
            if (index != states.Count - 1 || state is not (nameof(DurableOperationState.Dispatching) or
                nameof(DurableOperationState.NeedsAttention))) throw Invalid();
            return index;
        }
        return states.Count;

        static InvalidDataException Invalid() => new("Release deletion progress is out of order.");
    }

    // Submit inserts the intent and marks its only dispatch in the same transaction.
    // A surviving tip permits observation only, never a new attempt.
    internal static void RequireDeletionDispatch(DurableActionIntentRow intent, DurableOperationRow operation, DurableOperationAttemptRow attempt)
    {
        if (intent.DeploymentId != operation.DeploymentId || intent.Generation != operation.Generation ||
            intent.OperationId != operation.OperationId || operation.CreatedAt != intent.CreatedAt ||
            attempt.DeploymentId != intent.DeploymentId || attempt.Generation != intent.Generation ||
            attempt.OperationId != intent.OperationId || attempt.AttemptId == Guid.Empty || operation.CurrentAttemptId != attempt.AttemptId ||
            attempt.AttemptNumber != 1 || operation.AttemptNumber != 1 || string.IsNullOrWhiteSpace(intent.Actor) ||
            attempt.Actor != intent.Actor || operation.DispatchedAt is not { } sent || attempt.DispatchedAt != sent || attempt.StartedAt != sent ||
            sent < intent.CreatedAt || attempt.FinishedAt < sent || operation.FinalizedAt < attempt.FinishedAt ||
            operation.UpdatedAt != (operation.FinalizedAt ?? sent))
            throw new InvalidDataException("Release deletion dispatch evidence differs.");
    }

    internal static void RequireDeletionTip(DurableActionIntentRow intent, DurableOperationRow operation, DurableOperationAttemptRow attempt)
    {
        RequireDeletionDispatch(intent, operation, attempt);
        if (operation.FinalizedAt != attempt.FinishedAt ||
            !(operation is { State: nameof(DurableOperationState.Dispatching), ReasonCode: null, FinalizedAt: null } && attempt.Outcome is null ||
              operation is
              {
                  State: nameof(DurableOperationState.NeedsAttention), ReasonCode: nameof(DurableOperationReason.UncertainAfterDispatch),
                  FinalizedAt: not null
              } && attempt.Outcome == nameof(DurableAttemptOutcome.Uncertain)))
            throw new InvalidDataException("Release deletion attempt unavailable.");
    }

    private sealed record DeletionProgress(WorkloadDeletion[] Schedule, RolloutOrigin[] Confirmed, DurableOperationRow? Tip);

    private async Task<RolloutOrigin[]?> ReadDeletionOriginsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        WorkloadRelease release, DurableActionIntentRow[] intents, CancellationToken token)
    {
        var progress = await ReadDeletionProgressAsync(db, source, release, intents, token);
        return progress.Confirmed.Length == progress.Schedule.Length ? progress.Confirmed : null;
    }

    private async Task<DeletionProgress> ReadDeletionProgressAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        WorkloadRelease release, DurableActionIntentRow[] intents, CancellationToken token)
    {
        var steps = release.Deletions().ToArray();
        if (steps.Length == 0) throw new InvalidDataException("Release deletion inventory missing.");
        var proof = await DurableAggregateCompletion.ReadAsync(db, source, token, internalResourceStage: true, completedRead: true)
            ?? throw new InvalidDataException("Release deletion requires the current Resource checkpoint.");
        var schedule = DeletionSchedule(steps, step => ResolveDeletion(step).Stage);
        _ = HasDeletionIntents(source, proof.Id, schedule, intents);
        var ids = steps.Select(step => step.Operation).ToArray();
        var operations = await db.DurableOperations.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId &&
            row.Generation == source.Generation && ids.Contains(row.OperationId))
            .ToDictionaryAsync(row => row.OperationId, token);
        var states = operations.ToDictionary(entry => entry.Key, entry => entry.Value.State, StringComparer.Ordinal);
        var recorded = intents.Where(row => row.ActionMember.StartsWith("retire:", StringComparison.Ordinal));
        if (!states.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(recorded.Select(row => row.OperationId)))
            throw new InvalidDataException("Release deletion operations differ from the journal.");
        var confirmed = ConfirmedDeletionCount(schedule, states);
        var attempts = await db.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId &&
            row.Generation == source.Generation && ids.Contains(row.OperationId)).Take(states.Count + 1).ToArrayAsync(token);
        if (attempts.Length != states.Count || !states.Keys.ToHashSet(StringComparer.Ordinal)
                .SetEquals(attempts.Select(row => row.OperationId)))
            throw new InvalidDataException("Release deletion attempts differ from the journal.");
        DurableOperationRow? tip = null;
        if (confirmed < states.Count)
        {
            var operation = schedule[confirmed].Operation;
            tip = operations[operation];
            var attempt = attempts.Single(row => row.OperationId == operation);
            if (await db.OperationOutputs.AnyAsync(row => row.DeploymentId == source.DeploymentId &&
                    row.Generation == source.Generation && row.OperationId == operation, token) ||
                await db.ActionObservations.AnyAsync(row => row.DeploymentId == source.DeploymentId &&
                    row.Generation == source.Generation && row.OperationId == operation && row.Confirmed, token))
                throw new InvalidDataException("Release deletion has ambiguous dispatch evidence.");
            RequireDeletionTip(recorded.Single(row => row.OperationId == operation), tip, attempt);
        }
        if (confirmed == 0) return new(schedule, [], tip);
        var terminal = await AppliedMemberFacts.ReadSelectedActionsAsync(db, source.DeploymentId,
            schedule.Take(confirmed).Select(step => (source.Generation, step.Operation)).ToArray(), token);
        var origins = steps.Where(step => terminal.ContainsKey((source.Generation, step.Operation))).Select(step =>
        {
            var action = terminal[(source.Generation, step.Operation)];
            var intent = action.Intent;
            RequireDeletionDispatch(intent, action.Operation, action.Attempt);
            var contract = new InternalActionContract(intent.SubjectContract, intent.ProviderKind, intent.ConfigurationContract,
                intent.Implementation, intent.ActionContract, intent.InputFormat, intent.OutputContract);
            var key = new DurableOperationKey(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()),
                DeploymentGeneration.Create(source.Generation), OperationId.Create(step.Operation));
            var deletion = ResolveDeletion(step).Handler;
            if (deletion.Contract != contract ||
                !deletion.ObservationRecovery || !deletion.ValidateDeletion(step, key, intent.Marker, intent.Payload,
                    action.Output.Payload, action.Confirmation is not null))
                throw new InvalidDataException("Release deletion receipt unavailable.");
            return new RolloutOrigin(Logical(step.Subject), intent.ManagedIdentity, step.Operation, action.Attempt.AttemptId,
                action.Confirmation?.Id, intent.OutputContract, ResourcesReadyCheckpointCodec.Hash(action.Output.Payload));
        }).ToArray();
        if (origins.Length != confirmed) throw new InvalidDataException("Release deletion confirmations missing.");
        return new(schedule, origins, tip);
    }

    internal sealed record WithdrawalVacancy(InternalActionContext Context, IInternalDeletionHandler Handler,
        string Intent, RetirementRecipient Expected);

    // Reconstruct only the read-only, final observation per removed subject.
    // The ordinary Wait path independently authenticates the submitted current cohort.
    internal async Task<WithdrawalVacancy[]> ReadWithdrawalVacanciesAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow desired, Guid checkpoint, CancellationToken token)
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.RepeatableRead)
            throw Invalid();
        var source = await InternalGenerationAuthority.RequireStageReadAsync(db, desired, token);
        var update = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document ?? throw Invalid();
        if (update.Release is not { Removed.Length: > 0 } release || update.BaselineGeneration != source.Generation - 1)
            throw Invalid();
        var deletions = await UpdateRetirementCompletion.WithdrawalOriginsAsync(db, source, checkpoint, token);
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == source.DeploymentId &&
            row.DesiredGeneration == source.Generation, token) ?? throw Invalid();
        if (owner.AppliedGeneration == source.Generation) return []; // Completed proof was verified above.
        if (owner.AppliedGeneration != update.BaselineGeneration) throw Invalid();
        var applied = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token) ?? throw Invalid();
        if (applied.Source.PlanId != update.Plan || applied.Source.Fingerprint != update.Fingerprint ||
            applied.Completion?.Id != update.Completion) throw Invalid();
        var intents = await SubmittedIntentsAsync(db, source, token);
        var progress = await ReadDeletionProgressAsync(db, source, release, intents, token);
        if (progress.Confirmed.Length != progress.Schedule.Length || !deletions.SequenceEqual(progress.Confirmed)) throw Invalid();
        var expected = UpdateRetirementCompletion.VacancyEvidence(release, progress.Confirmed)
            .ToDictionary(item => item.Subject, StringComparer.Ordinal);
        var groups = progress.Schedule.GroupBy(step => step.Subject).OrderBy(group => Logical(group.Key), StringComparer.Ordinal).ToArray();
        var probes = new List<RemovalProbe>();
        await ReadRemovalFactsAsync(db, applied, groups.Select(group => group.Key).ToArray(), handlers, typedCodecs, token, probes);
        var byIdentity = probes.ToDictionary(probe => probe.Context.ManagedIdentity);
        var byOperation = intents.ToDictionary(intent => intent.OperationId, StringComparer.Ordinal);
        return groups.Select(group =>
        {
            var step = group.Last();
            var intent = byOperation[step.Operation];
            var key = new DurableOperationKey(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()),
                DeploymentGeneration.Create(source.Generation), OperationId.Create(step.Operation));
            var context = byIdentity[step.Owner.ManagedIdentity].BindDeletion(step, key, intent.Marker,
                group.SkipLast(1).Select(previous => previous.Operation).ToArray());
            var handler = ResolveDeletion(step).Handler;
            if (!handler.Validate(context, intent.Payload)) throw Invalid();
            return new WithdrawalVacancy(context, handler, intent.Payload, expected[Logical(group.Key)]);
        }).ToArray();

        static InvalidDataException Invalid() => new("Current withdrawal vacancy prerequisites unavailable.");
    }

    internal sealed record PendingDeletion(InternalActionContext Context, IInternalDeletionHandler Handler, string Payload,
        DurableOperationRow? Tip, DurableActionIntentRow? Intent);

    internal static (DurableActionIntentRow Intent, DurableOperationRow Operation) PrepareDeletionJournal(PendingDeletion pending,
        DeploymentGenerationRow source, ResourcesReadyCheckpoint proof, DateTimeOffset at, string actor)
    {
        var context = pending.Context;
        if (pending.Tip is not null || pending.Intent is not null || context.Deletion is not { Step: var step } || string.IsNullOrWhiteSpace(actor) ||
            !source.InternalEffects || source.DeploymentId != proof.DeploymentId || source.Generation != proof.Generation ||
            source.Fingerprint != proof.InputFingerprint || context.Key.Generation.Value != source.Generation ||
            context.Key.DeploymentId.ToString() != source.DeploymentId.ToString() || context.ActionMember != step.Member)
            throw new InvalidDataException("A fresh current release deletion is required.");
        var rows = ActionRows(source, proof, context.Key, step.Subject, step.Request, actor, step.Member, context.Marker,
            step.Owner.ManagedIdentity, context, pending.Handler, pending.Payload, at);
        _ = HasDeletionIntents(source, proof.Id, [step], [rows.Intent]);
        return rows;
    }

    // Reconstruct the one eligible role from the protected transition. This is catalog
    // evidence only. Submit must still authorize the caller and verify live readiness.
    internal async Task<PendingDeletion?> ReadPendingDeletionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow desired,
        CancellationToken token, Guid? freshMarker = null)
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.RepeatableRead)
            throw Invalid();
        var source = await InternalGenerationAuthority.RequireStageAsync(db, desired, token);
        var update = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document ?? throw Invalid();
        if (update.Release is not { Removed.Length: > 0 } release || update.BaselineGeneration != source.Generation - 1)
            throw Invalid();
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == source.DeploymentId &&
            row.DesiredGeneration == source.Generation && row.AppliedGeneration == update.BaselineGeneration, token) ?? throw Invalid();
        var applied = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token) ?? throw Invalid();
        if (applied.Source.PlanId != update.Plan || applied.Source.Fingerprint != update.Fingerprint ||
            applied.Completion?.Id != update.Completion) throw Invalid();
        var intents = await SubmittedIntentsAsync(db, source, token);
        var progress = await ReadDeletionProgressAsync(db, source, release, intents, token);
        if (progress.Confirmed.Length == progress.Schedule.Length) return null;
        var step = progress.Schedule[progress.Confirmed.Length];
        var prior = progress.Schedule.Take(progress.Confirmed.Length).Where(item => item.Owner.ManagedIdentity == step.Owner.ManagedIdentity)
            .Select(item => item.Operation).ToArray();
        var probes = new List<RemovalProbe>();
        await ReadRemovalFactsAsync(db, applied, [step.Subject], handlers, typedCodecs, token, probes);
        if (probes is not [var probe]) throw Invalid();
        var stored = intents.SingleOrDefault(intent => intent.OperationId == step.Operation);
        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()),
            DeploymentGeneration.Create(source.Generation), OperationId.Create(step.Operation));
        var context = probe.BindDeletion(step, key, stored?.Marker ?? freshMarker ?? Guid.CreateVersion7(), prior);
        var handler = ResolveDeletion(step).Handler;
        var payload = handler.Prepare(context);
        if (stored is null)
        {
            if (progress.Tip is not null || !handler.Validate(context, payload)) throw Invalid();
        }
        else
        {
            if (progress.Tip is null || stored.Payload != payload) throw Invalid();
            RequireActionRegistration(stored, context, handler);
        }
        return new(context, handler, payload, progress.Tip, stored);

        static InvalidDataException Invalid() => new("Current release withdrawal evidence unavailable.");
    }

    internal static void RequireIntroducedOrigins(DeploymentGenerationRow baseline, ManagedWorkloadRow[] managed,
        IReadOnlyList<AppliedMemberFactRow> facts, WorkloadAddition[] introduced,
        Dictionary<(Guid Managed, string Role), CompletedActionEvidence> actions, Guid checkpoint)
    {
        var inputs = baseline.Inputs();
        foreach (var addition in introduced)
        {
            var member = addition.Member;
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
            var provider = inputs.Providers.Entries[subject];
            var row = managed.SingleOrDefault(item => item.Component == member.Component && item.Workload == member.Workload);
            if (row is null || provider.Instance.ToString() != member.Provider.ToString() || provider.Configuration.Value != member.Configuration ||
                provider.Placement is null || facts.Count(item => item.ManagedWorkloadId == row.Id) != member.Objects.Length + 1)
                throw Invalid();
            foreach (var item in member.Objects)
            {
                var role = item.Role switch
                {
                    "deployment" => "deployment",
                    "service-account" => "runtime-identity",
                    _ => "adopted-" + item.Role
                };
                if (!actions.TryGetValue((row.Id, role), out var action) ||
                    !facts.Any(fact => fact.ManagedWorkloadId == row.Id && fact.Role == role && !fact.Retired)) throw Invalid();
                RequireAddedWitness(baseline, checkpoint, addition, InternalPlacementInput.Decode(provider.Placement).Id,
                    item.Role, row, action.Intent, action.Operation);
            }
            if (actions[(row.Id, AppliedMemberFacts.PrimaryRole)].Intent.OperationId != actions[(row.Id, "deployment")].Intent.OperationId)
                throw Invalid();
        }
        static InvalidDataException Invalid() => new("Release addition differs from terminal evidence.");
    }

    // Authenticate both the installed side of the transition and any prior additions
    // directly against Applied. Live adapter and permission checks remain separate.
    internal static void RequireReleaseOrigins(DeploymentGenerationRow baseline, AppliedMemberFacts.AppliedRoster roster,
        WorkloadRemoval[] removed, WorkloadAddition[] introduced,
        Dictionary<(Guid Managed, string Role), CompletedActionEvidence> actions, Guid checkpoint)
    {
        RequireIntroducedOrigins(baseline, roster.Managed, roster.Facts, introduced, actions, checkpoint);
        var inputs = baseline.Inputs();
        foreach (var removal in removed)
        {
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(removal.Component), ManifestLocalId.Create(removal.Workload));
            var provider = inputs.Providers.Entries[subject];
            var row = roster.Managed.SingleOrDefault(item => item.Id == removal.ManagedIdentity);
            if (row is null || provider.Instance.ToString() != removal.Provider.ToString() || provider.Configuration.Value != removal.Configuration ||
                provider.Placement is null || InternalPlacementInput.Decode(provider.Placement).Id != removal.PlacementId ||
                row.ProviderId != removal.Provider ||
                roster.Facts.Count(item => item.ManagedWorkloadId == row.Id) != removal.Facts.Length) throw Invalid();
            BindManaged(baseline, subject, removal.Target, removal.Provider, row, false, null, null);
            foreach (var fact in roster.Facts.Where(item => item.ManagedWorkloadId == row.Id))
            {
                var action = actions[(row.Id, fact.Role)];
                var intent = action.Intent;
                RequireActionIntentShape(intent);
                if (Subject(intent) != subject || intent.ProviderId != removal.Provider || intent.ConfigurationRevision != removal.Configuration ||
                    intent.PlacementId != InternalPlacementInput.Decode(provider.Placement).Id || intent.Implementation != provider.Implementation.Value ||
                    intent.Generation == baseline.Generation && intent.InputFingerprint != baseline.Fingerprint ||
                    intent.Generation > baseline.Generation || intent.OutputContract != fact.OutputContract ||
                    removal.Facts.SingleOrDefault(item => item.Role == fact.Role) is not { } expected ||
                    expected with { Target = null } != new WorkloadRemovalFact(fact.Role, fact.FactGeneration, fact.OperationId,
                        fact.AttemptId, fact.ConfirmationId, fact.OutputContract, fact.ObjectFormat,
                        ResourcesReadyCheckpointCodec.Hash(action.Output.Payload), fact.Retired)) throw Invalid();
            }
        }

        static InvalidDataException Invalid() => new("Release origin differs from the Applied member evidence.");
    }

    // Project the exact current object receipts. The primary confirmation authenticates
    // the Deployment action and is never a second object to retire.
    internal sealed record RemovalProbe(IInternalRemovalPlanner Adapter, InternalActionContext Context,
        WorkloadMaintenanceBaseline? Maintenance, WorkloadRemovalFact[] Facts, WorkloadUpdateObject[] Active)
    {
        // The caller verifies the current generation and global terminal prefix.
        // Never reconstruct a removed subject from the new manifest or a name lookup.
        internal InternalActionContext BindDeletion(WorkloadDeletion step, DurableOperationKey key, Guid marker, string[] predecessors)
        {
            var owner = step.Owner;
            if (Context.ConfirmedFact is not { } fact || Adapter is not IInternalWorkloadCorrectionPlanner prior ||
                Adapter is not IInternalActionHandler handler || marker == Guid.Empty || marker == Context.Marker ||
                key.DeploymentId != Context.Key.DeploymentId || key.Generation.Value <= Context.Key.Generation.Value ||
                key.OperationId.Value != step.Operation || step.Subject != Context.Subject ||
                owner.ManagedIdentity != Context.ManagedIdentity || owner.Provider.ToString() != Context.Provider.Instance.ToString() ||
                owner.Configuration != Context.Provider.Configuration.Value || owner.Target != handler.ManagedTarget(Context) ||
                Context.Provider.Placement is null || InternalPlacementInput.Decode(Context.Provider.Placement).Id != owner.PlacementId ||
                owner.Maintenance != Maintenance || !owner.Facts.SequenceEqual(Facts) ||
                Facts.Where(item => item.Role == step.Origin.Role).ToArray() is not [var matched] ||
                matched != step.Origin || matched.Retired || matched.Target is null ||
                prior.CaptureConfirmedObject(Context, fact.Intent, fact.Receipt) != owner.Confirmation)
                throw new InvalidDataException("Release deletion no longer matches the Applied subject.");
            Adapter.ValidateRemovalObservation(fact, owner.Observation);
            return Context with
            {
                Key = key,
                Marker = marker,
                ConfirmedFact = null,
                RetainedAdoption = null,
                ActionMember = step.Member,
                Deletion = new(step, Context, Active, predecessors)
            };
        }

        internal DurableActionPayload? Result { get; set; }
        internal Task<DurableActionPayload> ObserveAsync(CancellationToken token) =>
            Adapter.ObserveRemovalAsync(Context, Maintenance, Facts.Where(x => !x.Retired && x.Role != AppliedMemberFacts.PrimaryRole)
                .Select(x => x.Target ?? throw new InvalidDataException("Retirement target missing.")).ToArray(), Active, token);
    }

    internal static async Task<Dictionary<Guid, WorkloadRemovalFact[]>> ReadRemovalFactsAsync(
        ManifestCatalogDbContext db, AppliedResourceState applied, IReadOnlyList<ProviderInput.Workload> removed,
        IReadOnlyList<IInternalActionHandler> registrations, IReadOnlyList<IProviderConfigurationCodec> codecs, CancellationToken token,
        List<RemovalProbe>? probes = null)
    {
        if (removed.Count == 0) return [];
        if (applied.Roster is not { } roster || removed.Count > 512 || removed.Distinct().Count() != removed.Count ||
            roster.Anchor.Id != applied.Completion?.Id || roster.Anchor.InputFingerprint != applied.Source.Fingerprint ||
            roster.Anchor.DeploymentId != applied.Source.DeploymentId || roster.Anchor.Generation != applied.Source.Generation)
            throw Invalid();
        var subjects = removed.ToHashSet();
        var members = roster.Managed.Where(row => subjects.Contains(new(ManifestLocalId.Create(row.Component), ManifestLocalId.Create(row.Workload)))).ToArray();
        if (members.Length != subjects.Count) throw Invalid();
        var ids = members.Select(item => item.Id).ToArray();
        var facts = roster.Facts.Where(item => ids.Contains(item.ManagedWorkloadId)).ToArray();
        var actions = await AppliedMemberFacts.ReadActionsAsync(db, facts, token);
        var original = await db.OwnedObjects.AsNoTracking().Where(row => ids.Contains(row.ManagedWorkloadId)).Take(1025).ToArrayAsync(token);
        var progress = await db.ManagedObjectStates.AsNoTracking().Where(row => ids.Contains(row.ManagedWorkloadId)).Take(1025).ToArrayAsync(token);
        if (original.Length > 1024 || progress.Length > 1024 ||
            original.Any(row => row.DeploymentId != applied.Source.DeploymentId) || progress.Any(row => row.DeploymentId != applied.Source.DeploymentId))
            throw Invalid();
        var objects = original.ToDictionary(row => (row.ManagedWorkloadId, row.Role), row =>
            new WorkloadUpdateObject(row.ManagedWorkloadId, row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId));
        foreach (var row in progress)
            objects[(row.ManagedWorkloadId, row.Role)] = new(row.ManagedWorkloadId, row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId);
        if (!objects.Keys.ToHashSet().SetEquals(facts.Where(item => item.Role != AppliedMemberFacts.PrimaryRole)
            .Select(item => (item.ManagedWorkloadId, item.Role)))) throw Invalid();

        var maintenance = probes is null ? null :
            await CaptureMaintenanceBaselinesAsync(db, applied.Source.DeploymentId, applied.Source.Generation, token);
        var acquisition = PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(roster.Managed);
        var result = new Dictionary<Guid, WorkloadRemovalFact[]>();
        foreach (var member in members)
        {
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
            var provider = applied.Inputs.Providers.Entries[subject];
            if (member.ProviderId.ToString() != provider.Instance.ToString() || member.DeploymentId != applied.Source.DeploymentId ||
                member.ApplicationId != applied.Source.ApplicationRecordId || member.EnvironmentId != applied.Source.EnvironmentRecordId ||
                !actions.TryGetValue((member.Id, AppliedMemberFacts.PrimaryRole), out var primary) ||
                !actions.TryGetValue((member.Id, "deployment"), out var deployment) || primary.Intent.OperationId != deployment.Intent.OperationId ||
                primary.Intent.Generation != deployment.Intent.Generation) throw Invalid();
            var key = new DurableOperationKey(ApplicationDeploymentId.Parse(member.DeploymentId.ToString()),
                DeploymentGeneration.Create(primary.Intent.Generation), OperationId.Create(primary.Intent.OperationId));
            var confirmedPrimary = await AppliedMemberFacts.PrimaryFactAsync(db, applied.Source, key, primary, applied.Graph.WorkloadUpdate?.Document, token);
            var pinned = new List<WorkloadRemovalFact>();
            foreach (var fact in facts.Where(item => item.ManagedWorkloadId == member.Id).OrderBy(item => item.Role, StringComparer.Ordinal))
            {
                var action = actions[(member.Id, fact.Role)];
                var intent = action.Intent;
                RequireActionIntentShape(intent);
                if (fact.Generation != applied.Source.Generation || fact.DeploymentId != applied.Source.DeploymentId ||
                    Subject(intent) != subject || intent.ProviderId != member.ProviderId || intent.ConfigurationRevision != provider.Configuration.Value ||
                    intent.PlacementId != InternalPlacementInput.Decode(provider.Placement!).Id || intent.Implementation != provider.Implementation.Value ||
                    intent.Generation == applied.Source.Generation && intent.InputFingerprint != applied.Source.Fingerprint ||
                    intent.Generation > applied.Source.Generation || intent.OutputContract != fact.OutputContract) throw Invalid();
                var contract = new InternalActionContract(intent.SubjectContract, intent.ProviderKind, intent.ConfigurationContract,
                    intent.Implementation, intent.ActionContract, intent.InputFormat, intent.OutputContract);
                if (registrations.Where(handler => handler.Contract == contract).ToArray() is not [var handler] ||
                    handler.ObservationRecovery != intent.ObservationRecovery) throw Invalid();
                var companion = fact.Role.StartsWith("adopted-", StringComparison.Ordinal) ? fact.Role[8..] : null;
                if (fact.Retired && companion is null || intent.ActionMember != WorkloadAdoptionAction.Member(companion ?? "") ||
                    (companion is not null ? !WorkloadAdoptionAction.ValidRole(companion) ||
                        handler.AdoptionEffectRole != WorkloadAdoptionAction.Kind(companion) :
                        fact.Role switch
                        {
                            AppliedMemberFacts.PrimaryRole or "deployment" => handler is not IInternalWorkloadUpdatePlanner || handler.EstablishesIdentity,
                            "runtime-identity" => !handler.EstablishesIdentity,
                            _ => true
                        })) throw Invalid();
                if (fact.Role == AppliedMemberFacts.PrimaryRole)
                {
                    if (fact.ObjectFormat != 0) throw Invalid();
                }
                else if (fact.ObjectFormat < 1 || objects[(member.Id, fact.Role)] != new WorkloadUpdateObject(member.Id,
                    fact.Role, fact.OutputContract, fact.ObjectFormat, action.Output.Payload, fact.FactGeneration, fact.OperationId)) throw Invalid();
                if (handler.EstablishesIdentity)
                {
                    var origin = new DurableOperationKey(key.DeploymentId, DeploymentGeneration.Create(intent.Generation), OperationId.Create(intent.OperationId));
                    var confirmed = new ConfirmedWorkloadFact(origin, member.Id, intent.Marker, intent.Payload, action.Output.Payload);
                    var current = await ReadActionContextPinsCoreAsync(registrations, codecs, db, applied.Source, origin, subject, intent.ActionContract,
                        intent.Marker, member.Id, applied.Inputs, applied.Graph, token, joinFrozen: true, requireInstallation: true, confirmedIdentity: confirmed);
                    if (current.Handler != handler) throw Invalid();
                    var context = current.Context;
                    if (acquisition?.MemberFor(subject) is { } retained)
                    {
                        if (retained.Provider != intent.ProviderId || retained.Configuration != intent.ConfigurationRevision ||
                            retained.Objects.SingleOrDefault(item => item.Role == handler.AdoptionIdentityRole)?.Action != AdoptionObjectAction.Create)
                            throw Invalid();
                        context = context with { ConfirmedFact = confirmed, RetainedAdoption = retained };
                    }
                    RequireActionContract(intent, context, handler);
                    await ValidateIdentityAsync(db, new(intent, action.Operation, context, handler), action.Output.Payload, token);
                }
                pinned.Add(new(fact.Role, fact.FactGeneration, fact.OperationId, fact.AttemptId, fact.ConfirmationId,
                    fact.OutputContract, fact.ObjectFormat, ResourcesReadyCheckpointCodec.Hash(action.Output.Payload), fact.Retired)
                {
                    Target = fact.Retired || fact.Role == AppliedMemberFacts.PrimaryRole ? null :
                        handler.DescribeOwnedObject(new(fact.Role, member.DeploymentId, member.Id, intent.Marker, intent.Generation,
                            provider, new(member.TargetContract, member.TargetFormat, member.TargetPayload), fact.ConfirmationId is not null),
                            intent.Payload, action.Output.Payload)
                });
            }
            result.Add(member.Id, pinned.ToArray());
            if (probes is not null)
            {
                var current = await ReadActionContextPinsCoreAsync(registrations, codecs, db, applied.Source, key, subject,
                    primary.Intent.ActionContract, primary.Intent.Marker, member.Id, applied.Inputs, applied.Graph, token,
                    joinFrozen: true, requireInstallation: true, retainedPrimary: confirmedPrimary);
                if (current.Handler is not IInternalRemovalPlanner planner) throw Invalid();
                var active = pinned.Where(item => !item.Retired && item.Target is not null && item.Role != "deployment")
                    .Select(item => objects[(member.Id, item.Role)]).ToArray();
                probes.Add(new(planner, current.Context with
                {
                    ConfirmedFact = confirmedPrimary,
                    RetainedAdoption = acquisition?.MemberFor(subject)
                }, maintenance!.GetValueOrDefault(member.Id), result[member.Id], active));
            }
        }
        await RequireRemovalDeliveryAsync(db, applied, ids, objects, token);
        return result;

        static InvalidDataException Invalid() => new("Current removal inventory differs from Applied.");
    }

    private static async Task RequireRemovalDeliveryAsync(ManifestCatalogDbContext db, AppliedResourceState applied,
        Guid[] ids, Dictionary<(Guid ManagedWorkloadId, string Role), WorkloadUpdateObject> objects, CancellationToken token)
    {
        var bindings = await db.RuntimeIdentityBindings.AsNoTracking().Where(row => ids.Contains(row.ManagedWorkloadId)).Take(513).ToArrayAsync(token);
        if (bindings.Length > 512 || bindings.Select(row => row.ManagedWorkloadId).Distinct().Count() != bindings.Length ||
            !objects.Keys.Where(key => key.Role == "runtime-identity").Select(key => key.ManagedWorkloadId).ToHashSet()
                .SetEquals(bindings.Select(row => row.ManagedWorkloadId))) throw Invalid();
        foreach (var binding in bindings)
        {
            InternalRuntimePublication.ValidateBinding(binding);
            var member = applied.Roster!.Managed.Single(row => row.Id == binding.ManagedWorkloadId);
            if (binding.Role != "runtime-identity" || binding.Status != "Prepared" || binding.EnvironmentId != member.EnvironmentId ||
                binding.ProviderId != member.ProviderId || binding.InstallationId == Guid.Empty) throw Invalid();
        }
        var selected = bindings.Select(row => row.Id).ToArray();
        var expected = applied.Completion!.Publications.Select(item => new WorkloadUpdatePublication(item.Permission, item.Binding,
            item.Revision, item.PermissionToken, item.BindingToken, item.Request, item.Receipt, item.ReceiptHash))
            .Concat(applied.Graph.WorkloadUpdate?.Document.RetainedPublications ?? [])
            .Where(item => selected.Contains(item.Binding)).ToArray();
        var active = await (from permission in db.RuntimeConfigurationPermissions.AsNoTracking()
                            join receipt in db.RuntimePublicationReceipts.AsNoTracking() on permission.LastRequest equals receipt.RequestKey
                            where selected.Contains(permission.BindingId) && permission.Status == "Published"
                            select new { Permission = permission, Receipt = receipt }).Take(513).ToArrayAsync(token);
        if (active.Length > 512 || active.Length != expected.Length || expected.Select(item => item.Permission).Distinct().Count() != expected.Length)
            throw Invalid();
        var byPermission = expected.ToDictionary(item => item.Permission);
        foreach (var pair in active)
        {
            var permission = pair.Permission;
            var binding = bindings.Single(row => row.Id == permission.BindingId);
            var member = applied.Roster!.Managed.Single(row => row.Id == binding.ManagedWorkloadId);
            var identity = objects[(member.Id, binding.Role)];
            var receipt = InternalRuntimePublication.ReadReceipt(pair.Receipt);
            if (!byPermission.TryGetValue(permission.Id, out var saved) || saved.Request != permission.LastRequest ||
                saved.Binding != binding.Id || saved.BindingToken != binding.ConcurrencyToken || saved.Revision != permission.RevisionId ||
                saved.PermissionToken != permission.ConcurrencyToken || saved.Receipt != receipt.Id ||
                saved.ReceiptHash != ResourcesReadyCheckpointCodec.Hash(pair.Receipt.Payload) ||
                saved.OriginHash is not null && saved.OriginHash != ResourcesReadyCheckpointCodec.Hash(permission.OriginPayload) ||
                receipt.Outcome != RuntimePublicationOutcome.Published || receipt.Request.Operation != RuntimePublicationOperation.PublishPermission ||
                receipt.Request.Binding != saved.Binding || receipt.Request.Revision != saved.Revision ||
                receipt.Binding != InternalRuntimePublication.BindingState(binding) || receipt.After != InternalRuntimePublication.PermissionState(permission) ||
                receipt.Request.Origin is not { } origin || origin != RuntimePublicationCodec.Origin(permission.OriginPayload) ||
                origin.Deployment != member.DeploymentId || origin.ManagedWorkload != member.Id || origin.Environment != member.EnvironmentId ||
                origin.Application != member.ApplicationId || origin.Component != member.Component || origin.Workload != member.Workload ||
                origin.IdentityGeneration != identity.OriginGeneration || origin.IdentityOperation != identity.OriginOperation ||
                origin.Generation > applied.Source.Generation) throw Invalid();
        }

        static InvalidDataException Invalid() => new("Current delivery differs from the Applied removal inventory.");
    }
}
