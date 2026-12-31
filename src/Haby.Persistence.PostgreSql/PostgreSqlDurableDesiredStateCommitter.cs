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
    internal async ValueTask<DurableCommitResult> CommitDirectPlanAsync(DeploymentPlanId planId, string actor, CancellationToken token,
        IReadOnlyList<IInternalActionHandler>? handlers = null, bool internalComposition = false, string? replacementApproval = null)
    {
        ArgumentNullException.ThrowIfNull(planId);
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        token.ThrowIfCancellationRequested();
        var mode = internalComposition ? DeploymentAdmissionMode.Internal :
            handlers is null ? DeploymentAdmissionMode.ResourceOnly : DeploymentAdmissionMode.Operator;
        var id = Guid.Parse(planId.ToString());
        Guid? deployment;
        bool active;
        RetainedWorkloadObservation? observed = null;
        PostgreSqlDurableDeploymentPlanner.ReleaseCheck? release = null;
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var plan = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token);
            if (plan is null) return new DurableCommitResult.PlanNotFound();
            if (await ReplayDirectPlanAsync(db, plan, token) is { } replay) return replay;
            if (plan.InternalEffects && mode == DeploymentAdmissionMode.ResourceOnly)
                return new DurableCommitResult.UnsupportedShape();
            if (clock.GetUtcNow() >= plan.ExpiresAt &&
                await CommitCoreAsync(planId, actor, mode, token, replacementApproval, handlers, conflictOnly: true) is { } expired)
                return expired;
            deployment = await db.ApplicationDeployments.AsNoTracking()
                .Where(x => x.EnvironmentRecordId == plan.EnvironmentRecordId && x.ApplicationRecordId == plan.ApplicationRecordId)
                .Select(x => (Guid?)x.Id).SingleOrDefaultAsync(token);
            active = deployment is { } known && await PostgreSqlDeploymentExecutionAdmission.HasActiveAsync(db, known, token);
            try
            {
                var frozenGraph = DurableOperationGraphCodec.Decode(plan.GraphJson);
                if (frozenGraph.Acquisitions.WorkloadAdoption is { RequiresReplacement: true } || frozenGraph.WorkloadUpdate?.Document.Release is not null)
                {
                    if (mode != DeploymentAdmissionMode.Operator || frozenGraph.ReplacementApproval(planId, plan.Fingerprint) != replacementApproval)
                        return new DurableCommitResult.UnsupportedShape();
                    if (frozenGraph.WorkloadUpdate?.Document.Release is not null)
                        release = PostgreSqlDurableDeploymentPlanner.ReleaseCheck.Capture(plan);
                    var status = release is null ? await planner.CheckOperatorPlanAsync(planId, handlers!, token)
                        : await planner.CheckReleasePlanAsync(planId, handlers!, release, token);
                    if (status != DurablePlanCurrentStatus.Current)
                        return await CommitCoreAsync(planId, actor, mode, token, replacementApproval, handlers, conflictOnly: true)
                            ?? (status == DurablePlanCurrentStatus.PlanStale ? new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged)
                                : new DurableCommitResult.PlanInputUnavailable());
                }
                if (RetainedWorkloadObservation.Required(frozenGraph))
                    observed = await planner.ObserveRetainedWorkloadsAsync(plan.Inputs(), frozenGraph, handlers ?? [], token);
            }
            catch (InvalidDataException)
            {
                return await CommitCoreAsync(planId, actor, mode, token, replacementApproval, handlers, conflictOnly: true)
                    ?? new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
            }
        }
        if (deployment is null)
            return (await CommitCoreAsync(planId, actor, mode, token, replacementApproval, handlers, observed: observed, release: release))!;
        if (active && await CommitCoreAsync(planId, actor, mode, token, replacementApproval, handlers, conflictOnly: true) is { } refused)
            return refused;
        return await serialization.RunDeploymentAsync(ApplicationDeploymentId.Parse(deployment.Value.ToString()),
            async () => (await CommitCoreAsync(planId, actor, mode, token, replacementApproval, handlers, observed: observed, release: release))!, token);
    }

    private static async Task<DurableCommitResult?> ReplayDirectPlanAsync(ManifestCatalogDbContext db, DurablePlanRow plan, CancellationToken token)
    {
        var receipt = await db.DeploymentPlanCommits.AsNoTracking().SingleOrDefaultAsync(x => x.PlanId == plan.Id, token);
        if (receipt is null) return null;
        var accepted = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == receipt.DeploymentId &&
            x.Generation == receipt.Generation, token);
        if (accepted is null || !MatchesReceipt(plan, receipt, accepted, replay: true)) return new DurableCommitResult.PlanInputUnavailable();
        return new DurableCommitResult.Committed(ToCommit(receipt));
    }

    // Initial acquisition governs the original effects. A no-op Plan can refer to their
    // exact completed generation without acquiring that authority a second time.
    private static bool SameWorkloadGeneration(DurablePlanRow plan, DurableOperationGraph graph, DeploymentGenerationRow accepted) =>
        plan.InternalEffects && accepted.InternalEffects && plan.DirectExpectedGeneration == accepted.Generation &&
        graph.Acquisitions.WorkloadAdoption is null && graph.AdoptionProof.Count == 0 &&
        graph.WorkloadUpdate?.Document is
        {
            Applied: { Kind: WorkloadAppliedBaselineKind.Workload } applied,
            ReplacedDesiredGeneration: null, SupersededIncomplete: null
        } update &&
        update.Deployment == accepted.DeploymentId && update.TargetGeneration == accepted.Generation &&
        applied.Generation == accepted.Generation && applied.Plan == accepted.PlanId && applied.Fingerprint == accepted.Fingerprint &&
        accepted.Inputs().Acquisitions.Resources.SequenceEqual(graph.Acquisitions.Resources);

    internal static bool MatchesDirectReceipt(DurablePlanRow plan, DeploymentPlanCommitRow receipt, DeploymentGenerationRow accepted) =>
        MatchesReceipt(plan, receipt, accepted, replay: false);

    private static bool MatchesReceipt(DurablePlanRow plan, DeploymentPlanCommitRow receipt, DeploymentGenerationRow accepted, bool replay)
    {
        if (plan.SnapshotFormatVersion != DurableInputStorage.Version || receipt.PlanId != plan.Id ||
            accepted.DeploymentId != receipt.DeploymentId || accepted.Generation != receipt.Generation ||
            accepted.Presence != nameof(DesiredPresence.Present) || accepted.InternalEffects != plan.InternalEffects ||
            accepted.EnvironmentRecordId != plan.EnvironmentRecordId || accepted.ApplicationRecordId != plan.ApplicationRecordId ||
            accepted.RevisionNumber != plan.RevisionNumber || accepted.EnvironmentKey != plan.EnvironmentKey ||
            accepted.SnapshotFormatVersion != plan.SnapshotFormatVersion || accepted.ProviderInputsJson != plan.ProviderInputsJson ||
            accepted.ConfigurationJson != plan.ConfigurationJson) return false;
        if (accepted.PlanId == plan.Id)
            return accepted.ActorId == receipt.ActorId && accepted.AcceptedAt == receipt.CommittedAt &&
                accepted.GraphJson == plan.GraphJson && accepted.Fingerprint == plan.Fingerprint;
        if (plan.InternalEffects && !replay || plan.DirectExpectedGeneration != receipt.Generation) return false;
        try
        {
            var graph = DurableOperationGraphCodec.Decode(plan.GraphJson);
            return graph.Nodes.Count == 0 && graph.Baseline is { } baseline &&
                baseline.Deployment.ToString() == receipt.DeploymentId.ToString() && baseline.Generation == receipt.Generation &&
                baseline.Fingerprint == accepted.Fingerprint &&
                (!plan.InternalEffects || SameWorkloadGeneration(plan, graph, accepted) && plan.Inputs().Acquisitions.Equals(graph.Acquisitions));
        }
        catch (InvalidDataException) { return false; }
    }

    private async ValueTask<DurableCommitResult?> CommitCoreAsync(DeploymentPlanId planId, string actorId, DeploymentAdmissionMode mode, CancellationToken cancellationToken,
        string? replacementApproval, IReadOnlyList<IInternalActionHandler>? handlers = null,
        bool conflictOnly = false, RetainedWorkloadObservation? observed = null,
        PostgreSqlDurableDeploymentPlanner.ReleaseCheck? release = null)
    {
        ArgumentNullException.ThrowIfNull(planId);
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actorId);
        cancellationToken.ThrowIfCancellationRequested();
        var requestedPlanId = Guid.Parse(planId.ToString());
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);

        var direct = await context.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == requestedPlanId, cancellationToken);
        if (direct is null) return new DurableCommitResult.PlanNotFound();
        DurablePlanningInputs directInputs;
        try { directInputs = direct.Inputs(); }
        catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }
        if (directInputs.Acquisitions.Resources.Any(x => x.Mode != ResourceAcquisitionMode.Provision))
            await AcquisitionMutationGate.LockAsync(context, direct.EnvironmentRecordId, direct.ApplicationRecordId, cancellationToken);
        var gate = $"haby-deployment:{direct.EnvironmentRecordId:N}:{direct.ApplicationRecordId:N}";
        await context.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({gate}, 0))", cancellationToken);
        await context.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM deployment_plans WHERE id = {requestedPlanId} FOR UPDATE", cancellationToken);
        var plan = (await context.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == requestedPlanId, cancellationToken))!;
        if (plan is null) return new DurableCommitResult.PlanNotFound();
        if (await ReplayDirectPlanAsync(context, plan, cancellationToken) is { } replay) return replay;
        if (clock.GetUtcNow() >= plan.ExpiresAt) return new DurableCommitResult.Expired();
        if (plan.InternalEffects && mode == DeploymentAdmissionMode.ResourceOnly)
            return new DurableCommitResult.UnsupportedShape();
        var internalEffects = plan.InternalEffects;
        DeploymentPlanningProposal change;
        WorkloadUpdateDocument? proposedUpdate;
        try
        {
            var proposal = PostgreSqlDurableDeploymentPlanner.ToPlan(plan);
            if (proposal.Graph.ReplacementApproval(proposal.Id, proposal.Fingerprint) != replacementApproval)
                return new DurableCommitResult.UnsupportedShape();
            change = PostgreSqlDurableDeploymentPlanner.DirectPlanProposal(proposal);
            proposedUpdate = proposal.Graph.WorkloadUpdate?.Document;
        }
        catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }
        var correctiveIntent = change.CorrectiveIntent;
        var adopting = plan.Inputs().Acquisitions.WorkloadAdoption is not null;
        if (adopting && (mode != DeploymentAdmissionMode.Operator || handlers?.Any(x => x.AdoptionEffectRole == "target") != true))
            return new DurableCommitResult.PlanInputUnavailable();
        var actual = await context.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row =>
            row.EnvironmentRecordId == change.EnvironmentRecordId &&
            row.ApplicationRecordId == change.ApplicationRecordId, cancellationToken);
        var activeExecution = false;
        var handoff = proposedUpdate?.SupersededIncomplete?.Handoff;
        var activeHandoff = handoff is { Execution: not null, ReleasedAt: null };
        DeploymentGenerationRow? replaced = null;
        if (actual is not null)
        {
            await DurableAggregateCompletion.LockAsync(context, actual.Id, cancellationToken);
            activeExecution = await PostgreSqlDeploymentExecutionAdmission.HasActiveAsync(context, actual.Id, cancellationToken);
            if (await InternalDurableActions.HasPendingMaintenanceAsync(context, actual.Id, cancellationToken))
                return new DurableCommitResult.ExecutionInProgress();
            actual = await context.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == actual.Id, cancellationToken);
            if (!PostgreSqlDurableDeploymentPlanner.Matches(change, actual)) return new DurableCommitResult.PlanStale(PlanCommitStaleReason.DeploymentPreconditionChanged);
            if (activeHandoff && !activeExecution) return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
            if (activeExecution && !activeHandoff && (internalEffects || correctiveIntent is not null ||
                !await CouldRecordUnchangedAsync(context, actual, plan, cancellationToken)))
                return new DurableCommitResult.ExecutionInProgress();
        }
        if (conflictOnly) return null;
        if ((proposedUpdate?.Release is null) != (release is null) ||
            release is not null && (mode != DeploymentAdmissionMode.Operator || !plan.InternalEffects ||
                plan.DirectReplacementFingerprint is not null || plan.DirectExpectedGeneration is not > 0 ||
                release != PostgreSqlDurableDeploymentPlanner.ReleaseCheck.Capture(plan)))
            return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
        if (!PostgreSqlDurableDeploymentPlanner.Matches(change, actual))
            return new DurableCommitResult.PlanStale(PlanCommitStaleReason.DeploymentPreconditionChanged);
        if (plan.DirectReplacementFingerprint is not null)
        {
            if (actual is null || correctiveIntent is not null)
                return new DurableCommitResult.PlanInputUnavailable();
            replaced = internalEffects ? await UnusedWorkloadReplacement.CaptureAsync(context, actual, cancellationToken)
                : await AcquisitionCorrectionRules.CaptureDirectReplacementAsync(context, actual, change, cancellationToken) ??
                    await AcquisitionCorrectionRules.CaptureMixedDirectReplacementAsync(context, actual, change, cancellationToken);
            if (replaced?.Fingerprint != plan.DirectReplacementFingerprint) return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
        }
        if (actual is not null)
        {
            // Operator admission can also receive a Resource-only Plan. It cannot replace
            // an installed Workload generation without authenticated retirement.
            if (!internalEffects && await PostgreSqlDurableDeploymentPlanner.HasWorkloadBaselineAsync(context, actual, cancellationToken))
                return new DurableCommitResult.UnsupportedShape();
            if (replaced is null && correctiveIntent is null && actual.AppliedGeneration != actual.DesiredGeneration) return new DurableCommitResult.PlanInputUnavailable();
            if (replaced is null && correctiveIntent is null && !await PostgreSqlDurableDeploymentPlanner.HasAppliedBaselineProofAsync(context, actual.Id, actual.DesiredGeneration, cancellationToken))
                return new DurableCommitResult.PlanInputUnavailable();
            await ResourceContinuity.LockAsync(context, actual.Id, cancellationToken);
        }

        DurablePlanningInputs inputs;
        DurableOperationGraph graph;
        ProviderConfigurationRevisionRow? revision = null;
        try
        {
            inputs = plan.Inputs();
            if (!inputs.Acquisitions.Equals(ResourceAcquisitionIntentCodec.Decode(change.AcquisitionIntentJson ?? throw new InvalidDataException()))) return new DurableCommitResult.PlanInputUnavailable();
            graph = DurableOperationGraphCodec.Decode(plan.GraphJson);
            if ((correctiveIntent is not null) != (graph.IncompleteSupersession is not null)) return new DurableCommitResult.PlanInputUnavailable();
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
                    return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
                var exactRevision = await context.ProviderConfigurationRevisions.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.ProviderInstanceId == alias.ProviderInstanceId && x.RevisionNumber == alias.RevisionNumber &&
                    x.EnvironmentRecordId == change.EnvironmentRecordId && x.IsSealed, cancellationToken);
                if (exactRevision is null || exactRevision.ImplementationId != frozen.Implementation.Value)
                    return new DurableCommitResult.PlanInputUnavailable();
                if (frozen.Input is ProviderInput.Resource)
                {
                    var naming = await PostgreSqlResourceNamingStore.CaptureAsync(context, change.EnvironmentRecordId, aliasName, cancellationToken);
                    if (naming.Snapshot != frozen.ResourceNaming()) return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
                }
                if (!await planner.CodecAvailableAsync(context, exactRevision, cancellationToken)) return new DurableCommitResult.PlanInputUnavailable();
            }
            // Keep the existing call shape; admission and graph verification below dispatch
            // every Resource through its complete declaration-keyed exact context.
            if (inputs.Providers.Declaration.Spec.Resources.Count != 0)
            {
                var pilot = (internalEffects ? InternalResourceStage.Project(inputs) : inputs).Providers.Entries.Values.First(x => x.Input is ProviderInput.Resource);
                var instance = Guid.Parse(pilot.Instance.ToString());
                revision = await context.ProviderConfigurationRevisions.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.ProviderInstanceId == instance && x.RevisionNumber == pilot.Configuration.Value &&
                    x.EnvironmentRecordId == change.EnvironmentRecordId && x.IsSealed, cancellationToken);
            }
        }
        catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }
        if (replaced is { InternalEffects: false } && !replaced.Inputs().Providers.Equals(inputs.Providers))
            return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
        var configurationOnly = !internalEffects && DurableActionAdmission.SupportsExportConfigurationOnly(
            inputs.Providers.Declaration.Spec, actual is not null);
        var emptyStage = configurationOnly || internalEffects && ((replaced is not null || actual is null && change.ExpectedAbsence && change.ExpectedGeneration is null) && InternalResourceStage.IsEmpty(inputs, graph) ||
            (graph.WorkloadUpdate is not null) && inputs.Providers.Declaration.Spec.Resources.Count == 0);
        if (configurationOnly && !DurableActionAdmission.IsResourceFreeStage(inputs, graph))
            return new DurableCommitResult.UnsupportedShape();
        if (revision is null && !emptyStage) return new DurableCommitResult.UnsupportedShape();
        var baselineGeneration = replaced is not null ? actual?.AppliedGeneration : actual?.DesiredGeneration;
        if (baselineGeneration is null ? graph.Baseline is not null : graph.Baseline is not { } baseline ||
            baseline.Deployment.ToString() != actual!.Id.ToString() || baseline.Generation != baselineGeneration)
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
        if (!ConfigurationPlanningCapture.SameScopes(scopes, inputs.Configuration.Scopes)) return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);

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
            graph.Nodes.Count != 0 && !InternalResourceStage.HasResourceOperations(inputs, graph) ||
            graph.RetainedResources.Count != 0 && !InternalResourceStage.ProvisionedRelease(inputs, graph) ||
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
            if (await planner.ValidateExportCommitAsync(context, inputs, graph, actual, cancellationToken) is { } refusal)
                return refusal;
            var captured = await ConfigurationPlanningCapture.CaptureAsync(context,
                new(inputs.Environment, inputs.EnvironmentKey), inputs.Revision, declaration, cancellationToken,
                ConfigurationRenderingCatalog.Empty, inputs.Configuration.RenderPins, exports: inputs.Configuration.Exports);
            if (ConfigurationPlanningCapture.ParametersChanged(inputs.Configuration.Parameters, captured.Snapshot, captured.Expansion))
                return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
            if (captured.Snapshot?.WithConnections(inputs.Configuration.Connections).Equals(inputs.Configuration) != true)
                return new DurableCommitResult.PlanInputUnavailable();
        }
        catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }

        try
        {
            if ((!emptyStage || configurationOnly && graph.Baseline is not null ||
                InternalResourceStage.RetainedOnly(inputs, graph) || InternalResourceStage.FinalReferenceRetirement(graph)) &&
                !await planner.ValidateGraphAsync(context, spec, resourceInputs, graph, cancellationToken, change))
                return graph.Baseline is null ? new DurableCommitResult.PlanInputUnavailable() : new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
        }
        catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }

        if (mode == DeploymentAdmissionMode.Operator && internalEffects &&
            (correctiveIntent is null && !await planner.OperatorWorkloadShapeAsync(context, change, replaced is null || actual?.AppliedGeneration is not null ? actual : null, inputs, graph, cancellationToken, unusedReplacement: replaced is not null) ||
            !await PostgreSqlDurableDeploymentPlanner.ValidateOperatorPinsAsync(context, plan.Id, inputs, cancellationToken)))
            return new DurableCommitResult.UnsupportedShape();

        if (internalEffects)
        {
            try
            {
                if (graph.IncompleteSupersession is not null)
                {
                    if (actual is null || correctiveIntent is null) return new DurableCommitResult.PlanInputUnavailable();
                    try
                    {
                        var recaptured = await planner.CaptureCorrectiveAsync(context, change, actual, handlers ?? [], cancellationToken);
                        RetainedWorkloadObservation.RequireMatch(observed, actual, recaptured.Inputs, recaptured.Graph);
                        if (DurableOperationGraphCodec.Fingerprint(recaptured.Inputs, recaptured.Graph) != plan.Fingerprint)
                            return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
                    }
                    catch (InvalidDataException) { return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged); }
                }
                else if (release is not null)
                {
                    // AdmitInternalWorkloadsAsync already recaptured the full release under these locks.
                    if (actual is null || !planner.CanReviewRelease(inputs, graph, PostgreSqlManifestImportStore.Rehydrate(manifestRow), cancellationToken))
                        return new DurableCommitResult.PlanInputUnavailable();
                }
                else
                {
                    var selected = await planner.SelectInternalDocumentsAsync(context, inputs, manifestRow.ApplicationVersion, handlers ?? [], cancellationToken, graph);
                    if (graph.WorkloadUpdate is { } update)
                    {
                        if (actual is null || (await planner.CaptureWorkloadUpdateAsync(context, actual, inputs, graph, manifestRow.ApplicationVersion, handlers ?? [], selected, cancellationToken, replaced?.Generation)).Fingerprint != update.Fingerprint) return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
                    }
                    else
                    {
                        // Admission validates the sealed proof against the exact catalog inputs.
                        // Live object identity is checked before any Kubernetes action.
                        if (inputs.Acquisitions.WorkloadAdoption is { } adoption &&
                            graph.AdoptionProof.Count != adoption.Members.Length)
                            return new DurableCommitResult.PlanInputUnavailable();
                        var inventory = await InitialRetirementAuthority.CaptureAsync(context, inputs, graph, replaced is null ? actual : null, selected, cancellationToken);
                        if (graph.Retirement is null || !InitialRetirementAuthority.Same(inventory, graph.Retirement)) return new DurableCommitResult.PlanInputUnavailable();
                    }
                }
            }
            catch (WorkloadUpdateRefusedException) { return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged); }
            catch (InvalidDataException) { return new DurableCommitResult.PlanInputUnavailable(); }
        }
        cancellationToken.ThrowIfCancellationRequested();
        var deploymentId = actual is null ? ApplicationDeploymentId.New() : ApplicationDeploymentId.Parse(actual.Id.ToString());
        var deploymentGuid = Guid.Parse(deploymentId.ToString());
        var committedAt = clock.GetUtcNow();
        if (committedAt >= plan.ExpiresAt) return new DurableCommitResult.Expired();
        committedAt = committedAt.AddTicks(-(committedAt.Ticks % TimeSpan.TicksPerMicrosecond));
        var generation = actual is null ? 1 : checked(actual.DesiredGeneration + 1);
        var unchanged = false;
        if (actual is not null)
        {
            var previous = await context.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == actual.Id && x.Generation == actual.DesiredGeneration, cancellationToken);
            unchanged = release is null && replaced is null && correctiveIntent is null && previous.RevisionNumber == plan.RevisionNumber && previous.ConfigurationJson == plan.ConfigurationJson &&
                previous.Inputs().Providers.Equals(inputs.Providers) &&
                graph.Nodes.Count == 0 && (previous.Inputs().Acquisitions.Equals(inputs.Acquisitions) ||
                    SameWorkloadGeneration(plan, graph, previous));
            if (unchanged) generation = actual.DesiredGeneration;
            else
            {
                if (activeExecution && !activeHandoff) return new DurableCommitResult.ExecutionInProgress();
                var releasing = activeHandoff ? handoff!.Execution : null;
                if (releasing is { } execution && await context.DeploymentExecutions.Where(row => row.DeploymentId == actual.Id &&
                    row.Generation == actual.DesiredGeneration && row.Id == execution && row.ReleasedAt == null)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.ReleasedAt, committedAt), cancellationToken) != 1)
                    return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
                var requiredApplied = correctiveIntent is not null ? (graph.WorkloadUpdate?.Document.Applied?.Generation) : replaced is not null ? actual.AppliedGeneration : (long?)actual.DesiredGeneration;
                var changed = await context.ApplicationDeployments.Where(x => x.Id == actual.Id && x.DesiredGeneration == actual.DesiredGeneration &&
                    x.AppliedGeneration == requiredApplied)
                    .ExecuteUpdateAsync(s => s.SetProperty(x => x.DesiredGeneration, generation).SetProperty(x => x.ConcurrencyToken, x => x.ConcurrencyToken + 1), cancellationToken);
                if (changed != 1) return new DurableCommitResult.PlanStale(PlanCommitStaleReason.DeploymentPreconditionChanged);
            }
        }
        if (replaced is not null)
            context.Set<UnusedWorkloadSupersessionRow>().Add(new()
            { DeploymentId = replaced.DeploymentId, Generation = replaced.Generation, SuccessorGeneration = generation });
        if (graph.WorkloadUpdate?.Document.SupersededIncomplete is not null)
            context.Set<UnusedWorkloadSupersessionRow>().Add(new()
            { DeploymentId = deploymentGuid, Generation = graph.WorkloadUpdate.Document.ReplacedDesiredGeneration!.Value, SuccessorGeneration = generation });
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
        var commit = new DeploymentPlanCommitRow
        {

            PlanId = requestedPlanId,
            DeploymentId = deploymentGuid,
            Generation = generation,
            CommittedAt = committedAt,
            ActorId = actorId
        };
        context.DeploymentPlanCommits.Add(commit);
        if (inputs.Acquisitions.Resources.Any(x => x.GroupId is not null))
        {
            var candidates = await PostgreSqlDurableDeploymentPlanner.ReadPrivateCandidateOwnersAsync(context, plan.Id, inputs, graph, cancellationToken);
            if (candidates is null || unchanged && candidates.Length > 0) return new DurableCommitResult.PlanInputUnavailable();
            var replacement = await ReferencedCredentialRefresh.FindNewAsync(context, inputs, graph, cancellationToken);
            if (replacement is not null && (unchanged ||
                !await ReferencedCredentialRefresh.PromoteAsync(context, commit, plan.Fingerprint, inputs, replacement, cancellationToken)))
                return new DurableCommitResult.PlanInputUnavailable();
            foreach (var candidate in candidates)
            {
                if (replaced is { InternalEffects: false })
                {
                    var prior = replaced.Inputs().Acquisitions.Resources.Single(x => x.Resource.Value == candidate.Resource);
                    if (prior.Credential is not { } credential || !context.HoldsAcquisitionGate(candidate.Environment, candidate.Application) ||
                        await context.ProtectedCredentialOwners.Where(x => x.Environment == candidate.Environment &&
                            x.Application == candidate.Application && x.Resource == candidate.Resource && x.Request == prior.GroupId &&
                            x.Stage == credential.Id).ExecuteUpdateAsync(set => set.SetProperty(x => x.Request, candidate.Request)
                                .SetProperty(x => x.Stage, candidate.Stage), cancellationToken) != 1)
                        return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
                    if (await context.ProtectedApplicationCredentials.Where(x => x.Id == credential.Id &&
                        x.CandidatePlan == replaced.PlanId && x.Request == prior.GroupId && x.ConfirmedReceipt == null)
                        .ExecuteDeleteAsync(cancellationToken) != 1) return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
                }
                else
                {
                    if (await context.ProtectedCredentialOwners.AsNoTracking().AnyAsync(x => x.Environment == candidate.Environment &&
                        x.Application == candidate.Application && x.Resource == candidate.Resource, cancellationToken))
                        return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
                    context.ProtectedCredentialOwners.Add(candidate);
                }
            }
        }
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
        var newAssociations = unchanged ? new Dictionary<ManifestLocalId, Guid>() : spec.Resources.Keys
            .Where(resource => !graph.ReusedResources.Any(item => item.Resource == resource))
            .ToDictionary(resource => resource, _ => Guid.CreateVersion7());
        foreach (var (resource, association) in newAssociations)
        {
            var management = new ResourceManagementRow
            {
                Id = association,
                Environment = change.EnvironmentRecordId,
                Application = change.ApplicationRecordId,
                Resource = resource.Value,
                Deployment = deploymentGuid,
                SourceGeneration = generation,
                AdmissionJson = ResourceAdmissionFactCodec.Capture(association, deploymentGuid, generation, requestedPlanId,
                    plan.Fingerprint, inputs, graph, context.ResourceProjection, resource, newAssociations),
                Origin = ResourceAcquisitionIntent.Origin(inputs.Acquisitions.Resource(resource).Mode),
                Authority = ResourceAcquisitionIntent.Authority(inputs.Acquisitions.Resource(resource).Mode)
            };
            context.ResourceManagement.Add(management);
            managementRows.Add(management);
            if (replaced is not { InternalEffects: false }) context.ResourceManagementHeads.Add(new()
            { Environment = management.Environment, Application = management.Application, Resource = management.Resource, Management = management.Id });
        }
        await context.SaveChangesAsync(cancellationToken);
        if (replaced is { InternalEffects: false })
        {
            foreach (var management in managementRows)
            {
                var old = await context.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.Environment == management.Environment && x.Application == management.Application && x.Resource == management.Resource &&
                    x.Deployment == replaced.DeploymentId && x.SourceGeneration == replaced.Generation, cancellationToken);
                if (old is null || await context.ResourceManagementHeads.Where(x => x.Environment == management.Environment &&
                    x.Application == management.Application && x.Resource == management.Resource && x.Management == old.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(x => x.Management, management.Id), cancellationToken) != 1)
                    return new DurableCommitResult.PlanStale(PlanCommitStaleReason.FrozenInputsChanged);
            }
        }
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
            row.AcceptedAt, row.ActorId)
        { Graph = graph };
    }

    private static DurablePlanCommit ToCommit(DeploymentPlanCommitRow row) => new(
        DeploymentPlanId.Parse(row.PlanId.ToString()),
        ApplicationDeploymentId.Parse(row.DeploymentId.ToString()), DeploymentGeneration.Create(row.Generation),
        row.CommittedAt, row.ActorId);
}

public static class DurableDesiredStateCommitterServiceCollectionExtensions
{
    public static IServiceCollection AddPostgreSqlDurableDesiredStateCommitter(this IServiceCollection services)
    {
        services.AddPostgreSqlDurableDeploymentPlanner();
        services.AddPostgreSqlDurableOperationJournal();
        services.TryAddSingleton<DurableOperationSerialization>();
        services.TryAddSingleton<IDurableDesiredStateCommitter, PostgreSqlDurableDesiredStateCommitter>();
        services.TryAddSingleton<IDeploymentExecutionAdmission, PostgreSqlDeploymentExecutionAdmission>();
        return services;
    }
}
