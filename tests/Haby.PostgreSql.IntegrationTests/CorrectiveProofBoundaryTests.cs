using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Theory]
    [InlineData("different-valid-older-proof")]
    [InlineData("altered-origin-fingerprint")]
    [InlineData("broken-original-plan-link")]
    [InlineData("wrong-resource-revision")]
    public async Task Older_Resource_shape_never_authorizes_substituted_plan_CAS_or_historical_source(string fault)
    {
        JsonNode? envelope = null;
        var scenario = await InternalScenarioAsync(configureManifest: e => envelope = e.DeepClone());
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        var deployment = new ConfiguredSubmissionFixture();
        var identity = new IdentityFixture();
        var actions = await PrepareRollout(services, scenario, deployment, identity, configured: false);
        await SubmitRollout(actions, scenario, deployment);
        envelope!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:proof-checked";
        var revision = await ImportUpdate(services, envelope, "proof-checked");
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var handlers = services.GetServices<IInternalActionHandler>().ToArray();
        var plan = (await planner.CreateDirectPlanAsync(scenario.Environment, revision,
                new DeploymentPrecondition.ExpectedGeneration(scenario.Commit.Generation), "operator", handlers, default,
                correctiveDeployment: scenario.Commit.DeploymentId)).Plan!;
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        Guid fakeId; string forgedGraph; string forgedFingerprint;
        await using (var arrange = await contexts.CreateDbContextAsync())
        {
            var original = await arrange.DurablePlans.AsNoTracking().SingleAsync(x => x.Id == Guid.Parse(plan.Id.ToString()));
            var proofRow = await arrange.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.Generation == 1 && x.Stage == "ResourcesReady");
            var transition = Assert.IsType<WorkloadUpdateInventory>(plan.Graph.WorkloadUpdate).Document;
            var pending = Assert.IsType<WorkloadIncompleteSupersession>(transition.SupersededIncomplete);
            Assert.Equal(WorkloadAppliedBaselineKind.ResourceOnly, transition.Applied!.Kind);
            Assert.Equal(proofRow.Id, transition.Applied.Completion);
            var prior = await arrange.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.Generation == 1);
            Assert.Equal(prior.RevisionNumber, transition.Applied.Revision);
            Assert.NotEqual(pending.Checkpoint, proofRow.Id);
            var older = await DurableAggregateCompletion.ReadAsync(arrange,
                prior, default);
            Assert.Equal(proofRow.EvidenceJson, ResourcesReadyCheckpointCodec.Encode(older!));
            var document = fault switch
            {
                "different-valid-older-proof" => pending with { Checkpoint = older!.Id, CheckpointHash = proofRow.EvidenceFingerprint },
                "altered-origin-fingerprint" => pending with { Checkpoint = older!.Id, CheckpointHash = proofRow.EvidenceFingerprint, CheckpointFingerprint = older.InputFingerprint, Fingerprint = older.InputFingerprint },
                "wrong-resource-revision" => pending,
                _ => pending with { Plan = Guid.CreateVersion7() }
            };
            // Shape construction is deliberately not authority: even a valid older same-deployment proof must be recaptured.
            if (fault == "altered-origin-fingerprint")
                Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(transition with { SupersededIncomplete = document with { Fingerprint = pending.Fingerprint } }));
            var graph = new DurableOperationGraph(plan.Graph.Nodes, plan.Graph.ReusedResources, plan.Graph.Baseline! with { Fingerprint = document.Fingerprint }, plan.Graph.RetainedResources)
            { Acquisitions = plan.Graph.Acquisitions, ObservationGroups = plan.Graph.ObservationGroups }.WithWorkloadUpdate(new(transition with
                {
                    SupersededIncomplete = document,
                    Applied = fault == "wrong-resource-revision" ? transition.Applied with { Revision = prior.RevisionNumber + 1 } : transition.Applied
                }));
            forgedGraph = DurableOperationGraphCodec.Encode(graph); forgedFingerprint = DurableOperationGraphCodec.Fingerprint(original.Inputs(), graph);
            fakeId = Guid.CreateVersion7();
            arrange.DurablePlans.Add(new() { Id = fakeId, DirectExpectedGeneration = original.DirectExpectedGeneration, InternalEffects = true,
                EnvironmentRecordId = original.EnvironmentRecordId, EnvironmentKey = original.EnvironmentKey, ApplicationRecordId = original.ApplicationRecordId,
                RevisionNumber = original.RevisionNumber, SnapshotFormatVersion = original.SnapshotFormatVersion, ProviderInputsJson = original.ProviderInputsJson,
                GraphJson = forgedGraph, ConfigurationJson = original.ConfigurationJson, Fingerprint = forgedFingerprint,
                CreatedAt = original.CreatedAt, ExpiresAt = original.ExpiresAt, ActorId = original.ActorId });
            foreach (var pin in await arrange.InternalPlanInputs.AsNoTracking().Where(x => x.PlanId == original.Id).ToArrayAsync())
                arrange.InternalPlanInputs.Add(new() { PlanId = fakeId, Subject = pin.Subject, ProviderId = pin.ProviderId,
                    ConfigurationRevision = pin.ConfigurationRevision, PlacementId = pin.PlacementId });
            await arrange.SaveChangesAsync();
        }
        var fake = DeploymentPlanId.Parse(fakeId.ToString());
        Assert.Equal(DurablePlanCurrentStatus.PlanStale, await planner.CheckOperatorPlanAsync(fake, handlers, default));
        var committer = (PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>();
        Assert.IsType<DurableCommitResult.PlanStale>(await committer.CommitDirectPlanAsync(fake, "operator", default, handlers));
        await using (var verify = await contexts.CreateDbContextAsync())
        {
            Assert.Equal(scenario.Commit.Generation.Value, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
            Assert.Equal(2, await verify.DeploymentGenerations.CountAsync());
        }
        if (fault == "broken-original-plan-link")
        {
            var forgeKind = new ForgeIncompleteSupersessionMember(forgeApplied: true, forgeKind: true);
            await using (var faulty = Services(scenario.Connection, scenario.Time, internalActions: true, saveInterceptor: forgeKind))
            {
                var faulted = (PostgreSqlDurableDesiredStateCommitter)faulty.GetRequiredService<IDurableDesiredStateCommitter>();
                var refused = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await faulted.CommitDirectPlanAsync(plan.Id, "operator", default, handlers));
                Assert.Equal("P0001", refused.SqlState);
                Assert.Equal("Incomplete supersession prior Applied anchor differs", refused.MessageText);
                Assert.True(forgeKind.Triggered);
            }
            await using var exact = await contexts.CreateDbContextAsync();
            var owner = await exact.ApplicationDeployments.AsNoTracking().SingleAsync();
            var baseline = Assert.IsType<WorkloadAppliedBaseline>(await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(exact, owner, default));
            Assert.Equal(plan.Graph.WorkloadUpdate!.Document.Applied, baseline);
            Assert.Equal(scenario.Commit.Generation.Value, owner.DesiredGeneration);
            Assert.Equal(1, owner.AppliedGeneration);
            Assert.StartsWith("haby_plan_", exact.Database.GetDbConnection().Database, StringComparison.Ordinal);
            Assert.Equal(new Npgsql.NpgsqlConnectionStringBuilder(scenario.Connection).Database, exact.Database.GetDbConnection().Database);
            var selected = exact.GenerationStageCheckpoints.Where(row => row.DeploymentId == owner.Id && row.Generation == baseline.Generation &&
                row.Stage == "ResourcesReady" && row.Id == baseline.Completion && row.EvidenceFingerprint == baseline.CompletionHash);
            var normal = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => selected.ExecuteDeleteAsync());
            Assert.Equal("P0001", normal.SqlState);
            await using (var faulted = await exact.Database.BeginTransactionAsync())
            {
                await exact.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
                Assert.Equal(1, await selected.ExecuteDeleteAsync());
                Assert.Null(await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(exact, owner, default));
                await faulted.RollbackAsync();
            }
            Assert.Equal(baseline, await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(exact, owner, default));
            Assert.Equal(2, await exact.DeploymentGenerations.CountAsync());
        }
        var accepted = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(plan.Id, "operator", default, handlers)).Commit;
        await using var history = await contexts.CreateDbContextAsync();
        var source = await InternalGenerationAuthority.RequireStageReadAsync(history, accepted, default);
        var forged = (DeploymentGenerationRow)history.Entry(source).CurrentValues.ToObject();
        forged.GraphJson = forgedGraph; forged.Fingerprint = forgedFingerprint;
        var rejected = await Assert.ThrowsAsync<InvalidDataException>(() => InternalGenerationAuthority.RequireStageReadAsync(history, forged, default));
        Assert.Equal("Update read source mismatch.", rejected.Message);
        Assert.False(await history.GenerationStageCheckpoints.AnyAsync(x => x.Generation == accepted.Generation.Value && x.Stage == InitialRetirementCompletion.Stage));
        if (fault == "different-valid-older-proof")
        {
            await using var restarted = InternalServices(scenario.Connection, scenario.Time);
            var restartedContexts = restarted.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            var configuration = ConfigurationPreparation(restarted).Preparation;
            var update = new UpdateSubmissionFixture();
            var continuation = new InternalDurableActions(restartedContexts, [deployment, identity, update], restarted.GetServices<IProviderConfigurationCodec>(),
                restarted.GetServices<IExternalOperationOutputContract>(), restarted.GetRequiredService<DurableActionAdmission>(),
                restarted.GetRequiredService<DurableOperationSerialization>(), scenario.Time, configurationPreparation: configuration);
            var publication = new InternalRuntimePublication(restartedContexts, configuration, continuation, scenario.Time);
            var submitter = new PostgreSqlWorkloadSubmission(restartedContexts, configuration, continuation,
                new(restartedContexts, configuration, continuation, identity.Contract.Action), new(publication),
                restarted.GetRequiredService<DurableOperationSerialization>(), new(), InternalDeploymentAction.Create);
            await AdvanceWorkloadFixtureResourcesAsync(restarted, accepted);
            var submitted = await submitter.SubmitAsync(accepted.DeploymentId, accepted.Generation, "operator", default);
            Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Stage + "/" + submitted.Reason);
            var ready = await BatchFacade(restarted, scenario, continuation, deployment, identity).WaitAsync(accepted.DeploymentId, accepted.Generation,
                "resource-only-supersession-ready", "operator", new(MaximumRounds: 1), null, default);
            Assert.True(ready.CurrentReady); Assert.True(ready.CurrentApplied, ready.CompletionReason);
            var replay = await BatchFacade(restarted, scenario, continuation, deployment, identity).WaitAsync(accepted.DeploymentId, accepted.Generation,
                "resource-only-supersession-ready", "operator", new(MaximumRounds: 1), null, default);
            Assert.True(replay.Replayed); Assert.True(replay.OriginalRequestApplied); Assert.False(replay.CurrentApplied);
            Assert.Equal(1, deployment.Writes); Assert.Equal(1, update.Writes);
            await using var verify = await restartedContexts.CreateDbContextAsync();
            Assert.Equal(accepted.Generation.Value, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Single(await verify.ResourceManagement.AsNoTracking().ToArrayAsync());
            Assert.All(await verify.DurableOperations.AsNoTracking().Where(row => row.Generation == 1).ToArrayAsync(), row => Assert.Equal(1, row.AttemptNumber));
        }
    }
}
