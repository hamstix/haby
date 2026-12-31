using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal enum InternalActionFault { BeforeMarkerCommit, AfterMarkerCommit, AfterExternalResult, BeforeCompletionCommit, AfterCompletionCommit, BeforeReadinessCheckpoint, AfterRetirementStart, AfterRetirementPermission, BeforeUpdateApplied, AfterUpdateApplied }
internal sealed record InternalActionView(DurableActionIntentRow Intent, DurableOperationRow Operation,
    IReadOnlyList<DurableOperationAttemptRow> Attempts, IReadOnlyList<DurableActionObservationRow> Observations, OperationOutputRow? Output);

/// <summary>Internal-only composition over the common journal. Never registered with Host/RPC.
/// Each catalog transaction ends before adapter execution or observation begins.</summary>
internal sealed partial class InternalDurableActions(
    IDbContextFactory<ManifestCatalogDbContext> contexts, IEnumerable<IInternalActionHandler> registrations,
    IEnumerable<IProviderConfigurationCodec> codecs, IEnumerable<IExternalOperationOutputContract> resourceOutputs,
    DurableActionAdmission resourceAdmission, DurableOperationSerialization serialization, TimeProvider clock,
    Action<InternalActionFault>? fault = null, InternalWorkloadConfiguration? configurationPreparation = null, Action<UpdateCompletionDiagnostic>? updateDiagnostic = null, IEnumerable<IDurableResourceReuseVerifier>? reuseVerifiers = null,
    IEnumerable<IInternalDeletionHandler>? deletionRegistrations = null)
{
    private readonly IInternalActionHandler[] handlers = ValidateRegistrations(registrations);
    private readonly IInternalDeletionHandler[] deletionHandlers = ValidateRegistrations(deletionRegistrations ?? [], deletion: true)
        .Cast<IInternalDeletionHandler>().ToArray();
    private readonly IProviderConfigurationCodec[] typedCodecs = codecs.ToArray();
    private static IInternalActionHandler[] ValidateRegistrations(IEnumerable<IInternalActionHandler> values, bool deletion = false)
    {
        var result = values.ToArray();
        if (result.Any(x => (x is IInternalDeletionHandler) != deletion || deletion && !x.ObservationRecovery ||
            x.Contract is null || new[] { x.Contract.Subject, x.Contract.ProviderKind, x.Contract.Configuration,
            x.Contract.Implementation, x.Contract.Action, x.Contract.InputFormat, x.Contract.OutputContract }.Any(s => string.IsNullOrWhiteSpace(s) || s.Length > 128)) ||
            result.GroupBy(x => x.Contract).Any(x => x.Count() != 1)) throw new InvalidOperationException("Ambiguous internal action registration.");
        return result;
    }
    private DateTimeOffset Now()
    {
        var at = clock.GetUtcNow(); return at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMicrosecond));
    }
    internal ValueTask<DurableOperationKey> AcceptAsync(DurablePlanCommit accepted, ProviderInput subject,
        string action, string request, CancellationToken token) => serialization.RunAsync(
            new(accepted.DeploymentId, accepted.Generation, OperationId.Create("effect-" + request)),
            () => AcceptCoreAsync(accepted, subject, action, request, null, token), token);

    internal ValueTask<T> SerializeDeploymentAsync<T>(ApplicationDeploymentId deployment, Func<ValueTask<T>> call, CancellationToken token) =>
        serialization.RunDeploymentAsync(deployment, call, token);

    // Caller owns the deployment gate. Catalog locks/uniqueness remain mandatory.
    internal async ValueTask<DurableOperationKey> AcceptCoreAsync(DurablePlanCommit accepted, ProviderInput subject,
        string action, string request, string? actor, CancellationToken token)
    {
        if (actor is not null) PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        _ = OperationId.Create(request);
        var key = new DurableOperationKey(accepted.DeploymentId, accepted.Generation, OperationId.Create("effect-" + request));
        // Metadata and exact handler checks precede Resource material preflight.
        using var reuse = await VerifyReuseAsync(key, token);
        RequireReuse(reuse);
        await using (var preflight = await contexts.CreateDbContextAsync(token))
        {
            var source = await InternalGenerationAuthority.RequireStageAsync(preflight, accepted, token);
            var candidate = await ContextAsync(preflight, source, key, subject, action, Guid.CreateVersion7(), Guid.CreateVersion7(), token);
            if (candidate.Handler.RequiresPreparedConfiguration)
                await RequireConfigurationAsync(preflight, source, token);
            var proposed = candidate.Handler.Prepare(candidate.Context);
            if (!candidate.Handler.Validate(candidate.Context, proposed)) throw new InvalidDataException("Action preparation refused.");
            if (await DurableAggregateCompletion.ReadAsync(preflight, source, token, true) is null)
            {
                var metadata = await DurableAggregateCompletion.InspectMetadataAsync(preflight, source.DeploymentId, source.Generation,
                    resourceOutputs, typedCodecs, token, resourceAdmission, internalResourceStage: true);
                var prepared = await DurableAggregateCompletion.PrepareAsync(preflight, metadata, token)
                    ?? throw new InvalidDataException("Resource-stage evidence unavailable.");
                await using var tx = await preflight.Database.BeginTransactionAsync(token);
                await DurableAggregateCompletion.LockAsync(preflight, source.DeploymentId, token);
                source = await InternalGenerationAuthority.RequireStageAsync(preflight, accepted, token);
                if (await DurableAggregateCompletion.TryAdvanceAsync(preflight, source.DeploymentId, source.Generation, token,
                    resourceOutputs, resourceAdmission, typedCodecs, prepared, internalResourceStage: true, verification: reuse) is null) throw new InvalidDataException("Resource-stage proof refused.");
                token.ThrowIfCancellationRequested(); await tx.CommitAsync(CancellationToken.None);
            }
        }
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        await DurableAggregateCompletion.LockAsync(db, deployment, token);
        var generation = await InternalGenerationAuthority.RequireStageAsync(db, accepted, token);
        await RequireReuseTransitionAsync(db, deployment, key.Generation.Value, token, reuse);
        if (!await PostgreSqlDeploymentExecutionAdmission.AllowsMutationAsync(db, deployment, key.Generation.Value, token))
            throw new InvalidDataException("Execution no longer authorizes action acceptance.");
        var proof = await DurableAggregateCompletion.ReadAsync(db, generation, token, true)
            ?? throw new InvalidDataException("Resource-stage proof unavailable.");
        var actionRow = await ReadOrPrepareIntentAsync(db, generation, proof, key, subject, action, request, actor, token);
        if (actionRow.Operation is null)
        {
            _ = await LoadAsync(db, key, token);
            return key;
        }
        await db.SaveChangesAsync(token); token.ThrowIfCancellationRequested(); await transaction.CommitAsync(CancellationToken.None);
        return key;
    }

    private sealed record PreparedIntent(DurableActionIntentRow Intent, DurableOperationRow? Operation, InternalActionContext? Context,
        IInternalActionHandler? Handler);

    private async Task<PreparedIntent> ReadOrPrepareIntentAsync(ManifestCatalogDbContext db, DeploymentGenerationRow generation,
        ResourcesReadyCheckpoint proof, DurableOperationKey key, ProviderInput subject, string action, string request, string? actor,
        CancellationToken token, WorkloadSubmitInvocation? submission = null, string actionMember = "")
    {
        var deployment = generation.DeploymentId;
        if (actionMember.StartsWith("retire:", StringComparison.Ordinal))
            throw new InvalidDataException("Only ordered withdrawal can prepare a release deletion.");
        var acceptedGraph = submission?.Graph ?? DurableOperationGraphCodec.Decode(generation.GraphJson);
        var release = acceptedGraph.WorkloadUpdate?.Document.Release;
        if (release is not null && submission is null)
            throw new InvalidDataException("Release actions require the accepted Workload submission.");
        var old = await db.ActionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == key.Generation.Value && x.RequestId == request, token);
        if (old is not null)
        {
            if (Subject(old) != subject || old.ActionContract != action || old.ActionMember != actionMember || old.OperationId != key.OperationId.Value)
                throw new InvalidDataException("Conflicting immutable action request.");
            return new(old, null, null, null);
        }
        if (submission is null && acceptedGraph.Acquisitions.WorkloadAdoption is { RequiresReplacement: true })
            throw new InvalidDataException("Replacement actions require the accepted submission.");
        var targetActions = handlers.Where(h => h is IInternalReadinessHandler).Select(h => h.Contract.Action).ToArray();
        if ((acceptedGraph.WorkloadUpdate is not null) &&
            await db.ActionIntents.AsNoTracking().AnyAsync(x => x.DeploymentId == deployment && x.Generation == generation.Generation &&
                x.SubjectKind == "Workload" && targetActions.Contains(x.ActionContract) && subject is ProviderInput.Workload && x.Component == ((ProviderInput.Workload)subject).Component.Value && x.LocalId == ((ProviderInput.Workload)subject).Id.Value, token))
            throw new InvalidDataException("An update action already owns this generation target.");
        if (actionMember.Length != 0 && (subject is not ProviderInput.Workload memberSubject ||
            WorkloadAdoptionAction.Request(memberSubject, actionMember) != request))
            throw new InvalidDataException("Invalid frozen action member request.");
        var marker = Guid.CreateVersion7(); var managed = Guid.CreateVersion7();
        var exact = await ContextAsync(db, generation, key, subject, action, marker, managed, token, submission: submission, actionMember: actionMember);
        await RequireCurrentRuntimeAsync(db, exact.Context, token);
        ManagedWorkloadRow? stable = null;
        if (subject is ProviderInput.Workload workload)
        {
            if (exact.Handler.RequiresPreparedConfiguration && exact.Configuration is null) await RequireConfigurationAsync(db, generation, token);
            // Never attach a superseded per-intent identity, even when initialization was bypassed.
            stable = await ManagedAsync(db, generation, workload, exact.Context, exact.Handler, true, token);
            managed = stable.Id;
            var installation = await InstallationAsync(db, token);
            exact = (exact.Context with { ManagedIdentity = managed, InstallationId = installation }, exact.Handler, exact.Configuration);
        }
        if (exact.Context.CompanionUpdate is not null) await RequireCurrentCompanionOriginAsync(db, generation, exact.Context, token);
        var payload = exact.Handler.Prepare(exact.Context);
        var (intent, operation) = ActionRows(generation, proof, key, subject, request, actor, actionMember, marker, managed,
            exact.Context, exact.Handler, payload, Now());
        if (subject is ProviderInput.Workload added && release?.Addition(added) is { } addition)
        {
            var frozen = submission!.Inputs.Providers.Entries[added].Placement ?? throw new InvalidDataException("Addition placement unavailable.");
            RequireAdditionAdmission(generation, proof.Id, addition, added, InternalPlacementInput.Decode(frozen).Id, stable!, intent, operation);
        }
        db.DurableOperations.Add(operation);
        db.ActionIntents.Add(intent);
        return new(intent, operation, exact.Context, exact.Handler);
    }

    private static (DurableActionIntentRow Intent, DurableOperationRow Operation) ActionRows(DeploymentGenerationRow generation,
        ResourcesReadyCheckpoint proof, DurableOperationKey key, ProviderInput subject, string request, string? actor, string actionMember,
        Guid marker, Guid managed, InternalActionContext context, IInternalActionHandler handler, string payload, DateTimeOffset at)
    {
        var deployment = generation.DeploymentId;
        if (payload.Length is 0 or > 1_048_576 || System.Text.Encoding.UTF8.GetByteCount(payload) > 1_048_576 || !handler.Validate(context, payload)) throw new InvalidDataException("Action intent refused.");
        var contract = handler.Contract;
        var operation = new DurableOperationRow
        {
            DeploymentId = deployment,
            Generation = key.Generation.Value,
            OperationId = key.OperationId.Value,
            CreatedAt = at,
            State = nameof(DurableOperationState.Pending)
        };
        var intent = new DurableActionIntentRow
        {
            DeploymentId = deployment,
            Generation = key.Generation.Value,
            OperationId = key.OperationId.Value,
            RequestId = request,
            Marker = marker,
            ManagedIdentity = managed,
            FormatVersion = 1,
            SubjectKind = subject is ProviderInput.Workload ? "Workload" : "Resource",
            Component = (subject as ProviderInput.Workload)?.Component.Value ?? "",
            LocalId = subject switch { ProviderInput.Workload w => w.Id.Value, ProviderInput.Resource r => r.Id.Value, _ => throw new InvalidDataException() },
            SubjectContract = contract.Subject,
            ProviderKind = contract.ProviderKind,
            ConfigurationContract = contract.Configuration,
            Implementation = contract.Implementation,
            ActionContract = contract.Action,
            ActionMember = actionMember,
            InputFormat = contract.InputFormat,
            OutputContract = contract.OutputContract,
            ProviderId = Guid.Parse(context.Provider.Instance.ToString()),
            ConfigurationRevision = context.Provider.Configuration.Value,
            Payload = payload,
            ObservationRecovery = handler.ObservationRecovery,
            CheckpointId = proof.Id,
            InputFingerprint = generation.Fingerprint,
            PlacementId = context.Provider.Placement is { } placement ? InternalPlacementInput.Decode(placement).Id : null,
            CreatedAt = at,
            Actor = actor
        };
        return (intent, operation);
    }

    internal ValueTask<InternalActionResult> ExecuteAsync(DurableOperationKey key, CancellationToken token) =>
        serialization.RunAsync(key, () => ExecuteCoreAsync(key, false, token), token);
    internal ValueTask<InternalActionResult> RecoverByObservationAsync(DurableOperationKey key, CancellationToken token) =>
        serialization.RunAsync(key, () => ExecuteCoreAsync(key, true, token), token);

    internal async ValueTask<InternalActionResult> ExecuteCoreAsync(DurableOperationKey key, bool observationOnly, CancellationToken token, string? actor = null)
    {
        Loaded loaded;
        await using (var db = await contexts.CreateDbContextAsync(token)) loaded = await LoadAsync(db, key, token);
        if (loaded.Operation.State == nameof(DurableOperationState.Succeeded))
        {
            var terminal = await TerminalAsync(key, loaded, token);
            return terminal;
        }
        using var reuse = await VerifyReuseAsync(key, token, operation: true);
        if (reuse.Status != ResourceReuseValidationStatus.Confirmed)
            return ReuseRefusal(reuse.Status);
        var uncertain = loaded.Operation.State is nameof(DurableOperationState.Dispatching) or nameof(DurableOperationState.NeedsAttention);
        if (!uncertain && observationOnly) return new(InternalActionOutcome.NotConfirmed, "not-dispatched");
        if (uncertain)
        {
            if (!loaded.Handler.ObservationRecovery) return new(InternalActionOutcome.NotConfirmed, "manual-recovery-required");
            if (DeploymentExecutionScope.Current is not null && loaded.Operation.State == nameof(DurableOperationState.Dispatching))
            {
                if (loaded.Context.CompanionUpdate is not null)
                {
                    await using var db = await contexts.CreateDbContextAsync(token);
                    loaded = await WithServiceScopeAsync(db, loaded, token);
                }
                var seen = await loaded.Handler.ObserveAsync(loaded.Context, loaded.Intent.Payload, token);
                return seen.Outcome == InternalActionOutcome.Confirmed
                    ? await PublishAsync(key, loaded, seen, true, token, actor, reuse, observeMarkedAttempt: true)
                    : new(InternalActionOutcome.NotConfirmed, "dispatch-pending");
            }
            await using (var db = await contexts.CreateDbContextAsync(token))
            {
                await using var tx = await db.Database.BeginTransactionAsync(token);
                await DurableAggregateCompletion.LockAsync(db, loaded.Intent.DeploymentId, token);
                loaded = await LoadAsync(db, key, token);
                if (loaded.Operation.State == nameof(DurableOperationState.Succeeded)) return await TerminalAsync(db, loaded, token);
                loaded = await WithServiceScopeAsync(db, loaded, token);
                if (loaded.Operation.State == nameof(DurableOperationState.Dispatching))
                    _ = await DurableOperationTransitions.RecoverAsync(db, key, Now(), token, reuse);
                token.ThrowIfCancellationRequested(); await tx.CommitAsync(CancellationToken.None);
            }
            // No catalog connection is retained over the API read.
            var observed = await loaded.Handler.ObserveAsync(loaded.Context, loaded.Intent.Payload, token);
            return await PublishAsync(key, loaded, observed, true, token, actor, reuse);
        }
        if (loaded.Context.Inputs.Acquisitions.WorkloadAdoption is { RequiresReplacement: true })
            return new(InternalActionOutcome.Refused, "replacement-submission-required");
        if (loaded.Operation.State is not (nameof(DurableOperationState.Pending) or nameof(DurableOperationState.Preparing))) return new(InternalActionOutcome.Refused, "terminal-failure");
        if (DeploymentExecutionScope.Current is not null)
        {
            loaded = await AdmitExternalActionAsync(key, loaded.Intent, actor, reuse, token);
        }
        else
        {
            await using (var db = await contexts.CreateDbContextAsync(token))
            {
                await using var tx = await db.Database.BeginTransactionAsync(token);
                await DurableAggregateCompletion.LockAsync(db, loaded.Intent.DeploymentId, token);
                loaded = await LoadAsync(db, key, token);
                await RequireCurrentRuntimeAsync(db, loaded.Context, token);
                var begun = await DurableOperationTransitions.BeginAsync(db, key, Now(), token, actor, reuse)
                    ?? throw new InvalidDataException("Action attempt refused.");
                token.ThrowIfCancellationRequested(); await tx.CommitAsync(CancellationToken.None);
                loaded = loaded with { Operation = begun };
            }
            await using (var db = await contexts.CreateDbContextAsync(token))
            {
                await using var tx = await db.Database.BeginTransactionAsync(token);
                await DurableAggregateCompletion.LockAsync(db, loaded.Intent.DeploymentId, token);
                var exact = await LoadAsync(db, key, token);
                await RequireCurrentRuntimeAsync(db, exact.Context, token);
                if (exact.Context.CompanionUpdate is not null)
                    loaded = loaded with { Context = (await WithServiceScopeAsync(db, exact, token)).Context };
                if (exact.Intent.Payload != loaded.Intent.Payload || !await DurableOperationTransitions.MarkerAsync(db, key,
                    loaded.Operation.CurrentAttemptId!.Value, Now(), token, reuse)) throw new InvalidDataException("Dispatch barrier refused.");
                fault?.Invoke(InternalActionFault.BeforeMarkerCommit);
                token.ThrowIfCancellationRequested(); await tx.CommitAsync(CancellationToken.None);
            }
        }
        return await DispatchAsync(key, loaded, actor, reuse, token);
    }

    private static InternalActionResult ReuseRefusal(ResourceReuseValidationStatus status) =>
        new(status == ResourceReuseValidationStatus.Connectivity ? InternalActionOutcome.Unavailable : InternalActionOutcome.Refused,
            status switch { ResourceReuseValidationStatus.Conflict => "resource-reuse-conflict", ResourceReuseValidationStatus.Connectivity => "resource-reuse-connectivity", _ => "resource-reuse-unavailable" });

    private async Task<InternalActionResult> DispatchAsync(DurableOperationKey key, Loaded loaded, string? actor,
        ResourceReuseValidationResult reuse, CancellationToken token)
    {
        fault?.Invoke(InternalActionFault.AfterMarkerCommit);
        var result = await loaded.Handler.ExecuteAsync(loaded.Context, loaded.Intent.Payload, token);
        fault?.Invoke(InternalActionFault.AfterExternalResult);
        if (result.Outcome == InternalActionOutcome.Confirmed)
            return await PublishAsync(key, loaded, result, false, token, actor, reuse);
        // Even a pre-send or positively rejected kernel result cannot reopen this durable barrier.
        // Keeping it uncertain is conservative and permits observation, never another write.
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await DurableAggregateCompletion.LockAsync(db, loaded.Intent.DeploymentId, token);
            _ = await LoadAsync(db, key, token);
            _ = await DurableOperationTransitions.RecoverAsync(db, key, Now(), token, reuse);
            await tx.CommitAsync(CancellationToken.None);
        }
        return result with { Receipt = null };
    }

    private async Task<Loaded> AdmitExternalActionAsync(DurableOperationKey key, DurableActionIntentRow intent, string? actor,
        ResourceReuseValidationResult reuse, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        await DurableAggregateCompletion.LockAsync(db, intent.DeploymentId, token);
        var exact = await LoadAsync(db, key, token);
        await RequireCurrentRuntimeAsync(db, exact.Context, token);
        exact = await WithServiceScopeAsync(db, exact, token);
        if (exact.Intent.Payload != intent.Payload ||
            await DurableOperationTransitions.AdmitInternalActionAsync(db, key, Now(), token, actor, reuse) is not { } admitted)
            throw new InvalidDataException("Dispatch admission refused.");
        var permit = await PostgreSqlReuseVerificationScopes.ReadUpdatedAsync(db, key, token, begun: true, verification: reuse);
        fault?.Invoke(InternalActionFault.BeforeMarkerCommit);
        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
        permit?.Apply();
        return exact with { Operation = admitted };
    }

    private async ValueTask<InternalActionResult> PublishAsync(DurableOperationKey key, Loaded dispatched, InternalActionResult result, bool observation, CancellationToken token, string? actor, ResourceReuseValidationResult verification,
        bool observeMarkedAttempt = false)
    {
        if (result.Code.Length is 0 or > 128 || result.Code.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '-' or '.')))
            throw new InvalidDataException("Invalid bounded action outcome.");
        if (observation && result.Outcome is not (InternalActionOutcome.Confirmed or InternalActionOutcome.Unavailable or InternalActionOutcome.NotConfirmed or InternalActionOutcome.Refused))
            throw new InvalidDataException("Invalid observation outcome.");
        var confirmed = result.Outcome == InternalActionOutcome.Confirmed;
        if (confirmed && (result.Receipt is null || result.Receipt.Length > 1_048_576 || System.Text.Encoding.UTF8.GetByteCount(result.Receipt) > 1_048_576 ||
            !dispatched.Handler.ValidateReceipt(dispatched.Context, dispatched.Intent.Payload, result.Receipt, observation))) throw new InvalidDataException("Action receipt refused.");
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await DurableAggregateCompletion.LockAsync(db, dispatched.Intent.DeploymentId, token);
        var loaded = await LoadAsync(db, key, token);
        if (loaded.Operation.State == nameof(DurableOperationState.Succeeded))
        {
            var terminal = await TerminalAsync(db, loaded, token);
            return terminal;
        }
        if (loaded.Operation.CurrentAttemptId != dispatched.Operation.CurrentAttemptId || loaded.Intent.Payload != dispatched.Intent.Payload)
            throw new InvalidDataException("Stale action result.");
        var attempt = loaded.Operation.CurrentAttemptId ?? throw new InvalidDataException("Missing dispatched attempt.");
        var at = Now();
        if (observation)
        {
            if (observeMarkedAttempt && loaded.Operation.State == nameof(DurableOperationState.Dispatching))
            {
                if (!confirmed || !await PostgreSqlDeploymentExecutionAdmission.AllowsMutationAsync(db, loaded.Intent.DeploymentId,
                    key.Generation.Value, token) || !await DurableOperationTransitions.RecoverAsync(db, key, at, token, verification))
                    throw new InvalidDataException("Marked attempt observation no longer authorizes confirmation.");
                loaded = await LoadAsync(db, key, token);
            }
            if (loaded.Operation.State != nameof(DurableOperationState.NeedsAttention) ||
                !await db.DurableOperationAttempts.AsNoTracking().AnyAsync(x => x.AttemptId == attempt && x.DeploymentId == loaded.Intent.DeploymentId &&
                    x.Generation == key.Generation.Value && x.OperationId == key.OperationId.Value && x.Outcome == nameof(DurableAttemptOutcome.Uncertain), token))
                throw new InvalidDataException("Observation has no uncertain dispatch authority.");
            await RecordActionObservationAsync(db, key, loaded.Intent, attempt, result, at, actor, token);
        }
        if (confirmed)
        {
            if (!loaded.Handler.ValidateReceipt(loaded.Context, loaded.Intent.Payload, result.Receipt!, observation) ||
                !await DurableOperationTransitions.ConfirmAsync(db, key, attempt, at, observation, token, verification)) throw new InvalidDataException("Action completion refused.");
            await WriteConfirmedEffectAsync(db, loaded, result.Receipt!, token);
        }
        await db.SaveChangesAsync(token);
        if (confirmed && loaded.Handler is IInternalReadinessHandler)
        {
            var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == loaded.Intent.DeploymentId && x.Generation == key.Generation.Value, token);
            _ = await CaptureSubmittedAsync(db, source, token);
            await db.SaveChangesAsync(token);
        }
        fault?.Invoke(InternalActionFault.BeforeCompletionCommit);
        token.ThrowIfCancellationRequested();
        await tx.CommitAsync(CancellationToken.None);
        fault?.Invoke(InternalActionFault.AfterCompletionCommit);
        return confirmed ? new(InternalActionOutcome.Confirmed, "confirmed", result.Receipt) : result with { Receipt = null };
    }

    private static async Task RecordActionObservationAsync(ManifestCatalogDbContext db, DurableOperationKey key,
        DurableActionIntentRow intent, Guid attempt, InternalActionResult result, DateTimeOffset at, string? actor, CancellationToken token)
    {
        var confirmed = result.Outcome == InternalActionOutcome.Confirmed;
        var ordinal = (await db.ActionObservations.Where(x => x.DeploymentId == intent.DeploymentId && x.Generation == key.Generation.Value &&
            x.OperationId == key.OperationId.Value).MaxAsync(x => (long?)x.Ordinal, token) ?? 0) + 1;
        db.ActionObservations.Add(new()
        {
            Id = Guid.CreateVersion7(),
            DeploymentId = intent.DeploymentId,
            Generation = key.Generation.Value,
            OperationId = key.OperationId.Value,
            AttemptId = attempt,
            Ordinal = ordinal,
            At = at,
            Confirmed = confirmed,
            FormatVersion = 1,
            Outcome = result.Outcome.ToString(),
            Code = result.Code,
            Receipt = confirmed ? result.Receipt : null,
            Actor = actor
        });
    }

    private static async Task WriteConfirmedEffectAsync(ManifestCatalogDbContext db, Loaded loaded, string receipt, CancellationToken token)
    {
        await AcceptIdentityAsync(db, loaded, receipt, token);
        await AcceptObjectAsync(db, loaded, receipt, token);
        db.OperationOutputs.Add(new()
        {
            DeploymentId = loaded.Intent.DeploymentId,
            Generation = loaded.Intent.Generation,
            OperationId = loaded.Intent.OperationId,
            Contract = loaded.Intent.OutputContract,
            Key = "receipt",
            Payload = receipt
        });
    }

    private async ValueTask<InternalActionResult> TerminalAsync(DurableOperationKey key, Loaded loaded, CancellationToken token)
    {
        InternalActionResult saved;
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            saved = await TerminalAsync(db, loaded, token);
            loaded = await WithServiceScopeAsync(db, loaded, token, replay: true);
        }
        if (loaded.Handler.EstablishesIdentity)
        {
            // A saved confirmation does not authorize replacement of a missing/replaced managed object.
            var observed = await loaded.Handler.ObserveAsync(loaded.Context, loaded.Intent.Payload, token);
            if (observed.Outcome != InternalActionOutcome.Confirmed || observed.Receipt is null ||
                !loaded.Handler.ValidateReceipt(loaded.Context, loaded.Intent.Payload, observed.Receipt, true)) return observed with { Receipt = null };
            var current = loaded.Handler.IdentityConfirmation(loaded.Context, loaded.Intent.Payload, observed.Receipt);
            var original = loaded.Handler.IdentityConfirmation(loaded.Context, loaded.Intent.Payload, saved.Receipt!);
            if (current is null || original is null || current.ValidationPayload != original.ValidationPayload)
                return new(InternalActionOutcome.Refused, "managed-identity-conflict");
        }
        if (loaded.Handler.ObjectConfirmation(loaded.Context, loaded.Intent.Payload, saved.Receipt!) is { } originalObject)
        {
            var observed = await loaded.Handler.ObserveAsync(loaded.Context, loaded.Intent.Payload, token);
            if (observed.Outcome != InternalActionOutcome.Confirmed || observed.Receipt is null ||
                !loaded.Handler.ValidateReceipt(loaded.Context, loaded.Intent.Payload, observed.Receipt, true) ||
                loaded.Handler.ObjectConfirmation(loaded.Context, loaded.Intent.Payload, observed.Receipt)?.Identity != originalObject.Identity)
                return new(InternalActionOutcome.Refused, "managed-object-conflict");
        }
        return saved;
    }
    private static async ValueTask<InternalActionResult> TerminalAsync(ManifestCatalogDbContext db, Loaded loaded, CancellationToken token) =>
        (await ReadTerminalAsync(db, loaded, token)).Result;

    private static async ValueTask<(InternalActionResult Result, Guid? Confirmation)> ReadTerminalAsync(ManifestCatalogDbContext db,
        Loaded loaded, CancellationToken token)
    {
        var output = await db.OperationOutputs.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == loaded.Intent.DeploymentId &&
            x.Generation == loaded.Intent.Generation && x.OperationId == loaded.Intent.OperationId, token);
        var observation = await db.ActionObservations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == loaded.Intent.DeploymentId &&
            x.Generation == loaded.Intent.Generation && x.OperationId == loaded.Intent.OperationId && x.Confirmed, token);
        var attempt = await db.DurableOperationAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.AttemptId == loaded.Operation.CurrentAttemptId, token);
        if (output is null || output.Contract != loaded.Intent.OutputContract || output.Key != "receipt" ||
            attempt is null || attempt.DeploymentId != loaded.Intent.DeploymentId || attempt.Generation != loaded.Intent.Generation || attempt.OperationId != loaded.Intent.OperationId ||
            attempt.AttemptNumber != loaded.Operation.AttemptNumber || attempt.DispatchedAt is null || attempt.FinishedAt is null ||
            (observation is null ? attempt.Outcome != nameof(DurableAttemptOutcome.Succeeded) :
                attempt.Outcome != nameof(DurableAttemptOutcome.Uncertain) || observation.AttemptId != attempt.AttemptId || observation.Receipt != output.Payload) ||
            !loaded.Handler.ValidateReceipt(loaded.Context, loaded.Intent.Payload, output.Payload, observation is not null)) throw new InvalidDataException("Terminal action evidence unavailable.");
        await ValidateIdentityAsync(db, loaded, output.Payload, token);
        await ValidateObjectAsync(db, loaded, output.Payload, token);
        return (new(InternalActionOutcome.Confirmed, "confirmed", output.Payload), observation?.Id);
    }
    internal async ValueTask<InternalActionView?> HistoryAsync(DurableOperationKey key, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        var intent = await db.ActionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == key.Generation.Value && x.OperationId == key.OperationId.Value, token);
        if (intent is null) return null;
        return new(intent, await DurableOperationTransitions.Operation(db, key).AsNoTracking().SingleAsync(token),
            await db.DurableOperationAttempts.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == key.Generation.Value && x.OperationId == key.OperationId.Value).OrderBy(x => x.AttemptNumber).ToArrayAsync(token),
            await db.ActionObservations.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == key.Generation.Value && x.OperationId == key.OperationId.Value).OrderBy(x => x.Ordinal).ToArrayAsync(token),
            await db.OperationOutputs.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == key.Generation.Value && x.OperationId == key.OperationId.Value, token));
    }
}
