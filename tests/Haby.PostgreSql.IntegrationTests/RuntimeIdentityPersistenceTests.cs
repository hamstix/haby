using System.Text.Json;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    private static readonly ProviderInput.Workload RuntimeSubject = new(ManifestLocalId.Create("api"), ManifestLocalId.Create("main"));
    internal static InternalDurableActions IdentityActions(ServiceProvider services, IInternalActionHandler handler, Action<InternalActionFault>? fault = null) =>
        new(services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), [handler], services.GetServices<IProviderConfigurationCodec>(),
            services.GetServices<IExternalOperationOutputContract>(), services.GetRequiredService<DurableActionAdmission>(),
            services.GetRequiredService<DurableOperationSerialization>(), services.GetRequiredService<TimeProvider>(), fault,
            ConfigurationPreparation(services).Preparation);
    private static InternalRuntimeIdentityPreparation IdentityPreparation(ServiceProvider services, IInternalActionHandler handler, Action<InternalActionFault>? fault = null) =>
        new(services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), ConfigurationPreparation(services).Preparation,
            IdentityActions(services, handler, fault), handler.Contract.Action);
    private sealed class IdentityFixture : IInternalActionHandler
    {
        private readonly InternalRuntimeIdentityAction adapter = new(null!);
        internal int Writes; internal int Reads; internal bool Exists; internal string Uid = "persisted-uid"; internal bool LoseResponse = false;
        internal bool DistinctAccounts;
        internal bool MismatchAudience;
        private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, RuntimeAccountIntent> accounts = new();
        public InternalActionContract Contract => adapter.Contract;
        public bool ObservationRecovery => true;
        public bool RequiresPreparedConfiguration => true;
        public bool EstablishesIdentity => true;
        public WorkloadObjectTarget DescribeOwnedObject(OwnedObjectOrigin origin, string intent, string receipt) =>
            adapter.DescribeOwnedObject(origin, intent, receipt);
        public InternalManagedTarget ManagedTarget(InternalActionContext context) => adapter.ManagedTarget(context);
        public string Prepare(InternalActionContext context) => adapter.Prepare(context);
        public bool Validate(InternalActionContext context, string payload) => adapter.Validate(context, payload);
        public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation) => adapter.ValidateReceipt(context, payload, receipt, observation);
        public InternalIdentityConfirmation IdentityConfirmation(InternalActionContext context, string payload, string receipt)
        {
            var confirmation = adapter.IdentityConfirmation(context, payload, receipt);
            return MismatchAudience ? confirmation with { Audience = "foreign" } : confirmation;
        }
        public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (DistinctAccounts)
            {
                var intent = RuntimeIdentityCodec.Decode(payload);
                Assert.Equal(context.ManagedIdentity, intent.ManagedWorkload);
                Assert.True(accounts.TryAdd(intent.ManagedWorkload, intent));
            }
            Writes++; Exists = true;
            return ValueTask.FromResult(LoseResponse ? new InternalActionResult(InternalActionOutcome.Uncertain, "fixture-response-lost") : Result(payload, false));
        }
        public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Reads++;
            var exists = DistinctAccounts ? accounts.TryGetValue(context.ManagedIdentity, out var intent) &&
                intent == RuntimeIdentityCodec.Decode(payload) : Exists;
            return ValueTask.FromResult(exists ? Result(payload, true) : new(InternalActionOutcome.NotConfirmed, "object-absent"));
        }
        private InternalActionResult Result(string payload, bool observation)
        {
            var intent = RuntimeIdentityCodec.Decode(payload);
            return new(InternalActionOutcome.Confirmed, "fixture-confirmed",
                RuntimeIdentityCodec.Encode(new RuntimeAccountReceipt(intent,
                    DistinctAccounts ? "account-" + intent.ManagedWorkload.ToString("N") : Uid, false,
                    observation ? ConfirmationSource.Observation : ConfirmationSource.Response)));
        }
    }
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Exact_initial_and_mixed_runtime_preparation_survives_restart_and_replay_without_access(bool initial)
    {
        var scenario = await InternalScenarioAsync(initialOnly: initial, configureManifest: e => ConfiguredDocuments(e, secondDocument: true));
        var handler = new IdentityFixture(); Guid binding; string audience;
        await using (var services = InternalServices(scenario.Connection, scenario.Time))
        {
            Assert.Equal(2, (await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default)).Prepared.Count);
            var first = Assert.Single(await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default));
            Assert.Equal(InternalActionOutcome.Confirmed, first.Result.Outcome); binding = first.Binding!.Value;
        }
        var restored = await RestoreRuntimeCatalog(scenario.Connection);
        await using (var restarted = InternalServices(restored, scenario.Time))
        {
            await restarted.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
            var replay = Assert.Single(await IdentityPreparation(restarted, handler).PrepareAsync(scenario.Commit, default));
            Assert.Equal(binding, replay.Binding); Assert.Equal(1, handler.Writes); Assert.Equal(1, handler.Reads);
        }
        await using (var verify = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(scenario.Connection).Options))
        {
            var identity = await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync(); audience = identity.Audience;
            var installation = await verify.InstallationIdentities.AsNoTracking().SingleAsync();
            Assert.Equal($"urn:haby:{installation.Id:D}:{identity.ProviderId:D}", audience);
            Assert.Equal("Prepared", identity.Status); Assert.Single(await verify.OwnedObjects.AsNoTracking().ToArrayAsync());
            Assert.Single(await verify.ManagedWorkloads.AsNoTracking().ToArrayAsync());
            Assert.Equal(initial ? null : (long?)1, await verify.ApplicationDeployments.AsNoTracking().Select(x => x.AppliedGeneration).SingleAsync());
            Assert.Empty(await verify.ConfigurationAccess.AsNoTracking().ToArrayAsync());
            Assert.Single(await verify.DurableOperationAttempts.Where(x => x.Generation == scenario.Commit.Generation.Value).AsNoTracking().ToArrayAsync());
        }
    }
    private async Task<string> RestoreRuntimeCatalog(string source)
    {
        var target = await NewDatabaseAsync(); var directory = "/tmp/haby211-" + Guid.NewGuid().ToString("N"); var dump = directory + "/catalog.dump";
        Exception? primary = null;
        try
        {
            await fixture.RunClientUtilityAsync("mkdir", "-m", "700", directory);
            await fixture.RunClientUtilityAsync("pg_dump", "-U", "postgres", "--format=custom", "--file=" + dump,
                "--dbname=" + new Npgsql.NpgsqlConnectionStringBuilder(source).Database);
            await fixture.RunClientUtilityAsync("pg_restore", "-U", "postgres", "--exit-on-error", "--no-owner", "--no-privileges",
                "--dbname=" + new Npgsql.NpgsqlConnectionStringBuilder(target).Database, dump);
            return target;
        }
        catch (Exception error) { primary = error; throw; }
        finally
        {
            try { await fixture.RunClientUtilityAsync("rm", "-f", dump); await fixture.RunClientUtilityAsync("rmdir", directory); }
            catch when (primary is not null) { Console.Error.WriteLine("Owned runtime dump cleanup failed; primary failure retained."); }
        }
    }
    [Theory]
    [InlineData((int)InternalActionFault.AfterExternalResult)]
    [InlineData((int)InternalActionFault.BeforeCompletionCommit)]
    public async Task Object_confirmation_before_binding_commit_rolls_back_and_resumes_by_observation_only(int boundary)
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e)); var handler = new IdentityFixture();
        await using (var services = InternalServices(scenario.Connection, scenario.Time))
        {
            await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
            await Assert.ThrowsAsync<IOException>(() => IdentityPreparation(services, handler, point => { if ((int)point == boundary) throw new IOException("injected"); }).PrepareAsync(scenario.Commit, default));
        }
        await using (var verify = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(scenario.Connection).Options))
        {
            Assert.Empty(await verify.RuntimeIdentityBindings.AsNoTracking().ToArrayAsync()); Assert.Empty(await verify.OwnedObjects.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.OperationOutputs.AsNoTracking().ToArrayAsync());
        }
        await using (var restarted = InternalServices(scenario.Connection, scenario.Time))
            Assert.Equal(InternalActionOutcome.Confirmed, Assert.Single(await IdentityPreparation(restarted, handler).PrepareAsync(scenario.Commit, default)).Result.Outcome);
        Assert.Equal(1, handler.Writes); Assert.Equal(1, handler.Reads);
        await using var check = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(scenario.Connection).Options);
        Assert.Single(await check.RuntimeIdentityBindings.AsNoTracking().ToArrayAsync()); Assert.Single(await check.OwnedObjects.AsNoTracking().ToArrayAsync());
        Assert.Equal(nameof(DurableAttemptOutcome.Uncertain), (await check.DurableOperationAttempts.AsNoTracking().SingleAsync()).Outcome);
        Assert.True((await check.ActionObservations.AsNoTracking().SingleAsync()).Confirmed);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Missing_or_replaced_known_account_never_recreates_or_changes_binding(bool replaced)
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e)); var handler = new IdentityFixture();
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        var first = Assert.Single(await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default));
        if (replaced) handler.Uid = "replacement-uid"; else handler.Exists = false;
        var refused = Assert.Single(await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default));
        Assert.NotEqual(InternalActionOutcome.Confirmed, refused.Result.Outcome); Assert.Null(refused.Binding); Assert.Equal(1, handler.Writes);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(first.Binding, (await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync()).Id);
        Assert.Contains("persisted-uid", (await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync()).ValidationPayload);
    }
    [Fact]
    public async Task Every_selected_artifact_and_recipient_is_required_before_identity_acceptance()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e, secondDocument: true)); var handler = new IdentityFixture();
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        await Assert.ThrowsAsync<InvalidDataException>(() => IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default));
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await CorruptImmutableAsync(scenario, db => db.Database.ExecuteSqlRawAsync(
            "UPDATE workload_configuration_recipients SET actor = 'foreign' WHERE document = 'z-last'"));
        await Assert.ThrowsAsync<InvalidDataException>(() => IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default));
        Assert.Equal(0, handler.Writes);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Empty(await verify.ActionIntents.AsNoTracking().ToArrayAsync()); Assert.Empty(await verify.RuntimeIdentityBindings.AsNoTracking().ToArrayAsync());
    }
    [Fact]
    public async Task No_configuration_creates_no_runtime_objects()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true); var handler = new IdentityFixture();
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        Assert.Empty(await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default));
        Assert.Equal(0, handler.Writes);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Empty(await verify.RuntimeIdentityBindings.AsNoTracking().ToArrayAsync()); Assert.Empty(await verify.OwnedObjects.AsNoTracking().ToArrayAsync());
    }
    [Fact]
    public async Task Installation_first_use_converges_across_independent_transactions()
    {
        var connection = await NewDatabaseAsync();
        await using var services = InternalServices(connection, TimeProvider.System);
        await services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var values = await Task.WhenAll(Enumerable.Range(0, 6).Select(async _ =>
        {
            await using var db = await contexts.CreateDbContextAsync(); await using var tx = await db.Database.BeginTransactionAsync();
            var value = await InternalDurableActions.InstallationAsync(db, default);
            await db.SaveChangesAsync(); await tx.CommitAsync(); return value;
        }));
        Assert.Single(values.Distinct()); Assert.NotEqual(Guid.Empty, values[0]);
        await using var verify = await contexts.CreateDbContextAsync();
        Assert.Equal(values[0], (await verify.InstallationIdentities.AsNoTracking().SingleAsync()).Id);
    }
    [Fact]
    public async Task Old_Workload_intents_require_explicit_fresh_catalog_without_rewriting_history()
    {
        const string targetMigration = "20261114015351_PrepareWorkloadConfiguration";
        var deployment = ApplicationDeploymentId.Parse(Guid.CreateVersion7().ToString());
        var deploymentId = Guid.Parse(deployment.ToString());
        var checkpoint = Guid.CreateVersion7();
        var marker = Guid.CreateVersion7();
        var managed = Guid.CreateVersion7();
        var operation = OperationId.Create("workload-api-main-create");
        string[] migrations = [];
        long intentTable = 0;
        var payload = "";
        var evidence = "";
        var historicalConnection = await NewDatabaseAsync();
        var scenario = await InternalScenarioAsync(initialOnly: true, acceptGeneration: async (services, environment, revision) =>
        {
            var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            var plan = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, revision,
                new DeploymentPrecondition.ExpectedAbsence(), "tester", services.GetServices<IInternalActionHandler>().ToArray(),
                default, mode: DeploymentAdmissionMode.Internal)).Plan);
            Assert.Empty(plan.Graph.Nodes);

            // Prepare the old intent from real pinned inputs without committing a current Direct Plan.
            var provider = plan.Inputs.Providers.Entries[RuntimeSubject];
            var placement = InternalPlacementInput.Decode(provider.Placement!);
            var loaded = await services.GetRequiredService<IProviderPreflightRevisionReader>().ReadAsync(environment,
                new(provider.Instance, provider.Configuration), default);
            Assert.NotNull(loaded);
            var action = new InternalDeploymentAction(null!);
            var key = new DurableOperationKey(deployment, DeploymentGeneration.Create(1), operation);
            var prepared = DeploymentIntents.Decode(action.Prepare(new(key, plan.Inputs, RuntimeSubject, provider,
                loaded.Codec.Encode(loaded.Configuration), "internal-target", marker, managed, placement.Declaration)));
            payload = LegacyWorkloadIntent(prepared);

            // This original Workload-only shape had no Resource graph or frozen configuration secrets.
            const string graph = """{"Version":3,"Nodes":[]}""";
            var providers = ExactProviderResolutionSetCodec.Encode(plan.Inputs.Providers);
            var configuration = JsonNode.Parse(ConfigurationPlanningSnapshotCodec.Encode(plan.Inputs.Configuration!))!.AsObject();
            Assert.Empty(configuration["secrets"]!.AsArray());
            configuration.Remove("secrets");
            configuration["format"] = 2;
            var frozenConfiguration = configuration.ToJsonString();
            var fingerprint = "v4:" + ResourcesReadyCheckpointCodec.Hash(string.Join('\n', "haby-operation-plan/v4",
                environment.ToString(), plan.Inputs.EnvironmentKey.Value, revision.ApplicationRecordId.ToString(),
                revision.RevisionNumber.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), providers, graph, frozenConfiguration));
            // The pre-identity Resource proof used the v4 Plan fingerprint and had no management grants.
            evidence = JsonSerializer.Serialize(new
            {
                Version = 1,
                Stage = "ResourcesReady",
                Id = checkpoint,
                Deployment = deploymentId,
                Generation = 1,
                InputFingerprint = fingerprint,
                ConfirmedAt = plan.CreatedAt,
                Resources = Array.Empty<object>()
            });

            var clock = Assert.IsType<AdjustableTimeProvider>(services.GetRequiredService<TimeProvider>());
            clock.Advance(TimeSpan.FromHours(25));
            Assert.Equal(1, await planner.CollectExpiredDirectPlansAsync(default));
            await using var source = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Empty(await source.DurablePlans.AsNoTracking().ToArrayAsync());
            await using var historical = InternalServices(historicalConnection, clock);
            await using var catalog = await historical.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            await HistoricalCatalog.SeedAsync(source, catalog, targetMigration);
            migrations = (await catalog.Database.GetAppliedMigrationsAsync()).ToArray();
            Assert.Equal(targetMigration, migrations[^1]);
            intentTable = await catalog.Database.SqlQueryRaw<long>(
                """SELECT 'durable_action_intents'::regclass::oid::bigint AS "Value" """).SingleAsync();
            var change = Guid.CreateVersion7();
            var planId = Guid.Parse(plan.Id.ToString());
            var environmentId = Guid.Parse(environment.ToString());
            var application = Guid.Parse(revision.ApplicationRecordId.ToString());
            var providerId = Guid.Parse(provider.Instance.ToString());
            var contract = action.Contract;
            var at = plan.CreatedAt;
            await using var transaction = await catalog.Database.BeginTransactionAsync();
            await catalog.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO deployment_change_sets (id, environment_record_id, application_record_id, revision_number,
                    expected_absence, created_at, actor_id)
                VALUES ({change}, {environmentId}, {application}, {revision.RevisionNumber.Value}, true, {at}, {plan.ActorId});
                INSERT INTO deployment_plans (id, change_set_id, environment_record_id, environment_key, application_record_id, revision_number,
                    snapshot_format_version, provider_inputs_json, configuration_json, graph_json, fingerprint, created_at, expires_at, actor_id, internal_effects)
                VALUES ({planId}, {change}, {environmentId}, {plan.Inputs.EnvironmentKey.Value}, {application}, {revision.RevisionNumber.Value}, 4,
                    {providers}, {frozenConfiguration}, {graph}, {fingerprint}, {at}, {plan.ExpiresAt}, {plan.ActorId}, true);
                INSERT INTO application_deployments (id, environment_record_id, application_record_id, desired_generation, concurrency_token)
                VALUES ({deploymentId}, {environmentId}, {application}, 1, 1);
                INSERT INTO application_deployment_generations (deployment_id, generation, environment_record_id, environment_key, application_record_id,
                    revision_number, change_set_id, plan_id, snapshot_format_version, provider_inputs_json, configuration_json, graph_json,
                    fingerprint, accepted_at, actor_id, presence, internal_effects)
                VALUES ({deploymentId}, 1, {environmentId}, {plan.Inputs.EnvironmentKey.Value}, {application}, {revision.RevisionNumber.Value}, {change}, {planId},
                    4, {providers}, {frozenConfiguration}, {graph}, {fingerprint}, {at}, {plan.ActorId}, 'Present', true);
                INSERT INTO change_set_commits (change_set_id, plan_id, deployment_id, generation, committed_at, actor_id)
                VALUES ({change}, {planId}, {deploymentId}, 1, {at}, {plan.ActorId});
                INSERT INTO internal_plan_inputs (plan_id, subject, configuration_revision, placement_id, provider_id)
                VALUES ({planId}, 'Workload/api/main', {provider.Configuration.Value}, {placement.Id}, {providerId});
                INSERT INTO generation_stage_checkpoints (deployment_id, generation, stage, confirmed_at, evidence_fingerprint, evidence_json,
                    format_version, id, input_fingerprint)
                VALUES ({deploymentId}, 1, 'ResourcesReady', {at}, {ResourcesReadyCheckpointCodec.Hash(evidence)}, {evidence}, 1, {checkpoint}, {fingerprint});
                INSERT INTO durable_create_operations (deployment_id, generation, operation_id, state, attempt_number, created_at)
                VALUES ({deploymentId}, 1, {operation.Value}, 'Pending', 0, {at});
                INSERT INTO durable_action_intents (deployment_id, generation, operation_id, action_contract, checkpoint_id, component,
                    configuration_contract, configuration_revision, created_at, format_version, implementation, input_fingerprint, input_format,
                    local_id, managed_identity, marker, observation_recovery, output_contract, payload, placement_id, provider_id, provider_kind,
                    request_id, subject_contract, subject_kind)
                VALUES ({deploymentId}, 1, {operation.Value}, {contract.Action}, {checkpoint}, 'api', {contract.Configuration}, {provider.Configuration.Value},
                    {at}, 1, {contract.Implementation}, {fingerprint}, 'haby.kubernetes.deployment-intent/v1', 'main', {managed}, {marker}, true,
                    'haby.kubernetes.deployment-receipt/v1', {payload}, {placement.Id}, {providerId}, {contract.ProviderKind}, 'old-workload', {contract.Subject}, 'Workload');
                """);
            await transaction.CommitAsync();
            return new(plan.Id, deployment, DeploymentGeneration.Create(1), at, plan.ActorId);
        });

        await using var current = InternalServices(historicalConnection, scenario.Time);
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            current.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync());
        Assert.Equal("Superseded Workload identity requires an explicitly initialized fresh catalog; external resources remain unchanged.", failure.Message);
        var factory = current.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using var verify = await factory.CreateDbContextAsync();
        Assert.Equal(migrations, (await verify.Database.GetAppliedMigrationsAsync()).ToArray());
        Assert.Equal(intentTable, await verify.Database.SqlQueryRaw<long>(
            """SELECT 'durable_action_intents'::regclass::oid::bigint AS "Value" """).SingleAsync());
        var intent = await verify.ActionIntents.AsNoTracking().Select(x =>
            new { x.DeploymentId, x.Generation, x.OperationId, x.CheckpointId, x.ManagedIdentity, x.Marker, x.Payload }).SingleAsync();
        Assert.Equal((deploymentId, 1L, operation.Value, checkpoint, managed, marker, payload),
            (intent.DeploymentId, intent.Generation, intent.OperationId, intent.CheckpointId, intent.ManagedIdentity, intent.Marker, intent.Payload));
        Assert.Equal(evidence, await verify.GenerationStageCheckpoints.AsNoTracking().Select(x => x.EvidenceJson).SingleAsync());
        Assert.False(await verify.Database.SqlQueryRaw<bool>("""
            SELECT to_regclass('managed_workloads') IS NOT NULL OR to_regclass('installation_identity') IS NOT NULL AS "Value"
            """).SingleAsync());
        Assert.Equal("Pending", await verify.DurableOperations.AsNoTracking().Select(x => x.State).SingleAsync());
        Assert.Equal(0, await verify.DurableOperationAttempts.CountAsync());
    }

    private static string LegacyWorkloadIntent(DeploymentIntent intent) => JsonSerializer.Serialize(new
    {
        Format = 1,
        intent.Binding,
        intent.Component,
        intent.Workload,
        intent.Placement,
        intent.PlacementRevision,
        intent.Namespace,
        intent.Name,
        intent.Owner,
        intent.ManagedWorkload,
        intent.TargetGeneration,
        intent.Operation,
        Target = new
        {
            intent.Target.Container,
            intent.Target.Image,
            intent.Target.Replicas,
            intent.Target.Strategy,
            intent.Target.MaxSurge,
            intent.Target.MaxUnavailable,
            intent.Target.MinReadySeconds,
            intent.Target.ProgressDeadlineSeconds,
            intent.Target.NodeSelector,
            intent.Target.ImagePullSecrets
        },
        intent.ExpectedUid,
        intent.LastConfirmed
    }, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });

    [Fact]
    public async Task Current_schema_unbound_Workload_intent_refuses_before_external_effect()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true);
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        var handler = new InternalDeploymentAction(null!); var actions = Actions(services, handler);
        var key = await actions.AcceptAsync(scenario.Commit, RuntimeSubject, handler.Contract.Action, "unbound-workload", default);
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using (var arrange = await contexts.CreateDbContextAsync())
        {
            await using var transaction = await arrange.Database.BeginTransactionAsync();
            await arrange.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
            Assert.Equal(1, await arrange.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE durable_action_intents SET managed_identity = {Guid.NewGuid()} WHERE deployment_id = {Guid.Parse(scenario.Commit.DeploymentId.ToString())}"));
            await transaction.CommitAsync();
        }
        await Assert.ThrowsAsync<InvalidDataException>(async () => await actions.ExecuteAsync(key, default));
        await using var verify = await contexts.CreateDbContextAsync();
        Assert.Empty(await verify.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.OwnedObjects.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.RuntimeIdentityBindings.AsNoTracking().ToArrayAsync());
    }
    private static async Task<string[]> ReadMigrationHistory(IDbContextFactory<ManifestCatalogDbContext> contexts)
    { await using var db = await contexts.CreateDbContextAsync(); return (await db.Database.GetAppliedMigrationsAsync()).ToArray(); }
    [Fact]
    public async Task Prior_configuration_format_requires_fresh_catalog_without_rewriting_applied_generation()
    {
        var prepared = await PrepareCommitAsync(); await using var services = InternalServices(prepared.Connection, prepared.Time);
        await using var oldServices = InternalServices(await NewDatabaseAsync(), prepared.Time);
        var contexts = oldServices.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var envelope = System.Text.Json.Nodes.JsonNode.Parse(Envelope)!;
        var name = "haby211_" + Guid.NewGuid().ToString("N");
        envelope["manifest"]!["metadata"]!["id"] = "upgrade-" + Guid.NewGuid().ToString("N")[..12];
        envelope["manifest"]!["spec"]!["resources"]!["db"]!["properties"]!["name"] = name;
        var imported = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
            services.GetRequiredService<IManifestImportStore>(), Catalog, prepared.Time).ExecuteAsync(System.Text.Encoding.UTF8.GetBytes(envelope.ToJsonString()), "tester"));
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var revision = imported.ManifestRevisionRef;
        var plan = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(prepared.Environment, revision,
            new DeploymentPrecondition.ExpectedAbsence(), "tester", [], default, mode: DeploymentAdmissionMode.ResourceOnly)).Plan);
        var node = Assert.Single(plan.Graph.Nodes);

        await using var admin = new Npgsql.NpgsqlConnection(fixture.ConnectionString);
        await admin.OpenAsync();
        await using (var create = new Npgsql.NpgsqlCommand($"""CREATE DATABASE "{name}" """, admin))
            await create.ExecuteNonQueryAsync();
        await using var external = new Npgsql.NpgsqlConnection(new Npgsql.NpgsqlConnectionStringBuilder(fixture.ConnectionString) { Database = name }.ConnectionString);
        await external.OpenAsync();
        async Task<(uint Database, uint Schema)> ReadIdentity()
        {
            await using var command = new Npgsql.NpgsqlCommand("""
                SELECT (SELECT oid FROM pg_database WHERE datname = current_database()),
                       (SELECT oid FROM pg_namespace WHERE nspname = 'public')
                """, external);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            return (reader.GetFieldValue<uint>(0), reader.GetFieldValue<uint>(1));
        }
        var originalIdentity = await ReadIdentity();
        var output = Haby.PostgreSql.PostgreSqlDatabaseOutputContract.Encode(new(name, originalIdentity.Database, originalIdentity.Schema));

        // The current direct proposal supplies canonical payloads only. Remove it through
        // normal expiry and seed only in an independent historical catalog.
        prepared.Time.Advance(TimeSpan.FromHours(25));
        Assert.Equal(1, await planner.CollectExpiredDirectPlansAsync(default));
        var change = Guid.CreateVersion7();
        var deployment = Guid.CreateVersion7();
        var attempt = Guid.CreateVersion7();
        var planId = Guid.Parse(plan.Id.ToString());
        var environment = Guid.Parse(prepared.Environment.ToString());
        var application = Guid.Parse(revision.ApplicationRecordId.ToString());
        var configuration = ConfigurationPlanningSnapshotCodec.Encode(plan.Inputs.Configuration!);
        var providers = ExactProviderResolutionSetCodec.Encode(plan.Inputs.Providers);
        var graph = DurableOperationGraphCodec.Encode(plan.Graph);
        var acceptedAt = plan.CreatedAt;
        var completedAt = acceptedAt.AddSeconds(1);
        await using (var historical = await contexts.CreateDbContextAsync())
        {
            await using var source = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            await HistoricalCatalog.SeedAsync(source, historical, "20261116130234_InitialRetirementCompletion");
            await using var transaction = await historical.Database.BeginTransactionAsync();
            await historical.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO deployment_change_sets (id, environment_record_id, application_record_id, revision_number, expected_absence, created_at, actor_id)
                VALUES ({change}, {environment}, {application}, {revision.RevisionNumber.Value}, true, {acceptedAt}, 'tester');
                INSERT INTO deployment_plans (id, change_set_id, environment_record_id, environment_key, application_record_id, revision_number,
                    snapshot_format_version, provider_inputs_json, configuration_json, graph_json, fingerprint, created_at, expires_at, actor_id, internal_effects)
                VALUES ({planId}, {change}, {environment}, 'pilot', {application}, {revision.RevisionNumber.Value}, {DurableInputStorage.Version},
                    {providers}, {configuration}, {graph}, {plan.Fingerprint}, {acceptedAt}, {plan.ExpiresAt}, 'tester', false);
                INSERT INTO application_deployments (id, environment_record_id, application_record_id, desired_generation, applied_generation, concurrency_token)
                VALUES ({deployment}, {environment}, {application}, 1, 1, 1);
                INSERT INTO application_deployment_generations (deployment_id, generation, environment_record_id, environment_key, application_record_id,
                    revision_number, change_set_id, plan_id, snapshot_format_version, provider_inputs_json, configuration_json, graph_json,
                    fingerprint, accepted_at, actor_id, presence, internal_effects)
                VALUES ({deployment}, 1, {environment}, 'pilot', {application}, {revision.RevisionNumber.Value}, {change}, {planId},
                    {DurableInputStorage.Version}, {providers}, {configuration}, {graph}, {plan.Fingerprint}, {acceptedAt}, 'tester', 'Present', false);
                INSERT INTO change_set_commits (change_set_id, plan_id, deployment_id, generation, committed_at, actor_id)
                VALUES ({change}, {planId}, {deployment}, 1, {acceptedAt}, 'tester');
                INSERT INTO durable_create_operations (deployment_id, generation, operation_id, state, attempt_number, current_attempt_id,
                    created_at, updated_at, dispatched_at, finalized_at)
                VALUES ({deployment}, 1, {node.Id.Value}, 'Succeeded', 1, {attempt}, {acceptedAt}, {completedAt}, {acceptedAt}, {completedAt});
                INSERT INTO durable_create_operation_attempts (attempt_id, deployment_id, generation, operation_id, attempt_number,
                    started_at, dispatched_at, finished_at, outcome)
                VALUES ({attempt}, {deployment}, 1, {node.Id.Value}, 1, {acceptedAt}, {acceptedAt}, {completedAt}, 'Succeeded');
                INSERT INTO operation_outputs (deployment_id, generation, operation_id, output_contract, output_key, payload)
                VALUES ({deployment}, 1, {node.Id.Value}, {output.Contract}, {output.Key}, {output.Payload});
                """);
            await transaction.CommitAsync();
        }
        var before = await ReadMigrationHistory(contexts);
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => oldServices.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync());
        Assert.Equal("Superseded Resource provenance requires an explicitly initialized fresh catalog; external resources remain unchanged.", refusal.Message);
        await using var verify = await contexts.CreateDbContextAsync();
        Assert.Equal(before, (await verify.Database.GetAppliedMigrationsAsync()).ToArray());
        Assert.Equal(1, await verify.ApplicationDeployments.AsNoTracking().Select(x => x.AppliedGeneration).SingleAsync());
        Assert.Equal(plan.Fingerprint, await verify.DeploymentGenerations.AsNoTracking().Select(x => x.Fingerprint).SingleAsync());
        var savedOutput = await verify.OperationOutputs.AsNoTracking().SingleAsync();
        Assert.Equal((node.Id.Value, output.Contract, output.Key, output.Payload),
            (savedOutput.OperationId, savedOutput.Contract, savedOutput.Key, savedOutput.Payload));
        var savedAttempt = await verify.DurableOperationAttempts.AsNoTracking().SingleAsync();
        Assert.Equal((attempt, node.Id.Value, "Succeeded"), (savedAttempt.AttemptId, savedAttempt.OperationId, savedAttempt.Outcome));
        var savedOperation = await verify.DurableOperations.AsNoTracking().SingleAsync();
        Assert.Equal((node.Id.Value, "Succeeded", (Guid?)attempt), (savedOperation.OperationId, savedOperation.State, savedOperation.CurrentAttemptId));
        Assert.Equal(originalIdentity, await ReadIdentity());
    }
    [Fact]
    public async Task Concurrent_equivalent_preparation_keeps_one_identity_account_and_binding()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e)); var handler = new IdentityFixture();
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default)));
        Assert.Single(results.Select(x => Assert.Single(x).Binding).Distinct()); Assert.Equal(1, handler.Writes);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Single(await verify.ManagedWorkloads.AsNoTracking().ToArrayAsync()); Assert.Single(await verify.InstallationIdentities.AsNoTracking().ToArrayAsync());
        Assert.Single(await verify.RuntimeIdentityBindings.AsNoTracking().ToArrayAsync());
    }
}
