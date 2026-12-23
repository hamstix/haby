using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task Corrective_capture_is_read_only_and_stale_runtime_authority_blocks_acceptance(bool initial, bool mixed)
    {
        JsonNode? envelope = null;
        var scenario = await InternalScenarioAsync(initialOnly: initial, twoComponents: mixed, configureManifest: e =>
        {
            ConfiguredDocuments(e, secondDocument: true);
            if (mixed)
            {
                var components = e["manifest"]!["spec"]!["components"]!;
                components["worker"]!["documents"] = components["api"]!["documents"]!.DeepClone();
                components["worker"]!["workloads"]!["main"]!["properties"]!["configuration"] = components["api"]!["workloads"]!["main"]!["properties"]!["configuration"]!.DeepClone();
            }
            envelope = e.DeepClone();
        });
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        var deployment = new ConfiguredSubmissionFixture(); var identity = new IdentityFixture();
        var actions = await PrepareRollout(services, scenario, deployment, identity);
        await SubmitRollout(actions, scenario, deployment);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var handlers = services.GetServices<IInternalActionHandler>().ToArray();
        var beforeProof = ""; var beforeOperations = 0;
        await using (var read = await contexts.CreateDbContextAsync())
        {
            beforeProof = (await read.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.Generation == scenario.Commit.Generation.Value && x.Stage == "ResourcesReady")).EvidenceJson;
            beforeOperations = await read.DurableOperations.CountAsync();
        }
        envelope!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:corrected";
        var revision = await ImportUpdate(services, envelope);
        var precondition = new DeploymentPrecondition.ExpectedGeneration(scenario.Commit.Generation);
        Assert.Equal(DurablePlanStatus.PlanInputUnavailable, (await planner.CreateDirectPlanAsync(scenario.Environment, revision,
            precondition, "operator", handlers, default)).Status);
        ValueTask<DurablePlanResult> Propose(string actor) => planner.CreateDirectPlanAsync(scenario.Environment, revision,
            null, actor, handlers, default, supersede: true);
        var planned = await Propose("first-actor");
        Assert.Equal(DurablePlanStatus.Planned, planned.Status);
        var alternative = Assert.IsType<DurablePlan>((await Propose("second-actor")).Plan);
        Assert.NotEqual(planned.Plan!.Id, alternative.Id);
        Assert.Equal(planned.Plan.Fingerprint, alternative.Fingerprint);
        Assert.Equal("first-actor", planned.Plan.ActorId);
        Assert.Equal("second-actor", alternative.ActorId);
        var plan = planned.Plan!;

        var captured = Assert.IsType<WorkloadUpdateInventory>(plan.Graph.WorkloadUpdate).Document;
        var pendingOrigin = Assert.IsType<WorkloadIncompleteSupersession>(captured.SupersededIncomplete);
        Assert.Equal(scenario.Commit.Generation.Value, captured.ReplacedDesiredGeneration);
        Assert.Equal(initial ? null : (long?)1, captured.Applied?.Generation);
        Assert.Equal(initial ? null : (WorkloadAppliedBaselineKind?)WorkloadAppliedBaselineKind.ResourceOnly, captured.Applied?.Kind);
        var checkpoint = ResourcesReadyCheckpointCodec.Decode(beforeProof);
        Assert.Equal(checkpoint.Id, pendingOrigin.Checkpoint);
        Assert.Equal(ResourcesReadyCheckpointCodec.Hash(beforeProof), pendingOrigin.CheckpointHash);
        Assert.Equal(scenario.Commit.PlanId.ToString(), pendingOrigin.Plan.ToString());
        var confirmed = captured.Members.Single(x => x.Component == "api");
        Assert.NotEqual(Guid.Empty, confirmed.Attempt);
        Assert.Equal("deployment-uid", confirmed.ConfirmedExisting!.Confirmation.Identity);
        Assert.Equal("registry.example/app:v1", confirmed.ConfirmedExisting.Confirmation.Image);
        if (mixed)
        {
            var pending = Assert.Single(pendingOrigin.InitialMembers, x => x.Component == "worker");
            Assert.True(pending.AdmittedGeneration is null || pending.AdmittedGeneration == scenario.Commit.Generation.Value);
        }
        Assert.Equal(mixed ? 4 : 2, captured.ObsoletePublications.Length);
        Assert.Equal(initial ? 0 : 1, plan.Graph.ReusedResources.Count);
        Assert.Equal(DurablePlanCurrentStatus.Current, await planner.CheckOperatorPlanAsync(plan.Id, handlers, default));
        await using var restarted = InternalServices(scenario.Connection, scenario.Time);
        var saved = (await restarted.GetRequiredService<IDurableDeploymentPlanner>().FindPlanAsync(plan.Id, default))!;
        Assert.Equal(plan.Fingerprint, saved.Fingerprint); Assert.Equal(plan.Graph.WorkloadUpdate!.Fingerprint, saved.Graph.WorkloadUpdate!.Fingerprint);
        Assert.Equal(precondition, saved.Precondition);
        await using (var verify = await contexts.CreateDbContextAsync())
        {
            var owner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Equal(scenario.Commit.Generation.Value, owner.DesiredGeneration); Assert.Equal(captured.Applied?.Generation, owner.AppliedGeneration);
            Assert.Equal(beforeOperations, await verify.DurableOperations.CountAsync());
            Assert.False(await verify.DeploymentPlanCommits.AnyAsync(x => x.PlanId == Guid.Parse(plan.Id.ToString())));
            Assert.Equal(beforeProof, (await verify.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.Generation == scenario.Commit.Generation.Value && x.Stage == "ResourcesReady")).EvidenceJson);
        }
        // A new publication state makes the immutable Plan stale; it is never rewritten.
        await using (var mutate = await contexts.CreateDbContextAsync())
        {
            var permission = await mutate.RuntimeConfigurationPermissions.FirstAsync();
            permission.Status = "Revoked"; permission.ConcurrencyToken = Guid.CreateVersion7();
            await mutate.SaveChangesAsync();
        }
        Assert.Equal(DurablePlanCurrentStatus.PlanStale, await planner.CheckOperatorPlanAsync(plan.Id, handlers, default));
        var committer = (PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>();
        Assert.IsType<DurableCommitResult.PlanStale>(await committer.CommitDirectPlanAsync(plan.Id, "operator", default, handlers));
        Assert.IsType<DurableCommitResult.PlanStale>(await committer.CommitDirectPlanAsync(plan.Id, "internal", default, handlers, internalComposition: true));
        await using (var verify = await contexts.CreateDbContextAsync())
        {
            var owner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Equal(scenario.Commit.Generation.Value, owner.DesiredGeneration); Assert.Equal(captured.Applied?.Generation, owner.AppliedGeneration);
            Assert.Equal(beforeOperations, await verify.DurableOperations.CountAsync());
            Assert.False(await verify.DeploymentPlanCommits.AnyAsync(x => x.PlanId == Guid.Parse(plan.Id.ToString())));
        }
        Assert.Equal(plan.Fingerprint, (await planner.FindPlanAsync(plan.Id, default))!.Fingerprint);
    }
    [Theory]
    [InlineData("no-op")]
    [InlineData("settings")]
    [InlineData("missing-proof")]
    [InlineData("uncertain")]
    [InlineData("preparing")]
    [InlineData("retirement")]
    public async Task Corrective_plan_refuses_nonimage_stale_or_unproven_incomplete_authority(string fault)
    {
        JsonNode? envelope = null;
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => envelope = e.DeepClone());
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        var deployment = new ConfiguredSubmissionFixture { LoseResponse = fault == "uncertain" };
        var identity = new IdentityFixture();
        var actions = await PrepareRollout(services, scenario, deployment, identity, configured: false);
        var key = await actions.AcceptAsync(scenario.Commit, RuntimeSubject, deployment.Contract.Action, "pending-corrective", default);
        if (fault == "uncertain") Assert.Equal(InternalActionOutcome.Uncertain, (await actions.ExecuteAsync(key, default)).Outcome);
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        if (fault == "preparing")
        {
            // The public Resource journal deliberately cannot start an internal Workload.
            // Arrange the same shared Preparing transition used by the internal executor.
            await using var prepare = await contexts.CreateDbContextAsync();
            await using var transaction = await prepare.Database.BeginTransactionAsync();
            Assert.NotNull(await DurableOperationTransitions.BeginAsync(prepare, key, scenario.Time.GetUtcNow(), default, "fixture"));
            await transaction.CommitAsync();
        }
        GenerationStageCheckpointRow? corrupted = null;
        var invalidHash = new string('0', 64);
        try
        {
            if (fault is "missing-proof" or "retirement")
            {
                await using var mutate = await contexts.CreateDbContextAsync();
                var checkpoint = await mutate.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.Stage == "ResourcesReady");
                if (fault == "missing-proof")
                {
                    Assert.Equal(ResourcesReadyCheckpointCodec.Hash(checkpoint.EvidenceJson), checkpoint.EvidenceFingerprint);
                    var immutable = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => mutate.GenerationStageCheckpoints.Where(row => row.Id == checkpoint.Id)
                        .ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceFingerprint, invalidHash)));
                    Assert.Equal("P0001", immutable.SqlState);
                    corrupted = checkpoint;
                    await ChangeFixtureHashAsync(checkpoint, checkpoint.EvidenceFingerprint, invalidHash);
                }
                else
                {
                    mutate.GenerationStageCheckpoints.Add(new() { Id = Guid.CreateVersion7(), DeploymentId = checkpoint.DeploymentId, Generation = checkpoint.Generation,
                        Stage = "RetirementStarted", FormatVersion = 1, InputFingerprint = checkpoint.InputFingerprint, EvidenceJson = "{}",
                        EvidenceFingerprint = ResourcesReadyCheckpointCodec.Hash("{}"), ConfirmedAt = scenario.Time.GetUtcNow() });
                    await mutate.SaveChangesAsync();
                }
            }
            if (fault != "no-op") envelope!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:corrected";
            if (fault == "settings") envelope!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["containerName"] = "different";
            var revision = fault == "no-op" ? scenario.Revision : await ImportUpdate(services, envelope!);
            var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            var handlers = services.GetServices<IInternalActionHandler>().ToArray();
            ValueTask<DurablePlanResult> Propose(ApplicationDeploymentId deployment, DeploymentGeneration generation) =>
                planner.CreateDirectPlanAsync(scenario.Environment, revision, new DeploymentPrecondition.ExpectedGeneration(generation),
                    "operator", handlers, default, correctiveDeployment: deployment);
            Assert.Equal(DurablePlanStatus.PlanStale, (await Propose(scenario.Commit.DeploymentId,
                DeploymentGeneration.Create(scenario.Commit.Generation.Value + 1))).Status);
            Assert.Equal(DurablePlanStatus.PlanStale, (await Propose(ApplicationDeploymentId.New(), scenario.Commit.Generation)).Status);
            Assert.Equal(DurablePlanStatus.PlanInputUnavailable, (await planner.CreateDirectPlanAsync(scenario.Environment, revision, null, "operator", handlers, default, supersede: true)).Status);
            await using var verify = await contexts.CreateDbContextAsync();
            Assert.Empty(await verify.DurablePlans.AsNoTracking().Where(x => x.RevisionNumber == revision.RevisionNumber.Value &&
                x.DirectExpectedGeneration == scenario.Commit.Generation.Value).ToArrayAsync());
            var owner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Null(owner.AppliedGeneration); Assert.Equal(1, owner.DesiredGeneration);
        }
        finally
        {
            if (corrupted is not null)
            {
                await using var verify = await contexts.CreateDbContextAsync();
                var actual = await verify.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row => row.Id == corrupted.Id);
                if (actual.EvidenceFingerprint == invalidHash)
                    await ChangeFixtureHashAsync(corrupted, invalidHash, corrupted.EvidenceFingerprint);
                var restored = await verify.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row => row.Id == corrupted.Id);
                Assert.Equal(corrupted.EvidenceFingerprint, restored.EvidenceFingerprint);
                Assert.Equal(corrupted.EvidenceJson, restored.EvidenceJson);
            }
        }

        async Task ChangeFixtureHashAsync(GenerationStageCheckpointRow checkpoint, string before, string after)
        {
            await using var db = await contexts.CreateDbContextAsync();
            await db.Database.OpenConnectionAsync();
            var catalog = db.Database.GetDbConnection().Database;
            Assert.StartsWith("haby_plan_", catalog, StringComparison.Ordinal);
            Assert.Equal(new Npgsql.NpgsqlConnectionStringBuilder(scenario.Connection).Database, catalog);
            Assert.Equal(Guid.Parse(scenario.Commit.DeploymentId.ToString()), checkpoint.DeploymentId);
            Assert.True(await db.ApplicationDeployments.AnyAsync(row => row.Id == checkpoint.DeploymentId && row.DesiredGeneration == checkpoint.Generation));
            await using (var transaction = await db.Database.BeginTransactionAsync())
            {
                await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
                Assert.Equal(1, await db.GenerationStageCheckpoints.Where(row => row.Id == checkpoint.Id && row.DeploymentId == checkpoint.DeploymentId &&
                    row.Generation == checkpoint.Generation && row.Stage == "ResourcesReady" && row.EvidenceFingerprint == before && row.EvidenceJson == checkpoint.EvidenceJson)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceFingerprint, after)));
                await transaction.CommitAsync();
            }
            await using var role = db.Database.GetDbConnection().CreateCommand();
            role.CommandText = "SHOW session_replication_role";
            Assert.Equal("origin", await role.ExecuteScalarAsync());
        }
    }

}
