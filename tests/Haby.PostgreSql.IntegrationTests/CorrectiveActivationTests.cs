using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Haby.Kubernetes;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task ApplicationVersion_only_corrective_input_is_significant_with_executable_initial_CREATE_continuation()
    {
        JsonNode? envelope = null;
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => envelope = e.DeepClone());
        var audit = new SupersededGenerationReads { MeasureRows = true, MeasureInitialGeneration = true };
        await using var services = Services(scenario.Connection, scenario.Time, commandInterceptor: audit, internalActions: true);
        var deployment = new ConfiguredSubmissionFixture();
        var actions = await PrepareRollout(services, scenario, deployment, new IdentityFixture(), configured: false);
        var pending = await actions.AcceptAsync(scenario.Commit, RuntimeSubject, deployment.Contract.Action, "pending-version-change", default);
        var revision = await ImportUpdate(services, envelope!, "version-only-correction");
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var handlers = services.GetServices<IInternalActionHandler>().ToArray();
        Begin("Plan");
        var result = await planner.CreateDirectPlanAsync(scenario.Environment, revision,
            new DeploymentPrecondition.ExpectedGeneration(scenario.Commit.Generation), "operator", handlers, default,
            correctiveDeployment: scenario.Commit.DeploymentId);
        End();
        Assert.Equal(DurablePlanStatus.Planned, result.Status);

        var transition = Assert.IsType<WorkloadUpdateInventory>(result.Plan!.Graph.WorkloadUpdate).Document;
        Assert.Null(transition.Applied);
        Assert.Empty(transition.Members);
        var member = Assert.Single(Assert.IsType<WorkloadIncompleteSupersession>(transition.SupersededIncomplete).InitialMembers);
        Assert.Equal(pending.OperationId.Value, member.Operation);
        Assert.Equal(scenario.Commit.Generation.Value, member.AdmittedGeneration);
        Assert.Equal(member.DesiredDelta.PreviousImage, member.DesiredDelta.TargetImage);
        Begin("Commit");
        var accepted = Assert.IsType<DurableCommitResult.Committed>(await ((PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>())
            .CommitDirectPlanAsync(result.Plan.Id, "operator", default, handlers)).Commit;
        End();
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var configuration = ConfigurationPreparation(services).Preparation; var identity = new IdentityFixture();
        var continuation = ConfiguredActions(services, deployment, identity);
        var publication = new InternalRuntimePublication(contexts, configuration, continuation, scenario.Time);
        var submitter = new PostgreSqlWorkloadSubmission(contexts, configuration, continuation, new(contexts, configuration, continuation, identity.Contract.Action),
            new(publication), services.GetRequiredService<DurableOperationSerialization>(), new(), InternalDeploymentAction.Create);
        Begin("Execute");
        await AdvanceWorkloadFixtureResourcesAsync(services, accepted);
        Begin("Submit");
        var submitted = await submitter.SubmitAsync(accepted.DeploymentId, accepted.Generation, "operator", default);
        End();
        Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Stage + "/" + submitted.Reason);
        Begin("Wait");
        var ready = await BatchFacade(services, scenario, continuation, deployment, identity).WaitAsync(accepted.DeploymentId, accepted.Generation,
            "version-only-corrective-ready", "operator", new(MaximumRounds: 1), null, default);
        End();
        Assert.True(ready.CurrentReady); Assert.True(ready.CurrentApplied, ready.CompletionReason); Assert.Equal(1, deployment.Writes);
        await using var verify = await contexts.CreateDbContextAsync();
        Assert.Equal(accepted.Generation.Value, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        var original = await verify.DurableOperations.AsNoTracking().SingleAsync(x => x.Generation == scenario.Commit.Generation.Value && x.OperationId == pending.OperationId.Value);
        Assert.Equal("Pending", original.State); Assert.Equal(0, original.AttemptNumber); Assert.Null(original.DispatchedAt);
        Assert.Equal(2, await verify.DeploymentGenerations.CountAsync());
        Console.WriteLine($"Unified initial version-only audit: {audit.Totals}; outside={audit.Outside}; historicalCandidates={audit.Count}.");
        Console.WriteLine($"Unified initial version-only row audit: {audit.RowSummary}.");
        Assert.True(audit.CompleteRpcCoverage); Assert.Equal(0, audit.Outside);
        void Begin(string phase)
        {
            audit.Phase = audit.DirectPhase.Value = phase;
            audit.MinimumGeneration = 1;
        }
        void End()
        {
            audit.MinimumGeneration = 0;
            audit.DirectPhase.Value = null;
        }
    }
    [Fact]
    public Task Corrective_commit_accepts_exact_failed_initial_rollout_without_fabricating_applied() =>
        CompleteFirstCorrectionAsync(configured: false);

    [Fact]
    public Task Configured_corrective_continuation_retires_original_grants_only_after_fresh_readiness() =>
        CompleteFirstCorrectionAsync(configured: true);

    [Fact]
    public Task Corrective_mixed_members_UPDATE_confirmed_UID_and_CREATE_only_positively_never_dispatched_initial_target() =>
        CompleteFirstCorrectionAsync(configured: true, mixed: true);

    [Fact]
    public Task Unified_initial_mixed_transition_creates_a_proven_never_admitted_peer() =>
        CompleteFirstCorrectionAsync(configured: true, mixed: true, admitPeer: false);

    [Fact]
    public Task Successive_uncompleted_corrections_preserve_original_resources_and_accumulate_retirement_obligations() =>
        CompleteFirstCorrectionAsync(configured: true, successive: true);

    [Fact]
    public Task Supersede_partial_confirmed_prefix_fences_old_execution_and_preserves_pending_peer() =>
        CompleteFirstCorrectionAsync(configured: true, mixed: true, successive: true, partialSubmit: true);

    [Fact]
    public Task Successive_undispatched_correction_reuses_actual_mixed_members_without_history() =>
        CompleteFirstCorrectionAsync(configured: true, mixed: true, successive: true, undispatched: true);

    [Fact]
    public Task Corrective_commit_lost_response_reconciles_read_only_and_restart_continues_without_Resource_replay() =>
        CompleteFirstCorrectionAsync(configured: true, lostCommit: true);

    [Fact]
    public Task Corrective_winner_during_old_retirement_read_prevents_old_revocations_and_Applied() =>
        CompleteFirstCorrectionAsync(configured: true, successive: true, pauseRetirement: true);

    [Fact]
    public Task Actual_retirement_start_refuses_new_handoff_and_fresh_wait_finishes_exact_progress() =>
        CompleteFirstCorrectionAsync(configured: true, startedRetirement: true);

    private async Task CompleteFirstCorrectionAsync(bool configured, bool mixed = false, bool successive = false, bool lostCommit = false,
        bool pauseRetirement = false, bool startedRetirement = false, bool undispatched = false, bool admitPeer = true, bool partialSubmit = false)
    {
        JsonNode? envelope = null;
        var scenario = await InternalScenarioAsync(combinedInitial: true, configureManifest: e =>
        { if (configured) ConfiguredDocuments(e, shared: mixed); envelope = e.DeepClone(); });
        var ordinaryAfterMixed = mixed && !successive && admitPeer;
        var measureMixed = mixed && !successive && !ordinaryAfterMixed;
        var measureConfirmed = !mixed && !successive && !lostCommit && !startedRetirement;
        var history = new SupersededGenerationReads { MeasureRows = successive || mixed && !successive || measureConfirmed, MeasureInitialGeneration = measureMixed || measureConfirmed };
        await using var services = Services(scenario.Connection, scenario.Time, commandInterceptor: history, internalActions: true);
        var resources = await services.GetRequiredService<DurableGenerationRunner>().RunAsync(scenario.Commit.DeploymentId, scenario.Commit.Generation, default);
        Assert.Null(resources.StopOutcome); Assert.NotNull(resources.Progress!.ResourcesReady); Assert.Null(resources.Progress.AppliedGeneration);
        var deployment = new ConfiguredSubmissionFixture { Pending = true, ProgressDeadlineExceeded = true, DistinctOwnedUids = mixed };
        var initialIdentity = new IdentityFixture();
        var actions = await PrepareRollout(services, scenario, deployment, initialIdentity, configured);
        await SubmitRollout(actions, scenario, deployment);
        DurableOperationKey? pendingInitial = null;
        if (mixed && admitPeer) pendingInitial = await actions.AcceptAsync(scenario.Commit,
            new ProviderInput.Workload(ManifestLocalId.Create("api"), ManifestLocalId.Create("second")), deployment.Contract.Action, "never-dispatched-second", default);
        var failed = await actions.ObserveRolloutAsync(scenario.Commit, "failed-initial-rollout", OneRound, default);
        Assert.False(failed.Ready); Assert.False(failed.Applied);
        var failedMain = Assert.Single(failed.Members, x => x.Subject == "Workload/api/main");
        Assert.Equal(RolloutOutcome.Pending, failedMain.Observation.Outcome);
        Assert.Equal("progress-deadline", failedMain.Observation.Code);
        envelope!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:corrected";
        var revision = await ImportUpdate(services, envelope);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var handlers = services.GetServices<IInternalActionHandler>().ToArray();
        DurablePlanResult planned;
        BeginMixedMeasurement("Plan");
        try
        {
            planned = await planner.CreateDirectPlanAsync(scenario.Environment, revision,
                new DeploymentPrecondition.ExpectedGeneration(scenario.Commit.Generation), "operator", handlers, default,
                correctiveDeployment: scenario.Commit.DeploymentId);
        }
        finally { EndMixedMeasurement(); }
        Assert.Equal(DurablePlanStatus.Planned, planned.Status);
        var firstUnified = planned.Plan!.Graph.WorkloadUpdate?.Document;
        {
            var unified = Assert.IsType<WorkloadUpdateInventory>(planned.Plan.Graph.WorkloadUpdate).Document;
            Assert.Null(unified.Applied);
            var confirmed = Assert.Single(unified.Members);
            Assert.Equal("main", confirmed.Workload);
            Assert.NotNull(confirmed.ConfirmedExisting);
            if (!configured)
            {
                Assert.Null(confirmed.ConfirmedExisting.Role);
                Assert.Null(confirmed.ConfirmedExisting.Format);
                Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(unified with
                { Members = [confirmed with { ConfirmedExisting = confirmed.ConfirmedExisting with { Role = "deployment", Format = 4 } }] }));
            }
            var pending = Assert.IsType<WorkloadIncompleteSupersession>(unified.SupersededIncomplete);
            Assert.Equal(resources.Progress.ResourcesReady!.Id, pending.Checkpoint);
            Assert.Equal(ResourcesReadyCheckpointCodec.Hash(ResourcesReadyCheckpointCodec.Encode(resources.Progress.ResourcesReady)), pending.CheckpointHash);
            Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(unified with { SupersededIncomplete = pending with { Checkpoint = Guid.Empty } }));
            if (mixed)
            {
                var unstarted = Assert.Single(pending.InitialMembers);
                Assert.Equal("second", unstarted.Workload);
                Assert.Equal(pendingInitial?.OperationId.Value, unstarted.Operation);
                Assert.Equal(admitPeer ? scenario.Commit.Generation.Value : (long?)null, unstarted.AdmittedGeneration);
                Assert.Equal(deployment.Contract.Action, unstarted.Action);
                Assert.Equal(deployment.Contract.OutputContract, unstarted.OutputContract);
                Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(unified with
                { SupersededIncomplete = pending with { InitialMembers = [unstarted with { InitialTarget = confirmed.ConfirmedExisting.InitialTarget! }] } }));
                Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(unified with { SupersededIncomplete = pending with { InitialMembers = [unstarted with { ManagedIdentity = confirmed.ManagedIdentity }] } }));
                Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(unified with { SupersededIncomplete = pending with { InitialMembers = [unstarted with { DesiredDelta = unstarted.DesiredDelta with { TargetImage = "" } }] } }));
            }
            else
            {
                Assert.Empty(pending.InitialMembers);
                Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(unified with { Members = [] }));
            }
        }
        var committer = (PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>();
        DurablePlanCommit accepted;
        if (undispatched)
        {
            var omission = new OmitIncompleteSupersessionLink();
            await using var faulty = Services(scenario.Connection, scenario.Time, internalActions: true, saveInterceptor: omission);
            var faulted = (PostgreSqlDurableDesiredStateCommitter)faulty.GetRequiredService<IDurableDesiredStateCommitter>();
            var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await faulted.CommitDirectPlanAsync(planned.Plan.Id, "operator", default, handlers));
            Assert.Equal("P0001", refused.SqlState);
            Assert.True(omission.Triggered);
            await using var exact = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var deploymentId = Guid.Parse(scenario.Commit.DeploymentId.ToString());
            Assert.Equal(scenario.Commit.Generation.Value, (await exact.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == deploymentId)).DesiredGeneration);
            Assert.False(await exact.DeploymentGenerations.AnyAsync(row => row.DeploymentId == deploymentId && row.Generation > scenario.Commit.Generation.Value));
            Assert.False(await exact.DeploymentPlanCommits.AnyAsync(row => row.PlanId == Guid.Parse(planned.Plan.Id.ToString())));
            Assert.False(await exact.Set<UnusedWorkloadSupersessionRow>().AnyAsync(row => row.DeploymentId == deploymentId));
            var forgery = new ForgeIncompleteSupersessionMember();
            await using var forged = Services(scenario.Connection, scenario.Time, internalActions: true, saveInterceptor: forgery);
            var forgedCommitter = (PostgreSqlDurableDesiredStateCommitter)forged.GetRequiredService<IDurableDesiredStateCommitter>();
            var wrong = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await forgedCommitter.CommitDirectPlanAsync(planned.Plan.Id, "operator", default, handlers));
            Assert.Equal("P0001", wrong.SqlState);
            Assert.Equal("Incomplete supersession initial membership differs", wrong.MessageText);
            Assert.True(forgery.Triggered);
            Assert.Equal(scenario.Commit.Generation.Value, (await exact.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == deploymentId)).DesiredGeneration);
            Assert.False(await exact.DeploymentGenerations.AnyAsync(row => row.DeploymentId == deploymentId && row.Generation > scenario.Commit.Generation.Value));
            Assert.False(await exact.DeploymentPlanCommits.AnyAsync(row => row.DeploymentId == deploymentId && row.Generation > scenario.Commit.Generation.Value));
            Assert.False(await exact.Set<UnusedWorkloadSupersessionRow>().AnyAsync(row => row.DeploymentId == deploymentId));
            Console.WriteLine("Incomplete supersession writer guard: missing and forged membership rolled back.");
        }
        if (lostCommit)
        {
            var loss = new CorrectiveCommitResponseLoss();
            await using var committing = Services(scenario.Connection, scenario.Time, internalActions: true, commandInterceptor: loss);
            var faulted = (PostgreSqlDurableDesiredStateCommitter)committing.GetRequiredService<IDurableDesiredStateCommitter>();
            await Assert.ThrowsAsync<IOException>(async () => await faulted.CommitDirectPlanAsync(planned.Plan.Id, "operator", default, handlers));
            Assert.True(loss.Thrown);
            await using var reconciliation = InternalServices(scenario.Connection, scenario.Time);
            var reconcile = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(reconciliation.GetRequiredService<IDurableDesiredStateCommitter>());
            accepted = Assert.IsType<DurableCommitResult.Committed>(await reconcile.CommitDirectPlanAsync(planned.Plan.Id,
                "operator", default, handlers)).Commit;
            Assert.NotNull(accepted); // Read-only reconciliation; never repeat the uncertain accepting write.
        }
        else if (undispatched)
        {
            await using var independent = InternalServices(scenario.Connection, scenario.Time);
            var competing = await planner.CreateDirectPlanAsync(scenario.Environment, revision,
                new DeploymentPrecondition.ExpectedGeneration(scenario.Commit.Generation), "operator", handlers, default,
                correctiveDeployment: scenario.Commit.DeploymentId);
            Assert.Equal(DurablePlanStatus.Planned, competing.Status);
            Assert.NotEqual(planned.Plan.Id, competing.Plan!.Id);
            var independentCommitter = (PostgreSqlDurableDesiredStateCommitter)independent.GetRequiredService<IDurableDesiredStateCommitter>();
            var results = await Task.WhenAll(committer.CommitDirectPlanAsync(planned.Plan.Id, "operator", default, handlers).AsTask(),
                independentCommitter.CommitDirectPlanAsync(competing.Plan.Id, "operator", default, independent.GetServices<IInternalActionHandler>().ToArray()).AsTask());
            accepted = Assert.Single(results.OfType<DurableCommitResult.Committed>()).Commit;
            Assert.Single(results.OfType<DurableCommitResult.PlanStale>());
            await using var exact = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var link = Assert.Single(await exact.Set<UnusedWorkloadSupersessionRow>().AsNoTracking().ToArrayAsync());
            Assert.Equal(scenario.Commit.Generation.Value, link.Generation);
            Assert.Equal(accepted.Generation.Value, link.SuccessorGeneration);
            Console.WriteLine("Incomplete supersession writer guard: one concurrent accepted link.");
        }
        else
        {
            BeginMixedMeasurement("Commit");
            try { accepted = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(planned.Plan.Id, "operator", default, handlers)).Commit; }
            finally { EndMixedMeasurement(); }
        }
        Assert.Equal(scenario.Commit.Generation.Value + 1, accepted.Generation.Value);
        if (ordinaryAfterMixed && pendingInitial is not null)
        {
            await using var exact = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var source = await exact.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == Guid.Parse(accepted.DeploymentId.ToString()) && row.Generation == accepted.Generation.Value);
            var saved = await exact.DurablePlans.AsNoTracking().SingleAsync(row => row.Id == source.PlanId);
            Assert.True(await UnusedWorkloadReplacement.IsAcceptedAsync(exact, source, saved, default));
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            var unified = graph.WorkloadUpdate!.Document;
            var pending = unified.SupersededIncomplete!;
            var unstarted = Assert.Single(pending.InitialMembers);
            source.GraphJson = DurableOperationGraphCodec.Encode(graph.WithWorkloadUpdate(new(unified with
            {
                SupersededIncomplete = pending with { InitialMembers = [unstarted with { AdmittedGeneration = null, Operation = null, IntentHash = null }] }
            })));
            Assert.False(await UnusedWorkloadReplacement.IsAcceptedAsync(exact, source, saved, default));
        }
        if (undispatched)
        {
            await using var exact = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            await using var snapshot = await exact.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            var source = await exact.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
                row.DeploymentId == Guid.Parse(accepted.DeploymentId.ToString()) && row.Generation == accepted.Generation.Value);
            Assert.NotNull(firstUnified);
            Assert.True(firstUnified.RetainedBindings.Length > 1 && firstUnified.ObsoletePublications.Length > 1);
            history.ResetGroupProofQueries();
            history.MeasureResourceGroupProof = true;
            try { await InternalGenerationAuthority.RequireCurrentStageAsync(exact, source, default); }
            finally { history.MeasureResourceGroupProof = false; }
            var bindingQueries = history.GroupProofQueries("runtime_identity_bindings");
            var permissionQueries = history.GroupProofQueries("runtime_configuration_permissions");
            var wrongToken = Guid.NewGuid();
            Assert.Equal(1, await exact.RuntimeIdentityBindings.Where(row => row.Id == firstUnified.RetainedBindings[0].Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ConcurrencyToken, wrongToken)));
            await Assert.ThrowsAsync<InvalidDataException>(() => InternalGenerationAuthority.RequireCurrentStageAsync(exact, source, default));
            await snapshot.RollbackAsync();
            Console.WriteLine($"Current corrective authority queries: bindings={bindingQueries}, permissions={permissionQueries}.");
            Assert.True(bindingQueries == 1 && permissionQueries == 1, "Each selected current corrective authority set must be read once.");
        }
        if (mixed) { deployment.Pending = false; deployment.ProgressDeadlineExceeded = false; }
        await using var restarted = lostCommit ? InternalServices(scenario.Connection, scenario.Time) :
            undispatched ? Services(scenario.Connection, scenario.Time, commandInterceptor: history, internalActions: true) : null;
        var runtimeServices = restarted ?? services;
        var contexts = runtimeServices.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var configuration = ConfigurationPreparation(runtimeServices).Preparation;
        var update = new UpdateSubmissionFixture(); var identity = initialIdentity;
        var diagnostics = new List<UpdateCompletionDiagnostic>();
        var interruptAfterStart = startedRetirement;
        var interruptAfterConfirmed = partialSubmit;
        var continuation = new InternalDurableActions(contexts, [deployment, identity, update], runtimeServices.GetServices<IProviderConfigurationCodec>(),
            runtimeServices.GetServices<IExternalOperationOutputContract>(), runtimeServices.GetRequiredService<DurableActionAdmission>(),
            runtimeServices.GetRequiredService<DurableOperationSerialization>(), scenario.Time, fault: point =>
            {
                if (interruptAfterStart && point == InternalActionFault.AfterRetirementStart) { interruptAfterStart = false; throw new IOException("Controlled retirement-start response loss."); }
                if (interruptAfterConfirmed && update.Writes == 1 && point == InternalActionFault.AfterCompletionCommit)
                { interruptAfterConfirmed = false; throw new IOException("Controlled confirmed-prefix interruption."); }
            },
            configurationPreparation: configuration, updateDiagnostic: diagnostics.Add);
        var publication = new InternalRuntimePublication(contexts, configuration, continuation, scenario.Time);
        var submitter = new PostgreSqlWorkloadSubmission(contexts, configuration, continuation, new(contexts, configuration, continuation, identity.Contract.Action),
            new(publication), runtimeServices.GetRequiredService<DurableOperationSerialization>(), new(), InternalDeploymentAction.Create);
        if (!undispatched)
        {
            BeginMixedMeasurement("Execute");
            try { await AdvanceWorkloadFixtureResourcesAsync(services, accepted); }
            finally { EndMixedMeasurement(); }
            WorkloadSubmissionResult submitted;
            BeginMixedMeasurement("Submit");
            try
            {
                if (partialSubmit)
                {
                    var claim = await runtimeServices.GetRequiredService<IDeploymentExecutionAdmission>().AdmitAsync(accepted.DeploymentId, accepted.Generation, "operator", default);
                    Assert.Equal(DeploymentExecutionAdmissionStatus.Admitted, claim.Status);
                    Assert.True(claim.Active);
                    using var scope = new DeploymentExecutionScope(accepted.DeploymentId, accepted.Generation, claim.ExecutionId!.Value);
                    submitted = await submitter.SubmitAsync(accepted.DeploymentId, accepted.Generation, "operator", default);
                }
                else submitted = await submitter.SubmitAsync(accepted.DeploymentId, accepted.Generation, "operator", default);
            }
            finally { EndMixedMeasurement(); }
            if (partialSubmit)
            {
                Assert.Equal("unavailable", submitted.Outcome);
                Assert.Equal("storage-unavailable", submitted.Reason);
                Assert.True(submitted.RequiresInspection);
                Assert.False(interruptAfterConfirmed);
                Assert.Equal(1, update.Writes);
                Assert.Equal(1, deployment.Writes);
            }
            else Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Stage + "/" + submitted.Reason);
        }
        if (successive)
        {
            var firstAccepted = accepted;
            WorkloadHandoffBoundary? actualBoundary = null;
            await using (var read = await contexts.CreateDbContextAsync())
            {
                Assert.Null((await read.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.False(await read.GenerationStageCheckpoints.AnyAsync(x => x.Generation == firstAccepted.Generation.Value && x.Stage == UpdateRetirementCompletion.Started));
                if (undispatched)
                {
                    Assert.False(await read.ActionIntents.AnyAsync(row => row.Generation == firstAccepted.Generation.Value));
                    Assert.False(await read.DurableOperationAttempts.AnyAsync(row => row.Generation == firstAccepted.Generation.Value));
                    Assert.Equal(0, update.Writes);
                    var originalPlans = await read.DeploymentGenerations.AsNoTracking().Where(row => row.Generation < firstAccepted.Generation.Value).Select(row => row.PlanId).ToArrayAsync();
                    var originalStages = await read.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation < firstAccepted.Generation.Value).Select(row => row.Id).ToArrayAsync();
                    history.SupersededIds = originalPlans.Concat(originalStages).ToHashSet();
                    history.DirectCorrectiveCheckpoint = firstUnified!.SupersededIncomplete!.Checkpoint;
                }
                else
                {
                    var firstGeneration = firstAccepted.Generation.Value;
                    var submitted = await read.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(row => row.Generation == firstGeneration && row.Stage == "WorkloadsSubmitted");
                    var execution = await read.DeploymentExecutions.AsNoTracking().SingleOrDefaultAsync(row => row.Generation == firstGeneration);
                    if (partialSubmit)
                    {
                        Assert.Null(submitted);
                        Assert.NotNull(execution);
                        Assert.Null(execution.ReleasedAt);
                        var action = Assert.Single(await read.ActionIntents.AsNoTracking().Where(row => row.Generation == firstGeneration).ToArrayAsync());
                        Assert.Equal("main", action.LocalId);
                        var operation = Assert.Single(await read.DurableOperations.AsNoTracking().Where(row => row.Generation == firstGeneration).ToArrayAsync());
                        Assert.Equal(action.OperationId, operation.OperationId);
                        Assert.Equal("Succeeded", operation.State);
                        Assert.Single(await read.OperationOutputs.AsNoTracking().Where(row => row.Generation == firstGeneration).ToArrayAsync());
                        var plans = await read.DeploymentGenerations.AsNoTracking().Where(row => row.Generation < firstGeneration).Select(row => row.PlanId).ToArrayAsync();
                        var stages = await read.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation < firstGeneration).Select(row => row.Id).ToArrayAsync();
                        history.SupersededIds = plans.Concat(stages).ToHashSet();
                        history.DirectCorrectiveCheckpoint = firstUnified!.SupersededIncomplete!.Checkpoint;
                        Console.WriteLine("Partial handoff boundary: confirmed prefix, peer never admitted, exact active execution.");
                    }
                    else
                    {
                        Assert.NotNull(submitted);
                        Assert.True(execution is null || execution.ReleasedAt is not null);
                        Assert.Equal(submitted.EvidenceFingerprint, ResourcesReadyCheckpointCodec.Hash(submitted.EvidenceJson));
                    }
                    actualBoundary = new(execution?.Id, execution?.ReleasedAt, submitted?.Id, submitted?.EvidenceFingerprint);
                }
            }
            var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Task<GenerationReadinessResult>? retiring = null;
            if (pauseRetirement)
            {
                update.BeforeRecipients = async token => { entered.TrySetResult(); await release.Task.WaitAsync(token); };
                retiring = BatchFacade(runtimeServices, scenario, continuation, deployment, identity).WaitAsync(firstAccepted.DeploymentId, firstAccepted.Generation,
                    "superseded-retirement", "operator", new(MaximumRounds: 1), null, default).AsTask();
                await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            }
            try
            {
                if (pauseRetirement)
                {
                    await using var observation = await contexts.CreateDbContextAsync();
                    Assert.True(await observation.ObservationRecords.AnyAsync(row => row.Generation == firstAccepted.Generation.Value));
                    var observedReady = await observation.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row => row.Generation == firstAccepted.Generation.Value && row.Stage == "RolloutReady");
                    Assert.False(await observation.GenerationStageCheckpoints.AnyAsync(row => row.Generation == firstAccepted.Generation.Value && row.Stage == UpdateRetirementCompletion.Started));
                    actualBoundary = actualBoundary! with { ObservedReady = observedReady.Id, ObservedReadyHash = observedReady.EvidenceFingerprint };
                    var plans = await observation.DeploymentGenerations.AsNoTracking().Where(row => row.Generation < firstAccepted.Generation.Value).Select(row => row.PlanId).ToArrayAsync();
                    var stages = await observation.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation < firstAccepted.Generation.Value).Select(row => row.Id).ToArrayAsync();
                    history.SupersededIds = plans.Concat(stages).ToHashSet();
                    history.DirectCorrectiveCheckpoint = firstUnified!.SupersededIncomplete!.Checkpoint;
                    history.DirectHandoffSubmission = actualBoundary.Submitted;
                    Console.WriteLine("Paused handoff boundary: exact rollout read evidence, no retirement start.");
                }
                await using var independent = pauseRetirement ? Services(scenario.Connection, scenario.Time, commandInterceptor: history, internalActions: true) : null;
                var nextServices = independent ?? services;
                var nextPlanner = nextServices.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
                var nextCommitter = (PostgreSqlDurableDesiredStateCommitter)nextServices.GetRequiredService<IDurableDesiredStateCommitter>();
                var nextHandlers = nextServices.GetServices<IInternalActionHandler>().ToArray();
                envelope!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:corrected-again";
                var nextRevision = await ImportUpdate(nextServices, envelope, "second-correction");
                DurablePlanResult nextPlan;
                try
                {
                    BeginPendingMeasurement("Plan", firstAccepted.Generation.Value);
                    nextPlan = partialSubmit || pauseRetirement
                        ? await nextPlanner.CreateDirectPlanAsync(scenario.Environment, nextRevision, null, "operator", nextHandlers, default, supersede: true)
                        : await nextPlanner.CreateDirectPlanAsync(scenario.Environment, nextRevision,
                            new DeploymentPrecondition.ExpectedGeneration(accepted.Generation), "operator", nextHandlers, default,
                            correctiveDeployment: accepted.DeploymentId);
                }
                finally
                {
                    EndPendingMeasurement();
                }
                if (undispatched)
                    Console.WriteLine($"Undispatched correction Plan during acceptance: {history.Totals}; outside={history.Outside}; historical={history.Count}; directCorrectiveCheckpoints={history.DirectCorrectiveCheckpointQueries}.");
                Assert.Equal(DurablePlanStatus.Planned, nextPlan.Status);
                if (undispatched)
                {

                    var next = Assert.IsType<WorkloadUpdateInventory>(nextPlan.Plan!.Graph.WorkloadUpdate).Document;
                    Assert.Null(next.Applied);
                    var actual = Assert.Single(next.Members);
                    Assert.Equal(scenario.Commit.Generation.Value, actual.OriginGeneration);
                    Assert.Equal(Assert.Single(firstUnified!.Members).ConfirmedExisting!.Confirmation, actual.ConfirmedExisting!.Confirmation);
                    var pending = Assert.IsType<WorkloadIncompleteSupersession>(next.SupersededIncomplete);
                    var unstarted = Assert.Single(pending.InitialMembers);
                    Assert.Equal("second", unstarted.Workload);
                    Assert.Equal(pendingInitial!.OperationId.Value, unstarted.Operation);
                    Assert.Equal(resources.Progress.ResourcesReady!.Id, pending.Checkpoint);
                    Assert.Equal(ResourcesReadyCheckpointCodec.Hash(ResourcesReadyCheckpointCodec.Encode(resources.Progress.ResourcesReady)), pending.CheckpointHash);
                }
                else if (!pauseRetirement)
                {

                    var next = Assert.IsType<WorkloadUpdateInventory>(nextPlan.Plan!.Graph.WorkloadUpdate).Document;
                    Assert.Null(next.Applied);
                    var actual = Assert.Single(next.Members);
                    Assert.Equal(firstAccepted.Generation.Value, actual.OriginGeneration);
                    Assert.NotNull(actual.ConfirmedExisting);
                    var pending = Assert.IsType<WorkloadIncompleteSupersession>(next.SupersededIncomplete);
                    if (partialSubmit)
                    {
                        var peer = Assert.Single(pending.InitialMembers);
                        Assert.Equal("second", peer.Workload);
                        Assert.Equal(pendingInitial!.OperationId.Value, peer.Operation);
                    }
                    else Assert.Empty(pending.InitialMembers);
                    Assert.Equal(actualBoundary, pending.Handoff);
                    Assert.NotNull(actual.ConfirmedExisting!.OriginFingerprint);
                    Assert.Equal(resources.Progress.ResourcesReady!.Id, pending.Checkpoint);
                    Assert.Equal(ResourcesReadyCheckpointCodec.Hash(ResourcesReadyCheckpointCodec.Encode(resources.Progress.ResourcesReady)), pending.CheckpointHash);
                }
                else
                {

                    var unified = Assert.IsType<WorkloadUpdateInventory>(nextPlan.Plan!.Graph.WorkloadUpdate).Document;
                    Assert.Null(unified.Applied);
                    var actual = Assert.Single(unified.Members, member => member.Workload == "main");
                    Assert.Equal(firstAccepted.Generation.Value, actual.OriginGeneration);
                    var pending = Assert.IsType<WorkloadIncompleteSupersession>(unified.SupersededIncomplete);
                    Assert.Equal(actualBoundary, pending.Handoff);
                    Assert.Equal(resources.Progress.ResourcesReady!.Id, pending.Checkpoint);
                    Assert.Equal(ResourcesReadyCheckpointCodec.Hash(ResourcesReadyCheckpointCodec.Encode(resources.Progress.ResourcesReady)), pending.CheckpointHash);
                }
                DurablePlan? competingPartial = null;
                if (partialSubmit)
                {
                    Assert.Equal(DurablePlanCurrentStatus.Current, await nextPlanner.CheckOperatorPlanAsync(nextPlan.Plan!.Id, nextHandlers, default));
                    await using var verify = await contexts.CreateDbContextAsync();
                    Assert.Equal(firstAccepted.Generation.Value, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
                    Assert.Null((await verify.DeploymentExecutions.AsNoTracking().SingleAsync(row => row.Generation == firstAccepted.Generation.Value)).ReleasedAt);
                    var competing = await nextPlanner.CreateDirectPlanAsync(scenario.Environment, nextRevision, null, "operator", nextHandlers, default, supersede: true);
                    competingPartial = Assert.IsType<DurablePlan>(competing.Plan);
                    Assert.NotEqual(nextPlan.Plan.Id, competingPartial.Id);
                }
                if (pauseRetirement)
                {
                    var fault = new ForgeIncompleteSupersessionMember(forgeHandoff: true, forgeReady: true);
                    await using var faulty = Services(scenario.Connection, scenario.Time, internalActions: true, saveInterceptor: fault);
                    var faulted = (PostgreSqlDurableDesiredStateCommitter)faulty.GetRequiredService<IDurableDesiredStateCommitter>();
                    var rejected = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await faulted.CommitDirectPlanAsync(nextPlan.Plan!.Id, "operator", default, nextHandlers));
                    Assert.Equal("P0001", rejected.SqlState);
                    Assert.Equal("Incomplete supersession current handoff evidence differs", rejected.MessageText);
                    Assert.True(fault.Triggered);
                    await using var unchanged = await contexts.CreateDbContextAsync();
                    Assert.Equal(firstAccepted.Generation.Value, (await unchanged.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
                    Assert.False(await unchanged.GenerationStageCheckpoints.AnyAsync(row => row.Generation == firstAccepted.Generation.Value && row.Stage == UpdateRetirementCompletion.Started));
                    Assert.All(await unchanged.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync(), permission => Assert.Equal("Published", permission.Status));
                    Console.WriteLine("Paused handoff writer guard: forged readiness reference rolled back.");
                }
                if (!undispatched && !pauseRetirement)
                {
                    var faults = new Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor[]
                    {
                        new OmitIncompleteSupersessionLink(), new ForgeIncompleteSupersessionMember(forgeHandoff: true)
                    };
                    foreach (var fault in faults)
                    {
                        await using var faulty = Services(scenario.Connection, scenario.Time, internalActions: true, saveInterceptor: fault);
                        var faulted = (PostgreSqlDurableDesiredStateCommitter)faulty.GetRequiredService<IDurableDesiredStateCommitter>();
                        var rejected = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await faulted.CommitDirectPlanAsync(nextPlan.Plan!.Id, "operator", default, nextHandlers));
                        Assert.Equal("P0001", rejected.SqlState);
                        Assert.Equal(fault is OmitIncompleteSupersessionLink ? "Incomplete transition is missing its exact accepted link" :
                            "Incomplete supersession current handoff evidence differs", rejected.MessageText);
                        await using var unchanged = await contexts.CreateDbContextAsync();
                        Assert.Equal(firstAccepted.Generation.Value, (await unchanged.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
                        Assert.False(await unchanged.DeploymentGenerations.AnyAsync(row => row.Generation > firstAccepted.Generation.Value));
                        Assert.False(await unchanged.DeploymentPlanCommits.AnyAsync(row => row.Generation > firstAccepted.Generation.Value));
                        Assert.False(await unchanged.Set<UnusedWorkloadSupersessionRow>().AnyAsync(row => row.SuccessorGeneration > firstAccepted.Generation.Value));
                        if (partialSubmit)
                        {
                            var execution = await unchanged.DeploymentExecutions.AsNoTracking().SingleAsync(row => row.Generation == firstAccepted.Generation.Value);
                            Assert.Equal(actualBoundary!.Execution, execution.Id);
                            Assert.Null(execution.ReleasedAt);
                        }
                    }
                    Console.WriteLine("Handoff writer guard: missing and forged source rolled back.");
                }
                try
                {
                    BeginPendingMeasurement("Commit", firstAccepted.Generation.Value);
                    accepted = Assert.IsType<DurableCommitResult.Committed>(await nextCommitter.CommitDirectPlanAsync(nextPlan.Plan.Id, "operator", default, nextHandlers)).Commit;
                }
                finally { EndPendingMeasurement(); }
                Assert.Equal(firstAccepted.Generation.Value + 1, accepted.Generation.Value);
                if (partialSubmit)
                {
                    await using var verify = await contexts.CreateDbContextAsync();
                    var oldExecution = await verify.DeploymentExecutions.AsNoTracking().SingleAsync(row => row.Generation == firstAccepted.Generation.Value);
                    Assert.Equal(actualBoundary!.Execution, oldExecution.Id);
                    Assert.NotNull(oldExecution.ReleasedAt);
                    var successor = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == accepted.Generation.Value);
                    Assert.Equal(successor.AcceptedAt, oldExecution.ReleasedAt);
                    var previousPlans = await verify.DeploymentGenerations.AsNoTracking().Where(row => row.Generation < accepted.Generation.Value).Select(row => row.PlanId).ToArrayAsync();
                    var previousStages = await verify.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation < accepted.Generation.Value).Select(row => row.Id).ToArrayAsync();
                    history.SupersededIds = previousPlans.Concat(previousStages).ToHashSet();
                    Assert.Equal(DurablePlanCurrentStatus.PlanStale, await nextPlanner.CheckOperatorPlanAsync(competingPartial!.Id, nextHandlers, default));
                    Assert.IsType<DurableCommitResult.PlanStale>(await nextCommitter.CommitDirectPlanAsync(competingPartial.Id, "operator", default, nextHandlers));
                    using var oldScope = new DeploymentExecutionScope(firstAccepted.DeploymentId, firstAccepted.Generation, oldExecution.Id);
                    var stale = await submitter.SubmitAsync(firstAccepted.DeploymentId, firstAccepted.Generation, "operator", default);
                    Assert.NotEqual("submitted", stale.Outcome);
                    Assert.Equal(1, update.Writes);
                    Assert.Equal(1, deployment.Writes);
                }
                if (undispatched || !pauseRetirement)
                {
                    var recovered = (PostgreSqlDurableDesiredStateCommitter)runtimeServices.GetRequiredService<IDurableDesiredStateCommitter>();
                    var replay = Assert.IsType<DurableCommitResult.Committed>(await recovered.CommitDirectPlanAsync(nextPlan.Plan.Id, "operator", default,
                        runtimeServices.GetServices<IInternalActionHandler>().ToArray())).Commit;
                    Assert.Equal(accepted, replay);
                }
            }
            finally { release.TrySetResult(); }
            if (retiring is not null)
            {
                var stale = await retiring;
                Assert.False(stale.CurrentApplied); Assert.Equal("prerequisite-incomplete", stale.CompletionReason);
                update.BeforeRecipients = null;
                await using var verify = await contexts.CreateDbContextAsync();
                Assert.False(await verify.GenerationStageCheckpoints.AnyAsync(x => x.Generation == firstAccepted.Generation.Value &&
                    (x.Stage == UpdateRetirementCompletion.Started || x.Stage == InitialRetirementCompletion.Stage)));
                Assert.All(await verify.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync(), x => Assert.Equal("Published", x.Status));
                var oldPlans = await verify.DeploymentGenerations.AsNoTracking().Where(row => row.Generation < accepted.Generation.Value).Select(row => row.PlanId).ToArrayAsync();
                var oldStages = await verify.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation < accepted.Generation.Value).Select(row => row.Id).ToArrayAsync();
                history.SupersededIds = oldPlans.Concat(oldStages).ToHashSet();
            }
            if (undispatched)
            {
                await using var earlier = await contexts.CreateDbContextAsync();
                var plans = await earlier.DeploymentGenerations.AsNoTracking().Where(row => row.Generation < accepted.Generation.Value).Select(row => row.PlanId).ToArrayAsync();
                var stages = await earlier.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation < accepted.Generation.Value).Select(row => row.Id).ToArrayAsync();
                history.SupersededIds = plans.Concat(stages).ToHashSet();
                await using var exact = await contexts.CreateDbContextAsync();
                await using var locked = await exact.Database.BeginTransactionAsync();
                var deploymentId = Guid.Parse(accepted.DeploymentId.ToString());
                await DurableAggregateCompletion.LockAsync(exact, deploymentId, default);
                var current = await exact.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deploymentId &&
                    row.Generation == accepted.Generation.Value);
                var reference = await exact.WorkloadConfigurationRecipients.AsNoTracking().Where(row => row.DeploymentId == deploymentId &&
                    row.Generation == scenario.Commit.Generation.Value).OrderBy(row => row.Workload).FirstAsync();
                await InternalGenerationAuthority.RequireSupersededPreparationAsync(exact, current, reference, default);
                var workload = reference.Workload;
                reference.Workload = "foreign-workload";
                await Assert.ThrowsAsync<InvalidDataException>(() => InternalGenerationAuthority.RequireSupersededPreparationAsync(exact, current, reference, default));
                reference.Workload = workload;
                var checkpoint = reference.CheckpointId;
                reference.CheckpointId = Guid.NewGuid();
                await Assert.ThrowsAsync<InvalidDataException>(() => InternalGenerationAuthority.RequireSupersededPreparationAsync(exact, current, reference, default));
                reference.CheckpointId = checkpoint;
                await locked.RollbackAsync();
            }
            try
            {
                BeginPendingMeasurement("Execute", accepted.Generation.Value);
                await AdvanceWorkloadFixtureResourcesAsync(services, accepted);
                BeginPendingMeasurement("Submit", accepted.Generation.Value);
                var nextSubmitted = await submitter.SubmitAsync(accepted.DeploymentId, accepted.Generation, "operator", default);
                Assert.True(nextSubmitted.Outcome == "submitted", nextSubmitted.Outcome + "/" + nextSubmitted.Stage + "/" + nextSubmitted.Reason);
            }
            finally { EndPendingMeasurement(); }
            await using var verifyOld = await contexts.CreateDbContextAsync();
            _ = await InternalGenerationAuthority.RequireStageReadAsync(verifyOld, firstAccepted, default);
            Assert.False(await verifyOld.GenerationStageCheckpoints.AnyAsync(x => x.Generation == firstAccepted.Generation.Value && x.Stage == InitialRetirementCompletion.Stage));
        }
        if (configured)
        {
            update.PendingReadiness = true;
            GenerationReadinessResult pending;
            try
            {
                BeginPendingMeasurement("WaitPending", accepted.Generation.Value);
                pending = await BatchFacade(runtimeServices, scenario, continuation, deployment, identity).WaitAsync(accepted.DeploymentId, accepted.Generation,
                    "corrected-pending", "operator", new(MaximumRounds: 1), null, default);
            }
            finally { EndPendingMeasurement(); }
            Assert.False(pending.CurrentReady); Assert.False(pending.CurrentApplied);
            await RequirePermissionStatesAsync("Published");
            update.PendingReadiness = false; update.OldRecipients = true;
            var recipients = await BatchFacade(runtimeServices, scenario, continuation, deployment, identity).WaitAsync(accepted.DeploymentId, accepted.Generation,
                "corrected-old-recipients", "operator", new(MaximumRounds: 1), null, default);
            Assert.True(recipients.CurrentReady); Assert.False(recipients.CurrentApplied);
            Assert.Equal("old-recipients-present", recipients.CompletionReason);
            await RequirePermissionStatesAsync("Published");
            update.OldRecipients = false;
        }
        if (startedRetirement)
        {
            var interrupted = await BatchFacade(runtimeServices, scenario, continuation, deployment, identity).WaitAsync(accepted.DeploymentId, accepted.Generation,
                "interrupted-after-start", "operator", new(MaximumRounds: 1), null, default);
            Assert.Equal(GenerationReadinessOutcome.Unavailable, interrupted.Outcome); Assert.False(interrupted.CurrentApplied);
            await using (var verify = await contexts.CreateDbContextAsync())
            {
                Assert.True(await verify.GenerationStageCheckpoints.AnyAsync(x => x.Generation == accepted.Generation.Value && x.Stage == UpdateRetirementCompletion.Started));
                Assert.All(await verify.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync(), x => Assert.Equal("Published", x.Status));
                Assert.Null((await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            }
            envelope!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:forbidden-after-start";
            var refusedRevision = await ImportUpdate(services, envelope, "retirement-started-correction");
            Assert.Equal(DurablePlanStatus.PlanInputUnavailable, (await planner.CreateDirectPlanAsync(scenario.Environment, refusedRevision,
                new DeploymentPrecondition.ExpectedGeneration(accepted.Generation), "operator", handlers, default,
                correctiveDeployment: accepted.DeploymentId)).Status);
        }
        GenerationReadinessResult ready;
        try
        {
            BeginPendingMeasurement("Wait", accepted.Generation.Value);
            BeginMixedMeasurement("Wait");
            ready = await BatchFacade(runtimeServices, scenario, continuation, deployment, identity).WaitAsync(accepted.DeploymentId, accepted.Generation,
                "corrected-first-install", "operator", new(MaximumRounds: 1), null, default);
        }
        finally { EndPendingMeasurement(); EndMixedMeasurement(); }
        Assert.True(ready.CurrentReady, ready.Outcome + "/" + ready.CompletionReason + "/" + string.Join(",", (ready.Members ?? []).Select(x => x.Outcome + ":" + x.Code))); Assert.True(ready.CurrentApplied, ready.CompletionReason + "/" + string.Join(",", diagnostics.Select(x => x.Stage + ":" + x.Predicate))); Assert.Equal(successive && !undispatched ? 2 : 1, update.Writes);
        Assert.Equal(mixed ? 2 : 1, deployment.Writes);
        if (configured) await RequirePermissionStatesAsync("Revoked");
        await using (var read = await contexts.CreateDbContextAsync())
        {
            Assert.Equal(accepted.Generation.Value, (await read.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.False(await read.GenerationStageCheckpoints.AnyAsync(x => x.Generation == scenario.Commit.Generation.Value && x.Stage == "RetirementCompleted"));
            Assert.Single(await read.ResourceManagement.AsNoTracking().ToArrayAsync());
            var nodeIds = resources.Progress.Nodes.Select(x => x.Operation.Key.OperationId.Value).ToArray();
            Assert.All(await read.DurableOperations.AsNoTracking().Where(x => nodeIds.Contains(x.OperationId)).ToArrayAsync(), x => Assert.Equal(1, x.AttemptNumber));
            _ = await InternalGenerationAuthority.RequireStageReadAsync(read, scenario.Commit, default);
            _ = await InternalGenerationAuthority.RequireStageReadAsync(read, accepted, default);
            if (pendingInitial is not null)
            {
                var old = await read.DurableOperations.AsNoTracking().SingleAsync(x => x.Generation == scenario.Commit.Generation.Value && x.OperationId == pendingInitial.OperationId.Value);
                Assert.Equal("Pending", old.State); Assert.Equal(0, old.AttemptNumber);
                Assert.False(await read.DurableOperationAttempts.AnyAsync(x => x.Generation == scenario.Commit.Generation.Value && x.OperationId == old.OperationId));
            }
        }
        if (configured && (!mixed || !admitPeer) && !successive && !lostCommit && !startedRetirement)
        {
            await using var catalog = await contexts.CreateDbContextAsync();
            var owner = await catalog.ApplicationDeployments.AsNoTracking().SingleAsync();
            var environment = await catalog.Environments.AsNoTracking().SingleAsync(row => row.Id == owner.EnvironmentRecordId);
            var application = await catalog.Applications.AsNoTracking().SingleAsync(row => row.Id == owner.ApplicationRecordId);
            var selection = new ReconfigureImpactSelection(EnvironmentId.Create(environment.EnvironmentId),
                [Haby.Domain.ApplicationId.Create(application.ApplicationId)], false, null, null);
            var inspector = services.GetRequiredService<PostgreSqlReconfigureImpact>();
            var impact = Assert.Single(await inspector.InspectAsync(selection, default));
            Assert.Equal(accepted.Generation.Value, impact.AppliedGeneration);
            Assert.Equal(accepted.Generation.Value, impact.DesiredGeneration);
            Assert.NotEmpty(impact.Components);
            Assert.Equal(ReconfigureImpactAction.Current, impact.Action);
            if (mixed)
            {
                await using var fault = await contexts.CreateDbContextAsync();
                await using var transaction = await fault.Database.BeginTransactionAsync();
                var source = await fault.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == owner.Id && row.Generation == accepted.Generation.Value);
                var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
                var checkpoint = graph.IncompleteSupersession!.Checkpoint;
                var selectedSource = (Source: source, Inputs: source.Inputs(), Graph: graph);
                Assert.True((await DirectResourceAdmission.ReadAppliedStatesAsync(fault, [selectedSource], default)).ContainsKey(owner.Id));
                var prior = await fault.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == owner.Id && row.Generation == scenario.Commit.Generation.Value);
                await Assert.ThrowsAsync<InvalidDataException>(() => DirectResourceAdmission.ReadAppliedStatesAsync(fault,
                    [(source, selectedSource.Inputs, DurableOperationGraphCodec.Decode(prior.GraphJson))], default));
                await fault.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
                Assert.Equal(1, await fault.GenerationStageCheckpoints.Where(row => row.DeploymentId == owner.Id && row.Id == checkpoint)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceFingerprint, new string('0', 64))));
                Assert.Empty(await DirectResourceAdmission.ReadAppliedStatesAsync(fault, [selectedSource], default));
                await transaction.RollbackAsync();
            }
            var permission = await (from row in catalog.RuntimeConfigurationPermissions.AsNoTracking()
                                    join binding in catalog.RuntimeIdentityBindings.AsNoTracking() on row.BindingId equals binding.Id
                                    join managed in catalog.ManagedWorkloads.AsNoTracking() on binding.ManagedWorkloadId equals managed.Id
                                    where row.Status == "Published" && managed.DeploymentId == owner.Id && managed.Component == "api" && managed.Workload == "main"
                                    select row).SingleAsync();
            var published = await catalog.RuntimePublicationReceipts.AsNoTracking().SingleAsync(row => row.RequestKey == permission.LastRequest);
            var revoked = await publication.ApplyAsync(Revoke(InternalRuntimePublication.ReadReceipt(published).Request, permission.ConcurrencyToken), default);
            Assert.Equal(RuntimePublicationOutcome.Revoked, revoked.Receipt.Outcome);
            var unknown = Assert.Single(await inspector.InspectAsync(selection, default));
            Assert.Equal(ReconfigureImpactAction.Unknown, unknown.Action);
            Assert.Contains("correction-evidence-unavailable", unknown.Reasons);
            Assert.Null(unknown.SelectionToken);
            Assert.Equal(accepted.Generation.Value, unknown.AppliedGeneration);
            Assert.Equal(1, update.Writes);
        }
        if (successive && !pauseRetirement && !undispatched && !partialSubmit || ordinaryAfterMixed)
        {
            // A completed correction is an ordinary Applied baseline, not a new
            // special acceptance mode. Its immutable completion remains readable.
            var corrected = accepted;
            await using (var baseline = await contexts.CreateDbContextAsync())
            {
                var id = Guid.Parse(accepted.DeploymentId.ToString());
                Assert.True(await PostgreSqlDurableDeploymentPlanner.HasAppliedBaselineProofAsync(baseline, id, accepted.Generation.Value, default),
                    "Completed corrective baseline proof unavailable.");
                var source = await baseline.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == id && row.Generation == accepted.Generation.Value);
                var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
                Assert.True(await ResourceContinuity.ValidateAsync(baseline, id, graph, default), "Completed corrective Resource graph unavailable.");
                var management = await baseline.CurrentResourceManagement.AsNoTracking().SingleAsync(row => row.Deployment == id);
                Assert.Equal(Assert.Single(graph.ReusedResources).EvidenceFingerprint, await ResourceContinuity.EvidenceAsync(baseline, management, default));
                var checkpoint = graph.IncompleteSupersession!.Checkpoint;
                var immutable = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => baseline.GenerationStageCheckpoints.Where(row => row.Id == checkpoint)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceFingerprint, row => row.EvidenceFingerprint)));
                Assert.Equal("P0001", immutable.SqlState);
                foreach (var missing in new[] { false, true })
                {
                    await using var fault = await contexts.CreateDbContextAsync();
                    await fault.Database.OpenConnectionAsync();
                    await using (var transaction = await fault.Database.BeginTransactionAsync())
                    {
                        Assert.True(await fault.ApplicationDeployments.AnyAsync(row => row.Id == id && row.AppliedGeneration == accepted.Generation.Value));
                        await fault.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
                        var selected = fault.GenerationStageCheckpoints.Where(row => row.DeploymentId == id && row.Id == checkpoint);
                        Assert.Equal(1, missing ? await selected.ExecuteDeleteAsync() : await selected.ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceFingerprint, new string('0', 64))));
                        var owner = await fault.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == id);
                        Assert.Null(await DirectResourceAdmission.ReadAppliedStateAsync(fault, owner, default));
                        Assert.Null(await ResourceContinuity.EvidenceAsync(fault, management, default));
                        await transaction.RollbackAsync();
                    }
                    await using var role = fault.Database.GetDbConnection().CreateCommand();
                    role.CommandText = "SHOW session_replication_role";
                    Assert.Equal("origin", await role.ExecuteScalarAsync());
                }
                Assert.Equal(Assert.Single(graph.ReusedResources).EvidenceFingerprint, await ResourceContinuity.EvidenceAsync(baseline, management, default));
                Assert.Equal(ordinaryAfterMixed ? 1 : 2, update.Writes);
            }
            envelope!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:ordinary-after-correction";
            var ordinaryRevision = await ImportUpdate(services, envelope, "ordinary-after-correction");
            await using (var read = await contexts.CreateDbContextAsync())
            {
                var id = Guid.Parse(corrected.DeploymentId.ToString());
                var plans = await read.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == id && row.Generation < corrected.Generation.Value).Select(row => row.PlanId).ToArrayAsync();
                var stages = await read.GenerationStageCheckpoints.AsNoTracking().Where(row => row.DeploymentId == id && row.Generation < corrected.Generation.Value).Select(row => row.Id).ToArrayAsync();
                history.SupersededIds = plans.Concat(stages).ToHashSet();
                var source = await read.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == id && row.Generation == corrected.Generation.Value);
                var baselineGraph = DurableOperationGraphCodec.Decode(source.GraphJson);
                history.DirectCorrectiveCheckpoint = baselineGraph.IncompleteSupersession!.Checkpoint;
                history.DirectHandoffSubmission = baselineGraph.IncompleteSupersession?.Handoff?.Submitted;
            }
            SupersededGenerationReads.VerifyDetector();
            DurablePlanCommit ordinary;
            var priorWrites = update.Writes; int expectedWrites = 0;
            try
            {
                history.MinimumGeneration = corrected.Generation.Value;
                history.Phase = history.DirectPhase.Value = "Plan";
                var ordinaryPlan = await planner.CreateDirectPlanAsync(scenario.Environment, ordinaryRevision,
                    new DeploymentPrecondition.ExpectedGeneration(corrected.Generation), "operator", handlers, default);
                Assert.Equal(DurablePlanStatus.Planned, ordinaryPlan.Status);
                Assert.NotNull(ordinaryPlan.Plan!.Graph.WorkloadUpdate);
                var ordinaryMembers = ordinaryPlan.Plan.Graph.WorkloadUpdate.Document.Members;
                Assert.Equal(mixed ? 2 : 1, ordinaryMembers.Length);
                Assert.False(ordinaryMembers.Single(member => member.Workload == "main").RetainsDeployment);
                expectedWrites = ordinaryMembers.Count(member => !member.RetainsDeployment);
                history.Phase = history.DirectPhase.Value = "Commit";
                ordinary = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(ordinaryPlan.Plan.Id,
                    "operator", default, handlers)).Commit;
                history.Phase = history.DirectPhase.Value = "Execute";
                await AdvanceWorkloadFixtureResourcesAsync(services, ordinary);
                history.Phase = history.DirectPhase.Value = "Submit";
                var ordinarySubmitted = await submitter.SubmitAsync(ordinary.DeploymentId, ordinary.Generation, "operator", default);
                Assert.True(ordinarySubmitted.Outcome == "submitted", ordinarySubmitted.Outcome + "/" + ordinarySubmitted.Stage + "/" + ordinarySubmitted.Reason);
                history.Phase = history.DirectPhase.Value = "Wait";
                var completed = await BatchFacade(runtimeServices, scenario, continuation, deployment, identity).WaitAsync(ordinary.DeploymentId, ordinary.Generation,
                    "ordinary-after-corrective-ready", "operator", new(MaximumRounds: 1), null, default);
                Assert.True(completed.CurrentReady); Assert.True(completed.CurrentApplied, completed.CompletionReason);
            }
            finally
            {
                history.MinimumGeneration = 0; history.DirectPhase.Value = null;
            }
            Assert.Equal(priorWrites + expectedWrites, update.Writes); Assert.Equal(mixed ? 2 : 1, deployment.Writes);
            await using var historical = await contexts.CreateDbContextAsync();
            var correctedSource = await historical.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.Generation == corrected.Generation.Value);
            _ = await UpdateRetirementCompletion.RequireProofAsync(historical, correctedSource, default);
            Assert.Equal(ordinary.Generation.Value, (await historical.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Single(await historical.ResourceManagement.AsNoTracking().ToArrayAsync());
            Console.WriteLine($"Ordinary after correction audit: {history.Totals}; outside={history.Outside}; historical={history.Count}; directCorrectiveCheckpoints={history.DirectCorrectiveCheckpointQueries}; directHandoffSubmissions={history.DirectHandoffSubmissionQueries}.");
            if (history.DirectHandoffSubmission is not null) Assert.True(history.DirectHandoffSubmissionQueries > 0);
            if (history.MeasureRows) Console.WriteLine($"Ordinary after correction row audit: {history.RowSummary}.");
            Assert.True(history.DirectCorrectiveCheckpointQueries > 0, history.Summary);
            Assert.True(history.CompleteRpcCoverage); Assert.Equal(0, history.Outside);
            Assert.True(history.Count == 0, history.Summary);
        }
        if (partialSubmit || pauseRetirement)
        {
            var handoffLabel = partialSubmit ? "Partial handoff" : "Paused handoff";
            Console.WriteLine($"{handoffLabel} full audit: {history.Totals}; outside={history.Outside}; historical={history.Count}; directCorrectiveCheckpoints={history.DirectCorrectiveCheckpointQueries}; directHandoffSubmissions={history.DirectHandoffSubmissionQueries}.");
            Console.WriteLine($"{handoffLabel} row audit: {history.RowSummary}.");
            Assert.True(history.CompleteRpcCoverage);
            Assert.Equal(0, history.Outside);
            Assert.True(history.Count == 0, history.Summary);
        }
        if (undispatched)
        {
            Console.WriteLine($"Undispatched correction full audit: {history.Totals}; outside={history.Outside}; historical={history.Count}; directCorrectiveCheckpoints={history.DirectCorrectiveCheckpointQueries}.");
            Console.WriteLine($"Undispatched correction row audit: {history.RowSummary}.");
            Assert.True(history.CompleteRpcCoverage);
            Assert.Equal(0, history.Outside);
            Assert.True(history.Count == 0, history.Summary);
        }
        if (measureMixed || measureConfirmed)
        {
            Console.WriteLine($"First unified lifecycle audit: {history.Totals}; outside={history.Outside}; historicalCandidates={history.Count}; directCorrectiveCheckpoints={history.DirectCorrectiveCheckpointQueries}.");
            Console.WriteLine($"First unified row audit: {history.RowSummary}.");
            Assert.True(history.CompleteRpcCoverage);
            Assert.Equal(0, history.Outside);
        }
        void BeginMixedMeasurement(string phase)
        {
            if (!measureMixed && !measureConfirmed) return;
            history.Phase = history.DirectPhase.Value = phase;
            history.MinimumGeneration = 1;
        }
        void EndMixedMeasurement()
        {
            if (!measureMixed && !measureConfirmed) return;
            history.MinimumGeneration = 0;
            history.DirectPhase.Value = null;
        }
        void BeginPendingMeasurement(string phase, long minimumGeneration)
        {
            if (!undispatched && !partialSubmit && !pauseRetirement) return;
            history.Phase = history.DirectPhase.Value = phase;
            history.MinimumGeneration = minimumGeneration;
        }
        void EndPendingMeasurement()
        {
            if (!undispatched && !partialSubmit && !pauseRetirement) return;
            history.MinimumGeneration = 0;
            history.DirectPhase.Value = null;
        }
        async Task RequirePermissionStatesAsync(string originalStatus)
        {
            await using var read = await contexts.CreateDbContextAsync();
            var permissions = await read.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync();
            Assert.Equal((mixed ? 2 : 1) * (successive && !undispatched ? 3 : 2), permissions.Length);
            var original = permissions.Where(x => RuntimePublicationCodec.Origin(x.OriginPayload).Generation < accepted.Generation.Value).ToArray();
            var current = permissions.Where(x => RuntimePublicationCodec.Origin(x.OriginPayload).Generation == accepted.Generation.Value).ToArray();
            Assert.Equal((mixed ? 2 : 1) * (successive && !undispatched ? 2 : 1), original.Length); Assert.Equal(mixed ? 2 : 1, current.Length);
            Assert.All(original, x => Assert.Equal(originalStatus, x.Status));
            Assert.All(current, x => Assert.Equal("Published", x.Status));
            Assert.Equal(mixed ? 2 : 1, await read.RuntimeIdentityBindings.CountAsync());
            if (originalStatus == "Published")
            {
                Assert.Null((await read.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.False(await read.GenerationStageCheckpoints.AnyAsync(x => x.Generation == accepted.Generation.Value && x.Stage == UpdateRetirementCompletion.Started));
            }
        }
    }
    private sealed class OmitIncompleteSupersessionLink : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        internal bool Triggered { get; private set; }
        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var link = eventData.Context!.ChangeTracker.Entries<UnusedWorkloadSupersessionRow>().SingleOrDefault(entry => entry.State == EntityState.Added);
            if (link is not null)
            {
                link.State = EntityState.Detached;
                Triggered = true;
            }
            return ValueTask.FromResult(result);
        }
    }

    private sealed class ForgeIncompleteSupersessionMember(bool forgeHandoff = false, bool forgeReady = false, bool forgeApplied = false, bool forgeKind = false, bool forgeConfirmed = false, bool forgeRetainedPublication = false, bool forgePublicationOrigin = false) : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        internal bool Triggered { get; private set; }
        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result,
            CancellationToken cancellationToken = default)
        {
            var db = (ManifestCatalogDbContext)eventData.Context!;
            var entry = db.ChangeTracker.Entries<DeploymentGenerationRow>().SingleOrDefault(item => item.State == EntityState.Added);
            if (entry is null || DurableOperationGraphCodec.Decode(entry.Entity.GraphJson) is not { IncompleteSupersession: not null } graph) return result;
            var source = entry.Entity;
            var currentPlan = await db.DurablePlans.AsNoTracking().SingleAsync(row => row.Id == source.PlanId, cancellationToken);
            var update = graph.WorkloadUpdate!.Document;
            var pending = update.SupersededIncomplete!;
            WorkloadIncompleteSupersession changed;
            if (forgeApplied || forgeConfirmed || forgeRetainedPublication) changed = pending;
            else if (forgeHandoff)
                changed = pending with { Handoff = forgeReady ? pending.Handoff! with { ObservedReady = Guid.NewGuid() } :
                    pending.Handoff!.Submitted is null ? pending.Handoff with { Execution = Guid.NewGuid() } : pending.Handoff with { Submitted = Guid.NewGuid() } };
            else
            {
                var member = Assert.Single(pending.InitialMembers);
                changed = pending with { InitialMembers = [member with { InitialTarget = member.InitialTarget with { Provider = Guid.NewGuid() } }] };
            }
            var forged = graph.WithWorkloadUpdate(new(update with { SupersededIncomplete = changed,
                Members = forgeConfirmed ? [Assert.Single(update.Members) with { Attempt = Guid.NewGuid() }] : update.Members,
                RetainedPublications = forgeRetainedPublication ? forgePublicationOrigin ?
                    [Assert.Single(update.RetainedPublications) with { OriginHash = new string('A', 64) }] : [] : update.RetainedPublications,
                Applied = forgeApplied ? forgeKind ? update.Applied! with { Kind = WorkloadAppliedBaselineKind.Workload, Revision = null } :
                    update.Applied! with { CompletionHash = new string('0', 64) } : update.Applied }));
            var commit = db.ChangeTracker.Entries<DeploymentPlanCommitRow>().Single(item => item.State == EntityState.Added);
            commit.State = EntityState.Detached;
            currentPlan.Id = Guid.CreateVersion7();
            currentPlan.GraphJson = DurableOperationGraphCodec.Encode(forged);
            currentPlan.Fingerprint = DurableOperationGraphCodec.Fingerprint(source.Inputs(), forged);
            db.DurablePlans.Add(currentPlan);
            source.PlanId = currentPlan.Id;
            source.GraphJson = currentPlan.GraphJson;
            source.Fingerprint = currentPlan.Fingerprint;
            commit.Entity.PlanId = currentPlan.Id;
            db.DeploymentPlanCommits.Add(commit.Entity);
            Triggered = true;
            return result;
        }
    }

    private sealed class CorrectiveCommitResponseLoss : Microsoft.EntityFrameworkCore.Diagnostics.DbTransactionInterceptor
    {
        internal bool Thrown { get; private set; }
        public override Task TransactionCommittedAsync(System.Data.Common.DbTransaction transaction,
            Microsoft.EntityFrameworkCore.Diagnostics.TransactionEndEventData data, CancellationToken token = default)
        {
            if (!Thrown) { Thrown = true; throw new IOException("Controlled response loss after accepting transaction commit."); }
            return Task.CompletedTask;
        }
    }

}
