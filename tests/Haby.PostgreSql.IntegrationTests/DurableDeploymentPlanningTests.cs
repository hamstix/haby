using System.Text;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Haby.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests(PostgreSqlFixture fixture) : IClassFixture<PostgreSqlFixture>
{
    private const string Implementation = PostgreSqlDatabaseCheckpointCapability.ImplementationId;
    private const string AnyObject = """{"type":"object"}""";
    private static readonly ManifestContractCatalog Catalog = new(
        [new(ResourceTypeId.Create("postgresql.database/v1alpha1"), AnyObject, AnyObject)],
        [], [], []);
    private static readonly byte[] Envelope = Encoding.UTF8.GetBytes(
        """{"applicationVersion":"v1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"operator-example"},"spec":{"resources":{"db":{"type":"postgresql.database/v1alpha1","providerRef":"postgresql.primary","properties":{"name":"sample_db"}}}}}}""");

    [Fact]
    public async Task Direct_plans_store_independent_exact_proposals_without_staged_or_accepted_state()
    {
        var setup = await PrepareCommitAsync();
        await using var services = Services(setup.Connection, setup.Time);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var precondition = new DeploymentPrecondition.ExpectedAbsence();
        var stale = await planner.CreateDirectPlanAsync(setup.Environment, setup.Revision,
            new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(1)), "stale", [], default);
        Assert.Equal(DurablePlanStatus.PlanStale, stale.Status);
        Assert.Null(stale.Plan);

        var created = await planner.CreateDirectPlanAsync(setup.Environment, setup.Revision, precondition, "first", [], default);
        var competing = await planner.CreateDirectPlanAsync(setup.Environment, setup.Revision, precondition, "second", [], default);
        Assert.Equal(DurablePlanStatus.Planned, created.Status);
        Assert.Equal(DurablePlanStatus.Planned, competing.Status);
        var first = Assert.IsType<DurablePlan>(created.Plan);
        var second = Assert.IsType<DurablePlan>(competing.Plan);
        Assert.NotEqual(first.Id, second.Id);
        Assert.Equal(first.Fingerprint, second.Fingerprint);
        Assert.Equal(precondition, first.Precondition);
        Assert.Equal(setup.Environment, first.Inputs.Environment);
        Assert.Equal(setup.Revision, first.Inputs.Revision);
        Assert.Equal("first", first.ActorId);
        Assert.Equal("second", second.ActorId);
        Assert.Equal(TimeSpan.FromHours(24), first.ExpiresAt - first.CreatedAt);
        Assert.Equal(DurablePlanCurrentStatus.Current, await planner.CheckPlanAsync(first.Id, default));

        setup.Time.Advance(TimeSpan.FromHours(24));
        await using var restarted = Services(setup.Connection, setup.Time);
        var reload = restarted.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var restored = Assert.IsType<DurablePlan>(await reload.FindPlanAsync(first.Id, default));
        Assert.Equal(first.Id, restored.Id);
        Assert.Equal(first.Precondition, restored.Precondition);
        Assert.Equal(first.Inputs, restored.Inputs);
        Assert.Equal(first.Fingerprint, restored.Fingerprint);
        Assert.Equal(first.ExpiresAt, restored.ExpiresAt);
        Assert.Equal(DurablePlanCurrentStatus.Expired, await reload.CheckPlanAsync(first.Id, default));
        await using var verify = await restarted.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(2, await verify.DurablePlans.CountAsync());


        Assert.Empty(await verify.DeploymentPlanCommits.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.ApplicationDeployments.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.ProtectedCredentialOwners.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public async Task Direct_plan_commit_replays_its_receipt_and_keeps_no_op_generation_authority()
    {
        var setup = await PrepareCommitAsync(isolateTarget: true);
        await using var services = Services(setup.Connection, setup.Time);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>());
        var absent = new DeploymentPrecondition.ExpectedAbsence();
        async Task<DurablePlan> Propose(DeploymentPrecondition expected) =>
            Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(setup.Environment, setup.Revision,
                expected, "planner", [], default)).Plan);

        var first = await Propose(absent);
        var competing = await Propose(absent);
        var expired = await Propose(absent);
        var original = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(first.Id, "first", default)).Commit;
        Assert.Equal(first.Id, original.PlanId);

        Assert.Equal(DeploymentGeneration.Create(1), original.Generation);
        Assert.IsType<DurableCommitResult.PlanStale>(await committer.CommitDirectPlanAsync(competing.Id, "loser", default));

        var admission = new PostgreSqlDeploymentExecutionAdmission(
            services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), setup.Time,
            services.GetRequiredService<DurableActionRegistry>());
        var claim = await admission.AdmitAsync(original.DeploymentId, original.Generation, "executor", default);
        Assert.Equal(DeploymentExecutionAdmissionStatus.Admitted, claim.Status);
        Assert.True(claim.Active);
        Assert.Equal(original, Assert.IsType<DurableCommitResult.Committed>(
            await committer.CommitDirectPlanAsync(first.Id, "replay-during-execute", default)).Commit);
        Assert.IsType<DurableCommitResult.PlanStale>(await committer.CommitDirectPlanAsync(competing.Id, "loser-during-execute", default));
        setup.Time.Advance(TimeSpan.FromHours(24));
        Assert.IsType<DurableCommitResult.Expired>(await committer.CommitDirectPlanAsync(expired.Id, "expired", default));
        Assert.Equal(original, Assert.IsType<DurableCommitResult.Committed>(
            await committer.CommitDirectPlanAsync(first.Id, "replay-after-expiry", default)).Commit);

        using (new DeploymentExecutionScope(original.DeploymentId, original.Generation, claim.ExecutionId!.Value))
        {
            var executed = await services.GetRequiredService<DurableGenerationRunner>().RunAsync(original.DeploymentId, original.Generation, default);
            Assert.Null(executed.StopOutcome);
            Assert.Equal(1, executed.Progress?.AppliedGeneration);
        }
        var noOp = await Propose(new DeploymentPrecondition.ExpectedGeneration(original.Generation));
        var acceptedNoOp = Assert.IsType<DurableCommitResult.Committed>(
            await committer.CommitDirectPlanAsync(noOp.Id, "no-op", default)).Commit;
        Assert.Equal(noOp.Id, acceptedNoOp.PlanId);
        Assert.Equal(original.Generation, acceptedNoOp.Generation);
        Assert.Equal(original.DeploymentId, acceptedNoOp.DeploymentId);
        Assert.Equal(acceptedNoOp, Assert.IsType<DurableCommitResult.Committed>(
            await committer.CommitDirectPlanAsync(noOp.Id, "retry", default)).Commit);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(2, await verify.DeploymentPlanCommits.CountAsync());
        var generation = Assert.Single(await verify.DeploymentGenerations.AsNoTracking().ToArrayAsync());
        Assert.Equal(Guid.Parse(original.PlanId.ToString()), generation.PlanId);
        Assert.Equal(original.ActorId, generation.ActorId);

    }

    [Fact]
    public async Task Expired_direct_plan_collection_skips_locked_live_and_accepted_plans()
    {
        var setup = await PrepareCommitAsync();
        var sweepAudit = new SupersededGenerationReads { MeasureRows = true };
        await using var services = Services(setup.Connection, setup.Time, commandInterceptor: sweepAudit);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>());
        var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var absence = new DeploymentPrecondition.ExpectedAbsence();
        async Task<DurablePlan> Propose() => Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(setup.Environment,
            setup.Revision, absence, "planner", [], default)).Plan);

        var first = await Propose();
        var expired = await Propose();
        var locked = await Propose();
        var accepted = Assert.IsType<DurableCommitResult.Committed>(
            await committer.CommitDirectPlanAsync(first.Id, "winner", default)).Commit;
        Assert.Equal(0, await planner.CollectExpiredDirectPlansAsync(default));

        setup.Time.Advance(TimeSpan.FromHours(24));
        await using (var independent = await factory.CreateDbContextAsync())
        await using (var hold = await independent.Database.BeginTransactionAsync())
        {
            var id = Guid.Parse(locked.Id.ToString());
            await independent.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM deployment_plans WHERE id = {id} FOR UPDATE");
            Assert.Equal(1, await planner.CollectExpiredDirectPlansAsync(default));
            Assert.Null(await planner.FindPlanAsync(expired.Id, default));
            Assert.NotNull(await planner.FindPlanAsync(locked.Id, default));
        }
        // With the background worker stopped, planning does not collect expired rows.
        var stale = await planner.CreateDirectPlanAsync(setup.Environment, setup.Revision, absence, "stale", [], default);
        Assert.Equal(DurablePlanStatus.PlanStale, stale.Status);
        Assert.NotNull(await planner.FindPlanAsync(locked.Id, default));
        Assert.Equal(DurablePlanCurrentStatus.Expired, await planner.CheckPlanAsync(locked.Id, default));
        Assert.IsType<DurableCommitResult.Expired>(await committer.CommitDirectPlanAsync(locked.Id, "expired-with-worker-stopped", default));
        await using var restarted = Services(setup.Connection, setup.Time, commandInterceptor: sweepAudit);
        var restartedPlanner = restarted.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        Assert.Equal(DurablePlanCurrentStatus.Expired, await restartedPlanner.CheckPlanAsync(locked.Id, default));
        sweepAudit.MinimumGeneration = 2;
        sweepAudit.Phase = "Plan";
        sweepAudit.DirectPhase.Value = "Plan";
        try
        {
            Assert.Equal(1, (await Task.WhenAll(planner.CollectExpiredDirectPlansAsync(default),
                restartedPlanner.CollectExpiredDirectPlansAsync(default))).Sum());
        }
        finally
        {
            sweepAudit.DirectPhase.Value = null;
            sweepAudit.MinimumGeneration = 0;
        }
        Console.WriteLine($"Concurrent expired Plan sweep: commands={sweepAudit.CommandsFor("Plan")}; outside={sweepAudit.Outside}; rows={sweepAudit.RowSummary}.");
        Assert.Equal(0, sweepAudit.Outside);
        Assert.Null(await planner.FindPlanAsync(locked.Id, default));
        Assert.Equal(accepted, Assert.IsType<DurableCommitResult.Committed>(
            await committer.CommitDirectPlanAsync(first.Id, "replay", default)).Commit);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(1, await verify.DurablePlans.CountAsync());
        Assert.Single(await verify.DeploymentGenerations.AsNoTracking().ToArrayAsync());

        var storage = await verify.Database.SqlQueryRaw<long>(
            """SELECT 'deployment_plan_commits'::regclass::oid::bigint AS "Value" """).SingleAsync();
        await services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        Assert.Equal(storage, await verify.Database.SqlQueryRaw<long>(
            """SELECT 'deployment_plan_commits'::regclass::oid::bigint AS "Value" """).SingleAsync());
        Assert.Equal(accepted, Assert.IsType<DurableCommitResult.Committed>(
            await committer.CommitDirectPlanAsync(first.Id, "replay-after-migration", default)).Commit);
    }

    [Fact]
    public async Task Standalone_schema_retirement_refuses_old_history_without_partial_DDL()
    {
        var setup = await PrepareCommitAsync();
        await using var sourceServices = Services(setup.Connection, setup.Time);
        await using var source = await sourceServices.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        await using var services = Services(await NewDatabaseAsync(), setup.Time);
        var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var change = Guid.CreateVersion7();
        var environment = Guid.Parse(setup.Environment.ToString());
        var application = Guid.Parse(setup.Revision.ApplicationRecordId.ToString());
        string[] oldMigrations;
        long originalOid;
        await using (var arrange = await factory.CreateDbContextAsync())
        {
            await HistoricalCatalog.SeedAsync(source, arrange, "20261213195004_NamePlanCommitStorage");
            oldMigrations = (await arrange.Database.GetAppliedMigrationsAsync()).ToArray();
            originalOid = await arrange.Database.SqlQueryRaw<long>(
                """SELECT 'deployment_change_sets'::regclass::oid::bigint AS "Value" """).SingleAsync();
            await arrange.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO deployment_change_sets (id, environment_record_id, application_record_id, revision_number, expected_absence, created_at, actor_id)
                VALUES ({change}, {environment}, {application}, {setup.Revision.RevisionNumber.Value}, true, {setup.Time.GetUtcNow()}, {"historical"})
                """);
        }

        var failure = await Assert.ThrowsAsync<PostgresException>(() =>
            services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync());
        Assert.Equal(PostgresErrorCodes.RaiseException, failure.SqlState);
        Assert.Contains("fresh catalog", failure.MessageText);
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(oldMigrations, (await verify.Database.GetAppliedMigrationsAsync()).ToArray());
        Assert.Equal(originalOid, await verify.Database.SqlQueryRaw<long>(
            """SELECT 'deployment_change_sets'::regclass::oid::bigint AS "Value" """).SingleAsync());
        Assert.Equal(change, await verify.Database.SqlQuery<Guid>(
            $"""SELECT id AS "Value" FROM deployment_change_sets WHERE id = {change}""").SingleAsync());
        Assert.True(await verify.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('deployment_plan_closures') IS NOT NULL AND
                to_regclass('operator_resource_import_requests') IS NOT NULL AND
                to_regclass('resource_import_supersessions') IS NOT NULL AS "Value"
            """).SingleAsync());
        Assert.False(await verify.DeploymentGenerations.AsNoTracking().AnyAsync());
    }

    [Fact]
    public async Task Acquisition_cutover_refuses_previous_format_before_mutating_the_catalog()
    {
        var setup = await PrepareCommitAsync();
        await using var current = Services(setup.Connection, setup.Time);
        var planner = current.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var sourceFactory = current.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var plan = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(setup.Environment, setup.Revision,
            new DeploymentPrecondition.ExpectedAbsence(), "previous-format", [], default)).Plan);
        DurablePlanRow captured;
        await using (var read = await sourceFactory.CreateDbContextAsync())
            captured = await read.DurablePlans.AsNoTracking().SingleAsync();
        setup.Time.Advance(TimeSpan.FromHours(24));
        Assert.Equal(1, await planner.CollectExpiredDirectPlansAsync(default));

        await using var services = Services(await NewDatabaseAsync(), setup.Time);
        var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        string[] previousMigrations;
        long originalOid;
        await using (var source = await sourceFactory.CreateDbContextAsync())
        await using (var arrange = await factory.CreateDbContextAsync())
        {
            Assert.Empty(await source.DurablePlans.AsNoTracking().ToArrayAsync());
            await HistoricalCatalog.SeedAsync(source, arrange, "20261218135004_ScopeDurableActionMembers");
            previousMigrations = (await arrange.Database.GetAppliedMigrationsAsync()).ToArray();
            originalOid = await arrange.Database.SqlQueryRaw<long>(
                """SELECT 'deployment_plans'::regclass::oid::bigint AS "Value" """).SingleAsync();
            // Deliberately use the previous format discriminator. The guard must refuse
            // before decoding any payload, irrespective of whether its bytes can be read.
            await arrange.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO deployment_plans (id, environment_record_id, environment_key, application_record_id,
                    revision_number, snapshot_format_version, provider_inputs_json, configuration_json, graph_json, fingerprint,
                    direct_expected_generation, internal_effects, created_at, expires_at, actor_id)
                VALUES ({captured.Id}, {captured.EnvironmentRecordId}, {captured.EnvironmentKey}, {captured.ApplicationRecordId},
                    {captured.RevisionNumber}, 10, {captured.ProviderInputsJson}, {captured.ConfigurationJson}, {captured.GraphJson},
                    {captured.Fingerprint}, {captured.DirectExpectedGeneration}, {captured.InternalEffects},
                    {captured.CreatedAt}, {captured.ExpiresAt}, {captured.ActorId})
                """);
        }
        var initialized = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync());
        Assert.Contains("fresh catalog", initialized.Message);
        await using (var direct = await factory.CreateDbContextAsync())
        {
            var failure = await Assert.ThrowsAsync<InvalidOperationException>(() => direct.GetService<IMigrator>().MigrateAsync());
            var postgres = Assert.IsType<PostgresException>(failure.InnerException);
            Assert.Equal(PostgresErrorCodes.ObjectNotInPrerequisiteState, postgres.SqlState);
            Assert.Contains("fresh catalog", postgres.MessageText);
        }
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(previousMigrations, (await verify.Database.GetAppliedMigrationsAsync()).ToArray());
        Assert.Equal(originalOid, await verify.Database.SqlQueryRaw<long>(
            """SELECT 'deployment_plans'::regclass::oid::bigint AS "Value" """).SingleAsync());
        var unchanged = await verify.DurablePlans.AsNoTracking().SingleAsync();
        Assert.Equal(Guid.Parse(plan.Id.ToString()), unchanged.Id);
        Assert.Equal(10, unchanged.SnapshotFormatVersion);
        Assert.Equal(captured.GraphJson, unchanged.GraphJson);
        Assert.Equal(captured.ConfigurationJson, unchanged.ConfigurationJson);
        Assert.Equal(captured.ProviderInputsJson, unchanged.ProviderInputsJson);
        Assert.Equal(captured.Fingerprint, unchanged.Fingerprint);
        Assert.False(await verify.DeploymentGenerations.AsNoTracking().AnyAsync());
    }

    [Fact]
    public async Task Idle_operator_host_collects_expired_direct_plans_without_planning_requests()
    {
        var setup = await PrepareCommitAsync();
        await using var services = Services(setup.Connection, setup.Time);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var absence = new DeploymentPrecondition.ExpectedAbsence();
        async Task<DurablePlan> Propose() => Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(setup.Environment,
            setup.Revision, absence, "planner", [], default)).Plan);

        var accepted = await Propose();
        var expired = await Propose();
        var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>());
        var result = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(accepted.Id, "winner", default)).Commit;
        setup.Time.Advance(TimeSpan.FromHours(24));
        Assert.NotNull(await planner.FindPlanAsync(expired.Id, default));

        await using var host = Haby.Operator.Host.OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + setup.Connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], registrations => registrations.AddSingleton<TimeProvider>(setup.Time));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        while (await planner.FindPlanAsync(expired.Id, default) is not null && !limit.IsCancellationRequested)
            await Task.Delay(TimeSpan.FromMilliseconds(100));
        Assert.Null(await planner.FindPlanAsync(expired.Id, default));
        Assert.Equal(result, Assert.IsType<DurableCommitResult.Committed>(
            await committer.CommitDirectPlanAsync(accepted.Id, "replay", default)).Commit);
    }

    [Fact]
    public async Task Invalid_database_name_is_rejected_by_plan_check_and_commit_without_acceptance()
    {
        var setup = await PrepareCommitAsync();
        await using var services = Services(setup.Connection, setup.Time);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        ValueTask<DurablePlanResult> Propose() => planner.CreateDirectPlanAsync(setup.Environment, setup.Revision,
            new DeploymentPrecondition.ExpectedAbsence(), "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly);
        var plan = Assert.IsType<DurablePlan>((await Propose()).Plan);
        // Valid privileged catalog edits are inside ADR-023's trust boundary. Keep the
        // normalized shape valid while replacing the adapter-specific database name.
        await using (var database = new NpgsqlConnection(setup.Connection))
        {
            await database.OpenAsync();
            await using var mutation = await database.BeginTransactionAsync();
            await new NpgsqlCommand("SET LOCAL session_replication_role = replica", database).ExecuteNonQueryAsync();
            Assert.Equal(1, await new NpgsqlCommand("UPDATE manifest_revisions SET snapshot = replace(snapshot, 'sample_db', 'invalid-name')", database)
                .ExecuteNonQueryAsync());
            await mutation.CommitAsync();
        }
        Assert.Equal(DurablePlanStatus.UnsupportedShape,
            (await Propose()).Status);
        Assert.Equal(DurablePlanCurrentStatus.PlanInputUnavailable, await planner.CheckPlanAsync(plan.Id, default));
        Assert.IsType<DurableCommitResult.PlanInputUnavailable>(await Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>())
            .CommitDirectPlanAsync(plan.Id, "tester", default));
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>()
            .CreateDbContextAsync();
        Assert.Empty(await verify.DeploymentGenerations.AsNoTracking().ToListAsync());
        Assert.Empty(await verify.DurableOperations.AsNoTracking().ToListAsync());
    }

    [Fact]
    public async Task Commit_is_atomic_restartable_and_returns_original_plan_on_retry()
    {
        var setup = await PrepareCommitAsync();
        var (connection, time, environment, revision, firstBinding, secondBinding, providerPassword) = setup;
        DurablePlan winningPlan;
        DurablePlanCommit original;
        await using (var services = Services(connection, time))
        {
            var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>());
            async Task<DurablePlan> Propose() => Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, revision,
                new DeploymentPrecondition.ExpectedAbsence(), "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly)).Plan);
            var first = await Propose();
            var competing = await Propose();
            var independent = await Propose();
            Assert.Equal(3, new[] { first.Id, competing.Id, independent.Id }.Distinct().Count());
            Assert.IsType<DurableCommitResult.PlanNotFound>(
                await committer.CommitDirectPlanAsync(DeploymentPlanId.New(), "tester", default));
            using var canceled = new CancellationTokenSource();
            canceled.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await committer.CommitDirectPlanAsync(first.Id, "tester", canceled.Token));
            var results = await Task.WhenAll(
                committer.CommitDirectPlanAsync(first.Id, "winner", default).AsTask(),
                committer.CommitDirectPlanAsync(competing.Id, "competitor", default).AsTask());
            original = Assert.Single(results.OfType<DurableCommitResult.Committed>()).Commit;
            Assert.Equal(PlanCommitStaleReason.DeploymentPreconditionChanged,
                Assert.Single(results.OfType<DurableCommitResult.PlanStale>()).Reason);
            winningPlan = original.PlanId == first.Id ? first : competing;
            Assert.Equal(winningPlan.Id, original.PlanId);
            Assert.Equal(PlanCommitStaleReason.DeploymentPreconditionChanged, Assert.IsType<DurableCommitResult.PlanStale>(
                await committer.CommitDirectPlanAsync(independent.Id, "retry", default)).Reason);
            Assert.Equal(original, Assert.IsType<DurableCommitResult.Committed>(
                await committer.CommitDirectPlanAsync(winningPlan.Id, "retry", default)).Commit);
            Assert.Equal(DeploymentGeneration.Create(1), original.Generation);
            Assert.Equal(winningPlan.Inputs, (await committer.FindGenerationAsync(original.DeploymentId,
                original.Generation, default))!.Inputs);
            Assert.Equal(DesiredPresence.Present, (await committer.FindGenerationAsync(original.DeploymentId,
                original.Generation, default))!.Presence);
            Assert.Equal(ProviderAliasChangeOutcome.Changed,
                (await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(environment,
                    ProviderAlias.Create("postgresql.primary"), firstBinding, secondBinding,
                    "tester", default)).Outcome);
            Assert.Equal(winningPlan.Inputs, (await committer.FindGenerationAsync(original.DeploymentId,
                original.Generation, default))!.Inputs);
        }
        await using (var restarted = Services(connection, time))
        {
            var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(restarted.GetRequiredService<IDurableDesiredStateCommitter>());
            var operation = await restarted.GetRequiredService<IDurableOperationJournal>().FindAsync(
                new DurableOperationKey(original.DeploymentId, original.Generation,
                    OperationId.Create("db" + "-create")), default);
            Assert.NotNull(operation);
            Assert.Equal(DurableOperationState.Pending, operation.State);
            Assert.Equal(ManifestLocalId.Create("db"), operation.Node.ResourceId);
            Assert.Equal(winningPlan.Inputs.Providers.RequireUniformResourceProvider().Instance, operation.ProviderInstance);
            Assert.Equal(winningPlan.Inputs.Providers.RequireUniformResourceProvider().Configuration, operation.ConfigurationRevision);
            Assert.Equal(winningPlan.Inputs.Providers.RequireUniformResourceProvider().Implementation.Value, operation.ImplementationId);
            Assert.Null(await restarted.GetRequiredService<IDurableOperationJournal>().FindAsync(
                operation.Key with { OperationId = OperationId.Create("other") }, default));
            await using var catalog = await restarted.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var saved = await catalog.DeploymentPlanCommits.AsNoTracking().SingleAsync();
            Assert.Equal((Guid.Parse(original.PlanId.ToString()), Guid.Parse(original.DeploymentId.ToString()),
                original.Generation.Value, original.ActorId, original.CommittedAt),
                (saved.PlanId, saved.DeploymentId, saved.Generation, saved.ActorId, saved.CommittedAt));
            Assert.Equal(firstBinding.RevisionNumber, (await committer.FindGenerationAsync(original.DeploymentId,
                original.Generation, default))!.Inputs.Providers.RequireUniformResourceProvider().Configuration);
            Assert.Equal(original, Assert.IsType<DurableCommitResult.Committed>(
                await committer.CommitDirectPlanAsync(winningPlan.Id, "after-restart", default)).Commit);
        }
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync();
        Assert.Equal(1L, (long)(await new NpgsqlCommand("SELECT count(*) FROM application_deployments", database).ExecuteScalarAsync())!);
        Assert.Equal(1L, (long)(await new NpgsqlCommand("SELECT count(*) FROM application_deployment_generations", database).ExecuteScalarAsync())!);
        Assert.Equal(1L, (long)(await new NpgsqlCommand("SELECT count(*) FROM deployment_plan_commits", database).ExecuteScalarAsync())!);
        Assert.Equal(1L, (long)(await new NpgsqlCommand("SELECT count(*) FROM durable_create_operations", database).ExecuteScalarAsync())!);
        Assert.Equal("db-create", await new NpgsqlCommand("SELECT operation_id FROM durable_create_operations", database).ExecuteScalarAsync());
        Assert.Equal("Pending", await new NpgsqlCommand("SELECT state FROM durable_create_operations", database).ExecuteScalarAsync());
        await using (var duplicate = new NpgsqlCommand("""
            INSERT INTO durable_create_operations (deployment_id, generation, operation_id, state, created_at)
            SELECT deployment_id, generation, operation_id, state, created_at
            FROM durable_create_operations
            """, database))
        {
            var error = await Assert.ThrowsAsync<PostgresException>(async () => await duplicate.ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.UniqueViolation, error.SqlState);
        }
        var deploymentGuid = Guid.Parse(original.DeploymentId.ToString());
        await AssertConstraintRejected(database,
            "UPDATE durable_create_operations SET state = 'Dispatching' WHERE deployment_id = @id",
            PostgresErrorCodes.CheckViolation, deploymentGuid);
        await AssertConstraintRejected(database,
            "UPDATE durable_create_operations SET operation_id = '' WHERE deployment_id = @id",
            PostgresErrorCodes.CheckViolation, deploymentGuid);
        await AssertConstraintRejected(database, """
            INSERT INTO durable_create_operations (deployment_id, generation, operation_id, state, created_at)
            VALUES (@id, 1, 'db-create', 'Pending', now())
            """, PostgresErrorCodes.ForeignKeyViolation, Guid.NewGuid());
        Assert.Equal(1L, (long)(await new NpgsqlCommand("SELECT desired_generation FROM application_deployments", database).ExecuteScalarAsync())!);
        Assert.Equal(DBNull.Value, await new NpgsqlCommand("SELECT applied_generation FROM application_deployments", database).ExecuteScalarAsync());
        Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM pg_database WHERE datname = 'sample_db'", database).ExecuteScalarAsync())!);
        await AssertImmutableRejected(database,
            "UPDATE application_deployment_generations SET actor_id = 'replacement' WHERE deployment_id = @id",
            Guid.Parse(original.DeploymentId.ToString()));
        await AssertImmutableRejected(database,
            "DELETE FROM application_deployment_generations WHERE deployment_id = @id",
            Guid.Parse(original.DeploymentId.ToString()));
        await AssertImmutableRejected(database,
            "UPDATE deployment_plan_commits SET actor_id = 'replacement' WHERE plan_id = @id",
            Guid.Parse(winningPlan.Id.ToString()));
        await AssertImmutableRejected(database,
            "DELETE FROM deployment_plan_commits WHERE plan_id = @id",
            Guid.Parse(winningPlan.Id.ToString()));
        await AssertImmutableRejected(database,
            "DELETE FROM durable_create_operations WHERE deployment_id = @id", deploymentGuid);
        Assert.Equal(1L, (long)(await new NpgsqlCommand("SELECT count(*) FROM durable_create_operations", database).ExecuteScalarAsync())!);
        Assert.Equal(0L, (long)(await new NpgsqlCommand("""
            SELECT count(*) FROM information_schema.columns
            WHERE table_name IN ('application_deployments', 'application_deployment_generations', 'deployment_plan_commits', 'durable_create_operations')
              AND column_name ~ '(secret|password|payload|credential)'
            """, database).ExecuteScalarAsync())!);
        await using var redaction = new NpgsqlCommand("""
            SELECT (SELECT count(*) FROM application_deployments AS t WHERE to_jsonb(t)::text LIKE '%' || @secret || '%')
                 + (SELECT count(*) FROM application_deployment_generations AS t WHERE to_jsonb(t)::text LIKE '%' || @secret || '%')
                 + (SELECT count(*) FROM deployment_plan_commits AS t WHERE to_jsonb(t)::text LIKE '%' || @secret || '%')
                 + (SELECT count(*) FROM durable_create_operations AS t WHERE to_jsonb(t)::text LIKE '%' || @secret || '%')
            """, database);
        redaction.Parameters.AddWithValue("secret", providerPassword);
        Assert.Equal(0L, (long)(await redaction.ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Alias_update_ordered_before_commit_makes_plan_stale_without_partial_rows()
    {
        var (connection, time, environment, revision, _, secondBinding, _) = await PrepareCommitAsync();
        await using var services = Services(connection, time);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>());
        async Task<DurablePlan> Propose() => Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, revision,
            new DeploymentPrecondition.ExpectedAbsence(), "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly)).Plan);
        var oldPlan = await Propose();
        await using (var blocker = new NpgsqlConnection(connection))
        {
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using (var update = new NpgsqlCommand("""
                UPDATE provider_aliases SET revision_number = @revision
                WHERE environment_record_id = @environment AND alias = 'postgresql.primary'
                """, blocker, transaction))
            {
                update.Parameters.AddWithValue("revision", secondBinding.RevisionNumber.Value);
                update.Parameters.AddWithValue("environment", Guid.Parse(environment.ToString()));
                Assert.Equal(1, await update.ExecuteNonQueryAsync());
            }
            var pending = committer.CommitDirectPlanAsync(oldPlan.Id, "tester", default).AsTask();
            await Task.Delay(100);
            Assert.False(pending.IsCompleted);
            await transaction.CommitAsync();
            Assert.IsType<DurableCommitResult.PlanStale>(await pending);
        }
        await using (var database = new NpgsqlConnection(connection))
        {
            await database.OpenAsync();
            Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM application_deployments", database).ExecuteScalarAsync())!);
            Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM application_deployment_generations", database).ExecuteScalarAsync())!);
            Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM deployment_plan_commits", database).ExecuteScalarAsync())!);
            Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM durable_create_operations", database).ExecuteScalarAsync())!);
        }
        var newPlan = await Propose();
        Assert.Equal(secondBinding.RevisionNumber, newPlan.Inputs.Providers.RequireUniformResourceProvider().Configuration);
        Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(newPlan.Id, "tester", default));
    }

    [Fact]
    public async Task Alias_switch_reports_unavailable_while_commit_style_share_lock_is_held()
    {
        var (connection, time, environment, revision, firstBinding, secondBinding, _) = await PrepareCommitAsync();
        await using var services = Services(connection, time);
        var aliasStore = services.GetRequiredService<IProviderAliasStore>();
        var alias = ProviderAlias.Create("postgresql.primary");
        await using (var blocker = new NpgsqlConnection(connection))
        {
            await blocker.OpenAsync();
            await using var transaction = await blocker.BeginTransactionAsync();
            await using (var guard = new NpgsqlCommand("""
                SELECT environment_record_id FROM provider_aliases
                WHERE environment_record_id = @environment AND alias = 'postgresql.primary' FOR SHARE
                """, blocker, transaction))
            {
                guard.Parameters.AddWithValue("environment", Guid.Parse(environment.ToString()));
                Assert.NotNull(await guard.ExecuteScalarAsync());
            }
            Assert.Equal(ProviderAliasChangeOutcome.StoreUnavailable,
                (await aliasStore.ChangeAsync(environment, alias, firstBinding, secondBinding,
                    "tester", default)).Outcome);
            await transaction.CommitAsync();
        }
        Assert.Equal(firstBinding, (await services.GetRequiredService<IProviderAliasResolver>()
            .ResolveAsync(environment, alias, default))!.Binding);
        Assert.Equal(ProviderAliasChangeOutcome.Changed,
            (await aliasStore.ChangeAsync(environment, alias, firstBinding, secondBinding,
                "tester", default)).Outcome);
    }

    [Fact]
    public async Task Expired_and_unavailable_inputs_fail_without_committing()
    {
        var (connection, time, environment, revision, firstBinding, secondBinding, _) = await PrepareCommitAsync();
        await using var services = Services(connection, time);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>());
        async Task<DurablePlan> Propose() => Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, revision,
            new DeploymentPrecondition.ExpectedAbsence(), "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly)).Plan);
        var expired = await Propose();
        time.Advance(TimeSpan.FromHours(24));
        Assert.IsType<DurableCommitResult.Expired>(await committer.CommitDirectPlanAsync(expired.Id, "tester", default));
        var unavailable = await Propose();
        await using (var noCodec = Services(connection, time, registerCodec: false))
            Assert.IsType<DurableCommitResult.PlanInputUnavailable>(await Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(noCodec
                .GetRequiredService<IDurableDesiredStateCommitter>()).CommitDirectPlanAsync(unavailable.Id, "tester", default));
        await using (var database = new NpgsqlConnection(connection))
        {
            await database.OpenAsync();
            Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM application_deployments", database).ExecuteScalarAsync())!);
            Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM application_deployment_generations", database).ExecuteScalarAsync())!);
            Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM deployment_plan_commits", database).ExecuteScalarAsync())!);
            Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM durable_create_operations", database).ExecuteScalarAsync())!);
        }
        Assert.Equal(ProviderAliasChangeOutcome.Changed,
            (await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(environment,
                ProviderAlias.Create("postgresql.primary"), firstBinding, secondBinding,
                "tester", default)).Outcome);
        Assert.Equal(PlanCommitStaleReason.FrozenInputsChanged, Assert.IsType<DurableCommitResult.PlanStale>(
            await committer.CommitDirectPlanAsync(unavailable.Id, "tester", default)).Reason);
        var replacement = await Propose();
        Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(replacement.Id, "tester", default));
        Assert.Equal(DurablePlanStatus.PlanStale, (await planner.CreateDirectPlanAsync(environment, revision,
            new DeploymentPrecondition.ExpectedAbsence(), "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly)).Status);
    }

    [Fact]
    public async Task Cancellation_after_save_rolls_back_all_desired_state_rows()
    {
        var (connection, time, environment, revision, _, _, _) = await PrepareCommitAsync();
        using var cancellation = new CancellationTokenSource();
        var interceptor = new CancelAfterCommitRowsSaved(cancellation);
        await using var services = Services(connection, time, saveInterceptor: interceptor);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>());
        var plan = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, revision,
            new DeploymentPrecondition.ExpectedAbsence(), "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly)).Plan);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
            await committer.CommitDirectPlanAsync(plan.Id, "tester", cancellation.Token));
        Assert.True(interceptor.Triggered);
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync();
        Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM application_deployments", database).ExecuteScalarAsync())!);
        Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM application_deployment_generations", database).ExecuteScalarAsync())!);
        Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM deployment_plan_commits", database).ExecuteScalarAsync())!);
        Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM durable_create_operations", database).ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Operation_insert_failure_rolls_back_generation_and_commit()
    {
        var (connection, time, environment, revision, _, _, _) = await PrepareCommitAsync();
        await using var services = Services(connection, time);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>());
        var plan = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, revision,
            new DeploymentPrecondition.ExpectedAbsence(), "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly)).Plan);
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync();
        await new NpgsqlCommand("""
            CREATE FUNCTION reject_pilot_operation() RETURNS trigger LANGUAGE plpgsql AS $$
            BEGIN RAISE EXCEPTION 'injected operation insert failure'; END $$;
            CREATE TRIGGER reject_pilot_operation BEFORE INSERT ON durable_create_operations
            FOR EACH ROW EXECUTE FUNCTION reject_pilot_operation();
            """, database).ExecuteNonQueryAsync();

        await Assert.ThrowsAsync<DbUpdateException>(async () =>
            await committer.CommitDirectPlanAsync(plan.Id, "tester", default));
        Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM application_deployments", database).ExecuteScalarAsync())!);
        Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM application_deployment_generations", database).ExecuteScalarAsync())!);
        Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM deployment_plan_commits", database).ExecuteScalarAsync())!);
        Assert.Equal(0L, (long)(await new NpgsqlCommand("SELECT count(*) FROM durable_create_operations", database).ExecuteScalarAsync())!);
    }

    [Fact]
    public async Task Restart_alias_switch_replan_and_expiry_preserve_immutable_secret_free_plans()
    {
        var connection = await NewDatabaseAsync();
        var time = new AdjustableTimeProvider();
        var alias = ProviderAlias.Create("postgresql.primary");
        EnvironmentRecordId environment;
        ManifestRevisionRef revision;
        DurablePlan first;
        ProviderAliasBinding oldBinding;
        ProviderAliasBinding newBinding;
        var admin = new NpgsqlConnectionStringBuilder(fixture.ConnectionString);
        var providerPassword = "haby-test-" + Guid.NewGuid().ToString("N");
        var providerUser = "haby_plan_" + Guid.NewGuid().ToString("N");
        await using (var adminDatabase = new NpgsqlConnection(fixture.ConnectionString))
        {
            await adminDatabase.OpenAsync();
            await new NpgsqlCommand($"CREATE ROLE \"{providerUser}\" LOGIN CREATEDB PASSWORD '{providerPassword}'", adminDatabase)
                .ExecuteNonQueryAsync();
        }
        var target = new NpgsqlConnectionStringBuilder(admin.ConnectionString)
        { Username = providerUser, Password = providerPassword };
        await using (var services = Services(connection, time))
        {
            await services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
            var secrets = services.GetRequiredService<ISecretStore>();
            environment = await secrets.CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
            var secret = new SecretRef(SecretId.New(), SecretVersionId.New());
            await secrets.CreateAsync(new SecretDefinition(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator), secret, Encoding.UTF8.GetBytes(providerPassword), default);
            var provider = services.GetRequiredService<IProviderConfigurationStore>();
            var configuration = new PostgreSqlProviderConfiguration(PostgreSqlProviderConfiguration.CurrentShapeVersion, target.Host!, target.Port,
                target.Database!, target.Username!, secret, Implementation, PostgreSqlTransportMode.Disable);
            var instance = await provider.CreateInstanceAsync(environment, configuration, default);
            await provider.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(1),
                configuration, default);
            await provider.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(2),
                configuration, default);
            oldBinding = new(instance, ProviderConfigurationRevisionNumber.Create(1));
            newBinding = new(instance, ProviderConfigurationRevisionNumber.Create(2));
            var imported = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
                services.GetRequiredService<IManifestImportStore>(), Catalog, time).ExecuteAsync(Envelope, "tester"));
            revision = imported.ManifestRevisionRef;
            var otherEnvironment = await secrets.CreateEnvironmentAsync(EnvironmentId.Create("other"), default);
            var otherSecret = new SecretRef(SecretId.New(), SecretVersionId.New());
            await secrets.CreateAsync(new SecretDefinition(new SecretOwner.Environment(otherEnvironment), SecretPurpose.ProviderAdministrator), otherSecret, Encoding.UTF8.GetBytes(providerPassword), default);
            var otherConfiguration = new PostgreSqlProviderConfiguration(PostgreSqlProviderConfiguration.CurrentShapeVersion, target.Host!, target.Port,
                target.Database!, target.Username!, otherSecret, Implementation, PostgreSqlTransportMode.Disable);
            var otherInstance = await provider.CreateInstanceAsync(otherEnvironment, otherConfiguration, default);
            await provider.AddRevisionAsync(otherEnvironment, otherInstance,
                ProviderConfigurationRevisionNumber.Create(1), otherConfiguration, default);
            Assert.Equal(ProviderAliasChangeOutcome.Changed,
                (await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(otherEnvironment, alias, null,
                    new ProviderAliasBinding(otherInstance, ProviderConfigurationRevisionNumber.Create(1)),
                    "tester", default)).Outcome);
            Assert.Equal(DurablePlanStatus.AliasNotResolved,
                (await Propose(services)).Status);
            Assert.Equal(ProviderAliasChangeOutcome.Changed,
                (await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(environment, alias, null,
                    oldBinding, "tester", default)).Outcome);
            first = Assert.IsType<DurablePlan>((await Propose(services)).Plan);
            Assert.Equal(time.GetUtcNow().AddHours(24), first.ExpiresAt);
            Assert.Equal(oldBinding.InstanceId, first.Inputs.Providers.RequireUniformResourceProvider().Instance);
            Assert.Equal(oldBinding.RevisionNumber, first.Inputs.Providers.RequireUniformResourceProvider().Configuration);
            Assert.Equal(DurablePlanCurrentStatus.Current, await services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>().CheckPlanAsync(first.Id, default));
        }
        await using (var restarted = Services(connection, time))
        {
            var planner = restarted.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            Assert.Equal(first, await planner.FindPlanAsync(first.Id, default));
            Assert.Equal(ProviderAliasChangeOutcome.Changed,
                (await restarted.GetRequiredService<IProviderAliasStore>().ChangeAsync(environment, alias,
                    oldBinding, newBinding, "tester", default)).Outcome);
            Assert.Equal(DurablePlanCurrentStatus.PlanStale, await planner.CheckPlanAsync(first.Id, default));
            var second = Assert.IsType<DurablePlan>((await Propose(restarted)).Plan);
            Assert.NotEqual(first.Id, second.Id);
            Assert.Equal(newBinding.RevisionNumber, second.Inputs.Providers.RequireUniformResourceProvider().Configuration);
            Assert.Equal(oldBinding.RevisionNumber, (await planner.FindPlanAsync(first.Id, default))!.Inputs.Providers.RequireUniformResourceProvider().Configuration);
            var concurrent = await Task.WhenAll(Enumerable.Range(0, 2).Select(async _ =>
                await Propose(restarted)));
            Assert.All(concurrent, result => Assert.Equal(DurablePlanStatus.Planned, result.Status));
            Assert.NotEqual(concurrent[0].Plan!.Id, concurrent[1].Plan!.Id);
            await using (var noCodecServices = Services(connection, time, registerCodec: false))
                Assert.Equal(DurablePlanCurrentStatus.PlanInputUnavailable,
                    await noCodecServices.GetRequiredService<IDurableDeploymentPlanner>().CheckPlanAsync(second.Id, default));
            await using (var noCapabilityServices = Services(connection, time, supportsCapability: false))
                Assert.Equal(DurablePlanCurrentStatus.PlanInputUnavailable,
                    await noCapabilityServices.GetRequiredService<IDurableDeploymentPlanner>().CheckPlanAsync(second.Id, default));
            time.Advance(TimeSpan.FromHours(24).Add(TimeSpan.FromSeconds(-1)));
            Assert.Equal(DurablePlanCurrentStatus.Current, await planner.CheckPlanAsync(second.Id, default));
            time.Advance(TimeSpan.FromSeconds(1));
            Assert.Equal(DurablePlanCurrentStatus.Expired, await planner.CheckPlanAsync(second.Id, default));
            Assert.NotNull(await planner.FindPlanAsync(second.Id, default));
        }
        await using var database = new NpgsqlConnection(connection);
        await database.OpenAsync();
        var count = (long)(await new NpgsqlCommand("SELECT count(*) FROM deployment_plans", database).ExecuteScalarAsync())!;
        Assert.Equal(4, count);
        await AssertRejected("UPDATE deployment_plans SET actor_id = 'replacement' WHERE id = @id",
            Guid.Parse(first.Id.ToString()));
        var sensitiveColumns = (long)(await new NpgsqlCommand(
            "SELECT count(*) FROM information_schema.columns WHERE table_name = 'deployment_plans' AND column_name ~ '(secret|password|payload|credential)'", database)
            .ExecuteScalarAsync())!;
        Assert.Equal(0, sensitiveColumns);
        await using (var redaction = new NpgsqlCommand("""
            SELECT count(*) FROM deployment_plans AS t WHERE to_jsonb(t)::text LIKE '%' || @secret || '%'
            """, database))
        {
            redaction.Parameters.AddWithValue("secret", providerPassword);
            Assert.Equal(0L, (long)(await redaction.ExecuteScalarAsync())!);
        }
        await using var noCodec = Services(connection, time, registerCodec: false);
        Assert.Equal(DurablePlanStatus.ProviderRevisionUnavailable,
            (await Propose(noCodec)).Status);
        await using var noCapability = Services(connection, time, supportsCapability: false);
        Assert.Equal(DurablePlanStatus.ProviderCapabilityMismatch,
            (await Propose(noCapability)).Status);

        ValueTask<DurablePlanResult> Propose(IServiceProvider services) =>
            services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>().CreateDirectPlanAsync(environment, revision,
                new DeploymentPrecondition.ExpectedAbsence(), "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly);

        async Task AssertRejected(string sql, Guid id)
        {
            await using var command = new NpgsqlCommand(sql, database);
            command.Parameters.AddWithValue("id", id);
            var error = await Assert.ThrowsAsync<PostgresException>(async () => await command.ExecuteNonQueryAsync());
            Assert.Equal("P0001", error.SqlState);
        }
    }

    [Fact]
    public async Task Wrong_environment_missing_revision_and_generation_are_typed_without_writes()
    {
        var connection = await NewDatabaseAsync();
        await using var services = Services(connection, new AdjustableTimeProvider());
        await services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        var environment = await services.GetRequiredService<ISecretStore>()
            .CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
        var imported = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
            services.GetRequiredService<IManifestImportStore>(), Catalog, new AdjustableTimeProvider())
            .ExecuteAsync(Envelope, "tester"));
        var reference = imported.ManifestRevisionRef;
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        ValueTask<DurablePlanResult> Propose(EnvironmentRecordId target, ManifestRevisionRef requested, DeploymentPrecondition precondition) =>
            planner.CreateDirectPlanAsync(target, requested, precondition, "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly);
        var absence = new DeploymentPrecondition.ExpectedAbsence();
        Assert.Equal(DurablePlanStatus.EnvironmentNotFound, (await Propose(EnvironmentRecordId.New(), reference, absence)).Status);
        Assert.Equal(DurablePlanStatus.RevisionNotFound, (await Propose(environment,
            ManifestRevisionRef.Create(ApplicationRecordId.New(), reference.RevisionNumber), absence)).Status);
        Assert.Equal(DurablePlanStatus.RevisionNotFound, (await Propose(environment,
            ManifestRevisionRef.Create(reference.ApplicationRecordId, ManifestRevisionNumber.Create(99)), absence)).Status);
        Assert.Equal(DurablePlanStatus.PlanStale, (await Propose(environment, reference,
            new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(1)))).Status);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Empty(await verify.DurablePlans.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.DeploymentGenerations.AsNoTracking().ToArrayAsync());
    }

    private static async Task AssertImmutableRejected(NpgsqlConnection database, string sql, Guid id)
    {
        await using var command = new NpgsqlCommand(sql, database);
        command.Parameters.AddWithValue("id", id);
        var error = await Assert.ThrowsAsync<PostgresException>(async () => await command.ExecuteNonQueryAsync());
        Assert.Equal("P0001", error.SqlState);
    }

    private static async Task AssertConstraintRejected(NpgsqlConnection database, string sql,
        string expectedSqlState, Guid id)
    {
        await using var command = new NpgsqlCommand(sql, database);
        command.Parameters.AddWithValue("id", id);
        var error = await Assert.ThrowsAsync<PostgresException>(async () => await command.ExecuteNonQueryAsync());
        Assert.Equal(expectedSqlState, error.SqlState);
    }

    private async Task<(string Connection, AdjustableTimeProvider Time, EnvironmentRecordId Environment,
        ManifestRevisionRef Revision, ProviderAliasBinding First, ProviderAliasBinding Second,
        string Password)> PrepareCommitAsync(bool isolateTarget = false)
    {
        var connection = await NewDatabaseAsync();
        var time = new AdjustableTimeProvider();
        await using var services = Services(connection, time);
        await services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        var secrets = services.GetRequiredService<ISecretStore>();
        var environment = await secrets.CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
        var password = "haby-test-" + Guid.NewGuid().ToString("N");
        var user = "haby_commit_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(fixture.ConnectionString))
        {
            await admin.OpenAsync();
            await new NpgsqlCommand($"CREATE ROLE \"{user}\" LOGIN CREATEDB PASSWORD '{password}'", admin)
                .ExecuteNonQueryAsync();
        }
        var secret = new SecretRef(SecretId.New(), SecretVersionId.New());
        await secrets.CreateAsync(new SecretDefinition(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator), secret, Encoding.UTF8.GetBytes(password), default);
        var target = new NpgsqlConnectionStringBuilder(fixture.ConnectionString)
        { Username = user, Password = password };
        var configuration = new PostgreSqlProviderConfiguration(PostgreSqlProviderConfiguration.CurrentShapeVersion, target.Host!, target.Port,
            target.Database!, target.Username!, secret, Implementation, PostgreSqlTransportMode.Disable);
        var provider = services.GetRequiredService<IProviderConfigurationStore>();
        var instance = await provider.CreateInstanceAsync(environment, configuration, default);
        await provider.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(1),
            configuration, default);
        await provider.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(2),
            configuration, default);
        var first = new ProviderAliasBinding(instance, ProviderConfigurationRevisionNumber.Create(1));
        var second = new ProviderAliasBinding(instance, ProviderConfigurationRevisionNumber.Create(2));
        Assert.Equal(ProviderAliasChangeOutcome.Changed,
            (await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(environment,
                ProviderAlias.Create("postgresql.primary"), null, first, "tester", default)).Outcome);
        var envelope = isolateTarget
            ? Encoding.UTF8.GetBytes(Encoding.UTF8.GetString(Envelope).Replace("sample_db", $"haby_exec_{Guid.NewGuid():N}", StringComparison.Ordinal))
            : Envelope;
        var imported = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
            services.GetRequiredService<IManifestImportStore>(), Catalog, time).ExecuteAsync(envelope, "tester"));
        return (connection, time, environment, imported.ManifestRevisionRef, first, second, password);
    }

    private async Task<string> NewDatabaseAsync()
    {
        var name = "haby_plan_" + Guid.NewGuid().ToString("N");
        await using var connection = new NpgsqlConnection(fixture.ConnectionString);
        await connection.OpenAsync();
        await new NpgsqlCommand($"CREATE DATABASE \"{name}\"", connection).ExecuteNonQueryAsync();
        return new NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name }.ConnectionString;
    }

    private static ServiceProvider Services(string connection, TimeProvider clock, bool registerCodec = true,
        bool supportsCapability = true, SaveChangesInterceptor? saveInterceptor = null, IInterceptor? commandInterceptor = null, ConfigurationRenderingCatalog? rendering = null, bool internalActions = false, InternalKubernetesFixtureProbe? kubernetesProbe = null,
        IInternalActionHandler[]? workloadHandlers = null)
    {
        var services = new ServiceCollection()
            .AddSingleton(rendering ?? Haby.Tests.ConfigurationRenderingSamples.Catalog("postgresql.database/v1alpha1", producerAction: Haby.PostgreSql.PostgreSqlDatabaseCreateAction.RegistrationKey))
            .AddSingleton(clock)
            .AddPostgreSqlManifestCatalog(connection)
            .AddPostgreSqlPlaintextSecretStore()
            .AddPostgreSqlProviderConfigurationStore()
            .AddPostgreSqlProviderAliasStore();
        if (internalActions) services.AddSingleton<IInternalActionHandler>(p => new Haby.Kubernetes.InternalDeploymentAction(p.GetRequiredService<ISecretStore>(), update: true))
            .AddSingleton<IInternalActionHandler, Haby.Kubernetes.InternalDeploymentAction>()
            .AddSingleton<Haby.Kubernetes.KubernetesProviderConfigurationCodec>()
            .AddSingleton<IProviderConfigurationCodec>(p => p.GetRequiredService<Haby.Kubernetes.KubernetesProviderConfigurationCodec>());
        if (workloadHandlers is not null)
        {
            services.RemoveAll<IInternalActionHandler>();
            foreach (var handler in workloadHandlers) services.AddSingleton(handler);
        }
        if (saveInterceptor is not null)
            services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(saveInterceptor));
        if (commandInterceptor is not null)
            services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(commandInterceptor));
        if (supportsCapability) services.AddSingleton<ICheckpointProviderCapability, PostgreSqlDatabaseCheckpointCapability>();
        else services.AddSingleton<ICheckpointProviderCapability, RejectCapability>();
        if (registerCodec) services.AddPostgreSqlProviderConfigurationCodec();
        services.AddPostgreSqlProviderRevisionPreflight()
            .AddPostgreSqlDurableOperationJournal()
            .AddPostgreSqlDurableOperationExecution()
            .AddPostgreSqlDurableDesiredStateCommitter();
        if (internalActions)
        {
            services.AddSingleton<IProviderPreflightHandler, PostgreSqlPreflightHandler>();
            services.AddInternalKubernetesFixturePreflight(p => new InternalKubernetesFixturePreflight(
                p.GetRequiredService<Haby.Kubernetes.KubernetesProviderConfigurationCodec>(), p.GetRequiredService<ISecretStore>(),
                kubernetesProbe ?? InternalKubernetesFixturePreflight.DeterministicProbe));
        }
        if (!supportsCapability) services.RemoveAll<IDurableActionAdmissionHandler>().RemoveAll<IDurableActionHandler>();
        return services.BuildServiceProvider();
    }

    private sealed class AdjustableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now = new(2026, 10, 26, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan duration) => _now = _now.Add(duration);
    }

    private sealed class RejectCapability : ICheckpointProviderCapability
    {
        public bool Supports(ProviderResolution selection, ResourceTypeId contract) => false;
    }

    private sealed class CancelAfterCommitRowsSaved(CancellationTokenSource source) : SaveChangesInterceptor
    {
        public bool Triggered { get; private set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (eventData.Context?.ChangeTracker.Entries().Any(entry =>
                entry.Metadata.GetTableName() == "deployment_plan_commits") == true)
            {
                Triggered = true;
                source.Cancel();
            }
            return new ValueTask<int>(result);
        }
    }
}
