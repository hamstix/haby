using Haby.Application;
using Haby.Kubernetes;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public Task Correction_of_incomplete_ordinary_UPDATE_keeps_prior_Applied_and_original_Resource_producer() =>
        CompleteCorrectionOfOrdinaryUpdate(undispatched: false);

    [Fact]
    public Task Correction_of_undispatched_ordinary_UPDATE_uses_exact_prior_Applied_terminal() =>
        CompleteCorrectionOfOrdinaryUpdate(undispatched: true);

    [Fact]
    public Task Successive_undispatched_handoff_keeps_prior_Applied_Workload_and_confirmed_physical_origin() =>
        CompleteCorrectionOfOrdinaryUpdate(undispatched: false, successive: true);

    [Fact]
    public Task Successive_submitted_handoff_keeps_prior_Applied_Workload_and_new_confirmed_physical_origin() =>
        CompleteCorrectionOfOrdinaryUpdate(undispatched: false, successive: true, submittedIntermediate: true);

    [Fact]
    public async Task Superseding_undispatched_multi_workload_uses_one_exact_applied_terminal_selection()
    {
        var step = DeploymentStep.AppliedBaseline;
        var observed = -1;
        try { await CheckSupersedingAsync(value => (step, observed) = (value, -1), value => observed = value); }
        catch (Exception error)
        {
            HostFailureDiagnostics.RecordDeployment(DeploymentCase.Superseding, step, error, observed);
            throw;
        }
    }

    private async Task CheckSupersedingAsync(Action<DeploymentStep> at, Action<int> count)
    {
        var (scenario, envelope) = await AppliedUpdateBaseline(initial: false, configured: true, multiple: true);
        var history = new SupersededGenerationReads { MeasureRows = true };
        await using var services = Services(scenario.Connection, scenario.Time, commandInterceptor: history, internalActions: true);
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var committer = (PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>();
        var handlers = services.GetServices<IInternalActionHandler>().ToArray();
        foreach (var component in envelope["manifest"]!["spec"]!["components"]!.AsObject())
            component.Value!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:ordinary-before-handoff";
        at(DeploymentStep.OrdinaryPlan);
        var next = await ImportUpdate(services, envelope, "multi-workload-ordinary-before-handoff");
        var plan = await ProposeUpdate(services, scenario, next, DeploymentAdmissionMode.Operator, "operator");
        Assert.Equal(DurablePlanStatus.Planned, plan.Status);
        at(DeploymentStep.Commit);
        var accepted = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(plan.Plan!.Id, "operator", default, handlers)).Commit;
        at(DeploymentStep.Advance);
        await AdvanceWorkloadFixtureResourcesAsync(services, accepted);
        await using var view = await contexts.CreateDbContextAsync();
        at(DeploymentStep.PriorMembers);
        var prior = await view.AppliedMemberFacts.AsNoTracking().Where(row => row.Generation == scenario.Commit.Generation.Value && row.Role == AppliedMemberFacts.PrimaryRole).ToArrayAsync();
        Assert.Equal(2, prior.Length);
        Assert.False(await view.ActionIntents.AnyAsync(row => row.Generation == accepted.Generation.Value));
        foreach (var component in envelope["manifest"]!["spec"]!["components"]!.AsObject())
            component.Value!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:corrected-handoff";
        at(DeploymentStep.CorrectionPlan);
        var corrected = await ImportUpdate(services, envelope, "multi-workload-corrected-handoff");
        history.MeasureResourceGroupProof = true;
        DurablePlanResult proposed;
        try { proposed = await planner.CreateDirectPlanAsync(scenario.Environment, corrected, null, "operator", handlers, default, supersede: true); }
        finally { history.MeasureResourceGroupProof = false; }
        Assert.Equal(DurablePlanStatus.Planned, proposed.Status);
        at(DeploymentStep.ExactMembers);
        var transition = Assert.IsType<WorkloadUpdateInventory>(proposed.Plan!.Graph.WorkloadUpdate).Document;
        Assert.NotNull(transition.SupersededIncomplete);
        Assert.Equal(2, transition.Members.Length);
        Assert.All(transition.Members, member =>
        {
            var actual = Assert.Single(prior, fact => fact.ManagedWorkloadId == member.ManagedIdentity);
            Assert.Equal(actual.FactGeneration, member.OriginGeneration);
            Assert.Equal(actual.OperationId, member.Operation);
            Assert.Equal(actual.AttemptId, member.Attempt);
        });
        Assert.False(await view.ActionIntents.AnyAsync(row => row.Generation == accepted.Generation.Value));
        Assert.Equal(accepted.Generation.Value, (await view.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
        // Stage admission and Resource metadata each revalidate completion and the Applied roster.
        // The current planning decision uses one batch for both members.
        at(DeploymentStep.CatalogQueries);
        var catalog = history.GroupProofQueries("catalog-workload-terminal");
        count(catalog);
        Assert.Equal(2, catalog);
        at(DeploymentStep.BaselineQueries);
        var baseline = history.GroupProofQueries("baseline-workload-terminal");
        count(baseline);
        Assert.Equal(2, baseline);
        at(DeploymentStep.SelectedQueries);
        var selected = history.GroupProofQueries("selected-workload-terminal");
        count(selected);
        Assert.Equal(1, selected);
        at(DeploymentStep.Cleanup);
    }

    private async Task CompleteCorrectionOfOrdinaryUpdate(bool undispatched, bool successive = false, bool submittedIntermediate = false)
    {
        var (scenario, envelope) = await AppliedUpdateBaseline(initial: false, configured: true);
        var history = new SupersededGenerationReads { MeasureRows = true };
        var measure = !successive;
        await using var services = Services(scenario.Connection, scenario.Time, commandInterceptor: history, internalActions: true);
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var committer = (PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>();
        var handlers = services.GetServices<IInternalActionHandler>().ToArray();
        envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:ordinary-bad";
        var ordinaryRevision = await ImportUpdate(services, envelope, "ordinary-bad-before-correction");
        var ordinaryPlan = await ProposeUpdate(services, scenario, ordinaryRevision, DeploymentAdmissionMode.Operator, "operator");
        Assert.Equal(DurablePlanStatus.Planned, ordinaryPlan.Status);
        var ordinary = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(ordinaryPlan.Plan!.Id,
            "operator", default, handlers)).Commit;
        var configuration = ConfigurationPreparation(services).Preparation;
        var create = new ConfiguredSubmissionFixture(); var identity = new IdentityFixture { Exists = true };
        var update = new UpdateSubmissionFixture { PendingReadiness = true };
        var actions = new InternalDurableActions(contexts, [create, identity, update], services.GetServices<IProviderConfigurationCodec>(),
            services.GetServices<IExternalOperationOutputContract>(), services.GetRequiredService<DurableActionAdmission>(),
            services.GetRequiredService<DurableOperationSerialization>(), scenario.Time, configurationPreparation: configuration);
        var publication = new InternalRuntimePublication(contexts, configuration, actions, scenario.Time);
        var submitter = new PostgreSqlWorkloadSubmission(contexts, configuration, actions, new(contexts, configuration, actions, identity.Contract.Action),
            new(publication), services.GetRequiredService<DurableOperationSerialization>(), new(), InternalDeploymentAction.Create);
        await AdvanceWorkloadFixtureResourcesAsync(services, ordinary);
        if (!undispatched)
        {
            var submitted = await submitter.SubmitAsync(ordinary.DeploymentId, ordinary.Generation, "operator", default);
            Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Stage + "/" + submitted.Reason);
            var pending = await BatchFacade(services, scenario, actions, create, identity).WaitAsync(ordinary.DeploymentId, ordinary.Generation,
                "ordinary-bad-pending", "operator", new(MaximumRounds: 1), null, default);
            Assert.False(pending.CurrentReady); Assert.False(pending.CurrentApplied);
        }
        string originalProof;
        AppliedMemberFactRow? prior = null;
        await using (var read = await contexts.CreateDbContextAsync())
        {
            Assert.Equal(scenario.Commit.Generation.Value, (await read.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            if (undispatched)
            {
                Assert.False(await read.ActionIntents.AnyAsync(x => x.Generation == ordinary.Generation.Value));
                Assert.False(await read.DurableOperationAttempts.AnyAsync(x => x.Generation == ordinary.Generation.Value));
                prior = await read.AppliedMemberFacts.AsNoTracking().SingleAsync(x => x.Generation == scenario.Commit.Generation.Value &&
                    x.Role == AppliedMemberFacts.PrimaryRole);
            }
            var deploymentId = Guid.Parse(ordinary.DeploymentId.ToString());
            var plans = await read.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == deploymentId &&
                    row.Generation < scenario.Commit.Generation.Value).Select(row => row.PlanId).ToArrayAsync();
                var stages = await read.GenerationStageCheckpoints.AsNoTracking().Where(row => row.DeploymentId == deploymentId &&
                    row.Generation < scenario.Commit.Generation.Value).Select(row => row.Id).ToArrayAsync();
            history.SupersededIds = plans.Concat(stages).ToHashSet();
            originalProof = (await read.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.Generation == ordinary.Generation.Value &&
                x.Stage == ResourcesReadyCheckpoint.Stage)).EvidenceJson;
            Assert.False(await read.GenerationStageCheckpoints.AnyAsync(x => x.Generation == ordinary.Generation.Value && x.Stage == UpdateRetirementCompletion.Started));
        }
        envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:ordinary-corrected";
        var fixedRevision = await ImportUpdate(services, envelope, "correction-of-ordinary");
        history.MeasureResourceGroupProof = true;
        Begin("Plan");
        DurablePlanResult plan;
        try
        {
            plan = await planner.CreateDirectPlanAsync(scenario.Environment, fixedRevision, null, "operator", handlers, default, supersede: true);
        }
        finally
        {
            history.MeasureResourceGroupProof = false;
            End();
        }
        Assert.Equal(DurablePlanStatus.Planned, plan.Status);

        var transition = Assert.IsType<WorkloadUpdateInventory>(plan.Plan!.Graph.WorkloadUpdate).Document;
        Assert.Equal(scenario.Commit.Generation.Value, transition.Applied!.Generation);
        var pendingOrigin = Assert.IsType<WorkloadIncompleteSupersession>(transition.SupersededIncomplete);
        var checkpoint = ResourcesReadyCheckpointCodec.Decode(originalProof);
        Assert.Equal(checkpoint.Id, pendingOrigin.Checkpoint);
        Assert.Equal(ResourcesReadyCheckpointCodec.Hash(originalProof), pendingOrigin.CheckpointHash);
        Assert.Equal(ordinary.Generation.Value, pendingOrigin.CheckpointGeneration);
        Assert.Empty(pendingOrigin.InitialMembers);
        var member = Assert.Single(transition.Members);
        Assert.NotNull(member.ConfirmedExisting);
        if (undispatched)
        {
            Assert.Equal(prior!.FactGeneration, member.OriginGeneration);
            Assert.Equal(prior.OperationId, member.Operation);
            Assert.Equal(prior.AttemptId, member.Attempt);
            Assert.Equal(0, history.GroupProofQueries("corrective-member-history"));
            Console.WriteLine($"First ordinary corrective Plan: {history.Totals}; historical={history.Count}; outside={history.Outside}.");
            Assert.True(history.Count == 0, $"Historical first ordinary correction: {history.Summary}.");
            Assert.Equal(0, history.Outside);
        }
        else Assert.Equal(ordinary.Generation.Value, member.OriginGeneration);
        Assert.Equal(DurablePlanCurrentStatus.Current, await planner.CheckOperatorPlanAsync(plan.Plan.Id, handlers, default));
        var fault = new ForgeIncompleteSupersessionMember(forgeApplied: true);
        await using (var faulty = Services(scenario.Connection, scenario.Time, internalActions: true, saveInterceptor: fault))
        {
            var faulted = (PostgreSqlDurableDesiredStateCommitter)faulty.GetRequiredService<IDurableDesiredStateCommitter>();
            var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await faulted.CommitDirectPlanAsync(plan.Plan.Id, "operator", default, handlers));
            Assert.Equal("P0001", refused.SqlState);
            Assert.Equal("Incomplete supersession prior Applied anchor differs", refused.MessageText);
            Assert.True(fault.Triggered);
            await using var exact = await contexts.CreateDbContextAsync();
            var owner = await exact.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Equal(ordinary.Generation.Value, owner.DesiredGeneration);
            Assert.Equal(scenario.Commit.Generation.Value, owner.AppliedGeneration);
            Assert.False(await exact.DeploymentGenerations.AnyAsync(row => row.Generation > ordinary.Generation.Value));
            Assert.False(await exact.Set<UnusedWorkloadSupersessionRow>().AnyAsync(row => row.SuccessorGeneration > ordinary.Generation.Value));
        }
        history.DirectCorrectiveCheckpoint = checkpoint.Id;
        history.DirectHandoffSubmission = pendingOrigin.Handoff?.Submitted;
        DurablePlanCommit corrected;
        Begin("Commit");
        try { corrected = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(plan.Plan.Id, "operator", default, handlers)).Commit; }
        finally { End(); }
        Assert.Equal(corrected, Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(plan.Plan.Id, "operator", default, handlers)).Commit);
        await using (var read = await contexts.CreateDbContextAsync())
        {
            var ids = await read.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation == ordinary.Generation.Value).Select(row => row.Id).ToArrayAsync();
            history.SupersededIds.UnionWith(ids);
            history.SupersededIds.Add(Guid.Parse(ordinary.PlanId.ToString()));
            history.SupersededGenerations.Add(ordinary.Generation.Value);
        }
        if (successive)
        {
            var intermediate = corrected;
            await AdvanceWorkloadFixtureResourcesAsync(services, intermediate);
            if (submittedIntermediate)
            {
                var submitted = await submitter.SubmitAsync(intermediate.DeploymentId, intermediate.Generation, "operator", default);
                Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Stage + "/" + submitted.Reason);
            }
            Guid? submittedId = null;
            await using (var read = await contexts.CreateDbContextAsync())
            {
                var owner = await read.ApplicationDeployments.AsNoTracking().SingleAsync();
                Assert.Equal(scenario.Commit.Generation.Value, owner.AppliedGeneration);
                Assert.Equal(intermediate.Generation.Value, owner.DesiredGeneration);
                if (submittedIntermediate)
                {
                    var terminal = Assert.Single(await read.DurableOperations.AsNoTracking().Where(row => row.Generation == intermediate.Generation.Value).ToArrayAsync());
                    Assert.Equal("Succeeded", terminal.State);
                    Assert.Equal(1, terminal.AttemptNumber);
                    submittedId = (await read.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row => row.Generation == intermediate.Generation.Value && row.Stage == "WorkloadsSubmitted")).Id;
                    Assert.False(await read.GenerationStageCheckpoints.AnyAsync(row => row.Generation == intermediate.Generation.Value && row.Stage == UpdateRetirementCompletion.Started));
                }
                else
                {
                    Assert.Empty(await read.ActionIntents.AsNoTracking().Where(row => row.Generation == intermediate.Generation.Value).ToArrayAsync());
                    Assert.Empty(await read.DurableOperationAttempts.AsNoTracking().Where(row => row.Generation == intermediate.Generation.Value).ToArrayAsync());
                }
                var current = await InternalGenerationAuthority.RequireStageReadAsync(read, intermediate, default);
                var readyProof = await DurableAggregateCompletion.ReadAsync(read, current, default, internalResourceStage: true);
                Assert.Equal(pendingOrigin.Checkpoint, readyProof!.Id);
                if (!submittedIntermediate) Assert.Empty(await read.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation == intermediate.Generation.Value).ToArrayAsync());
            }
            envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:successive-prior-applied";
            var successorRevision = await ImportUpdate(services, envelope, "successive-prior-applied");
            measure = true;
            Begin("Plan");
            DurablePlanResult successor;
            try { successor = await planner.CreateDirectPlanAsync(scenario.Environment, successorRevision, null, "operator", handlers, default, supersede: true); }
            finally { End(); }
            Assert.Equal(DurablePlanStatus.Planned, successor.Status);
            var next = Assert.IsType<WorkloadUpdateInventory>(successor.Plan!.Graph.WorkloadUpdate).Document;
            Assert.Equal(transition.Applied, next.Applied);
            Assert.Equal(intermediate.Generation.Value, next.ReplacedDesiredGeneration);
            Assert.Equal(pendingOrigin.Checkpoint, next.SupersededIncomplete!.Checkpoint);
            Assert.Equal(pendingOrigin.CheckpointHash, next.SupersededIncomplete.CheckpointHash);
            var newMember = Assert.Single(next.Members);
            if (submittedIntermediate)
            {
                Assert.Equal(intermediate.Generation.Value, newMember.OriginGeneration);
                Assert.Equal(member.OriginGeneration, newMember.ConfirmedExisting!.PreviousGeneration);
                Assert.Equal(member.Operation, newMember.ConfirmedExisting.PreviousOperation);
                Assert.Equal(submittedId, next.SupersededIncomplete.Handoff!.Submitted);
                Assert.All(transition.ObsoletePublications, item => Assert.Contains(item, next.ObsoletePublications));
            }
            else
            {
                Assert.Equal(member.OriginGeneration, newMember.OriginGeneration);
                Assert.Equal(member.Attempt, newMember.Attempt);
                Assert.Equal(member.Operation, newMember.Operation);
                Assert.Equal(transition.ObsoletePublications, next.ObsoletePublications);
            }
            Assert.Equal(DurablePlanCurrentStatus.Current, await planner.CheckOperatorPlanAsync(successor.Plan.Id, handlers, default));
            foreach (var forged in new[] { new ForgeIncompleteSupersessionMember(forgeApplied: true), new ForgeIncompleteSupersessionMember(forgeConfirmed: true) })
            {
                await using var faulty = Services(scenario.Connection, scenario.Time, internalActions: true, saveInterceptor: forged);
                var faulted = (PostgreSqlDurableDesiredStateCommitter)faulty.GetRequiredService<IDurableDesiredStateCommitter>();
                var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await faulted.CommitDirectPlanAsync(successor.Plan.Id, "operator", default, handlers));
                Assert.Equal("P0001", refused.SqlState);
                Assert.True(forged.Triggered);
                await using var unchanged = await contexts.CreateDbContextAsync();
                var owner = await unchanged.ApplicationDeployments.AsNoTracking().SingleAsync();
                Assert.Equal(intermediate.Generation.Value, owner.DesiredGeneration);
                Assert.Equal(scenario.Commit.Generation.Value, owner.AppliedGeneration);
                Assert.False(await unchanged.DeploymentGenerations.AnyAsync(row => row.Generation > intermediate.Generation.Value));
                Assert.False(await unchanged.Set<UnusedWorkloadSupersessionRow>().AnyAsync(row => row.SuccessorGeneration > intermediate.Generation.Value));
            }
            history.ResetGroupProofQueries();
            history.MeasureResourceGroupProof = submittedIntermediate;
            Begin("Commit");
            try { corrected = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(successor.Plan.Id, "operator", default, handlers)).Commit; }
            finally { history.MeasureResourceGroupProof = false; End(); }
            if (submittedIntermediate)
            {
                var selections = history.GroupProofQueries("document-selection-provider-instance");
                Console.WriteLine($"Incomplete Commit document selections: {selections}.");
                Assert.Equal(2, selections);
            }
            await using (var restarted = InternalServices(scenario.Connection, scenario.Time))
            {
                var replay = (PostgreSqlDurableDesiredStateCommitter)restarted.GetRequiredService<IDurableDesiredStateCommitter>();
                Assert.Equal(corrected, Assert.IsType<DurableCommitResult.Committed>(await replay.CommitDirectPlanAsync(successor.Plan.Id, "operator", default,
                    restarted.GetServices<IInternalActionHandler>().ToArray())).Commit);
            }
            await using var exact = await contexts.CreateDbContextAsync();
            history.SupersededIds.Add(Guid.Parse(intermediate.PlanId.ToString()));
            history.SupersededGenerations.Add(intermediate.Generation.Value);
            if (submittedIntermediate)
            {
                history.DirectHandoffSubmission = submittedId;
                history.SupersededIds.Add(submittedId!.Value);
                Assert.Single(await exact.ActionIntents.AsNoTracking().Where(row => row.Generation == intermediate.Generation.Value).ToArrayAsync());
            }
            else Assert.Empty(await exact.ActionIntents.AsNoTracking().Where(row => row.Generation == intermediate.Generation.Value).ToArrayAsync());
            var stale = await submitter.SubmitAsync(intermediate.DeploymentId, intermediate.Generation, "operator", default);
            Assert.NotEqual("submitted", stale.Outcome);
            Assert.Equal(submittedIntermediate ? 2 : 1, update.Writes);
        }
        update.PendingReadiness = false;
        Begin("Execute");
        try { await AdvanceWorkloadFixtureResourcesAsync(services, corrected); }
        finally { End(); }
        WorkloadSubmissionResult correctedSubmission;
        Begin("Submit");
        try { correctedSubmission = await submitter.SubmitAsync(corrected.DeploymentId, corrected.Generation, "operator", default); }
        finally { End(); }
        Assert.True(correctedSubmission.Outcome == "submitted", correctedSubmission.Outcome + "/" + correctedSubmission.Stage + "/" + correctedSubmission.Reason);
        GenerationReadinessResult ready;
        Begin("Wait");
        try { ready = await BatchFacade(services, scenario, actions, create, identity).WaitAsync(corrected.DeploymentId, corrected.Generation,
            "corrected-ordinary-ready", "operator", new(MaximumRounds: 1), null, default); }
        finally { End(); }
        Assert.True(ready.CurrentReady); Assert.True(ready.CurrentApplied, ready.CompletionReason);
        Assert.Equal(undispatched ? 1 : submittedIntermediate ? 3 : 2, update.Writes); Assert.Equal(0, create.Writes);
        await using var verify = await contexts.CreateDbContextAsync();
        Assert.Equal(corrected.Generation.Value, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        var resource = Assert.Single(await verify.ResourceManagement.AsNoTracking().ToArrayAsync());
        Assert.True(resource.SourceGeneration < scenario.Commit.Generation.Value);
        var originalResource = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.Generation == resource.SourceGeneration);
        var resourceIds = DurableOperationGraphCodec.Decode(originalResource.GraphJson).Nodes.Select(x => x.Id.Value).ToArray();
        Assert.All(await verify.DurableOperations.AsNoTracking().Where(x => x.Generation == resource.SourceGeneration && resourceIds.Contains(x.OperationId)).ToArrayAsync(),
            x => Assert.Equal(1, x.AttemptNumber));
        var permissions = await verify.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync();
        Assert.All(permissions.Where(x => RuntimePublicationCodec.Origin(x.OriginPayload).Generation < corrected.Generation.Value), x => Assert.Equal("Revoked", x.Status));
        Assert.All(permissions.Where(x => RuntimePublicationCodec.Origin(x.OriginPayload).Generation == corrected.Generation.Value), x => Assert.Equal("Published", x.Status));
        var historical = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.Generation == ordinary.Generation.Value);
        _ = await InternalGenerationAuthority.RequireStageReadAsync(verify, historical, default);
        Assert.False(await verify.GenerationStageCheckpoints.AnyAsync(x => x.Generation == ordinary.Generation.Value && x.Stage == InitialRetirementCompletion.Stage));
        Console.WriteLine($"Prior Applied handoff full audit: {history.Totals}; outside={history.Outside}; historical={history.Count}; directCorrectiveCheckpoints={history.DirectCorrectiveCheckpointQueries}; directHandoffSubmissions={history.DirectHandoffSubmissionQueries}.");
        Console.WriteLine($"Prior Applied handoff row audit: {history.RowSummary}.");
        Assert.True(history.CompleteRpcCoverage);
        Assert.Equal(0, history.Outside);
        Assert.True(history.Count == 0, history.Summary);
        void Begin(string phase)
        {
            if (!measure) return;
            history.Phase = history.DirectPhase.Value = phase;
            history.MinimumGeneration = scenario.Commit.Generation.Value;
        }
        void End()
        {
            history.MinimumGeneration = 0;
            history.DirectPhase.Value = null;
        }
    }
    // These catalog tests invoke the internal Submit implementation directly.
    // Establish the same ResourcesReady boundary the authenticated Execute RPC provides.
    private static async Task AdvanceWorkloadFixtureResourcesAsync(IServiceProvider services, DurablePlanCommit accepted)
    {
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var outputs = services.GetServices<IExternalOperationOutputContract>().ToArray();
        var codecs = services.GetServices<IProviderConfigurationCodec>().ToArray();
        var admission = services.GetRequiredService<DurableActionAdmission>();
        var id = Guid.Parse(accepted.DeploymentId.ToString());
        var generation = accepted.Generation.Value;
        DurableAggregateCompletion.ReadinessPreparation prepared;
        await using (var read = await contexts.CreateDbContextAsync())
        {
            var source = await InternalGenerationAuthority.RequireStageAsync(read, accepted, default);
            if (await DurableAggregateCompletion.ReadAsync(read, source, default, internalResourceStage: true) is not null) return;
            var metadata = await DurableAggregateCompletion.InspectMetadataAsync(read, id, generation, outputs, codecs, default, admission,
                internalResourceStage: true);
            prepared = Assert.IsType<DurableAggregateCompletion.ReadinessPreparation>(await DurableAggregateCompletion.PrepareAsync(read, metadata, default));
        }
        await using var write = await contexts.CreateDbContextAsync();
        await using var transaction = await write.Database.BeginTransactionAsync();
        Assert.NotNull(await DurableAggregateCompletion.TryAdvanceAsync(write, id, generation, default, outputs, admission, codecs, prepared,
            internalResourceStage: true));
        await transaction.CommitAsync();
    }
}
