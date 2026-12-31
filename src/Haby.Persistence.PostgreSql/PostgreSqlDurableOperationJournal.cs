using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Haby.Persistence.PostgreSql;

/// <summary>
/// The durable journal behind the ADR-025 dispatch barrier. Every transition is a conditional
/// single-row update, so a stale observer can never overwrite a newer durable state. Terminal
/// rows are changed only by the separate audited recovery path; retained attempts are never
/// rewritten and reads never consult the Provider alias.
/// </summary>
public sealed class PostgreSqlDurableOperationJournal(IDbContextFactory<ManifestCatalogDbContext> contexts,
    IEnumerable<IExternalOperationOutputContract> outputContracts, IEnumerable<IProviderConfigurationCodec>? codecs = null,
    IEnumerable<IDurableResourceReuseVerifier>? reuseVerifiers = null, Func<DurableActionAdmission>? admissionFactory = null)
    : IDurableOperationJournal
{
    internal Func<DeploymentGenerationRow, CancellationToken, Task<bool>>? CheckReplacement { get; init; }

    public ValueTask<ResourceReuseValidationResult> ValidateReuseAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation,
        DurableActionAdmission admission, CancellationToken cancellationToken, OperationId? operation = null) =>
        ValidateReuseCoreAsync(deployment, generation, admission, cancellationToken, operation, false);

    internal ValueTask<ResourceReuseValidationResult> ValidateInternalReuseAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation,
        DurableActionAdmission admission, CancellationToken cancellationToken, OperationId? operation = null) =>
        ValidateReuseCoreAsync(deployment, generation, admission, cancellationToken, operation, true);

    private async ValueTask<ResourceReuseValidationResult> ValidateReuseCoreAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation,
        DurableActionAdmission admission, CancellationToken cancellationToken, OperationId? operation, bool internalResourceStage)
    {
        try
        {
            var id = Guid.Parse(deployment.ToString());
            var registrations = outputContracts.ToArray(); var typedCodecs = (codecs ?? []).ToArray();
            var provisionedDispatch = false;
            if (!internalResourceStage && DeploymentExecutionScope.Current is not null)
            {
                await using var exact = await contexts.CreateDbContextAsync(cancellationToken);
                var source = await exact.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(row =>
                    row.DeploymentId == id && row.Generation == generation.Value, cancellationToken);
                if (source is { InternalEffects: true })
                {
                    var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
                    var inputs = source.Inputs();
                    provisionedDispatch = ScopedWorkloadExecution(source, inputs, graph) &&
                        InternalResourceStage.ProvisionedRelease(inputs, graph) && graph.Nodes.Any(node => node.Id == operation);
                    internalResourceStage = provisionedDispatch || InternalResourceStage.HasReferenceReintroductions(inputs, graph);
                }
            }
            if (internalResourceStage && !provisionedDispatch)
            {
                await using var check = await contexts.CreateDbContextAsync(cancellationToken);
                // Preserve existing Provision/internal behavior. Explicit import capability is never optional.
                if (!await PostgreSqlReuseVerificationScopes.RequiresAsync(check, id, generation.Value, cancellationToken, workloadAdvance: true))
                    return new(ResourceReuseValidationStatus.Confirmed);
            }
            PostgreSqlReuseVerificationScopes.Capture? before;
            await using (var read = await contexts.CreateDbContextAsync(cancellationToken))
            await using (var snapshot = await read.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken))
            {
                before = await PostgreSqlReuseVerificationScopes.ReadAsync(read, id, generation.Value, operation, admission, registrations,
                    typedCodecs, cancellationToken, validateMaterial: true, internalResourceStage: internalResourceStage);
            }
            if (before is null) return new(ResourceReuseValidationStatus.InputUnavailable);
            if (before.Originals.Count == 0 && !internalResourceStage) return new(ResourceReuseValidationStatus.Confirmed);
            var verifiers = (reuseVerifiers ?? []).ToArray();
            if (before.Originals.Any(x => verifiers.Count(v => v.Supports(x.Accepted.Node.Action.Admission)) != 1))
                return new(ResourceReuseValidationStatus.InputUnavailable);
            var refreshed = before.Originals.Where(original => original.Target is not null).ToArray();
            if (refreshed.Length != 0)
            {
                var status = await WorkloadSubmitInvocation.ObserveGroupsAsync(refreshed, verifiers, cancellationToken);
                if (status != ResourceReuseValidationStatus.Confirmed) return new(status);
            }
            var unchanged = before.Originals.Where(original => original.Target is null).ToArray();
            if (internalResourceStage)
            {
                // The exact Workload group contract is already required at Submit.
                // Observe it once at this barrier, with the same full receipt and members.
                var status = await WorkloadSubmitInvocation.ObserveGroupsAsync(unchanged, verifiers, cancellationToken);
                if (status != ResourceReuseValidationStatus.Confirmed) return new(status);
            }
            else
            {
                foreach (var original in unchanged)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var status = await verifiers.Single(x => x.Supports(original.Accepted.Node.Action.Admission))
                        .VerifyAsync(original.Accepted, original.Receipt, cancellationToken);
                    if (status != ResourceReuseValidationStatus.Confirmed) return new(status);
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
            await DurableAggregateCompletion.LockAsync(db, id, cancellationToken);
            await ResourceContinuity.LockAsync(db, id, cancellationToken);
            var after = await PostgreSqlReuseVerificationScopes.ReadAsync(db, id, generation.Value, operation, admission, registrations, typedCodecs, cancellationToken, internalResourceStage: internalResourceStage);
            if (after is null || before.Fingerprint != after.Fingerprint || before.Operation != after.Operation || db.ReuseVerificationScopes is null)
                return new(ResourceReuseValidationStatus.InputUnavailable);
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None);
            return new(ResourceReuseValidationStatus.Confirmed,
                db.ReuseVerificationScopes.Create(id, generation.Value, operation, after, admission, registrations, typedCodecs, cancellationToken, internalResourceStage));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception e) when (e is InvalidDataException or System.Data.Common.DbException or IOException or InvalidOperationException or System.Text.Json.JsonException or ArgumentException)
        { return new(ResourceReuseValidationStatus.InputUnavailable); }
    }

    public async ValueTask<DurableGenerationProgress?> TryCompleteGenerationAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, DurableActionAdmission admission, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var id = Guid.Parse(deployment.ToString());
        try
        {
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, cancellationToken);
            var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == id && x.Generation == generation.Value, cancellationToken);
            if (source is null) return null;
            var internalStage = source.InternalEffects;
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            var inputs = source.Inputs();
            var usualStage = InternalResourceStage.HasResourceOperations(inputs, graph);
            var executionStage = internalStage && ScopedWorkloadExecution(source, inputs, graph);
            if (internalStage && !usualStage && !executionStage) return null;
            if (owner?.AppliedGeneration >= generation.Value)
                return await DurableAggregateCompletion.ReadAsync(db, source, cancellationToken, internalResourceStage: internalStage, completedRead: true) is not null
                    ? await ProgressAsync(deployment, generation, CancellationToken.None) : null;
            if (internalStage) _ = await InternalGenerationAuthority.RequireStageAsync(db, source, cancellationToken);
            // The aggregate has no operation ID. Obtain its own full protected-group
            // verification after the last operation, under this exact execution.
            using var verification = executionStage && (!usualStage || InternalResourceStage.ProvisionsAlongsideAdoption(inputs, graph))
                ? await ValidateInternalReuseAsync(deployment, generation, admission, cancellationToken)
                : await PostgreSqlReuseVerificationScopes.VerifyAsync(contexts, outputContracts, codecs ?? [], reuseVerifiers ?? [],
                    () => admission, deployment, generation, cancellationToken);
            if (verification.Status != ResourceReuseValidationStatus.Confirmed) return null;
            var metadata = await DurableAggregateCompletion.InspectMetadataAsync(db, id, generation.Value, outputContracts, codecs ?? [], cancellationToken, admission, internalResourceStage: internalStage);
            var prepared = await DurableAggregateCompletion.PrepareAsync(db, metadata, cancellationToken);
            await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
            var completed = await DurableAggregateCompletion.TryAdvanceAsync(db, id, generation.Value, cancellationToken,
                outputContracts, admission, codecs, prepared, internalResourceStage: internalStage, verification: verification);
            if (completed is null) return null;
            // Project the same exact, owner-locked state before committing it. A
            // historical or superseded source still requires the separate audit read.
            DurableGenerationProgress? progress = null;
            if (completed.Owner.DesiredGeneration == generation.Value &&
                !await db.Set<UnusedWorkloadSupersessionRow>().AsNoTracking().AnyAsync(row =>
                    row.DeploymentId == id && row.Generation == generation.Value, cancellationToken))
            {
                progress = await ProjectProgressAsync(db, deployment, generation, completed.Source, completed.Owner,
                    completed.Inputs, completed.Graph, completed.Proof, supersededBy: null, cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            await tx.CommitAsync(CancellationToken.None);
            return progress ?? await ProgressAsync(deployment, generation, CancellationToken.None);
        }
        catch (InvalidDataException) { return null; }
    }

    public async ValueTask<DurableGenerationProgress?> ProgressAsync(ApplicationDeploymentId deployment,
        DeploymentGeneration generation, CancellationToken cancellationToken)
    {
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        var id = Guid.Parse(deployment.ToString());
        var gen = await context.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(r => r.DeploymentId == id && r.Generation == generation.Value, cancellationToken);
        if (gen is null) return null;
        var inputs = gen.Inputs();
        var graph = DurableOperationGraphCodec.Decode(gen.GraphJson);
        var resourceStage = InternalResourceStage.HasResourceOperations(inputs, graph);
        var executionStage = ScopedWorkloadExecution(gen, inputs, graph);
        var directSuccessor = await context.Set<UnusedWorkloadSupersessionRow>().AsNoTracking()
            .Where(x => x.DeploymentId == id && x.Generation == generation.Value)
            .Select(x => (long?)x.SuccessorGeneration).SingleOrDefaultAsync(cancellationToken);
        if (gen.InternalEffects && !resourceStage && !executionStage && directSuccessor is null) return null;
        var owner = await context.ApplicationDeployments.AsNoTracking().SingleAsync(r => r.Id == id, cancellationToken);
        var supersededBy = directSuccessor;
        var checkpoint = directSuccessor is null ? await DurableAggregateCompletion.ReadAsync(context, gen, cancellationToken,
            internalResourceStage: gen.InternalEffects, decodedSource: (inputs, graph)) : null;
        if (directSuccessor is { } successor)
        {
            var next = await context.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == id && row.Generation == successor, cancellationToken);
            var update = DurableOperationGraphCodec.Decode(next.GraphJson).WorkloadUpdate?.Document;
            if (update?.SupersededIncomplete is { } incomplete)
            {
                var plan = await context.DurablePlans.AsNoTracking().SingleAsync(row => row.Id == next.PlanId, cancellationToken);
                var stored = await DirectResourceAdmission.ReadIncompleteCheckpointAsync(context, id, gen.Generation, incomplete, cancellationToken);
                if (incomplete.Plan != gen.PlanId || incomplete.Fingerprint != gen.Fingerprint || stored is null ||
                    !await UnusedWorkloadReplacement.IsAcceptedAsync(context, next, plan, cancellationToken))
                    throw new InvalidDataException("Superseded incomplete Resource-stage audit proof differs.");
                checkpoint = stored.Value.Proof;
            }
        }
        if (owner.AppliedGeneration >= generation.Value && checkpoint is null && supersededBy is null)
            throw new InvalidDataException("Applied generation has no Resource checkpoint.");
        return await ProjectProgressAsync(context, deployment, generation, gen, owner, inputs, graph, checkpoint,
            supersededBy, cancellationToken);
    }

    private static async Task<DurableGenerationProgress> ProjectProgressAsync(ManifestCatalogDbContext context,
        ApplicationDeploymentId deployment, DeploymentGeneration generation, DeploymentGenerationRow gen,
        ApplicationDeploymentRow owner, DurablePlanningInputs inputs, DurableOperationGraph graph,
        ResourcesReadyCheckpoint? checkpoint, long? supersededBy, CancellationToken cancellationToken)
    {
        var id = gen.DeploymentId;
        var resourceStage = InternalResourceStage.HasResourceOperations(inputs, graph);
        var executionStage = ScopedWorkloadExecution(gen, inputs, graph);
        var nodes = Array.Empty<DurableNodeProgress>();
        if (graph.Nodes.Count != 0)
        {
            if (gen.InternalEffects && !resourceStage) throw new InvalidDataException("Incomplete operation journal.");
            var operationIds = graph.Nodes.Select(node => node.Id.Value).ToArray();
            var rows = await context.DurableOperations.AsNoTracking().Where(row => row.DeploymentId == id &&
                row.Generation == generation.Value && operationIds.Contains(row.OperationId))
                .ToDictionaryAsync(row => row.OperationId, cancellationToken);
            if (rows.Count != operationIds.Length) throw new InvalidDataException("Incomplete operation journal.");

            // Operation IDs are distinct from Resource IDs. Decode their correspondence once
            // from the accepted graph, then read the exact origin rows in the same snapshot.
            var resources = graph.Nodes.Select(node => node.ResourceId.Value).Distinct(StringComparer.Ordinal).ToArray();
            var management = await context.ResourceManagement.AsNoTracking().Where(row => row.Deployment == id &&
                row.SourceGeneration == generation.Value && resources.Contains(row.Resource)).ToListAsync(cancellationToken);
            var origins = management.ToLookup(row => row.Resource, StringComparer.Ordinal);
            var currentAttempts = rows.Values.Where(row => row.CurrentAttemptId is not null).Select(row => row.CurrentAttemptId!.Value).ToArray();
            var attempts = await context.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == id &&
                row.Generation == generation.Value && currentAttempts.Contains(row.AttemptId))
                .ToDictionaryAsync(row => row.AttemptId, cancellationToken);
            var succeeded = rows.Values.Where(row => row.State == nameof(DurableOperationState.Succeeded))
                .Select(row => row.OperationId).ToHashSet(StringComparer.Ordinal);
            nodes = graph.Nodes.Select(node =>
            {
                var row = rows[node.Id.Value];
                var operation = ToOperation(new(deployment, generation, node.Id), gen, inputs, node, row,
                    origins[node.ResourceId.Value].SingleOrDefault());
                DurableAttemptOutcome? outcome = null;
                if (operation.AttemptId is { } attemptId)
                {
                    if (!attempts.TryGetValue(attemptId, out var attempt) || attempt.OperationId != node.Id.Value || attempt.AttemptNumber != row.AttemptNumber)
                        throw new InvalidDataException("Current operation attempt does not match the journal.");
                    if (attempt.Outcome is { } value) outcome = ParseOutcome(value);
                }
                return new DurableNodeProgress(operation, Array.AsReadOnly(node.Dependencies.Where(dependency => !succeeded.Contains(dependency.Value)).ToArray()), outcome);
            }).ToArray();
        }
        return new(deployment, generation, owner.DesiredGeneration, owner.AppliedGeneration, nodes)
        {
            Reused = graph.ReusedResources.Count,
            Retained = graph.RetainedResources.Count,
            Reintroduced = graph.ReusedResources.Count(x => x.Reintroduced),
            ResourcesReady = checkpoint,
            DeferredWorkloadAdvance = gen.InternalEffects && (executionStage || InternalResourceStage.IsInitialObservedAcquisition(inputs, graph)),
            ConfigurationOnly = !gen.InternalEffects && DurableActionAdmission.IsResourceFreeStage(inputs, graph),
            SupersededByGeneration = supersededBy
        };
    }

    // Admission and completion validate the full frozen stage authority. This projection
    // only selects the Resource stage of the exact admitted Workload generation.
    private static bool ScopedWorkloadExecution(DeploymentGenerationRow source, DurablePlanningInputs inputs, DurableOperationGraph graph) =>
        DeploymentExecutionScope.Current is { } scope && scope.DeploymentId == source.DeploymentId &&
        scope.Generation == source.Generation && source.InternalEffects &&
        (InternalResourceStage.HasResourceOperations(inputs, graph) ||
            InternalResourceStage.IsEmpty(inputs, graph) || graph.Retirement?.Document.Shape == "ResourceBaseline" ||
            graph.WorkloadUpdate is not null);

    public async ValueTask<DurableOperation?> FindAsync(DurableOperationKey key,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        return await ReadAsync(context, key, cancellationToken);
    }

    public async ValueTask<IReadOnlyList<DurableOperationAttempt>> FindAttemptsAsync(
        DurableOperationKey key, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var (deployment, generation, resourceId) = Identity(key);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        var rows = await context.DurableOperationAttempts.AsNoTracking()
            .Where(row => row.DeploymentId == deployment && row.Generation == generation &&
                          row.OperationId == resourceId)
            .OrderBy(row => row.AttemptNumber)
            .ToListAsync(cancellationToken);
        return rows.Select(ToAttempt).ToArray();
    }

    public async ValueTask<DurableBeginAttemptResult> TryBeginAttemptAsync(DurableOperationKey key,
        DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        DurableOperation? current;
        DeploymentGenerationRow? replacement;
        await using (var read = await contexts.CreateDbContextAsync(cancellationToken))
            (current, replacement) = await ReadCandidateAsync(read, key, cancellationToken);
        if (current is null) return new DurableBeginAttemptResult.NotFound();
        if (current.State is not (DurableOperationState.Pending or DurableOperationState.Preparing)) return new DurableBeginAttemptResult.Terminal(current);
        // Run, Resume and direct Resource commands all acquire their attempt here.
        // Never require an old live UID to read terminal history or observe an uncertain dispatch.
        if (replacement is not null && (CheckReplacement is null || !await CheckReplacement(replacement, cancellationToken)))
            return new DurableBeginAttemptResult.InputUnavailable(current);
        using var verification = await PostgreSqlReuseVerificationScopes.VerifyAsync(contexts, outputContracts, codecs ?? [], reuseVerifiers ?? [],
            admissionFactory, key.DeploymentId, key.Generation, cancellationToken, key.OperationId);
        if (verification.Status != ResourceReuseValidationStatus.Confirmed)
            return new DurableBeginAttemptResult.Terminal(await FindAsync(key, cancellationToken) ?? throw new InvalidDataException("Operation unavailable."));
        var (deployment, generation, resourceId) = Identity(key);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        var row = await DurableOperationTransitions.BeginAsync(context, key, at, cancellationToken, verification: verification);
        if (row is null)
        {
            await transaction.RollbackAsync(cancellationToken);
            var observed = await ReadAsync(context, key, cancellationToken);
            return observed is null ? new DurableBeginAttemptResult.NotFound() : new DurableBeginAttemptResult.Terminal(observed);
        }
        var operation = await ReadAsync(context, key, cancellationToken) ?? throw new InvalidDataException("Operation disappeared.");
        await transaction.CommitAsync(CancellationToken.None);
        return new DurableBeginAttemptResult.Started(operation, row.CurrentAttemptId!.Value, row.AttemptNumber);
    }

    public async ValueTask<DurableMarkerResult> TryCommitDispatchMarkerAsync(DurableOperationKey key,
        Guid attemptId, DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var local = await FindAsync(key, cancellationToken);
        if (local is null) throw new InvalidDataException("Operation is not publicly admitted.");
        if (GeneratedCredentialContracts.IsProducer(local.Node) || local.State != DurableOperationState.Preparing)
            return new DurableMarkerResult.Rejected(local);
        using var verification = await PostgreSqlReuseVerificationScopes.VerifyAsync(contexts, outputContracts, codecs ?? [], reuseVerifiers ?? [],
            admissionFactory, key.DeploymentId, key.Generation, cancellationToken, key.OperationId, attemptId);
        if (verification.Status != ResourceReuseValidationStatus.Confirmed) return new DurableMarkerResult.Rejected(local);
        var (deployment, generation, resourceId) = Identity(key);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = DeploymentExecutionScope.Current is null
            ? await context.Database.BeginTransactionAsync(cancellationToken)
            : await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        bool marked;
        try
        {
            marked = await DurableOperationTransitions.MarkerAsync(context, key, attemptId, at, cancellationToken, verification,
                referenceObservation: local.AttemptId == attemptId && local.Node.Action.Admission.Mode == ResourceAcquisitionMode.Reference);
        }
        catch (DurableOperationTransitions.ReferenceMarkerConflict conflict)
        {
            // A concurrent observer can replace Preparing after our snapshot. Never retry dispatch.
            await transaction.RollbackAsync(cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            await using var fresh = await contexts.CreateDbContextAsync(cancellationToken);
            await using var snapshot = await fresh.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
            var current = await ReadAsync(fresh, key, cancellationToken);
            if (current?.AttemptId is { } replacement && replacement != attemptId)
            {
                var attempts = await fresh.DurableOperationAttempts.AsNoTracking().Where(row =>
                    row.DeploymentId == deployment && row.Generation == generation && row.OperationId == resourceId &&
                    (row.AttemptId == attemptId || row.AttemptId == replacement)).ToArrayAsync(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                if (ProvesReplacement(local, current, attempts)) return new DurableMarkerResult.Rejected(current);
            }
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(conflict.InnerException!);
            throw;
        }
        if (!marked)
        {
            await transaction.RollbackAsync(cancellationToken);
            return new DurableMarkerResult.Rejected(await ReadAsync(context, key, cancellationToken) ?? throw new InvalidDataException("Operation disappeared."));
        }
        await transaction.CommitAsync(CancellationToken.None);
        return new DurableMarkerResult.Committed();
    }

    internal static bool ProvesReplacement(DurableOperation original, DurableOperation current, DurableOperationAttemptRow[] attempts)
    {
        if (original.State != DurableOperationState.Preparing || original.AttemptId is not { } prior || prior == Guid.Empty ||
            original.AttemptNumber <= 0 || original.DispatchedAt is not null || original.Key != current.Key ||
            original.Node.Action.Admission.Mode != ResourceAcquisitionMode.Reference ||
            current.Node.Action.Admission.Mode != ResourceAcquisitionMode.Reference ||
            current.AttemptId is not { } next || next == Guid.Empty || next == prior ||
            current.AttemptNumber <= original.AttemptNumber || attempts.Length != 2) return false;
        var (deployment, generation, operation) = Identity(original.Key);
        return attempts.All(row => row.DeploymentId == deployment && row.Generation == generation && row.OperationId == operation) &&
            attempts.Any(row => row.AttemptId == prior && row.AttemptNumber == original.AttemptNumber &&
                row.Outcome == nameof(DurableAttemptOutcome.AbandonedBeforeDispatch) && row.FinishedAt is not null && row.DispatchedAt is null) &&
            attempts.Any(row => row.AttemptId == next && row.AttemptNumber == current.AttemptNumber);
    }

    public async ValueTask<bool> TryCloseAttemptBeforeDispatchAsync(DurableOperationKey key, Guid attemptId,
        DurableAttemptOutcome outcome, DurableOperationReason? reason, DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (await FindAsync(key, cancellationToken) is null) return false;
        if ((outcome == DurableAttemptOutcome.CanceledBeforeDispatch && reason is not null) ||
            (outcome == DurableAttemptOutcome.FailedBeforeDispatch &&
             reason is not (DurableOperationReason.InputUnavailable or
                 DurableOperationReason.SecretUnavailable or DurableOperationReason.Connectivity)) ||
            outcome is not (DurableAttemptOutcome.CanceledBeforeDispatch or
                DurableAttemptOutcome.FailedBeforeDispatch))
            throw new ArgumentOutOfRangeException(nameof(outcome));
        var (deployment, generation, resourceId) = Identity(key);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (!await PostgreSqlDeploymentExecutionAdmission.AllowsMutationAsync(context, deployment, generation, cancellationToken)) return false;
        var held = await context.DurableOperations
            .Where(row => row.DeploymentId == deployment && row.Generation == generation &&
                          row.OperationId == resourceId &&
                          row.State == nameof(DurableOperationState.Preparing) &&
                          row.CurrentAttemptId == attemptId)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.ReasonCode, FormatReason(reason))
                .SetProperty(row => row.UpdatedAt, at), cancellationToken);
        if (held == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var closed = await context.DurableOperationAttempts
            .Where(row => row.AttemptId == attemptId && row.FinishedAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.FinishedAt, at)
                .SetProperty(row => row.Outcome, outcome.ToString()), cancellationToken);
        if (closed != 1) throw new InvalidOperationException("Create operation attempt is inconsistent.");
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    public async ValueTask<bool> TryFinalizeFailureAsync(DurableOperationKey key, Guid attemptId,
        DurableOperationState terminal, DurableOperationReason reason, DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (await FindAsync(key, cancellationToken) is null) return false;
        if (terminal is not (DurableOperationState.Failed or DurableOperationState.NeedsAttention))
            throw new ArgumentOutOfRangeException(nameof(terminal));
        var (deployment, generation, resourceId) = Identity(key);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (!await PostgreSqlDeploymentExecutionAdmission.AllowsMutationAsync(context, deployment, generation, cancellationToken)) return false;
        var affected = await context.DurableOperations
            .Where(row => row.DeploymentId == deployment && row.Generation == generation &&
                          row.OperationId == resourceId &&
                          row.CurrentAttemptId == attemptId &&
                          (row.State == nameof(DurableOperationState.Preparing) ||
                           row.State == nameof(DurableOperationState.Dispatching)))
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.State, terminal.ToString())
                .SetProperty(row => row.ReasonCode, FormatReason(reason))
                .SetProperty(row => row.FinalizedAt, at)
                .SetProperty(row => row.UpdatedAt, at), cancellationToken);
        if (affected == 0)
        {
            await transaction.RollbackAsync(cancellationToken);
            return false;
        }

        var outcome = MapFailureOutcome(terminal, reason);
        var closed = await context.DurableOperationAttempts
            .Where(row => row.AttemptId == attemptId && row.FinishedAt == null)
            .ExecuteUpdateAsync(setters => setters
                .SetProperty(row => row.FinishedAt, at)
                .SetProperty(row => row.Outcome, outcome.ToString()), cancellationToken);
        if (closed != 1) throw new InvalidOperationException("Create operation attempt is inconsistent.");
        if (DeploymentExecutionScope.Current is not null &&
            outcome is DurableAttemptOutcome.Conflict or DurableAttemptOutcome.ServerRejected &&
            !await context.DurableOperations.AsNoTracking().AnyAsync(row => row.DeploymentId == deployment &&
                row.Generation == generation && (row.State == nameof(DurableOperationState.Preparing) ||
                row.State == nameof(DurableOperationState.Dispatching) || row.State == nameof(DurableOperationState.NeedsAttention)), cancellationToken))
            await PostgreSqlDeploymentExecutionAdmission.ReleaseAsync(context, deployment, generation, at, cancellationToken);
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    public async ValueTask<bool> TryRecoverDispatchingAsync(DurableOperationKey key, DateTimeOffset at,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        if (await FindAsync(key, cancellationToken) is null) return false;
        var (deployment, generation, resourceId) = Identity(key);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        if (!await DurableOperationTransitions.RecoverAsync(context, key, at, cancellationToken)) return false;
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    public async ValueTask<bool> TryRecordSuccessAsync(DurableOperationKey key, Guid attemptId,
        DateTimeOffset at, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        var local = await FindAsync(key, cancellationToken);
        if (local is not null && (local.Node.RequiresExternalOutput || GeneratedCredentialContracts.IsProducer(local.Node) ||
            outputContracts.Any(c => c.Producer == local.Node.Action)))
            return false;
        if (local is null || local.State != DurableOperationState.Dispatching || local.AttemptId != attemptId) return false;
        using var verification = await PostgreSqlReuseVerificationScopes.VerifyAsync(contexts, outputContracts, codecs ?? [], reuseVerifiers ?? [],
            admissionFactory, key.DeploymentId, key.Generation, cancellationToken, key.OperationId, attemptId);
        if (verification.Status != ResourceReuseValidationStatus.Confirmed) return false;
        var (deployment, generation, resourceId) = Identity(key);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        var prepared = await DurableAggregateCompletion.PrepareAsync(context, deployment, generation, outputContracts, codecs ?? [], cancellationToken,
            pending: new(key, attemptId, null));
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
        await DurableAggregateCompletion.LockAsync(context, deployment, cancellationToken);
        if (!await DurableOperationTransitions.ConfirmAsync(context, key, attemptId, at, false, cancellationToken, verification)) return false;
        _ = await DurableAggregateCompletion.TryAdvanceConfirmedAsync(context, deployment, generation, cancellationToken, outputContracts, codecs: codecs, prepared: prepared, verification: verification);
        await transaction.CommitAsync(CancellationToken.None);
        return true;
    }

    private static async ValueTask<DurableOperation?> ReadAsync(ManifestCatalogDbContext context,
        DurableOperationKey key, CancellationToken cancellationToken) =>
        (await ReadCandidateAsync(context, key, cancellationToken)).Operation;

    private static async ValueTask<(DurableOperation? Operation, DeploymentGenerationRow? Replacement)> ReadCandidateAsync(
        ManifestCatalogDbContext context, DurableOperationKey key, CancellationToken cancellationToken)
    {
        var (deployment, generation, resourceId) = Identity(key);
        var joined = await (from operation in context.DurableOperations.AsNoTracking()
                            join gen in context.DeploymentGenerations.AsNoTracking()
                                on new { operation.DeploymentId, operation.Generation }
                                equals new { gen.DeploymentId, gen.Generation }
                            where operation.DeploymentId == deployment && operation.Generation == generation &&
                                  operation.OperationId == resourceId
                            select new { operation, gen }).SingleOrDefaultAsync(cancellationToken);
        if (joined is null) return default;
        var graph = DurableOperationGraphCodec.Decode(joined.gen.GraphJson);
        var inputs = joined.gen.Inputs();
        if (joined.gen.InternalEffects && (!InternalResourceStage.HasResourceOperations(inputs, graph) || graph.Nodes.All(n => n.Id != key.OperationId))) return default;
        var node = graph.Nodes.Single(n => n.Id == key.OperationId);
        // Historical metadata retains its original provenance; active execution is fenced separately.
        var management = await context.ResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Deployment == deployment &&
            x.Resource == node.ResourceId.Value && x.SourceGeneration == generation, cancellationToken);
        return (ToOperation(key, joined.gen, inputs, node, joined.operation, management),
            graph.Acquisitions.WorkloadAdoption is { RequiresReplacement: true } ? joined.gen : null);
    }

    private static DurableOperation ToOperation(DurableOperationKey key, DeploymentGenerationRow source, DurablePlanningInputs inputs,
        DurableOperationNode node, DurableOperationRow row, ResourceManagementRow? management)
    {
        if (source.Presence != nameof(DesiredPresence.Present))
            throw new InvalidDataException("Stored create operation is inconsistent.");
        if (management is null || management.Deployment != row.DeploymentId || management.SourceGeneration != row.Generation ||
            !ResourceContinuity.HasAcquisitionAuthority(management, inputs))
            throw new InvalidDataException("Operation has no persisted Resource authority.");
        var provider = inputs.Providers.Resource(node.ResourceId);
        return new DurableOperation(key, ParseState(row.State),
            EnvironmentRecordId.Parse(source.EnvironmentRecordId.ToString()),
            ApplicationRecordId.Parse(source.ApplicationRecordId.ToString()),
            ManifestRevisionRef.Create(ApplicationRecordId.Parse(source.ApplicationRecordId.ToString()),
                ManifestRevisionNumber.Create(source.RevisionNumber)),
            provider.Instance, provider.Configuration,
            provider.Implementation.Value, row.CreatedAt, row.UpdatedAt, ParseReason(row.ReasonCode),
            row.CurrentAttemptId, row.AttemptNumber, row.DispatchedAt, row.FinalizedAt)
        { Node = node };
    }

    private static (Guid Deployment, long Generation, string OperationId) Identity(
        DurableOperationKey key) =>
        (Guid.Parse(key.DeploymentId.ToString()), key.Generation.Value, key.OperationId.Value);

    private static DurableOperationAttempt ToAttempt(DurableOperationAttemptRow row) => new(
        row.AttemptId, row.AttemptNumber, row.StartedAt, row.DispatchedAt, row.FinishedAt,
        row.Outcome is null ? null : ParseOutcome(row.Outcome));

    private static DurableOperationState ParseState(string value) => value switch
    {
        nameof(DurableOperationState.Pending) => DurableOperationState.Pending,
        nameof(DurableOperationState.Preparing) => DurableOperationState.Preparing,
        nameof(DurableOperationState.Dispatching) => DurableOperationState.Dispatching,
        nameof(DurableOperationState.Succeeded) => DurableOperationState.Succeeded,
        nameof(DurableOperationState.Failed) => DurableOperationState.Failed,
        nameof(DurableOperationState.NeedsAttention) => DurableOperationState.NeedsAttention,
        _ => throw new InvalidDataException("Stored create operation state is unsupported.")
    };

    private static string? FormatReason(DurableOperationReason? reason) => reason switch
    {
        null => null,
        DurableOperationReason.SecretUnavailable => nameof(DurableOperationReason.SecretUnavailable),
        DurableOperationReason.Connectivity => nameof(DurableOperationReason.Connectivity),
        DurableOperationReason.Conflict => nameof(DurableOperationReason.Conflict),
        DurableOperationReason.ServerRejected => nameof(DurableOperationReason.ServerRejected),
        DurableOperationReason.UncertainAfterDispatch => nameof(DurableOperationReason.UncertainAfterDispatch),
        DurableOperationReason.InputInvalid => nameof(DurableOperationReason.InputInvalid),
        DurableOperationReason.InputUnavailable => nameof(DurableOperationReason.InputUnavailable),
        DurableOperationReason.HandlerUnavailable => nameof(DurableOperationReason.HandlerUnavailable),
        _ => throw new ArgumentOutOfRangeException(nameof(reason), "Operation reason is unsupported.")
    };

    private static DurableOperationReason? ParseReason(string? value) => value switch
    {
        null => null,
        nameof(DurableOperationReason.InputInvalid) => DurableOperationReason.InputInvalid,
        nameof(DurableOperationReason.InputUnavailable) => DurableOperationReason.InputUnavailable,
        nameof(DurableOperationReason.HandlerUnavailable) => DurableOperationReason.HandlerUnavailable,

        nameof(DurableOperationReason.SecretUnavailable) => DurableOperationReason.SecretUnavailable,
        nameof(DurableOperationReason.Connectivity) => DurableOperationReason.Connectivity,
        nameof(DurableOperationReason.Conflict) => DurableOperationReason.Conflict,
        nameof(DurableOperationReason.ServerRejected) => DurableOperationReason.ServerRejected,
        nameof(DurableOperationReason.UncertainAfterDispatch) =>
            DurableOperationReason.UncertainAfterDispatch,
        _ => throw new InvalidDataException("Stored create operation reason is unsupported.")
    };

    private static DurableAttemptOutcome ParseOutcome(string value) => value switch
    {
        nameof(DurableAttemptOutcome.Succeeded) => DurableAttemptOutcome.Succeeded,
        nameof(DurableAttemptOutcome.Conflict) => DurableAttemptOutcome.Conflict,
        nameof(DurableAttemptOutcome.ServerRejected) => DurableAttemptOutcome.ServerRejected,
        nameof(DurableAttemptOutcome.Uncertain) => DurableAttemptOutcome.Uncertain,
        nameof(DurableAttemptOutcome.CanceledBeforeDispatch) =>
            DurableAttemptOutcome.CanceledBeforeDispatch,
        nameof(DurableAttemptOutcome.AbandonedBeforeDispatch) =>
            DurableAttemptOutcome.AbandonedBeforeDispatch,
        nameof(DurableAttemptOutcome.FailedBeforeDispatch) =>
            DurableAttemptOutcome.FailedBeforeDispatch,
        _ => throw new InvalidDataException("Stored create attempt outcome is unsupported.")
    };

    private static DurableAttemptOutcome MapFailureOutcome(DurableOperationState terminal,
        DurableOperationReason reason) => (terminal, reason) switch
        {
            (DurableOperationState.NeedsAttention, _) => DurableAttemptOutcome.Uncertain,
            (DurableOperationState.Failed, DurableOperationReason.Conflict) =>
                DurableAttemptOutcome.Conflict,
            (DurableOperationState.Failed, DurableOperationReason.ServerRejected) =>
                DurableAttemptOutcome.ServerRejected,
            (DurableOperationState.Failed, _) => DurableAttemptOutcome.FailedBeforeDispatch,
            _ => throw new InvalidOperationException("Create operation terminal state is unsupported.")
        };
}

