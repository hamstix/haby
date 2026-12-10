using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Haby.Persistence.PostgreSql;

/// <summary>Atomically accepts initial or bounded additive desired state; execution remains explicit.</summary>
public sealed class PostgreSqlDurableDesiredStateCommitter(
    IDbContextFactory<ManifestCatalogDbContext> contexts,
    PostgreSqlDurableDeploymentPlanner planner,
    TimeProvider clock, DurableOperationSerialization serialization) : IDurableDesiredStateCommitter
{
    public ValueTask<DurableCommitResult> CommitAsync(DeploymentChangeSetId changeSetId,
        DeploymentPlanId planId, string actorId, CancellationToken cancellationToken) => CommitSerializedAsync(changeSetId, planId, actorId, DeploymentAdmissionMode.ResourceOnly, cancellationToken);

    internal ValueTask<DurableCommitResult> CommitInternalAsync(DeploymentChangeSetId change, DeploymentPlanId plan, string actor, CancellationToken token, IReadOnlyList<IInternalActionHandler>? handlers = null) =>
        CommitSerializedAsync(change, plan, actor, DeploymentAdmissionMode.Internal, token, handlers);

    internal ValueTask<DurableCommitResult> CommitOperatorAsync(DeploymentChangeSetId change, DeploymentPlanId plan, string actor, CancellationToken token, IReadOnlyList<IInternalActionHandler> handlers) =>
        CommitSerializedAsync(change, plan, actor, DeploymentAdmissionMode.Operator, token, handlers);

    private async ValueTask<DurableCommitResult> CommitSerializedAsync(DeploymentChangeSetId change, DeploymentPlanId plan, string actor,
        DeploymentAdmissionMode mode, CancellationToken token, IReadOnlyList<IInternalActionHandler>? handlers = null)
    {
        ArgumentNullException.ThrowIfNull(change); ArgumentNullException.ThrowIfNull(plan);
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor); token.ThrowIfCancellationRequested();
        Guid? deployment;
        bool active;
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var id = Guid.Parse(change.ToString());
            deployment = await (from candidate in db.DurableChangeSets.AsNoTracking()
                                join owner in db.ApplicationDeployments.AsNoTracking() on new { candidate.EnvironmentRecordId, candidate.ApplicationRecordId }
                                    equals new { owner.EnvironmentRecordId, owner.ApplicationRecordId }
                                where candidate.Id == id
                                select (Guid?)owner.Id).SingleOrDefaultAsync(token);
            active = deployment is { } known && await PostgreSqlDeploymentExecutionAdmission.HasActiveAsync(db, known, token);
        }
        // Before initial acceptance no deployment ID exists. The existing catalog
        // advisory lock still orders all competing first commits atomically.
        if (deployment is null)
            return (await CommitCoreAsync(change, plan, actor, mode, token, handlers))!;
        if (active && await CommitCoreAsync(change, plan, actor, mode, token, handlers, conflictOnly: true) is { } result)
            return result;
        return await serialization.RunDeploymentAsync(ApplicationDeploymentId.Parse(deployment.Value.ToString()),
            async () => (await CommitCoreAsync(change, plan, actor, mode, token, handlers))!, token);
    }

    private async ValueTask<DurableCommitResult?> CommitCoreAsync(DeploymentChangeSetId changeSetId,
        DeploymentPlanId planId, string actorId, DeploymentAdmissionMode mode, CancellationToken cancellationToken, IReadOnlyList<IInternalActionHandler>? handlers = null,
        bool conflictOnly = false)
    {
        ArgumentNullException.ThrowIfNull(changeSetId);
        ArgumentNullException.ThrowIfNull(planId);
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actorId);
        cancellationToken.ThrowIfCancellationRequested();
        var changeId = Guid.Parse(changeSetId.ToString());
        var requestedPlanId = Guid.Parse(planId.ToString());
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        var identity = await context.DurableChangeSets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == changeId, cancellationToken);
        if (identity is null) return new DurableCommitResult.ChangeSetNotFound();
        var adopting = identity.AcquisitionIntentJson is { } adopted && ResourceAcquisitionIntentCodec.Decode(adopted).WorkloadAdoption is not null;
        if (adopting && (mode != DeploymentAdmissionMode.Operator || handlers?.Any(x => x.AdoptionEffectRole == "target") != true))
            return new DurableCommitResult.PlanInputUnavailable();
        if (identity.ImportIntentJson is not null || identity.AcquisitionIntentJson is { } acquisitionJson &&
            ResourceAcquisitionIntentCodec.Decode(acquisitionJson).Resources.Any(x => x.Mode == ResourceAcquisitionMode.ImportUseAndRetain))
            await ImportMutationGate.LockAsync(context, identity.EnvironmentRecordId, identity.ApplicationRecordId, cancellationToken);

        // A row lock serializes retries of one ChangeSet. The advisory transaction lock
        // serializes different ExpectedAbsence ChangeSets for the same deployment key,
        // including the interval before the deployment row exists. The unique index is
        // a second database backstop. READ COMMITTED gives each post-lock read a fresh view.
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT id FROM deployment_change_sets WHERE id = {changeId} FOR UPDATE", cancellationToken);
        var change = await context.DurableChangeSets.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == changeId, cancellationToken);
        if (change is null) return new DurableCommitResult.ChangeSetNotFound();
        var correctiveIntent = CorrectiveIntentCodec.Decode(change.CorrectiveIntentJson);
        var lockKey = $"haby-deployment:{change.EnvironmentRecordId:N}:{change.ApplicationRecordId:N}";
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock(hashtextextended({lockKey}, 0))", cancellationToken);

        var internalEffects = mode == DeploymentAdmissionMode.Internal;
        var prior = await context.ChangeSetCommits.AsNoTracking()
            .SingleOrDefaultAsync(row => row.ChangeSetId == changeId, cancellationToken);
        if (prior is not null)
        {
            var accepted = await context.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == prior.DeploymentId && x.Generation == prior.Generation, cancellationToken);
            if (mode == DeploymentAdmissionMode.Operator)
            {
                var original = await context.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == prior.PlanId, cancellationToken);
                if (!OperatorReplayMatches(change, prior, original, accepted))
                    return new DurableCommitResult.PlanInputUnavailable();
                internalEffects = accepted.InternalEffects;
            }
            return accepted.InternalEffects == internalEffects ? new DurableCommitResult.Committed(ToCommit(prior)) : new DurableCommitResult.UnsupportedShape();
        }

        var plan = await context.DurablePlans.AsNoTracking()
            .SingleOrDefaultAsync(row => row.Id == requestedPlanId, cancellationToken);
        if (plan is null) return new DurableCommitResult.PlanNotFound();
        if (mode == DeploymentAdmissionMode.Operator) internalEffects = plan.InternalEffects;
        if (plan.InternalEffects != internalEffects) return new DurableCommitResult.UnsupportedShape();
        if (plan.ChangeSetId != changeId) return new DurableCommitResult.PlanDoesNotBelongToChangeSet();
        // The closure insert takes a foreign-key KEY SHARE lock on this Plan;
        // FOR UPDATE orders closure against the commit's closure check.
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT id FROM deployment_plans WHERE id = {requestedPlanId} FOR UPDATE", cancellationToken);
        if (clock.GetUtcNow() >= plan.ExpiresAt) return new DurableCommitResult.Expired();
        if (await context.DurablePlanClosures.AsNoTracking().AnyAsync(row => row.PlanId == requestedPlanId,
            cancellationToken)) return new DurableCommitResult.Closed();
        var actual = await context.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row =>
            row.EnvironmentRecordId == change.EnvironmentRecordId &&
            row.ApplicationRecordId == change.ApplicationRecordId, cancellationToken);
        var activeExecution = false;
        if (actual is not null)
        {
            await DurableAggregateCompletion.LockAsync(context, actual.Id, cancellationToken);
            activeExecution = await PostgreSqlDeploymentExecutionAdmission.HasActiveAsync(context, actual.Id, cancellationToken);
            actual = await context.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == actual.Id, cancellationToken);
            if (activeExecution && (internalEffects || correctiveIntent is not null ||
                !await CouldRecordUnchangedAsync(context, actual, plan, cancellationToken)))
                return new DurableCommitResult.ExecutionInProgress();
        }
        if (conflictOnly) return null;
        if (!PostgreSqlDurableDeploymentPlanner.Matches(change, actual))
            return new DurableCommitResult.ChangeSetStale(actual is null ? null : DeploymentGeneration.Create(actual.DesiredGeneration));
        if (change.ImportIntentJson is null && !await GenericImportIntake.ValidateAsync(context, change, cancellationToken))
            return new DurableCommitResult.PlanInputUnavailable();
        var correction = change.ImportIntentJson is null ? null : await ImportAdmissionAuthority.CorrectionAsync(context, change.Id, cancellationToken);
        if (change.ImportIntentJson is not null && !await ImportAdmissionAuthority.CanPlanAsync(context, change, correction, cancellationToken))
            return new DurableCommitResult.PlanInputUnavailable();
        if (actual is not null)
        {
            if (correctiveIntent is null && mode == DeploymentAdmissionMode.ResourceOnly && await PostgreSqlDurableDeploymentPlanner.HasWorkloadBaselineAsync(context, actual, cancellationToken)) return new DurableCommitResult.UnsupportedShape();
            if (correction is null && correctiveIntent is null && actual.AppliedGeneration != actual.DesiredGeneration) return new DurableCommitResult.PlanInputUnavailable();
            if (correction is null && correctiveIntent is null && !await PostgreSqlDurableDeploymentPlanner.HasAppliedBaselineProofAsync(context, actual.Id, actual.DesiredGeneration, cancellationToken))
                return new DurableCommitResult.PlanInputUnavailable();
            await ResourceContinuity.LockAsync(context, actual.Id, cancellationToken);
        }

        DurablePlanningInputs inputs;
        DurableOperationGraph graph;
        ProviderConfigurationRevisionRow? revision = null;
        try
        {
            inputs = plan.Inputs();
            if (!inputs.Acquisitions.Equals(ResourceAcquisitionIntentCodec.Decode(change.AcquisitionIntentJson ?? throw new InvalidDataException())) || !Equals(inputs.Import, ResourceImportIntentCodec.Decode(change.ImportIntentJson))) return new DurableCommitResult.PlanInputUnavailable();
            graph = DurableOperationGraphCodec.Decode(plan.GraphJson);
            if ((correctiveIntent is not null) != (graph.Correction is not null)) return new DurableCommitResult.PlanInputUnavailable();
            if (graph.WorkloadUpdate is not null && mode == DeploymentAdmissionMode.ResourceOnly) return new DurableCommitResult.UnsupportedShape();
            var environment = await context.Environments.AsNoTracking().SingleOrDefaultAsync(x =>
                x.Id == change.EnvironmentRecordId, cancellationToken);
            if (environment is null || environment.EnvironmentId != inputs.EnvironmentKey.Value)
                return new DurableCommitResult.PlanInputUnavailable();
            // Lock all aliases in a stable order. Naming capture shares the same alias lock.
            foreach (var frozen in inputs.Providers.Entries.Values.OrderBy(x => x.Alias.Value, StringComparer.Ordinal))
            {
                var aliasName = frozen.Alias.Value;
                await context.Database.ExecuteSqlInterpolatedAsync(
                    $"SELECT environment_record_id FROM provider_aliases WHERE environment_record_id = {change.EnvironmentRecordId} AND alias = {aliasName} FOR SHARE", cancellationToken);
                var alias = await context.ProviderAliases.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.EnvironmentRecordId == change.EnvironmentRecordId && x.Alias == aliasName, cancellationToken);
                if (alias is null) return new DurableCommitResult.PlanInputUnavailable();
                if (alias.ProviderInstanceId != Guid.Parse(frozen.Instance.ToString()) || alias.RevisionNumber != frozen.Configuration.Value)
                    return new DurableCommitResult.PlanStale();
                var exactRevision = await context.ProviderConfigurationRevisions.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.ProviderInstanceId == alias.ProviderInstanceId && x.RevisionNumber == alias.RevisionNumber &&
                    x.EnvironmentRecordId == change.EnvironmentRecordId && x.IsSealed, cancellationToken);
                if (exactRevision is null || exactRevision.ImplementationId != frozen.Implementation.Value)
                    return new DurableCommitResult.PlanInputUnavailable();
                if (frozen.Input is ProviderInput.Resource)
                {
                    var naming = await PostgreSqlResourceNamingStore.CaptureAsync(context, change.EnvironmentRecordId, aliasName, cancellationToken);
                    if (naming.Snapshot != frozen.ResourceNaming()) return new DurableCommitResult.PlanStale();
                }
                if (!await planner.CodecAvailableAsync(context, exactRevision, cancellationToken)) return new DurableCommitResult.PlanInputUnavailable();
            }
            // Keep the existing call shape; admission and graph verification below dispatch
            // every Resource through its complete declaration-keyed exact context.
            if (!(internalEffects && inputs.Configuration!.Manifest.Spec.Resources.Count == 0))
            {
                var pilot = (internalEffects ? InternalResourceStage.Project(inputs) : inputs).Providers.Entries.Values.First(x => x.Input is ProviderInput.Resource);
                var instance = Guid.Parse(pilot.Instance.ToString());
                revision = await context.ProviderConfigurationRevisions.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.ProviderInstanceId == instance && x.RevisionNumber == pilot.Configuration.Value &&
                    x.EnvironmentRecordId == change.EnvironmentRecordId && x.IsSealed, cancellationToken);
            }
        }
        catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }
        var emptyStage = internalEffects && (actual is null && change.ExpectedAbsence && change.ExpectedGeneration is null && InternalResourceStage.IsEmpty(inputs, graph) ||
            (graph.WorkloadUpdate is not null || graph.Correction is not null) && inputs.Providers.Declaration.Spec.Resources.Count == 0);
        if (revision is null && !emptyStage) return new DurableCommitResult.UnsupportedShape();
        if (correction is not null ? graph.Baseline is not null : actual is null ? graph.Baseline is not null : graph.Baseline is not { } baseline ||
            baseline.Deployment.ToString() != actual.Id.ToString() || baseline.Generation != actual.DesiredGeneration)
            return new DurableCommitResult.PlanInputUnavailable();
        if (plan.EnvironmentRecordId != change.EnvironmentRecordId ||
            plan.ApplicationRecordId != change.ApplicationRecordId || plan.RevisionNumber != change.RevisionNumber ||
            plan.EnvironmentKey != inputs.EnvironmentKey.Value ||
            plan.Fingerprint != DurableOperationGraphCodec.Fingerprint(inputs, graph))
            return new DurableCommitResult.PlanInputUnavailable();

        IReadOnlyList<ConfigurationPlanningScope> scopes;
        try
        {
            scopes = await ConfigurationPlanningCapture.ReadScopesAsync(context,
                new(inputs.Environment, inputs.EnvironmentKey), inputs.Configuration!.Manifest, cancellationToken);
        }
        catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }
        if (!ConfigurationPlanningCapture.SameScopes(scopes, inputs.Configuration.Scopes)) return new DurableCommitResult.PlanStale();

        var manifestRow = await context.Revisions.AsNoTracking().SingleOrDefaultAsync(row =>
            row.ApplicationRecordId == change.ApplicationRecordId &&
            row.LocalRevisionNumber == change.RevisionNumber, cancellationToken);
        if (manifestRow is null) return new DurableCommitResult.PlanInputUnavailable();
        NormalizedApplicationManifest declaration;
        try
        {
            declaration = NormalizedSnapshotCodec.Decode(manifestRow.Snapshot, manifestRow.InputApiVersion,
                manifestRow.NormalizedModelVersion, manifestRow.ApplicationId, manifestRow.SnapshotFormatVersion);
        }
        catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }
        var resourceInputs = internalEffects ? InternalResourceStage.Project(inputs) : inputs;
        var spec = internalEffects ? resourceInputs.Configuration!.Manifest.Spec : declaration.Spec;
        if (internalEffects && ((!emptyStage && actual is null && !InternalResourceStage.IsInitialWithResources(inputs, graph)) ||
            graph.Nodes.Count != 0 && !InternalResourceStage.IsInitialWithResources(inputs, graph) || graph.RetainedResources.Count != 0 ||
            !await planner.ValidateInternalProvidersAsync(context, inputs, cancellationToken) ||
            !await planner.AdmitInternalWorkloadsAsync(context, inputs, manifestRow.ApplicationVersion, handlers ?? [], cancellationToken, graph)))
            return new DurableCommitResult.PlanInputUnavailable();
        if (!emptyStage)
        {
            if (!DurableActionAdmission.SupportsPilotShape(spec)) return new DurableCommitResult.UnsupportedShape();
            var admitted = await planner.AdmitAsync(context, spec, revision!, resourceInputs, cancellationToken);
            if (admitted == DurablePlanStatus.UnsupportedShape) return new DurableCommitResult.UnsupportedShape();
            if (admitted != DurablePlanStatus.Planned) return new DurableCommitResult.PlanInputUnavailable();
        }

        if (!planner.SupportsRendering(inputs.Configuration) || !declaration.Equals(inputs.Configuration.Manifest)) return new DurableCommitResult.PlanInputUnavailable();
        try
        {
            var captured = await ConfigurationPlanningCapture.CaptureAsync(context,
                new(inputs.Environment, inputs.EnvironmentKey), inputs.Revision, declaration, cancellationToken, ConfigurationRenderingCatalog.Empty, inputs.Configuration.RenderPins);
            if (captured.Snapshot is null || !captured.Snapshot.Equals(inputs.Configuration)) return new DurableCommitResult.PlanInputUnavailable();
        }
        catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }

        try
        {
            if (!emptyStage && !await planner.ValidateGraphAsync(context, spec, revision!, resourceInputs, graph, cancellationToken))
                return graph.Baseline is null ? new DurableCommitResult.PlanInputUnavailable() : new DurableCommitResult.PlanStale();
        }
        catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }

        if (mode == DeploymentAdmissionMode.Operator && internalEffects &&
            (correctiveIntent is null && !await planner.OperatorWorkloadShapeAsync(context, change, actual, inputs, graph, cancellationToken) ||
            !await PostgreSqlDurableDeploymentPlanner.ValidateOperatorPinsAsync(context, plan.Id, inputs, cancellationToken)))
            return new DurableCommitResult.UnsupportedShape();

        if (internalEffects)
        {
            try
            {
                var selected = await planner.SelectInternalDocumentsAsync(context, inputs, manifestRow.ApplicationVersion, handlers ?? [], cancellationToken, graph);
                if (graph.Correction is { } corrective)
                {
                    if (actual is null || correctiveIntent is null) return new DurableCommitResult.PlanInputUnavailable();
                    var recaptured = await planner.CaptureCorrectiveAsync(context, change, actual, handlers ?? [], cancellationToken);
                    if (recaptured.Graph.Correction?.Fingerprint != corrective.Fingerprint ||
                        DurableOperationGraphCodec.Fingerprint(recaptured.Inputs, recaptured.Graph) != plan.Fingerprint) return new DurableCommitResult.PlanStale();
                }
                else if (graph.WorkloadUpdate is { } update)
                {
                    if (actual is null || (await planner.CaptureWorkloadUpdateAsync(context, actual, inputs, graph, manifestRow.ApplicationVersion, handlers ?? [], selected, cancellationToken)).Fingerprint != update.Fingerprint) return new DurableCommitResult.PlanStale();
                    var previous = await context.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == actual.Id && x.Generation == actual.DesiredGeneration, cancellationToken);
                    if (DurableOperationGraphCodec.Decode(previous.GraphJson).WorkloadUpdate is not null)
                        await UpdateRetirementCompletion.CaptureObjectsAsync(context, previous, clock.GetUtcNow(), cancellationToken);
                }
                else
                {
                    if (adopting)
                    {
                        if (graph.AdoptionProof.Count == 0) return new DurableCommitResult.PlanInputUnavailable();
                        var observed = await planner.CaptureAdoptionAsync(context, inputs, manifestRow.ApplicationVersion, handlers ?? [], cancellationToken);
                        if (!observed.SequenceEqual(graph.AdoptionProof)) return new DurableCommitResult.PlanStale();
                    }
                    var inventory = await InitialRetirementAuthority.CaptureAsync(context, inputs, graph, actual, selected, cancellationToken);
                    if (graph.Retirement is null || !InitialRetirementAuthority.Same(inventory, graph.Retirement)) return new DurableCommitResult.PlanInputUnavailable();
                }
            }
            catch (WorkloadUpdateRefusedException) { return new DurableCommitResult.PlanStale(); }
            catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var deploymentId = actual is null ? ApplicationDeploymentId.New() : ApplicationDeploymentId.Parse(actual.Id.ToString());
        var deploymentGuid = Guid.Parse(deploymentId.ToString());
        var committedAt = clock.GetUtcNow();
        committedAt = committedAt.AddTicks(-(committedAt.Ticks % TimeSpan.TicksPerMicrosecond));
        var generation = actual is null ? 1 : checked(actual.DesiredGeneration + 1);
        var unchanged = false;
        if (actual is not null)
        {
            var previous = await context.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == actual.Id && x.Generation == actual.DesiredGeneration, cancellationToken);
            unchanged = correction is null && correctiveIntent is null && previous.RevisionNumber == plan.RevisionNumber && previous.ConfigurationJson == plan.ConfigurationJson &&
                previous.Inputs().Providers.Equals(inputs.Providers);
            if (unchanged) generation = actual.DesiredGeneration;
            else
            {
                if (activeExecution) return new DurableCommitResult.ExecutionInProgress();
                var requiredApplied = correctiveIntent is not null ? graph.Correction!.Document.LastApplied : correction is not null ? null : (long?)actual.DesiredGeneration;
                var changed = await context.ApplicationDeployments.Where(x => x.Id == actual.Id && x.DesiredGeneration == actual.DesiredGeneration &&
                    x.AppliedGeneration == requiredApplied)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.DesiredGeneration, generation).SetProperty(x => x.ConcurrencyToken, x => x.ConcurrencyToken + 1), cancellationToken);
                if (changed != 1) return new DurableCommitResult.ChangeSetStale(DeploymentGeneration.Create(actual.DesiredGeneration));
            }
        }
        if (actual is null)
            context.ApplicationDeployments.Add(new ApplicationDeploymentRow
            {
                Id = deploymentGuid,
                EnvironmentRecordId = change.EnvironmentRecordId,
                ApplicationRecordId = change.ApplicationRecordId,
                DesiredGeneration = 1,
                AppliedGeneration = null,
                ConcurrencyToken = 1
            });
        if (!unchanged) context.DeploymentGenerations.Add(new DeploymentGenerationRow
        {
            InternalEffects = internalEffects,
            DeploymentId = deploymentGuid,
            Generation = generation,
            Presence = nameof(DesiredPresence.Present),
            ChangeSetId = changeId,
            PlanId = requestedPlanId,
            ApplicationRecordId = change.ApplicationRecordId,
            RevisionNumber = change.RevisionNumber,
            EnvironmentRecordId = change.EnvironmentRecordId,
            EnvironmentKey = inputs.EnvironmentKey.Value,
            SnapshotFormatVersion = DurableInputStorage.Version,
            ProviderInputsJson = plan.ProviderInputsJson,
            Fingerprint = plan.Fingerprint,
            GraphJson = plan.GraphJson,
            ConfigurationJson = plan.ConfigurationJson,
            AcceptedAt = committedAt,
            ActorId = actorId
        });
        var commit = new ChangeSetCommitRow
        {
            ChangeSetId = changeId,
            PlanId = requestedPlanId,
            DeploymentId = deploymentGuid,
            Generation = generation,
            CommittedAt = committedAt,
            ActorId = actorId
        };
        context.ChangeSetCommits.Add(commit);
        if (!unchanged) foreach (var node in graph.Nodes)
            context.DurableOperations.Add(new DurableOperationRow
            {
                DeploymentId = deploymentGuid,
                Generation = generation,
                OperationId = node.Id.Value,
                State = nameof(DurableOperationState.Pending),
                CreatedAt = committedAt
            });
        var managementRows = new List<ResourceManagementRow>();
        if (!unchanged) foreach (var resource in spec.Resources.Keys.Where(r => !graph.ReusedResources.Any(x => x.Resource == r)))
        {
            var management = new ResourceManagementRow
            {
                Id = Guid.CreateVersion7(),
                Environment = change.EnvironmentRecordId,
                Application = change.ApplicationRecordId,
                Resource = resource.Value,
                Deployment = deploymentGuid,
                SourceGeneration = generation,
                Origin = ResourceAcquisitionIntent.Origin(inputs.Acquisitions.Resource(resource).Mode),
                Authority = ResourceAcquisitionIntent.Authority(inputs.Acquisitions.Resource(resource).Mode)
            };
            context.ResourceManagement.Add(management);
            managementRows.Add(management);
            if (correction is null) context.ResourceManagementHeads.Add(new()
            { Environment = management.Environment, Application = management.Application, Resource = management.Resource, Management = management.Id });
        }
        await context.SaveChangesAsync(cancellationToken);
        if (correction is not null && !await ImportCorrectionCommit.ApplyAsync(context, correction, commit, managementRows, cancellationToken))
            return new DurableCommitResult.PlanInputUnavailable();
        if (change.ImportIntentJson is null && !await GenericImportIntake.AcceptCorrectionsAsync(context, change, commit, cancellationToken))
            return new DurableCommitResult.PlanInputUnavailable();
        cancellationToken.ThrowIfCancellationRequested();
        await transaction.CommitAsync(CancellationToken.None);
        return new DurableCommitResult.Committed(ToCommit(commit));
    }

    private static async Task<bool> CouldRecordUnchangedAsync(ManifestCatalogDbContext db, ApplicationDeploymentRow owner,
        DurablePlanRow plan, CancellationToken token)
    {
        if (owner.AppliedGeneration != owner.DesiredGeneration) return false;
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(row =>
            row.DeploymentId == owner.Id && row.Generation == owner.DesiredGeneration, token);
        if (source is null || source.InternalEffects || source.RevisionNumber != plan.RevisionNumber ||
            source.ConfigurationJson != plan.ConfigurationJson) return false;
        try { return source.Inputs().Providers.Equals(plan.Inputs().Providers); }
        catch (InvalidDataException) { return false; }
    }

    public async ValueTask<DurableChangeSetCommit?> FindCommitAsync(DeploymentChangeSetId changeSetId,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(changeSetId);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        var id = Guid.Parse(changeSetId.ToString());
        var row = await context.ChangeSetCommits.AsNoTracking()
            .SingleOrDefaultAsync(item => item.ChangeSetId == id, cancellationToken);
        return row is null ? null : ToCommit(row);
    }

    public async ValueTask<DurableDesiredGeneration?> FindGenerationAsync(ApplicationDeploymentId deploymentId,
        DeploymentGeneration generation, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(deploymentId);
        ArgumentNullException.ThrowIfNull(generation);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        var id = Guid.Parse(deploymentId.ToString());
        var row = await context.DeploymentGenerations.AsNoTracking()
            .SingleOrDefaultAsync(item => item.DeploymentId == id && item.Generation == generation.Value,
                cancellationToken);
        return row is null ? null : ToDesiredGeneration(row, deploymentId, generation);
    }

    internal static DurableDesiredGeneration ToDesiredGeneration(DeploymentGenerationRow row,
        ApplicationDeploymentId deploymentId, DeploymentGeneration generation)
    {
        if (row.Presence != nameof(DesiredPresence.Present))
            throw new InvalidDataException("Generation presence is unsupported.");
        var inputs = row.Inputs();
        var graph = DurableOperationGraphCodec.Decode(row.GraphJson);
        if (row.Fingerprint != DurableOperationGraphCodec.Fingerprint(inputs, graph))
            throw new InvalidDataException("Generation snapshot is inconsistent.");
        return new(deploymentId, generation, DesiredPresence.Present, inputs, DeploymentPlanId.Parse(row.PlanId.ToString()),
            DeploymentChangeSetId.Parse(row.ChangeSetId.ToString()), row.AcceptedAt, row.ActorId)
        { Graph = graph };
    }

    // Pure retained-receipt policy; the transaction still owns all catalog reads and retry ordering.
    internal static bool OperatorReplayMatches(DurableChangeSetRow change, ChangeSetCommitRow prior, DurablePlanRow? original, DeploymentGenerationRow accepted)
    {
        if (original is null || original.Id != prior.PlanId || original.ChangeSetId != change.Id || prior.ChangeSetId != change.Id ||
            accepted.DeploymentId != prior.DeploymentId || accepted.Generation != prior.Generation || accepted.Presence != nameof(DesiredPresence.Present) ||
            original.EnvironmentRecordId != change.EnvironmentRecordId || original.ApplicationRecordId != change.ApplicationRecordId || original.RevisionNumber != change.RevisionNumber ||
            accepted.EnvironmentRecordId != change.EnvironmentRecordId || accepted.ApplicationRecordId != change.ApplicationRecordId || accepted.RevisionNumber != change.RevisionNumber ||
            original.InternalEffects != accepted.InternalEffects || original.SnapshotFormatVersion != accepted.SnapshotFormatVersion || original.EnvironmentKey != accepted.EnvironmentKey ||
            original.ProviderInputsJson != accepted.ProviderInputsJson || original.ConfigurationJson != accepted.ConfigurationJson) return false;
        if (accepted.ChangeSetId == change.Id && accepted.PlanId == prior.PlanId)
            return accepted.ActorId == prior.ActorId && accepted.AcceptedAt == prior.CommittedAt &&
                accepted.Fingerprint == original.Fingerprint && accepted.GraphJson == original.GraphJson;
        // A Resource-only no-op has its OWN immutable receipt and Plan, pointing to
        // an older generation. Its actor/time must never replace that generation's creation audit.
        // No Workload no-op authority is introduced; historical replay does not check live aliases.
        if (accepted.InternalEffects || accepted.ChangeSetId == change.Id || accepted.PlanId == prior.PlanId ||
            change.ExpectedAbsence || change.ExpectedGeneration != prior.Generation) return false;
        try
        {
            var graph = DurableOperationGraphCodec.Decode(original.GraphJson);
            return graph.Nodes.Count == 0 && graph.Baseline is { } baseline &&
                baseline.Deployment.ToString() == prior.DeploymentId.ToString() && baseline.Generation == prior.Generation && baseline.Fingerprint == accepted.Fingerprint;
        }
        catch (InvalidDataException) { return false; }
    }

    private static DurableChangeSetCommit ToCommit(ChangeSetCommitRow row) => new(
        DeploymentChangeSetId.Parse(row.ChangeSetId.ToString()), DeploymentPlanId.Parse(row.PlanId.ToString()),
        ApplicationDeploymentId.Parse(row.DeploymentId.ToString()), DeploymentGeneration.Create(row.Generation),
        row.CommittedAt, row.ActorId);
}

public static class DurableDesiredStateCommitterServiceCollectionExtensions
{
    public static IServiceCollection AddPostgreSqlDurableDesiredStateCommitter(this IServiceCollection services)
    {
        services.AddPostgreSqlDurableDeploymentPlanner();
        services.AddPostgreSqlDurableOperationQuery();
        services.TryAddSingleton<DurableOperationSerialization>();
        services.TryAddSingleton<IDurableDesiredStateCommitter, PostgreSqlDurableDesiredStateCommitter>();
        services.TryAddSingleton<IDeploymentExecutionAdmission, PostgreSqlDeploymentExecutionAdmission>();
        return services;
    }
}