public static class DurableOperationJournalServiceCollectionExtensions
{
    public static IServiceCollection AddPostgreSqlDurableOperationJournal(this IServiceCollection services)
    {
        // Explicit typed deferred dependency: handlers depend on this journal during registry construction.
        services.TryAddSingleton<Func<DurableActionAdmission>>(p => () => p.GetRequiredService<DurableActionAdmission>());
        services.TryAddSingleton(p => new PostgreSqlDurableOperationJournal(
            p.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), p.GetServices<IExternalOperationOutputContract>(),
            p.GetServices<IProviderConfigurationCodec>(), p.GetServices<IDurableResourceReuseVerifier>(), p.GetRequiredService<Func<DurableActionAdmission>>())
        {
            CheckReplacement = (source, token) => p.GetRequiredService<PostgreSqlDurableDeploymentPlanner>()
                .CheckReplacementAsync(source, p.GetServices<IInternalActionHandler>().ToArray(), token)
        });
        services.TryAddSingleton<PostgreSqlExternalOperationOutputs>();
        services.TryAddSingleton<IExternalOperationOutputs, PostgreSqlExternalOperationOutputs>();
        services.TryAddSingleton<IConfigurationOutputEvidence, PostgreSqlExternalOperationOutputs>();
        services.TryAddSingleton<IDurableOperationJournal>(provider =>
            provider.GetRequiredService<PostgreSqlDurableOperationJournal>());
        return services;
    }

}
