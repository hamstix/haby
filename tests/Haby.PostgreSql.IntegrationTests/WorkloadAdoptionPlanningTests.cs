using System.Data.Common;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Google.Protobuf;
using System.Text.Json.Nodes;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Operator.Composition.Sample;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Npgsql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task Public_adoption_plans_freeze_target_and_refuse_commit_or_drift()
    {
        await CheckPublicAdoptionAsync(verifyAdmission: false);
        await CheckPublicAdoptionAsync(verifyAdmission: true);
        await CheckPublicAdoptionAsync(verifyAdmission: false, staleConfirmation: true);
        await CheckPublicAdoptionAsync(verifyAdmission: false, concurrentTerminal: true);
    }

    private DeploymentStep adoptionStep;

    // Pause the owner after its repeatable-read snapshot and before the acquisition lock.
    // The competing Host then replaces the preparing attempt under the normal locks.
    private sealed class ReferenceMarkerRace : DbCommandInterceptor
    {
        private readonly TaskCompletionSource snapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource replaced = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private DbTransaction? marker;
        internal volatile bool Armed;
        internal bool Conflicted { get; private set; }

        internal void Release()
        {
            Armed = false;
            snapshot.TrySetCanceled();
            replaced.TrySetCanceled();
        }

        private async Task WaitAsync(Task signal, CancellationToken token)
        {
            try { await signal.WaitAsync(TimeSpan.FromSeconds(15), token); }
            catch { Release(); throw; }
        }

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<int> result, CancellationToken token = default)
        {
            if (Armed && command.Transaction?.IsolationLevel == System.Data.IsolationLevel.RepeatableRead &&
                command.CommandText.StartsWith("SELECT pg_advisory_xact_lock", StringComparison.Ordinal) &&
                command.Parameters.Cast<DbParameter>().Any(p => p.Value is string v && v.StartsWith("haby-import:", StringComparison.Ordinal)) &&
                snapshot.TrySetResult())
            {
                marker = command.Transaction;
                await WaitAsync(replaced.Task, token);
            }
            return result;
        }

        public override Task CommandFailedAsync(DbCommand command, CommandErrorEventData data, CancellationToken token = default)
        {
            if (marker is not null && command.Transaction == marker && IsOperationUpdate(command) &&
                data.Exception is PostgresException { SqlState: PostgresErrorCodes.SerializationFailure })
                Conflicted = true;
            return Task.CompletedTask;
        }

        private static bool IsOperationUpdate(DbCommand command) =>
            command.CommandText.StartsWith("UPDATE durable_create_operations", StringComparison.Ordinal);

        internal sealed class Contender(ReferenceMarkerRace race) : DbCommandInterceptor
        {
            public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
                CommandEventData data, InterceptionResult<DbDataReader> result, CancellationToken token = default)
            {
                if (race.Armed) await race.WaitAsync(race.snapshot.Task, token);
                return result;
            }

            public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData data,
                int result, CancellationToken token = default)
            {
                if (race.Armed && result == 1 && command.Transaction?.IsolationLevel == System.Data.IsolationLevel.ReadCommitted &&
                    IsOperationUpdate(command) && command.CommandText.Contains("attempt_number", StringComparison.Ordinal))
                    race.replaced.TrySetResult();
                return ValueTask.FromResult(result);
            }
        }
    }

    private async Task CheckPublicAdoptionAsync(bool verifyAdmission, bool staleConfirmation = false, bool concurrentTerminal = false)
    {
        JsonNode? envelope = null;
        adoptionStep = DeploymentStep.Setup;
        await Assert.ThrowsAsync<AdoptionPreviewFinished>(async () =>
        {
            try { await RunScenarioAsync(); }
            catch (Exception error) when (error is not AdoptionPreviewFinished)
            {
                var scenario = verifyAdmission ? DeploymentCase.Admission : staleConfirmation ? DeploymentCase.StaleConfirmation :
                    concurrentTerminal ? DeploymentCase.ConcurrentTerminal : DeploymentCase.Preview;
                HostFailureDiagnostics.RecordDeployment(scenario, adoptionStep, error);
                throw;
            }
        });

        Task RunScenarioAsync() => InternalScenarioAsync(initialOnly: true, configureManifest: value => envelope = value.DeepClone(), acceptGeneration: async (services, environment, revision) =>
        {
            var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            string connection;
            Guid provider;
            await using (var setup = await contexts.CreateDbContextAsync())
            {
                connection = setup.Database.GetConnectionString()!;
                provider = (await setup.ProviderInstances.AsNoTracking().SingleAsync()).Id;
            }
            var fixture = new AdoptionPreviewReader { IncludePeerDependency = verifyAdmission };
            await using var host = OperatorHostApplication.BuildComposed(["--Haby:PostgreSql:ConnectionString=" + connection,
                "--Haby:Port=0", "--Haby:Tls:Enabled=false"], (registrations, _) =>
            {
                ReferenceAdapter.Register(registrations);
                registrations.Replace(ServiceDescriptor.Singleton<IOperatorDeploymentAdmission>(sp => new PostgreSqlOperatorDeploymentAdmission(
                    sp.GetRequiredService<PostgreSqlDurableDeploymentPlanner>(), (PostgreSqlDurableDesiredStateCommitter)sp.GetRequiredService<IDurableDesiredStateCommitter>(),
                    sp.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), [fixture])));
            });
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var request = new CreatePlanRequest
            {
                EnvironmentId = "initial",
                Precondition = PlanningPrecondition.ExpectedAbsence,
                Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                Acquisitions = new() { Workloads = new() { Mode = Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate } }
            };
            var malformed = request.Clone();
            malformed.Acquisitions.Workloads.Mode = Haby.Operator.Contracts.WorkloadAcquisitionMode.Unspecified;
            Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(malformed)).Status);
            await OperatorHostIntegrationTests.AuthDenied(async () => await new ManifestOperator.ManifestOperatorClient(channel).CreatePlanAsync(request));
            fixture.RequireReleasedCatalog = async token =>
            {
                await using var independent = new NpgsqlConnection(connection);
                await independent.OpenAsync(token);
                await using var command = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(hashtextextended(@key, 0))", independent);
                command.Parameters.AddWithValue("key", $"haby-deployment:{Guid.Parse(environment.ToString()):N}:{Guid.Parse(revision.ApplicationRecordId.ToString()):N}");
                if (await command.ExecuteScalarAsync(token) is not true)
                    throw new InvalidDataException("Plan held its catalog lock while observing Kubernetes.");
            };
            PlanningReply planned;
            try { planned = await client.CreatePlanAsync(request); }
            finally { fixture.RequireReleasedCatalog = null; }
            Assert.Equal(PlanningStatus.Planned, planned.Status);
            Assert.Equal(request.Reference, planned.Plan.Reference);
            var key = new PlanRequest { PlanId = planned.Plan.PlanId };
            var loaded = await client.GetPlanAsync(key);
            Assert.Equal(planned.Plan, loaded.Plan);
            Assert.Contains("original", Assert.Single(loaded.Plan.WorkloadAdoption).Json, StringComparison.Ordinal);
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(key)).Status);
            var refused = await client.CommitPlanAsync(key);
            Assert.Equal(CommitStatus.PlanInputUnavailable, refused.Status);
            fixture.Uid = "replacement";
            Assert.Equal(PlanningStatus.PlanStale, (await client.CheckPlanAsync(key)).Status);

            fixture.ExpectedResources = 3;
            fixture.Uid = "original";
            adoptionStep = DeploymentStep.MixedPlan;
            await WithMixedDatabasePairAsync(connection, (database, login, material, _) =>
                CheckMixedPreviewAsync(client, envelope!, connection, database, login, material));

            fixture.ExpectedResources = 2;
            adoptionStep = DeploymentStep.ReferencePreview;
            await CheckReferencePreviewAsync(client, envelope!, provider);

            await using var verify = await contexts.CreateDbContextAsync();
            var plans = await verify.DurablePlans.AsNoTracking().ToArrayAsync();
            Assert.Equal(4, plans.Length);
            var mixed = Assert.Single(plans, row => DurableOperationGraphCodec.Decode(row.GraphJson).Acquisitions.Resources.Count == 3);
            var acquisitions = DurableOperationGraphCodec.Decode(mixed.GraphJson).Acquisitions;
            Assert.NotNull(acquisitions.WorkloadAdoption);
            var imported = acquisitions.Resources.Where(item => item.Mode == ResourceAcquisitionMode.Adopt).ToArray();
            Assert.Equal(new[] { "app-login", "db" }, imported.Select(item => item.Resource.Value).Order(StringComparer.Ordinal));
            Assert.NotNull(Assert.Single(imported, item => item.Resource.Value == "app-login").Credential);

            var group = await verify.DirectPlanImportGroups.AsNoTracking().SingleAsync(x => x.Plan == mixed.Id);
            Assert.All(imported, item => Assert.Equal(group.Group, item.GroupId));
            Assert.Empty(await verify.ProtectedCredentialOwners.ToArrayAsync());
            Assert.Equal(mixed.Id, await verify.ProtectedApplicationCredentials.AsNoTracking()
                .Where(x => x.Request == group.Group).Select(x => x.CandidatePlan).SingleAsync());
            Assert.Equal("service", Assert.Single(acquisitions.Resources, item => item.Mode == ResourceAcquisitionMode.Reference).Resource.Value);
            Assert.Empty(await verify.ResourceManagement.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.DeploymentPlanCommits.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.DeploymentGenerations.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.ActionIntents.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.GenerationStageCheckpoints.AsNoTracking().ToArrayAsync());
            // Exercise the same frozen Reference-only inventory through the real
            // catalog and public runner with a controlled Workload effect boundary.
            var effects = new List<string>();
            var dispatch = new AdoptionDispatchGate();
            var providerInputs = new ProviderInputSnapshotProbe();
            var admissionPause = verifyAdmission ? new AdmissionSnapshotPause() : null;
            var traversal = new AdoptionAdmissionTraversalCounter();
            Microsoft.AspNetCore.Builder.WebApplication CreateExecutable(bool withReference = true, IInterceptor? barrier = null) =>
                OperatorHostApplication.BuildComposed(["--Haby:PostgreSql:ConnectionString=" + connection,
                    "--Haby:Port=0", "--Haby:Tls:Enabled=false"], (registrations, _) =>
                {
                    if (withReference)
                    {
                        ReferenceAdapter.Register(registrations);
                        var evidence = registrations.Last(x => x.ServiceType == typeof(IExternalOperationOutputContract));
                        registrations.Remove(evidence);
                        registrations.AddSingleton<IExternalOperationOutputContract>(sp => new SnapshotReferenceEvidence(
                            (IResourceReferenceSharingContract)ActivatorUtilities.CreateInstance(sp, evidence.ImplementationType!), providerInputs));
                    }
                    registrations.AddDbContextFactory<ManifestCatalogDbContext>(options =>
                    {
                        if (admissionPause is not null) options.AddInterceptors(admissionPause);
                        else options.AddInterceptors(traversal);
                        if (barrier is not null) options.AddInterceptors(barrier);
                    });
                    registrations.RemoveAll<IInternalActionHandler>();
                    registrations.AddSingleton<IInternalActionHandler>(fixture);
                    foreach (var role in verifyAdmission ? new[] { "service", "service-account", "ingress" } : ["service", "service-account"])
                        registrations.AddSingleton<IInternalActionHandler>(new AdoptionJournalEffect(role, effects, dispatch));
                    registrations.AddSingleton<IInternalActionHandler>(new AdoptionJournalTarget(effects, providerInputs));
                });
            adoptionStep = DeploymentStep.ExecutableHost;
            var race = !verifyAdmission && !staleConfirmation && !concurrentTerminal ? new ReferenceMarkerRace() : null;
            await using var executable = CreateExecutable(barrier: race);
            await using var restarted = CreateExecutable();
            await using var contender = CreateExecutable(barrier: race is null ? null : new ReferenceMarkerRace.Contender(race));
            await using var recovery = staleConfirmation ? CreateExecutable() : null;
            await using var unsupported = CreateExecutable(withReference: false);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(executable);
            using var executableChannel = GrpcChannel.ForAddress(executable.Urls.Single());
            GrpcChannel? resumedChannel = null;
            GrpcChannel? recoveryChannel = null;
            try
            {
                adoptionStep = DeploymentStep.ExecutablePlan;
                await CheckReferencePreviewAsync(OperatorTestCredentials.Client(executableChannel), envelope!, provider, effects, async () =>
                {
                    await executable.StopAsync();
                    await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
                    resumedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
                    return OperatorTestCredentials.Client(resumedChannel);
                }, fixture, contender, executableChannel, dispatch, unsupported, providerInputs, admissionPause, executable.Services, traversal,
                    recovery is null ? null : async () =>
                    {
                        await restarted.StopAsync();
                        await OperatorTestCredentials.StartWithIssuedOperatorAsync(recovery);
                        recoveryChannel = GrpcChannel.ForAddress(recovery.Urls.Single());
                        return OperatorTestCredentials.Client(recoveryChannel);
                    }, concurrentTerminal, race);
            }
            finally { resumedChannel?.Dispose(); recoveryChannel?.Dispose(); }
            if (!verifyAdmission) traversal.RequireOneTargetTraversal();
            if (!verifyAdmission && !staleConfirmation && !concurrentTerminal)
            {
                await restarted.StopAsync();
                await contender.StopAsync();
                await unsupported.StopAsync();
                await host.StopAsync();
                adoptionStep = DeploymentStep.Cutover;
                await VerifyLegacyWorkloadCutoverAsync(contexts, Guid.Parse(key.PlanId));
            }
            throw new AdoptionPreviewFinished();
        });
    }

    private static async Task WithMixedDatabasePairAsync(string connection,
        Func<string, string, string, NpgsqlConnection, Task> test)
    {
        var suffix = Guid.NewGuid().ToString("N")[..16];
        var database = "adoption_db_" + suffix;
        var login = "adoption_login_" + suffix;
        const string material = "synthetic-adoption-import";
        await using var control = new NpgsqlConnection(connection);
        await control.OpenAsync();
        await ExecuteMixedFixtureSqlAsync(control, $"CREATE ROLE {login} LOGIN PASSWORD '{material}'");
        try
        {
            await ExecuteMixedFixtureSqlAsync(control, $"CREATE DATABASE {database} OWNER {login}");
            var target = new NpgsqlConnectionStringBuilder(connection) { Database = database, Pooling = false };
            await using (var observed = new NpgsqlConnection(target.ConnectionString))
            {
                await observed.OpenAsync();
                await ExecuteMixedFixtureSqlAsync(observed, $"""
                    ALTER SCHEMA public OWNER TO pg_database_owner;
                    REVOKE ALL PRIVILEGES ON SCHEMA public FROM PUBLIC;
                    REVOKE ALL PRIVILEGES ON DATABASE "{database}" FROM PUBLIC;
                    ALTER ROLE "{login}" IN DATABASE "{database}" SET search_path TO public;
                    ALTER DEFAULT PRIVILEGES FOR ROLE "{login}" REVOKE EXECUTE ON ROUTINES FROM PUBLIC;
                    ALTER DEFAULT PRIVILEGES FOR ROLE "{login}" REVOKE USAGE ON TYPES FROM PUBLIC;
                    """);
            }
            await test(database, login, material, control);
        }
        finally
        {
            await ExecuteMixedFixtureSqlAsync(control, $"DROP DATABASE IF EXISTS {database}");
            await ExecuteMixedFixtureSqlAsync(control, $"DROP ROLE {login}");
        }
    }

    private static async Task ExecuteMixedFixtureSqlAsync(NpgsqlConnection target, string sql)
    {
        await using var command = new NpgsqlCommand(sql, target);
        await command.ExecuteNonQueryAsync();
    }

    private static async Task CheckMixedPreviewAsync(ManifestOperator.ManifestOperatorClient client, JsonNode envelope,
        string connection, string database, string login, string material)
    {
        var plan = await PrepareMixedAdoptionPlanAsync(client, envelope, connection, database, login, material);
        Assert.Equal(CommitStatus.PlanInputUnavailable, (await client.CommitPlanAsync(plan)).Status);
    }

    private static async Task<PlanRequest> PrepareMixedAdoptionPlanAsync(ManifestOperator.ManifestOperatorClient client,
        JsonNode envelope, string connection, string database, string login, string material, int workloadCount = 1)
    {
        envelope["applicationVersion"] = "adoption-mixed";
        envelope["manifest"]!["spec"]!["resources"] = JsonNode.Parse("""
            {"db":{"type":"postgresql.database/v1alpha1","providerRef":"postgresql.primary","properties":{"name":"adoption_fixture"},"lifecycle":{"deletionPolicy":"retain"}},
             "app-login":{"type":"postgresql.application-login/v1alpha1","providerRef":"postgresql.primary","properties":{"databaseRef":"db","schema":"public","privilegePolicy":"database-owner/v1"},"lifecycle":{"deletionPolicy":"retain"}},
             "service":{"type":"sample.reference/v1","providerRef":"sample.primary","properties":{}}}
            """u8);
        envelope["manifest"]!["spec"]!["resources"]!["db"]!["properties"]!["name"] = database;
        var control = new NpgsqlConnectionStringBuilder(connection);
        await Secret("administrator", "ProviderAdministrator", control.Password!);
        await Secret("shared", "SharedApplicationCredential", "fixture-shared-reference");
        var pg = JsonNode.Parse("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"postgresql","environment":"initial"},"spec":{
              "revision":1,"providerKind":"postgresql/v1","configurationContract":"haby.postgresql.connection/v1","implementationId":"haby.postgresql.database-checkpoint/v1",
              "properties":{"host":"127.0.0.1","port":5432,"maintenanceDatabase":"postgres","administratorUserName":"postgres","transportMode":"disable"},
              "secretRefs":{"administrator-password":{"secretName":"administrator","version":1}}}}
            """u8)!;
        pg["spec"]!["properties"]!["port"] = control.Port;
        pg["spec"]!["implementationId"] = PostgreSqlDatabaseCheckpointCapability.ImplementationId;
        await Provider(pg, "postgresql");
        var sample = JsonNode.Parse("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"sample","environment":"initial"},"spec":{
              "revision":1,"providerKind":"sample.service/v1","configurationContract":"sample.service.configuration/v1","implementationId":"sample.service.impl/v1",
              "properties":{"Endpoint":"https://service.example.invalid/"},"secretRefs":{"system":{"secretName":"shared","version":1},"application":{"secretName":"shared","version":1}}}}
            """u8)!;
        await Provider(sample, "sample");
        sample["metadata"]!["name"] = "monitor";
        await Provider(sample, "monitor");
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var revision = imported.Created.Revision.Reference;
        var request = new CreatePlanRequest
        {
            EnvironmentId = "initial",
            Precondition = PlanningPrecondition.ExpectedAbsence,
            Reference = revision,
            Acquisitions = new() { Workloads = new() { Mode = Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate } }
        };
        var group = new PlanAcquisitionGroup
        {
            Input = new()
            {
                Format = PostgreSqlExistingPairPreparer.NamesFormat,
                Json = PostgreSqlExistingPairPreparer.Encode(new(database, login, "public")).Json
            },
            Credential = new() { Slot = "application-password", InputName = "adoption-credential" }
        };
        group.Resources.AddRange(["db", "app-login"]);
        request.Acquisitions.AdoptGroups.Add(group);
        request.Acquisitions.ProtectedInputs.Add(new PlanProtectedInput { Name = "adoption-credential", Material = ByteString.CopyFromUtf8(material) });
        request.Acquisitions.References.Add(new PlanReference { Resource = "service",
            Input = new() { Format = "sample.reference-input/v1", Json = """{"Identity":"sample-service"}""" } });
        var mismatched = request.Clone();
        mismatched.Acquisitions.AdoptGroups[0].Resources.Add("service");
        Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(mismatched)).Status);
        var result = await client.CreatePlanAsync(request);
        request.Acquisitions.ProtectedInputs.Clear();
        Assert.Equal(PlanningStatus.Planned, result.Status);
        Assert.True(result.Plan.RequiresSeparateWorkloadAdvance);
        Assert.Equal(revision, result.Plan.Reference);
        Assert.Equal(workloadCount, result.Plan.WorkloadAdoption.Count);
        Assert.Equal(new[] { "app-login", "db", "service" }, result.Plan.Operations.Select(operation => operation.ResourceId).Order(StringComparer.Ordinal));
        var planKey = new PlanRequest { PlanId = result.Plan.PlanId };
        Assert.Equal(result.Plan, (await client.GetPlanAsync(planKey)).Plan);
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(planKey)).Status);
        Assert.DoesNotContain(material, result.Plan.ToString(), StringComparison.Ordinal);
        return planKey;

        async Task Secret(string name, string purpose, string value) =>
            Assert.Equal(SecretStatus.Created, (await client.CreateSecretAsync(new() { Environment = "initial", Name = name, Purpose = purpose,
                RequestId = Guid.NewGuid().ToString(), Material = ByteString.CopyFromUtf8(value) })).Status);

        async Task Provider(JsonNode declaration, string name)
        {
            Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(declaration.ToJsonString()) })).Status);
            Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
            { Environment = "initial", Alias = name + ".primary", ExpectedAbsent = true, Target = new() { Name = name, Revision = 1 } })).Status);
        }
    }

    private async Task VerifyLegacyWorkloadCutoverAsync(IDbContextFactory<ManifestCatalogDbContext> contexts, Guid plan)
    {
        await using var source = await contexts.CreateDbContextAsync();
        await using var catalog = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>()
            .UseNpgsql(await NewDatabaseAsync()).Options);
        const string predecessor = "20261214064833_RetireStandalonePlanningLinks";
        const string cutover = "20261214122000_RequireDirectWorkloadAcquisition";
        var migrations = catalog.Database.GetMigrations().ToArray();
        var cutoverIndex = Array.IndexOf(migrations, cutover);
        Assert.True(cutoverIndex > 0);
        var beforeCutover = migrations[..cutoverIndex];
        Assert.Equal(predecessor, beforeCutover[^1]);
        var migrator = catalog.GetService<IMigrator>();
        await HistoricalCatalog.SeedAsync(source, catalog, predecessor);
        var original = await source.Database.SqlQuery<string>($"""
            SELECT to_jsonb(p)::text AS "Value" FROM deployment_plans p WHERE id = {plan}
            """).SingleAsync();
        Assert.Equal(1, await catalog.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO deployment_plans SELECT * FROM jsonb_populate_record(NULL::deployment_plans, {original}::jsonb)
            """));
        Assert.Equal(beforeCutover, await catalog.Database.GetAppliedMigrationsAsync());
        var current = await catalog.DurablePlans.AsNoTracking().Where(row => row.Id == plan).Select(row => row.GraphJson).SingleAsync();
        var graph = JsonNode.Parse(current)!.AsObject();
        var acquisitions = JsonNode.Parse(graph["Acquisitions"]!.GetValue<string>())!.AsObject();
        acquisitions["WorkloadAdoption"]!.AsObject()["Source"] = 1;
        graph["Acquisitions"] = acquisitions.ToJsonString();
        var retired = graph.ToJsonString();
        await migrator.MigrateAsync(cutover);
        Assert.Equal(migrations[..(cutoverIndex + 1)], await catalog.Database.GetAppliedMigrationsAsync());
        Assert.Equal(current, await catalog.DurablePlans.AsNoTracking().Where(row => row.Id == plan).Select(row => row.GraphJson).SingleAsync());

        // Recreate the historical row only in this test-owned catalog. Leave
        // the immutable records and triggers enabled throughout the exercise.
        await migrator.MigrateAsync(predecessor);
        Assert.Equal(beforeCutover, await catalog.Database.GetAppliedMigrationsAsync());
        var old = Guid.NewGuid();
        await catalog.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO deployment_plans
            SELECT (jsonb_populate_record(NULL::deployment_plans,
                to_jsonb(p) || jsonb_build_object('id', {old}, 'graph_json', {retired}::text))).*
            FROM deployment_plans p WHERE p.id = {plan}
            """);
        var refusal = await Assert.ThrowsAsync<PostgresException>(() => migrator.MigrateAsync(cutover));
        Assert.Equal(PostgresErrorCodes.RaiseException, refusal.SqlState);
        Assert.Equal("Retired Workload adoption proof requires an explicitly initialized fresh catalog; external resources remain unchanged.", refusal.MessageText);
        Assert.Equal(beforeCutover, await catalog.Database.GetAppliedMigrationsAsync());
        Assert.Equal(current, await catalog.DurablePlans.AsNoTracking().Where(row => row.Id == plan).Select(row => row.GraphJson).SingleAsync());
        Assert.Equal(retired, await catalog.DurablePlans.AsNoTracking().Where(row => row.Id == old).Select(row => row.GraphJson).SingleAsync());
    }

    private async Task CheckReferencePreviewAsync(ManifestOperator.ManifestOperatorClient client, JsonNode envelope, Guid provider, List<string>? effects = null, Func<Task<ManifestOperator.ManifestOperatorClient>>? restart = null,
        AdoptionPreviewReader? executableFixture = null, Microsoft.AspNetCore.Builder.WebApplication? contender = null,
        GrpcChannel? originChannel = null, AdoptionDispatchGate? dispatch = null,
        Microsoft.AspNetCore.Builder.WebApplication? unsupported = null, ProviderInputSnapshotProbe? providerInputs = null, AdmissionSnapshotPause? admissionPause = null, IServiceProvider? origin = null, AdoptionAdmissionTraversalCounter? traversal = null,
        Func<Task<ManifestOperator.ManifestOperatorClient>>? restartAfterStaleResponse = null, bool concurrentTerminal = false,
        ReferenceMarkerRace? race = null)
    {
        envelope["applicationVersion"] = effects is null ? "adoption-reference-only" : "adoption-reference-executable";
        envelope["manifest"]!["spec"]!["resources"] = JsonNode.Parse("""
            {"service":{"type":"sample.reference/v1","providerRef":"sample.primary","properties":{}},
             "monitor":{"type":"sample.reference/v1","providerRef":"monitor.primary","properties":{}}}
            """u8);
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var request = new CreatePlanRequest
        {
            EnvironmentId = "initial",
            Precondition = PlanningPrecondition.ExpectedAbsence,
            Reference = imported.Created.Revision.Reference,
            Acquisitions = new()
        };
        request.Acquisitions.References.AddRange([
            new() { Resource = "service", Input = new() { Format = "sample.reference-input/v1", Json = """{"Identity":"sample-service"}""" } },
            new() { Resource = "monitor", Input = new() { Format = "sample.reference-input/v1", Json = """{"Identity":"sample-service"}""" } }]);
        Assert.Equal(effects is null ? PlanningStatus.ReferenceNotSupported : PlanningStatus.PlanInputUnavailable,
            (await client.CreatePlanAsync(request)).Status);
        request.Acquisitions.Workloads = new() { Mode = Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate };
        var unregistered = request.Clone();
        unregistered.Acquisitions.References[0].Input.Format = "sample.unregistered/v1";
        Assert.NotEqual(PlanningStatus.Planned, (await client.CreatePlanAsync(unregistered)).Status);
        var result = await client.CreatePlanAsync(request);
        Assert.Equal(PlanningStatus.Planned, result.Status);
        Assert.Equal(request.Reference, result.Plan.Reference);
        Assert.Single(result.Plan.WorkloadAdoption);
        Assert.Equal(effects is not null, result.Plan.RequiresSeparateWorkloadAdvance);
        Assert.Equal(new[] { "monitor", "service" }, result.Plan.Operations.Select(operation => operation.ResourceId).Order(StringComparer.Ordinal));
        var repeated = await client.CreatePlanAsync(request);
        Assert.Equal(PlanningStatus.Planned, repeated.Status);
        Assert.Equal(result.Plan.Fingerprint, repeated.Plan.Fingerprint);
        Assert.Equal(result.Plan.WorkloadAdoption, repeated.Plan.WorkloadAdoption);
        var key = new PlanRequest { PlanId = result.Plan.PlanId };
        Assert.Equal(result.Plan, (await client.GetPlanAsync(key)).Plan);
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(key)).Status);
        PlanRequest? competingCommit = null;
        if (effects is not null)
        {
            var alternative = envelope.DeepClone();
            alternative["applicationVersion"] = "adoption-reference-competing";
            var alternativeImport = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(alternative.ToJsonString()) });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, alternativeImport.OutcomeCase);
            var alternativeRequest = request.Clone();
            alternativeRequest.Reference = alternativeImport.Created.Revision.Reference;
            var alternativePlan = await client.CreatePlanAsync(alternativeRequest);
            Assert.Equal(PlanningStatus.Planned, alternativePlan.Status);
            competingCommit = new() { PlanId = alternativePlan.Plan.PlanId };
        }
        if (executableFixture is not null) executableFixture.RejectObservation = true;
        CommitReply committed;
        try { committed = await client.CommitPlanAsync(key); }
        finally { if (executableFixture is not null) executableFixture.RejectObservation = false; }
        if (effects is null)
        {
            Assert.Equal(CommitStatus.PlanInputUnavailable, committed.Status);
            return;
        }

        Assert.Equal(CommitStatus.Committed, committed.Status);
        Assert.Empty(effects);
        var generation = new GenerationRequest { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation };
        Assert.Equal("execution-not-admitted", (await client.SubmitGenerationAsync(generation)).Reason);
        Assert.Empty(effects);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(unsupported!);
        using (var unsupportedChannel = GrpcChannel.ForAddress(unsupported!.Urls.Single()))
        {
            var unsupportedClient = OperatorTestCredentials.Client(unsupportedChannel);
            var refusal = await unsupportedClient.ExecuteGenerationAsync(generation);
            Assert.Equal(GenerationExecutionStatus.NotFound, refusal.Status);
            Assert.False(refusal.HasExecutionId);
        }
        Assert.Null(await unsupported.Services.GetRequiredService<IDeploymentExecutionAdmission>().FindAsync(
            ApplicationDeploymentId.Parse(generation.DeploymentId), DeploymentGeneration.Create(generation.Generation), default));
        adoptionStep = DeploymentStep.Contender;
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(contender!);
        using var contenderChannel = GrpcChannel.ForAddress(contender!.Urls.Single());
        var competingClient = OperatorTestCredentials.Client(contenderChannel);
        var firstGrant = await client.CreateOperatorAccessAsync(new() { DisplayName = "execution contender one" });
        var secondGrant = await client.CreateOperatorAccessAsync(new() { DisplayName = "execution contender two" });
        var first = OperatorTestCredentials.Client(originChannel!, firstGrant.Credential);
        var second = OperatorTestCredentials.Client(contenderChannel, secondGrant.Credential);
        adoptionStep = DeploymentStep.ExecuteRace;
        GenerationExecutionReply[] admitted;
        if (race is not null) race.Armed = true;
        try
        {
            admitted = await Task.WhenAll(first.ExecuteGenerationAsync(generation).ResponseAsync,
                second.ExecuteGenerationAsync(generation).ResponseAsync);
        }
        finally { race?.Release(); }
        adoptionStep = DeploymentStep.AdmissionProof;
        var original = Assert.Single(admitted, reply => reply.Status != GenerationExecutionStatus.AlreadyAdmitted);
        var duplicate = Assert.Single(admitted, reply => reply.Status == GenerationExecutionStatus.AlreadyAdmitted);
        Assert.True(Guid.TryParse(original.ExecutionId, out var executionId));
        Assert.Equal(original.ExecutionId, duplicate.ExecutionId);
        if (race is not null)
        {
            Assert.True(race.Conflicted);
            Assert.Equal(GenerationExecutionStatus.DispatchUncertain, original.Status);
        }
        if (original.Status == GenerationExecutionStatus.DispatchUncertain)
        {
            await CheckConcurrentPreMarkerReplacementAsync(contender.Services, generation, executionId, original, duplicate);
            Assert.Empty(effects);
        }
        else
            Assert.True(original.Status is GenerationExecutionStatus.ResourcesReady or GenerationExecutionStatus.InputUnavailable);
        adoptionStep = DeploymentStep.Checkpoint;
        var checkpoint = await client.ExecuteGenerationAsync(generation);
        Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, checkpoint.Status);
        Assert.Equal(original.ExecutionId, checkpoint.ExecutionId);
        Assert.NotNull(checkpoint.Progress.ResourcesReady);
        Assert.False(checkpoint.Progress.HasAppliedGeneration);
        var executionStore = contender.Services.GetRequiredService<IDeploymentExecutionAdmission>();
        var deploymentId = ApplicationDeploymentId.Parse(generation.DeploymentId);
        var generationId = DeploymentGeneration.Create(generation.Generation);
        var held = await executionStore.FindAsync(deploymentId, generationId, default);
        Assert.Equal(new DeploymentExecutionContinuation(Guid.Parse(checkpoint.ExecutionId), true), held);
        if (admissionPause is not null)
        {
            adoptionStep = DeploymentStep.ExternalAdmission;
            await CheckExternalAdmissionAsync(origin!, contender.Services, admissionPause, dispatch!, effects, deploymentId, generationId, held!.Id);
            return;
        }
        adoptionStep = DeploymentStep.Receipt;
        await CheckReceiptGraphHintAsync(contender.Services, deploymentId, generationId, traversal);
        var conflicting = await competingClient.ExecuteGenerationAsync(new()
        { DeploymentId = generation.DeploymentId, Generation = generation.Generation + 1 });
        Assert.Equal(GenerationExecutionStatus.ExecutionInProgress, conflicting.Status);
        Assert.Equal(CommitStatus.Committed, (await competingClient.CommitPlanAsync(
            key)).Status);
        Assert.Equal(CommitStatus.PlanStale, (await competingClient.CommitPlanAsync(competingCommit!)).Status);
        foreach (var node in checkpoint.Progress.Nodes)
        {
            var operation = await client.GetOperationAsync(new() { DeploymentId = generation.DeploymentId,
                Generation = generation.Generation, OperationId = node.Operation.Key.OperationId });
            Assert.Single(operation.Attempts, attempt => attempt.HasDispatchedAtUtc);
        }
        Assert.Empty(effects);
        var peerEnvelope = envelope.DeepClone();
        peerEnvelope["manifest"]!["metadata"]!["id"] = "independent-" + Guid.NewGuid().ToString("N")[..12];
        peerEnvelope["manifest"]!["spec"]!.AsObject().Remove("resources");
        var peerImport = await competingClient.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(peerEnvelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, peerImport.OutcomeCase);
        var peerPlan = await competingClient.CreatePlanAsync(new()
        {
            EnvironmentId = "initial", Precondition = PlanningPrecondition.ExpectedAbsence,
            Reference = peerImport.Created.Revision.Reference
        });
        Assert.Equal(PlanningStatus.Planned, peerPlan.Status);
        Assert.NotEmpty(peerPlan.Plan.WorkloadAdoption);
        var peerCommit = await competingClient.CommitPlanAsync(new() { PlanId = peerPlan.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, peerCommit.Status);
        var peer = new GenerationRequest { DeploymentId = peerCommit.Commit.DeploymentId, Generation = peerCommit.Commit.Generation };
        var peerClaim = await executionStore.AdmitAsync(ApplicationDeploymentId.Parse(peer.DeploymentId),
            DeploymentGeneration.Create(peer.Generation), "peer-execution-fixture", default);
        Assert.Equal(DeploymentExecutionAdmissionStatus.Admitted, peerClaim.Status);
        Assert.Equal("resources-not-ready", (await competingClient.SubmitGenerationAsync(peer)).Reason);
        Assert.Empty(effects);
        var peerExecution = await competingClient.ExecuteGenerationAsync(peer);
        Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, peerExecution.Status);
        Assert.NotNull(peerExecution.Progress.ResourcesReady);
        Assert.Equal(peerClaim.ExecutionId, Guid.Parse(peerExecution.ExecutionId));
        Assert.NotEqual(checkpoint.ExecutionId, peerExecution.ExecutionId);
        Assert.Equal(held, await executionStore.FindAsync(deploymentId, generationId, default));
        Assert.Equal("adoption-manager-handoff-required", (await client.SubmitGenerationAsync(generation)).Reason);
        Assert.Empty(effects);

        generation.AdoptionManagerHandoff = true;
        var initiating = admitted[0] == original ? first : second;
        var initiatingGrant = admitted[0] == original ? firstGrant : secondGrant;
        adoptionStep = DeploymentStep.Submission;
        using var active = initiating.SubmitGenerationAsync(generation);
        try
        {
            await dispatch!.Entered.Task.WaitAsync(TimeSpan.FromSeconds(25));
            var otherHostAdmin = admitted[0] == original ? competingClient : client;
            var inProgress = await otherHostAdmin.SubmitGenerationAsync(generation);
            Assert.Equal("dispatch-pending", inProgress.Reason);
            Assert.Equal(new[] { "execute:service" }, effects);
            await otherHostAdmin.RevokeOperatorAccessAsync(new() { GrantId = initiatingGrant.Grant.GrantId });
            await OperatorHostIntegrationTests.AuthDenied(async () => await initiating.SubmitGenerationAsync(generation));
        }
        finally { dispatch!.Resume.TrySetResult(); }
        var partial = await active.ResponseAsync;
        Assert.Equal("stopped", partial.Outcome);
        Assert.Equal("fixture-lost-response", partial.Reason);
        Assert.Equal(new[] { "execute:service" }, effects);
        using (var scope = new DeploymentExecutionScope(deploymentId, generationId, held!.Id))
            await CheckProviderInputSnapshotAsync(contender.Services, Guid.Parse(peer.DeploymentId), provider, providerInputs!);
        adoptionStep = DeploymentStep.Restart;
        client = await restart!();
        await CheckDirectAdoptionReceiptRefusalsAsync(client, contender.Services, generation, deploymentId, generationId, traversal!, effects);
        var deploymentChecks = 0;
        providerInputs!.CheckTarget = async key =>
        {
            var scope = Assert.IsType<DeploymentExecutionScope>(DeploymentExecutionScope.Current);
            Assert.Equal(held.Id, scope.Id);
            Assert.Equal(held, await executionStore.FindAsync(deploymentId, generationId, default));
            Assert.Equal(deploymentId, key.DeploymentId);
            Assert.Equal(generationId, key.Generation);
            deploymentChecks++;
        };
        var confirmationViews = new List<(bool After, bool TargetOutput)>();
        var resourceCatalog = contender.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var reservations = contender.Services.GetRequiredService<IProviderResourceReservations>();
        ProviderResourceReservation[] afterCutoff = [];
        providerInputs.AfterTargetResponse = async action =>
        {
            if (concurrentTerminal)
            {
                await ConfirmByIndependentObservationAndRevokeAsync(contender.Services, resourceCatalog, action);
                return;
            }
            await using var read = await resourceCatalog.CreateDbContextAsync();
            var id = Guid.Parse(action.DeploymentId.ToString());
            var source = await read.DeploymentGenerations.AsNoTracking().SingleAsync(value => value.DeploymentId == id &&
                value.Generation == action.Generation.Value);
            var input = source.Inputs();
            var before = SnapshotReservations(input, "before-cutoff");
            var after = SnapshotReservations(input, "after-cutoff");
            foreach (var reservation in before.Values) Assert.True(await reservations.TryReserveAsync(reservation, default));
            if (restartAfterStaleResponse is not null)
            {
                await RetireDispatchedTestAttemptAsync(resourceCatalog, action);
                return;
            }
            afterCutoff = after.Values.ToArray();
            providerInputs.ConfirmationView = (node, outputs, values) =>
            {
                Assert.Contains(before[node.ResourceId], values);
                confirmationViews.Add((values.Contains(after[node.ResourceId]), outputs.Any(value => value.Producer == action.OperationId)));
                if (confirmationViews.Count != 1) return;
                Task.Run(() => RequireReservationLocksAsync(resourceCatalog, after.Values, default)).GetAwaiter().GetResult();
            };
        };

        var resumed = await client.SubmitGenerationAsync(generation);
        Assert.Equal(1, deploymentChecks);
        providerInputs.CheckTarget = null;
        providerInputs.AfterTargetResponse = null;
        providerInputs.ConfirmationView = null;
        if (concurrentTerminal)
        {
            Assert.Equal("submitted", resumed.Outcome);
            Assert.Single(effects, effect => effect == "execute:target");
            Assert.Single(effects, effect => effect == "observe:target");
            await using var read = await resourceCatalog.CreateDbContextAsync();
            var id = Guid.Parse(deploymentId.ToString());
            var target = await read.ActionIntents.AsNoTracking().SingleAsync(value => value.DeploymentId == id &&
                value.Generation == generationId.Value && value.ActionContract == "fixture.adopt-target/v1");
            var attempt = await read.DurableOperationAttempts.AsNoTracking().SingleAsync(value => value.DeploymentId == id &&
                value.Generation == generationId.Value && value.OperationId == target.OperationId);
            Assert.Equal(nameof(DurableAttemptOutcome.Uncertain), attempt.Outcome);
            var receipt = await read.OperationOutputs.AsNoTracking().SingleAsync(value => value.DeploymentId == id &&
                value.Generation == generationId.Value && value.OperationId == target.OperationId);
            Assert.Equal("observed:" + target.Payload, receipt.Payload);
            // An observation can be sampled, but the revoked Reference must prevent Ready.
            var refusedWait = await client.WaitGenerationAsync(new()
            {
                DeploymentId = generation.DeploymentId, Generation = generation.Generation, RequestId = "revoked-before-adoption-wait",
                Settings = new() { MaximumRounds = 1 }
            });
            Assert.False(refusedWait.CurrentReady);
            Assert.False(refusedWait.CurrentApplied);
            Assert.False(await read.GenerationStageCheckpoints.AsNoTracking().AnyAsync(row => row.DeploymentId == id &&
                row.Generation == generationId.Value && row.Stage == "RolloutReady"));
            Assert.Null(await read.ApplicationDeployments.AsNoTracking().Where(row => row.Id == id)
                .Select(row => row.AppliedGeneration).SingleAsync());
            return;
        }
        if (restartAfterStaleResponse is not null)
        {
            Assert.Empty(confirmationViews);
            Assert.Equal("stopped", resumed.Outcome);
            Assert.Equal("Deployment", resumed.Stage);
            Assert.Equal("input-unavailable", resumed.Reason);
            Assert.Single(effects, effect => effect == "execute:target");
            Assert.DoesNotContain("observe:target", effects);
            await using (var read = await resourceCatalog.CreateDbContextAsync())
            {
                var id = Guid.Parse(deploymentId.ToString());
                var target = await read.ActionIntents.AsNoTracking().SingleAsync(value => value.DeploymentId == id &&
                    value.Generation == generationId.Value && value.ActionContract == "fixture.adopt-target/v1");
                var attempts = await read.DurableOperationAttempts.AsNoTracking().Where(value => value.DeploymentId == id &&
                    value.Generation == generationId.Value && value.OperationId == target.OperationId).ToArrayAsync();
                Assert.Equal(nameof(DurableAttemptOutcome.Uncertain), Assert.Single(attempts).Outcome);
                Assert.False(await read.OperationOutputs.AnyAsync(value => value.DeploymentId == id &&
                    value.Generation == generationId.Value && value.OperationId == target.OperationId));
                Assert.Equal(held, await executionStore.FindAsync(deploymentId, generationId, default));
            }
            client = await restartAfterStaleResponse();
            resumed = await client.SubmitGenerationAsync(generation);
            Assert.Single(effects, effect => effect == "execute:target");
            Assert.Single(effects, effect => effect == "observe:target");
        }
        else
        {
            Assert.NotEmpty(confirmationViews);
            Assert.Equal(2, afterCutoff.Length);
            foreach (var reservation in afterCutoff) Assert.True(await reservations.TryReserveAsync(reservation, default));
            Assert.All(confirmationViews, view => Assert.False(view.TargetOutput));
            Assert.All(confirmationViews, view => Assert.False(view.After)); // One coherent pre-persistence check.
            Assert.Equal(new[] { "execute:service", "observe:service", "execute:service-account", "execute:target" }, effects);
        }
        Assert.True(resumed.Outcome == "submitted", "Submission outcome: " + resumed.Outcome + "/" + resumed.Reason + "/" + resumed.Stage);
        Assert.False(resumed.Progress.HasAppliedGeneration);
        Assert.Equal(held! with { Active = false }, await executionStore.FindAsync(deploymentId, generationId, default));
        Assert.Equal(CommitStatus.PlanStale, (await competingClient.CommitPlanAsync(competingCommit!)).Status);
        Assert.Equal("submitted", (await client.SubmitGenerationAsync(generation)).Outcome);
        Assert.Equal(restartAfterStaleResponse is null ? 4 : 5, effects.Count);
        await CheckMissingOrMismatchedAdoptionReceiptAsync(contender.Services, deploymentId, generationId);

        adoptionStep = DeploymentStep.Completion;
        var ready = await client.WaitGenerationAsync(new()
        {
            DeploymentId = generation.DeploymentId, Generation = generation.Generation, RequestId = "adoption-ready",
            Settings = new() { MaximumRounds = 1 }
        });
        Assert.True(ready.CurrentReady && ready.CurrentApplied && ready.RetirementCompleted,
            "Adoption completion: " + ready.Outcome + "/" + ready.CompletionReason);

        if (restartAfterStaleResponse is not null) return;
        adoptionStep = DeploymentStep.Successor;
        var successor = envelope.DeepClone();
        successor["applicationVersion"] = "adoption-reference-successor";
        successor["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] =
            "registry.example/app:successor";
        var next = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(successor.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, next.OutcomeCase);
        var successorPlan = await client.CreatePlanAsync(new()
        {
            EnvironmentId = "initial",
            Reference = next.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = generation.Generation
        });
        Assert.Equal(PlanningStatus.Planned, successorPlan.Status);
        var successorKey = new PlanRequest { PlanId = successorPlan.Plan.PlanId };
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(successorKey)).Status);
        Assert.Equal(4, effects.Count);
    }

    private static async Task ConfirmByIndependentObservationAndRevokeAsync(IServiceProvider services,
        IDbContextFactory<ManifestCatalogDbContext> contexts, DurableOperationKey key)
    {
        var observation = await services.GetRequiredService<InternalDurableActions>()
            .ExecuteCoreAsync(key, observationOnly: true, default);
        Assert.Equal(InternalActionOutcome.Confirmed, observation.Outcome);
        await using var catalog = await contexts.CreateDbContextAsync();
        var id = Guid.Parse(key.DeploymentId.ToString());
        var source = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(value => value.DeploymentId == id &&
            value.Generation == key.Generation.Value);
        var reference = DurableOperationGraphCodec.Decode(source.GraphJson).Nodes.First().References;
        var provider = Guid.Parse(reference.ProviderInstance.ToString());
        var binding = await catalog.SharedCredentialBindings.AsNoTracking().SingleAsync(value =>
            value.ProviderInstanceId == provider && value.RevisionNumber == reference.ConfigurationRevision.Value && value.Use == "SystemAccess");
        var scope = new SharedCredentialScope(EnvironmentRecordId.Parse(binding.EnvironmentRecordId.ToString()), reference.ProviderInstance,
            reference.ConfigurationRevision, binding.Slot, SharedCredentialUse.SystemAccess,
            new(SecretId.Parse(binding.SecretId.ToString()), SecretVersionId.Parse(binding.SecretVersionId.ToString())));
        Assert.Equal(SharedCredentialRevocationOutcome.Revoked, await services.GetRequiredService<ISharedCredentialAdministration>()
            .RevokeAsync(scope, "duplicate-terminal-fixture", default));
    }

    private static async Task RetireDispatchedTestAttemptAsync(IDbContextFactory<ManifestCatalogDbContext> contexts, DurableOperationKey key)
    {
        await using var writer = await contexts.CreateDbContextAsync();
        await using var transaction = await writer.Database.BeginTransactionAsync();
        await DurableAggregateCompletion.LockAsync(writer, Guid.Parse(key.DeploymentId.ToString()), default);
        Assert.True(await DurableOperationTransitions.RecoverAsync(writer, key, DateTimeOffset.UtcNow, default));
        await transaction.CommitAsync();
    }

    private static async Task CheckDirectAdoptionReceiptRefusalsAsync(ManifestOperator.ManifestOperatorClient client,
        IServiceProvider services, GenerationRequest request, ApplicationDeploymentId deployment, DeploymentGeneration generation,
        AdoptionAdmissionTraversalCounter traversal, List<string> effects)
    {
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var id = Guid.Parse(deployment.ToString());
        foreach (var missing in new[] { true, false })
        {
            traversal.ArmReceiptRefusal(missing);
            try
            {
                var refused = await client.SubmitGenerationAsync(request);
                Assert.Equal("stopped", refused.Outcome);
                Assert.Equal("Documents", refused.Stage);
                Assert.Equal("input-unavailable", refused.Reason);
                Assert.True(refused.RequiresInspection);
                traversal.RequireReceiptRefusal(missing);
            }
            finally { traversal.DisarmReceiptRefusal(); }

            await using var catalog = await contexts.CreateDbContextAsync();
            Assert.False(await catalog.ActionIntents.AsNoTracking().AnyAsync(value => value.DeploymentId == id &&
                value.Generation == generation.Value && value.ActionContract == "fixture.adopt-target/v1"));
            Assert.DoesNotContain("execute:target", effects);
        }
    }

    private static async Task CheckMissingOrMismatchedAdoptionReceiptAsync(IServiceProvider services,
        ApplicationDeploymentId deployment, DeploymentGeneration generation)
    {
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var actions = services.GetRequiredService<InternalDurableActions>();
        var id = Guid.Parse(deployment.ToString());
        await using var catalog = await contexts.CreateDbContextAsync();
        var intents = catalog.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == id && row.Generation == generation.Value);
        var predecessor = await intents.SingleAsync(row => row.ActionContract == "fixture.adopt-service/v1");
        var source = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == id && row.Generation == generation.Value);
        var preparation = services.GetRequiredService<InternalWorkloadConfiguration>();
        await using (var snapshot = await catalog.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            var submission = await actions.ReadSubmissionAsync(catalog, source, preparation, default);
            Assert.Equal("submitted", submission.Submission);
        }
        foreach (var missing in new[] { false, true })
        {
            var receipt = catalog.OperationOutputs.Where(row => row.DeploymentId == id && row.Generation == generation.Value &&
                row.OperationId == predecessor.OperationId && row.Key == "receipt");
            Task<int> Damage() => missing ? receipt.ExecuteDeleteAsync() :
                receipt.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Payload, "wrong-adoption-receipt"));
            await RequireImmutableAsync(catalog, Damage);
            await using var transaction = await catalog.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            await catalog.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
            Assert.Equal(1, await Damage());
            await catalog.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = origin");
            await Assert.ThrowsAsync<InvalidDataException>(() => actions.ReadSubmissionAsync(catalog, source, preparation, default));
            await transaction.RollbackAsync();
        }
    }

    private static async Task RequireImmutableAsync(ManifestCatalogDbContext catalog, Func<Task<int>> damage)
    {
        Assert.Matches("^haby_plan_[a-f0-9]{32}$", catalog.Database.GetDbConnection().Database);
        await using var probe = await catalog.Database.BeginTransactionAsync();
        Assert.Equal(PostgresErrorCodes.RaiseException, (await Assert.ThrowsAsync<PostgresException>(damage)).SqlState);
        await probe.RollbackAsync();
    }

    private sealed class AdoptionDispatchGate
    {
        internal readonly TaskCompletionSource Entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal readonly TaskCompletionSource Resume = new(TaskCreationOptions.RunContinuationsAsynchronously);
    }

    private static async Task CheckExternalAdmissionAsync(IServiceProvider firstHost, IServiceProvider secondHost,
        AdmissionSnapshotPause pause, AdoptionDispatchGate dispatch, List<string> effects,
        ApplicationDeploymentId deployment, DeploymentGeneration generation, Guid execution)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = limit.Token;
        var contexts = secondHost.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var first = firstHost.GetRequiredService<InternalDurableActions>();
        var second = secondHost.GetRequiredService<InternalDurableActions>();
        var id = Guid.Parse(deployment.ToString());
        var subject = new ProviderInput.Workload(ManifestLocalId.Create("api"), ManifestLocalId.Create("main"));
        DurablePlanCommit accepted;
        SharedCredentialScope grant;
        await using (var arrange = await contexts.CreateDbContextAsync(token))
        {
            var row = await arrange.DeploymentGenerations.AsNoTracking().SingleAsync(
                x => x.DeploymentId == id && x.Generation == generation.Value, token);
            accepted = new(DeploymentPlanId.Parse(row.PlanId.ToString()), deployment,
                generation, row.AcceptedAt, row.ActorId);
            var reference = DurableOperationGraphCodec.Decode(row.GraphJson).Nodes.First().References;
            var provider = Guid.Parse(reference.ProviderInstance.ToString());
            var binding = await arrange.SharedCredentialBindings.AsNoTracking().SingleAsync(x =>
                x.ProviderInstanceId == provider && x.RevisionNumber == reference.ConfigurationRevision.Value && x.Use == "SystemAccess", token);
            grant = new(EnvironmentRecordId.Parse(binding.EnvironmentRecordId.ToString()), reference.ProviderInstance,
                reference.ConfigurationRevision, binding.Slot, SharedCredentialUse.SystemAccess,
                new(SecretId.Parse(binding.SecretId.ToString()), SecretVersionId.Parse(binding.SecretVersionId.ToString())));
        }

        const string firstRequest = "admission-first";
        const string followingRequest = "admission-following";
        var key = new DurableOperationKey(deployment, generation, OperationId.Create("effect-" + firstRequest));
        var following = new DurableOperationKey(deployment, generation, OperationId.Create("effect-" + followingRequest));

        var rolledBack = await SubmitAsync(first, "service", firstRequest, false, rollback: true);
        Assert.Equal(InternalActionOutcome.Refused, rolledBack.Outcome);
        Assert.True(pause.RollbackReached.Task.IsCompletedSuccessfully);
        Assert.Empty(effects);
        await RequireNoAdmissionAsync(key);

        var next = SubmitAsync(second, "ingress", followingRequest, false, beforeSnapshot: true);
        await pause.NextBeforeCapture.Task.WaitAsync(token);
        var primary = SubmitAsync(first, "service", firstRequest, true);
        Task<InternalActionResult>? duplicate = null;
        try
        {
            await pause.Captured.Task.WaitAsync(token);
            duplicate = SubmitAsync(second, "service", firstRequest, false, duplicate: true);
            await pause.DuplicateArrived.Task.WaitAsync(token);
            Assert.Equal(SharedCredentialRevocationOutcome.Revoked, await secondHost.GetRequiredService<ISharedCredentialAdministration>()
                .RevokeAsync(grant, "fixture-revocation-winner", token));
            pause.Release.TrySetResult();
            Assert.Same(dispatch.Entered.Task, await Task.WhenAny(primary, dispatch.Entered.Task).WaitAsync(token));
            // The following action starts its actual snapshot after both the revocation and first marker.
            pause.NextMayCapture.TrySetResult();
            Assert.Contains((await duplicate.WaitAsync(token)).Outcome, new[] { InternalActionOutcome.Refused, InternalActionOutcome.Unavailable });
            Assert.Equal(InternalActionOutcome.Refused, (await next.WaitAsync(token)).Outcome);
            Assert.Equal(new[] { "execute:service" }, effects);
            await using (var verify = await contexts.CreateDbContextAsync(token))
            {
                var row = await DurableOperationTransitions.Operation(verify, key).AsNoTracking().SingleAsync(token);
                Assert.Equal(nameof(DurableOperationState.Dispatching), row.State);
                Assert.NotNull(row.DispatchedAt);
                var attempt = await verify.DurableOperationAttempts.AsNoTracking().SingleAsync(value => value.DeploymentId == id &&
                    value.Generation == generation.Value && value.OperationId == key.OperationId.Value, token);
                Assert.Equal(row.CurrentAttemptId, attempt.AttemptId);
                Assert.Equal(row.DispatchedAt, attempt.DispatchedAt);
                Assert.Equal("admission-operator", attempt.Actor);
                Assert.Null(attempt.Outcome);
            }
            await RequireNoAdmissionAsync(following);
            Assert.Equal(new[] { "execute:service" }, effects);
        }
        finally
        {
            pause.Release.TrySetResult();
            pause.NextMayCapture.TrySetResult();
            dispatch.Resume.TrySetResult();
            await primary;
            await next;
            if (duplicate is not null) await duplicate;
        }

        async Task RequireNoAdmissionAsync(DurableOperationKey operation)
        {
            await using var verify = await contexts.CreateDbContextAsync(token);
            Assert.False(await DurableOperationTransitions.Operation(verify, operation).AsNoTracking().AnyAsync(token));
            Assert.False(await verify.ActionIntents.AsNoTracking().AnyAsync(row => row.DeploymentId == id &&
                row.Generation == generation.Value && row.OperationId == operation.OperationId.Value, token));
            Assert.False(await verify.DurableOperationAttempts.AsNoTracking().AnyAsync(row => row.DeploymentId == id &&
                row.Generation == generation.Value && row.OperationId == operation.OperationId.Value, token));
        }

        async Task<InternalActionResult> SubmitAsync(InternalDurableActions actions, string role, string request, bool waitAtSnapshot,
            bool duplicate = false, bool rollback = false, bool beforeSnapshot = false)
        {
            using var scope = new DeploymentExecutionScope(deployment, generation, execution);
            var (invocation, status) = await actions.CaptureSubmitAsync(accepted, token);
            Assert.Equal(ResourceReuseValidationStatus.Confirmed, status);
            Assert.NotNull(invocation);
            try
            {
                return await pause.RunAsync(waitAtSnapshot, duplicate, rollback, beforeSnapshot, () =>
                    actions.SubmitActionAsync(invocation, subject, "fixture.adopt-" + role + "/v1", request, "admission-operator", token));
            }
            catch (DbUpdateException error) when (duplicate && error.InnerException is PostgresException
                { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_installation_identity" or "PK_durable_create_operations" })
            {
                // The duplicate's snapshot can precede both the installation and the exact operation insert.
                // Public Submit maps the rolled-back write conflict to storage-unavailable.
                return new(InternalActionOutcome.Unavailable, "storage-unavailable");
            }
            catch (InvalidDataException error) when (rollback || beforeSnapshot)
            {
                Assert.Equal(rollback ? "Fixture failure before marker commit." : "Workload Submit dispatch admission refused.", error.Message);
                return new(InternalActionOutcome.Refused, "admission-refused");
            }
        }
    }

    private sealed class AdoptionAdmissionTraversalCounter : DbCommandInterceptor
    {
        private readonly Dictionary<Guid, List<string>> selections = [];
        private readonly HashSet<Guid> marked = [];
        private readonly HashSet<Guid> recursivePredecessorLoads = [];
        private readonly Dictionary<Guid, int> observationHeaders = [];

        internal int ObservationHeaders(Guid transaction)
        {
            lock (selections) return observationHeaders.GetValueOrDefault(transaction);
        }
        private static readonly string[] targetPredecessors = ["service"];

        private bool? requestMissingReceipt;
        private Guid? receiptTransaction;
        private Guid? receiptCommand;
        private bool? replacementHasRows;

        private static string PredecessorOperation(string role) => "effect-adopt-" + Convert.ToHexStringLower(
            System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("v1|api|main|" + role)));

        private static bool IsPredecessorOperation(string value) => targetPredecessors.Any(role => value == PredecessorOperation(role));

        internal void ArmReceiptRefusal(bool missing)
        {
            lock (selections)
            {
                requestMissingReceipt = missing;
                receiptTransaction = null;
                receiptCommand = null;
                replacementHasRows = null;
            }
        }

        internal void DisarmReceiptRefusal()
        {
            lock (selections) requestMissingReceipt = null;
        }

        internal void RequireReceiptRefusal(bool missing)
        {
            lock (selections)
            {
                var transaction = Assert.IsType<Guid>(receiptTransaction);
                Assert.Equal(!missing, replacementHasRows);
                Assert.DoesNotContain(transaction, marked);
                Assert.DoesNotContain(transaction, recursivePredecessorLoads);
            }
        }

        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData data,
            DbDataReader result, CancellationToken token = default)
        {
            lock (selections)
                if (receiptCommand == data.CommandId) replacementHasRows = result.HasRows;
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<int> result, CancellationToken token = default)
        {
            if (command.Transaction?.IsolationLevel == System.Data.IsolationLevel.RepeatableRead &&
                data.Context?.Database.CurrentTransaction?.TransactionId is { } transaction &&
                command.CommandText.StartsWith("UPDATE durable_create_operation_attempts", StringComparison.Ordinal) &&
                command.CommandText.Contains("SET dispatched_at", StringComparison.Ordinal))
            {
                lock (selections) marked.Add(transaction);
            }
            return ValueTask.FromResult(result);
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<DbDataReader> result, CancellationToken token = default)
        {
            if (command.Transaction?.IsolationLevel == System.Data.IsolationLevel.RepeatableRead &&
                data.Context?.Database.CurrentTransaction?.TransactionId is { } observationTransaction &&
                command.CommandText.Contains("FROM resource_import_receipts", StringComparison.Ordinal) &&
                command.CommandText.Contains("JOIN application_deployment_generations", StringComparison.Ordinal))
            {
                lock (selections)
                    observationHeaders[observationTransaction] = observationHeaders.GetValueOrDefault(observationTransaction) + 1;
            }
            if (command.Transaction?.IsolationLevel == System.Data.IsolationLevel.RepeatableRead &&
                data.Context?.Database.CurrentTransaction?.TransactionId is { } proofTransaction &&
                command.CommandText.Contains("FROM durable_action_intents", StringComparison.Ordinal) &&
                command.CommandText.Contains(".operation_id =", StringComparison.Ordinal) &&
                command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).OfType<string>().Any(IsPredecessorOperation))
            {
                lock (selections) recursivePredecessorLoads.Add(proofTransaction);
            }

            if (command.Transaction?.IsolationLevel == System.Data.IsolationLevel.RepeatableRead &&
                data.Context?.Database.CurrentTransaction?.TransactionId is { } transaction &&
                command.CommandText.Contains("FROM durable_action_intents", StringComparison.Ordinal) &&
                command.CommandText.Contains(".action_contract =", StringComparison.Ordinal) &&
                command.CommandText.Contains(".component =", StringComparison.Ordinal) &&
                command.Parameters.Cast<DbParameter>().Select(parameter => parameter.Value).OfType<string>()
                    .SingleOrDefault(value => value.StartsWith("fixture.adopt-", StringComparison.Ordinal)) is { } action)
            {
                lock (selections)
                {
                    if (!selections.TryGetValue(transaction, out var visits)) selections[transaction] = visits = [];
                    visits.Add(action);
                }
            }
            if (command.Transaction?.IsolationLevel == System.Data.IsolationLevel.RepeatableRead &&
                data.Context?.Database.CurrentTransaction?.TransactionId is { } terminalTransaction &&
                command.CommandText.Contains("FROM operation_outputs", StringComparison.Ordinal) &&
                command.Parameters.Cast<DbParameter>().SingleOrDefault(parameter => parameter.Value is string value &&
                    value == PredecessorOperation("service")) is { } predecessor)
            {
                lock (selections)
                {
                    if (requestMissingReceipt is { } missing && receiptTransaction is null &&
                        DeploymentExecutionScope.Current is not null && !recursivePredecessorLoads.Contains(terminalTransaction))
                    {
                        receiptTransaction = terminalTransaction;
                        receiptCommand = data.CommandId;
                        // The actual PostgreSQL SELECT must either return no row or the
                        // other persisted receipt. Nothing is written to the catalog.
                        predecessor.Value = missing ? "effect-missing-terminal-receipt" : "service-reference";
                    }
                }
            }
            return ValueTask.FromResult(result);
        }

        internal void RequireOneTargetTraversal()
        {
            lock (selections)
            {
                var target = Assert.Single(selections.Where(pair => marked.Contains(pair.Key)),
                    pair => pair.Value.Contains("fixture.adopt-service-account/v1", StringComparer.Ordinal));
                Assert.Equal(new[] { "fixture.adopt-service/v1", "fixture.adopt-service-account/v1" }, target.Value);
                Assert.DoesNotContain(target.Key, recursivePredecessorLoads);
            }
        }
    }

    private sealed class AdmissionSnapshotPause : DbCommandInterceptor
    {
        private readonly AsyncLocal<int> route = new();
        private int primaryLocks;
        private int nextLocks;
        internal TaskCompletionSource RollbackReached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Captured { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource NextBeforeCapture { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource NextMayCapture { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource DuplicateArrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        internal async Task<InternalActionResult> RunAsync(bool primary, bool duplicate, bool rollback, bool beforeSnapshot, Func<ValueTask<InternalActionResult>> execute)
        {
            route.Value = beforeSnapshot ? 4 : rollback ? 3 : primary ? 1 : duplicate ? 2 : 0;
            try { return await execute(); }
            finally { route.Value = 0; }
        }

        private static bool IsDeploymentLock(DbCommand command) =>
            command.CommandText.StartsWith("SELECT id FROM application_deployments WHERE id =", StringComparison.Ordinal);

        public override async ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData data,
            InterceptionResult<int> result, CancellationToken token = default)
        {
            if (!IsDeploymentLock(command)) return result;
            if (route.Value == 2) DuplicateArrived.TrySetResult();
            if (route.Value == 4 && Interlocked.Increment(ref nextLocks) == 1)
            {
                NextBeforeCapture.TrySetResult();
                await NextMayCapture.Task.WaitAsync(token);
            }
            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData data,
            int result, CancellationToken token = default)
        {
            if (route.Value == 3 && command.CommandText.StartsWith("UPDATE durable_create_operation_attempts", StringComparison.Ordinal) &&
                command.CommandText.Contains("SET dispatched_at", StringComparison.Ordinal))
            {
                RollbackReached.TrySetResult();
                throw new InvalidDataException("Fixture failure before marker commit.");
            }
            // The Submit admission transaction has acquired its repeatable-read snapshot.
            if (route.Value == 1 && IsDeploymentLock(command) && Interlocked.Increment(ref primaryLocks) == 1)
            {
                Captured.TrySetResult();
                await Release.Task.WaitAsync(token);
            }
            return result;
        }
    }

    private static async Task CheckConcurrentPreMarkerReplacementAsync(IServiceProvider services, GenerationRequest generation, Guid executionId,
        GenerationExecutionReply original, GenerationExecutionReply duplicate)
    {
        Assert.True(original.HasStopOutcome);
        Assert.Equal(OperationStatus.DispatchUncertain, original.StopOutcome);
        Assert.True(original.HasStoppedOperationId);
        Assert.False(string.IsNullOrEmpty(original.StoppedOperationId));
        Assert.Equal(generation.DeploymentId, original.Progress.DeploymentId);
        Assert.Equal(generation.Generation, original.Progress.Generation);
        Assert.Null(original.Progress.ResourcesReady);
        Assert.False(original.Progress.HasAppliedGeneration);
        Assert.False(duplicate.HasStopOutcome);
        Assert.False(duplicate.HasStoppedOperationId);
        Assert.Equal(generation.DeploymentId, duplicate.Progress.DeploymentId);
        Assert.Equal(generation.Generation, duplicate.Progress.Generation);
        Assert.Equal(2, duplicate.Progress.Completed);
        Assert.Equal(2, duplicate.Progress.Total);
        Assert.NotNull(duplicate.Progress.ResourcesReady);
        Assert.False(duplicate.Progress.HasAppliedGeneration);

        var deployment = Guid.Parse(generation.DeploymentId);
        var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using var verify = await factory.CreateDbContextAsync();
        var claim = await verify.DeploymentExecutions.AsNoTracking().SingleAsync(x => x.DeploymentId == deployment &&
            x.Generation == generation.Generation);
        Assert.Equal(executionId, claim.Id);
        Assert.Null(claim.ReleasedAt);
        var checkpoint = await verify.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.DeploymentId == deployment &&
            x.Generation == generation.Generation);
        Assert.Equal("ResourcesReady", checkpoint.Stage);
        Assert.Equal(checkpoint.Id, Guid.Parse(duplicate.Progress.ResourcesReady.CheckpointId));
        Assert.Equal(checkpoint.FormatVersion, duplicate.Progress.ResourcesReady.FormatVersion);
        Assert.Equal(checkpoint.InputFingerprint, duplicate.Progress.ResourcesReady.InputFingerprint);
        Assert.False(await verify.ActionIntents.AsNoTracking().AnyAsync(x => x.DeploymentId == deployment && x.Generation == generation.Generation));

        var source = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == deployment && x.Generation == generation.Generation);
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        Assert.Equal(2, graph.ObservationGroups.Count);
        Assert.Equal(2, duplicate.Progress.Nodes.Count);
        var operations = await verify.DurableOperations.AsNoTracking().Where(x => x.DeploymentId == deployment &&
            x.Generation == generation.Generation).ToArrayAsync();
        var attempts = await verify.DurableOperationAttempts.AsNoTracking().Where(x => x.DeploymentId == deployment &&
            x.Generation == generation.Generation).OrderBy(x => x.AttemptNumber).ToArrayAsync();
        var receipts = await verify.ResourceObservationReceipts.AsNoTracking().Where(x => x.Deployment == deployment &&
            x.Generation == generation.Generation).ToArrayAsync();
        Assert.Equal(2, operations.Length);
        Assert.Equal(2, receipts.Length);
        Assert.Equal(3, attempts.Length);
        Assert.Contains(graph.ObservationGroups, group => group.Operations.Any(operation => operation.Value == original.StoppedOperationId));
        foreach (var group in graph.ObservationGroups)
        {
            Assert.Equal(ResourceAcquisitionMode.Reference, group.Mode);
            var operationId = Assert.Single(group.Operations).Value;
            var journal = Assert.Single(operations, row => row.OperationId == operationId);
            Assert.Equal("Succeeded", journal.State);
            var reported = Assert.Single(duplicate.Progress.Nodes, row => row.Operation.Key.OperationId == operationId);
            Assert.Equal(OperationState.Succeeded, reported.Operation.State);
            var history = attempts.Where(row => row.OperationId == operationId).ToArray();
            if (operationId == original.StoppedOperationId)
            {
                Assert.Equal(2, history.Length);
                var displaced = history[0];
                Assert.Equal(1, displaced.AttemptNumber);
                Assert.Equal("AbandonedBeforeDispatch", displaced.Outcome);
                Assert.Null(displaced.DispatchedAt);
                Assert.NotNull(displaced.FinishedAt);
                var key = new DurableOperationKey(ApplicationDeploymentId.Parse(generation.DeploymentId),
                    DeploymentGeneration.Create(generation.Generation), group.Operations[0]);
                var current = await services.GetRequiredService<IDurableOperationJournal>().FindAsync(key, default);
                Assert.NotNull(current);
                var preparing = current with
                {
                    State = DurableOperationState.Preparing, AttemptId = displaced.AttemptId, AttemptNumber = displaced.AttemptNumber,
                    DispatchedAt = null, FinalizedAt = null
                };
                Assert.True(PostgreSqlDurableOperationJournal.ProvesReplacement(preparing, current, history));
                Assert.False(PostgreSqlDurableOperationJournal.ProvesReplacement(preparing, preparing, history));
                Assert.False(PostgreSqlDurableOperationJournal.ProvesReplacement(preparing, current, [history[1]]));
                Assert.False(PostgreSqlDurableOperationJournal.ProvesReplacement(preparing, current, [displaced]));
                Assert.False(PostgreSqlDurableOperationJournal.ProvesReplacement(preparing, current with { AttemptNumber = 3 }, history));
                var finished = displaced.FinishedAt;
                displaced.FinishedAt = null;
                Assert.False(PostgreSqlDurableOperationJournal.ProvesReplacement(preparing, current, history));
                displaced.FinishedAt = finished;
                displaced.DispatchedAt = finished;
                Assert.False(PostgreSqlDurableOperationJournal.ProvesReplacement(preparing, current, history));
                displaced.DispatchedAt = null;
                displaced.Outcome = "CanceledBeforeDispatch";
                Assert.False(PostgreSqlDurableOperationJournal.ProvesReplacement(preparing, current, history));
                displaced.Outcome = "AbandonedBeforeDispatch";
                displaced.Generation++;
                Assert.False(PostgreSqlDurableOperationJournal.ProvesReplacement(preparing, current, history));
                displaced.Generation--;
            }
            else
                Assert.Single(history);
            var accepted = history[^1];
            Assert.Equal(history.Length, accepted.AttemptNumber);
            Assert.Equal("Succeeded", accepted.Outcome);
            Assert.NotNull(accepted.DispatchedAt);
            Assert.NotNull(accepted.FinishedAt);
            Assert.Equal(accepted.AttemptId, journal.CurrentAttemptId);
            Assert.Equal(accepted.DispatchedAt, journal.DispatchedAt);
            var receipt = Assert.Single(receipts, row => row.Group == group.Id);
            var document = ResourceObservationReceiptIntegrity.Decode(receipt.Document);
            Assert.Equal(group.Id, document.Group);
            Assert.Equal((int)ResourceAcquisitionMode.Reference, document.Mode);
            var member = Assert.Single(document.Operations);
            Assert.Equal(operationId, member.Operation);
            Assert.Equal(accepted.AttemptId, member.Attempt);
        }
    }

    private static async Task CheckReceiptGraphHintAsync(IServiceProvider services,
        ApplicationDeploymentId deployment, DeploymentGeneration generation, AdoptionAdmissionTraversalCounter? traversal)
    {
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using var verify = await contexts.CreateDbContextAsync();
        var id = Guid.Parse(deployment.ToString());
        var source = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == id && row.Generation == generation.Value);
        var group = DurableOperationGraphCodec.Decode(source.GraphJson).ObservationGroups.First();
        var key = new DurableOperationKey(deployment, generation, group.Operations[0]);
        var old = await ResourceObservationReceiptIntegrity.ReadAsync(verify, key, default);
        Assert.NotNull(old);

        await SameReceiptAsync(source);
        await SameReceiptAsync(Hint(source.GraphJson, "wrong-fingerprint", generation.Value));
        await SameReceiptAsync(Hint(source.GraphJson + " ", source.Fingerprint, generation.Value));
        await SameReceiptAsync(Hint("{", source.Fingerprint, generation.Value));
        await SameReceiptAsync(Hint(source.GraphJson, source.Fingerprint, generation.Value + 1));
        Assert.Null(await ResourceObservationReceiptIntegrity.ReadAsync(verify,
            key with { OperationId = OperationId.Create("fixture-absent-receipt") }, default, knownSource: source));
        Assert.True(await ResourceObservationReceiptIntegrity.HasActiveAssociationAsync(verify, key, default, knownSource: source));

        await using (var snapshot = await verify.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            Assert.True((await InspectAsync(verify))?.Complete);
            if (traversal is not null)
                Assert.Equal(DurableOperationGraphCodec.Decode(source.GraphJson).ObservationGroups.Count,
                    traversal.ObservationHeaders(snapshot.TransactionId));
        }

        await using var drift = await contexts.CreateDbContextAsync();
        Task<int> Damage() => drift.ResourceObservationReceipts.Where(row => row.Id == old.Id)
            .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Fingerprint, "wrong-fingerprint"));
        await RequireImmutableAsync(drift, Damage);
        await using var transaction = await drift.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        await drift.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
        Assert.Equal(1, await Damage());
        await drift.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = origin");
        Assert.Null(await ResourceObservationReceiptIntegrity.ReadAsync(drift, key, default, knownSource: source));
        Assert.False(await ResourceObservationReceiptIntegrity.HasActiveAssociationAsync(drift, key, default, knownSource: source));
        Assert.Null(await InspectAsync(drift));
        await transaction.RollbackAsync();

        Task<DurableAggregateCompletion.ReadinessMetadata?> InspectAsync(ManifestCatalogDbContext catalog) =>
            DurableAggregateCompletion.InspectMetadataAsync(catalog, id, generation.Value,
                services.GetServices<IExternalOperationOutputContract>(), services.GetServices<IProviderConfigurationCodec>(), default,
                services.GetRequiredService<DurableActionAdmission>(), internalResourceStage: true, completedRead: true);

        async Task SameReceiptAsync(DeploymentGenerationRow hint)
        {
            var result = await ResourceObservationReceiptIntegrity.ReadAsync(verify, key, default, knownSource: hint);
            Assert.NotNull(result);
            Assert.Equal(old.Id, result.Id);
            Assert.Equal(old.Evidence, result.Evidence);
            Assert.Equal(old.Operations.ToArray(), result.Operations.ToArray());
        }

        DeploymentGenerationRow Hint(string graph, string fingerprint, long value) => new()
        {
            DeploymentId = id,
            Generation = value,
            GraphJson = graph,
            Fingerprint = fingerprint,
            Presence = source.Presence,
            EnvironmentKey = source.EnvironmentKey,
            ConfigurationJson = source.ConfigurationJson,
            ProviderInputsJson = source.ProviderInputsJson,
            ActorId = source.ActorId
        };
    }

    // The staged Reference gate and reservation writers serialize on the same Provider row.
    private static async Task RequireReservationLocksAsync(IDbContextFactory<ManifestCatalogDbContext> contexts,
        IEnumerable<ProviderResourceReservation> reservations, CancellationToken token)
    {
        foreach (var reservation in reservations)
        {
            await using var db = await contexts.CreateDbContextAsync(token);
            var id = Guid.Parse(reservation.ProviderInstanceId.ToString());
            var blocked = await Assert.ThrowsAsync<PostgresException>(() =>
                db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM provider_instances WHERE id = {id} FOR UPDATE NOWAIT", token));
            Assert.Equal(PostgresErrorCodes.LockNotAvailable, blocked.SqlState);
        }
    }

    private static Dictionary<ManifestLocalId, ProviderResourceReservation> SnapshotReservations(DurablePlanningInputs inputs, string label) =>
        new[] { ManifestLocalId.Create("service"), ManifestLocalId.Create("monitor") }.ToDictionary(id => id,
            id => new ProviderResourceReservation(inputs.Providers.Resource(id).Instance, inputs.Environment,
                inputs.Revision.ApplicationRecordId, id, "snapshot-" + label, id.Value + "-" + label));

    private static async Task CheckProviderInputSnapshotAsync(IServiceProvider services, Guid peer, Guid provider,
        ProviderInputSnapshotProbe probe)
    {
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = limit.Token;
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var actions = services.GetRequiredService<InternalDurableActions>();
        var reservations = new PostgreSqlProviderResourceReservations(contexts);
        var execution = Assert.IsType<DeploymentExecutionScope>(DeploymentExecutionScope.Current);
        var deploymentId = execution.DeploymentId;
        var deployment = ApplicationDeploymentId.Parse(deploymentId.ToString());
        var generation = DeploymentGeneration.Create(execution.Generation);
        DeploymentGenerationRow source;
        ConfirmedOperationOutput[] expectedOutputs;
        await using (var arrange = await contexts.CreateDbContextAsync(token))
        {
            source = await arrange.DeploymentGenerations.AsNoTracking().SingleAsync(
                row => row.DeploymentId == deploymentId && row.Generation == generation.Value, token);
            expectedOutputs = (await arrange.OperationOutputs.AsNoTracking().Where(row =>
                row.DeploymentId == deploymentId && row.Generation == generation.Value).ToArrayAsync(token))
                .Select(row => new ConfirmedOperationOutput(OperationId.Create(row.OperationId), new(row.Contract, row.Key, row.Payload))).ToArray();
        }

        ProviderResourceReservation Reservation(string value) => new(ProviderInstanceId.Parse(provider.ToString()),
            source.Inputs().Environment, source.Inputs().Revision.ApplicationRecordId, ManifestLocalId.Create("unrelated"), "snapshot-fixture", value);

        var existing = Enumerable.Range(0, 65).Select(index => Reservation("existing-" + index) with
        { ResourceLocalId = ManifestLocalId.Create("unrelated-" + index) }).ToArray();
        var before = SnapshotReservations(source.Inputs(), "initial");
        var concurrent = SnapshotReservations(source.Inputs(), "concurrent");
        {
            await using var arrange = await contexts.CreateDbContextAsync(token);
            var foreignApplication = await arrange.ApplicationDeployments.AsNoTracking().Where(row => row.Id == peer)
                .Select(row => row.ApplicationRecordId).SingleAsync(token);
            Assert.NotEqual(source.ApplicationRecordId, foreignApplication);
            var foreign = Reservation("foreign") with { ApplicationRecordId = ApplicationRecordId.Parse(foreignApplication.ToString()) };
            arrange.ProviderResourceReservations.AddRange(existing.Append(foreign).Concat(before.Values).Select(value => new ProviderResourceReservationRow
            {
                ProviderInstanceId = Guid.Parse(value.ProviderInstanceId.ToString()),
                EnvironmentRecordId = Guid.Parse(value.EnvironmentRecordId.ToString()),
                ApplicationRecordId = Guid.Parse(value.ApplicationRecordId.ToString()),
                ResourceLocalId = value.ResourceLocalId.Value, Namespace = value.Namespace, Value = value.Value
            }));
            await arrange.SaveChangesAsync(token);
        }

        var accepted = new DurablePlanCommit(DeploymentPlanId.Parse(source.PlanId.ToString()), deployment,
            generation, source.AcceptedAt, source.ActorId);
        var (invocation, status) = await actions.CaptureSubmitAsync(accepted, token);
        Assert.Equal(ResourceReuseValidationStatus.Confirmed, status);
        Assert.NotNull(invocation);
        var codecs = services.GetServices<IProviderConfigurationCodec>().ToArray();
        using var capture = probe.Arm(token);
        var first = Task.Run(ReadStepAsync, token);
        try
        {
            await probe.First.WaitAsync(token);
            await RequireReservationLocksAsync(contexts, concurrent.Values, token);
            var unrelated = Reservation("document-writer") with { ResourceLocalId = ManifestLocalId.Create("document-writer") };
            Assert.True(await reservations.TryReserveAsync(unrelated, token));
            Assert.True(await reservations.ContainsAsync(unrelated, token));
        }
        finally { probe.WriterCommitted(); }
        await first;
        foreach (var reservation in concurrent.Values)
        {
            Assert.True(await reservations.TryReserveAsync(reservation, token));
            Assert.True(await reservations.ContainsAsync(reservation, token));
        }
        var firstLoadCallbacks = probe.Views.Count;
        await ReadStepAsync();

        Assert.Equal(firstLoadCallbacks * 2, probe.Views.Count);
        Assert.Equal(2, firstLoadCallbacks);
        foreach (var wave in probe.Views.Chunk(firstLoadCallbacks))
            Assert.True(before.Keys.ToHashSet().SetEquals(wave.Select(view => view.Node.ResourceId)));
        for (var index = 0; index < probe.Views.Count; index++)
        {
            var view = probe.Views[index];
            var resource = view.Node.ResourceId;
            Assert.Equal(Assert.Single(expectedOutputs, output => output.Producer == view.Node.Id), Assert.Single(view.Outputs));
            var expected = new HashSet<ProviderResourceReservation> { before[resource] };
            if (index >= firstLoadCallbacks) expected.Add(concurrent[resource]);
            Assert.True(expected.SetEquals(view.Reservations));
        }

        async Task ReadStepAsync()
        {
            await using var read = await contexts.CreateDbContextAsync(token);
            await using var snapshot = await read.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
            Assert.True(await invocation.HasCurrentAuthorityAsync(read, codecs, token));
        }
    }

    private sealed class ProviderInputSnapshotProbe
    {
        private TaskCompletionSource first = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private TaskCompletionSource writer = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private CancellationToken? active;
        internal Task First => first.Task;
        internal Func<DurableOperationKey, Task>? CheckTarget { get; set; }
        internal Func<DurableOperationKey, Task>? AfterTargetResponse { get; set; }
        internal Action<DurableOperationNode, IReadOnlyList<ConfirmedOperationOutput>, IReadOnlyCollection<ProviderResourceReservation>>? ConfirmationView { get; set; }
        internal List<(DurableOperationNode Node, ConfirmedOperationOutput[] Outputs, ProviderResourceReservation[] Reservations)> Views { get; } = [];
        internal IDisposable Arm(CancellationToken token)
        {
            Views.Clear();
            first = new(TaskCreationOptions.RunContinuationsAsynchronously);
            writer = new(TaskCreationOptions.RunContinuationsAsynchronously);
            active = token;
            return new Reset(this);
        }

        internal void WriterCommitted() => writer.TrySetResult();

        internal void Record(DurableOperationNode node, IReadOnlyList<ConfirmedOperationOutput> outputs, IReadOnlyCollection<ProviderResourceReservation> reservations)
        {
            ConfirmationView?.Invoke(node, outputs, reservations);
            if (active is not { } token) return;
            Views.Add((node, outputs.ToArray(), reservations.ToArray()));
            if (Views.Count != 1) return;
            first.TrySetResult();
            writer.Task.WaitAsync(token).GetAwaiter().GetResult();
        }

        private sealed class Reset(ProviderInputSnapshotProbe probe) : IDisposable
        {
            public void Dispose() => probe.active = null;
        }
    }

    private sealed class SnapshotReferenceEvidence(IResourceReferenceSharingContract original, ProviderInputSnapshotProbe probe) : IResourceReferenceSharingContract
    {
        public DurableActionExecutionKey Producer => original.Producer;
        public ExternalOperationOutputIdentity Identity => original.Identity;
        public string SharingContract => original.SharingContract;
        public bool Validate(DurableOperationNode node, ExternalOperationOutput output) => original.Validate(node, output);
        public bool ValidateObservationEvidence(AcceptedOperation accepted, DurableActionPayload evidence) => original.ValidateObservationEvidence(accepted, evidence);
        public bool ValidateReferenceIdentities(AcceptedOperation accepted, IReadOnlyList<ProviderResourceReservation> identities) => original.ValidateReferenceIdentities(accepted, identities);
        public DurableActionPayload? AuthorizeSharing(DurableOperationNode operation, DurableActionPayload request) => original.AuthorizeSharing(operation, request);
        public bool AreCompatible(ReferenceSharingParticipant own, ReferenceSharingParticipant peer) => original.AreCompatible(own, peer);
        public ValueTask<bool> ValidateAcceptedAsync(DurableOperationKey key, AcceptedOperation accepted, ExternalOperationOutput output, CancellationToken token) =>
            original.ValidateAcceptedAsync(key, accepted, output, token);
        public bool ValidatePublicationMetadata(DurableOperationKey key, AcceptedOperation accepted, ExternalOperationOutput output,
            IReadOnlyList<ConfirmedOperationOutput> sources, PreparedProviderConfiguration configuration, IReadOnlyCollection<ProviderResourceReservation> reservations) =>
            original.ValidatePublicationMetadata(key, accepted, output, sources, configuration, reservations);

        public bool ValidateReuse(DurableOperationKey key, AcceptedOperation accepted, ExternalOperationOutput output,
            IReadOnlyList<ConfirmedOperationOutput> sources, PreparedProviderConfiguration configuration, IReadOnlyCollection<ProviderResourceReservation> reservations)
        {
            probe.Record(accepted.Node, sources, reservations);
            return original.ValidateReuse(key, accepted, output, sources, configuration, reservations);
        }
    }

    private class AdoptionJournalEffect(string role, List<string> effects, AdoptionDispatchGate? dispatch = null) : IInternalActionHandler
    {
        public InternalActionContract Contract { get; } = new("kubernetes.workload/v1alpha1", KubernetesProviderConfigurationCodec.Kind,
            KubernetesProviderConfigurationCodec.Shape, KubernetesProviderConfigurationCodec.Implementation, "fixture.adopt-" + role + "/v1",
            "fixture.adopt-action/v1", "fixture.adopt-result/v1");
        public string AdoptionEffectRole => role;
        public bool ObservationRecovery => true;
        public bool RequiresInstallationIdentity => role == "service-account";
        public IReadOnlyList<ManifestLocalId> PreparationDocuments(InternalActionContext context) => [];
        public string Prepare(InternalActionContext context)
        {
            Assert.Equal("fixture.adoption/v1", context.Adoption?.Format);
            if (role == "target") Assert.Equal(WorkloadAdoptionAction.Replaces(context.Inputs.Acquisitions.WorkloadAdoption!.RequireMember(context.Subject).Member) ? 3 : 2,
                context.AdoptionReceipts?.Count);
            if (RequiresInstallationIdentity)
            {
                Assert.NotEqual(Guid.Empty, context.InstallationId);
                return context.Marker.ToString("N") + ":" + context.InstallationId.ToString("N");
            }
            return context.Marker.ToString("N");
        }
        public bool Validate(InternalActionContext context, string payload) => Prepare(context) == payload;
        public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation) =>
            Validate(context, payload) && (observation ? "observed:" : "confirmed:") + payload == receipt;
        public virtual async ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (context.Inputs.Acquisitions.WorkloadAdoption?.RequiresReplacement == true)
            {
                effects.Add(((ProviderInput.Workload)context.Subject).Component.Value + ":" + role);
                return new(InternalActionOutcome.Confirmed, "fixture-confirmed", "confirmed:" + payload);
            }
            effects.Add("execute:" + role);
            if (role == "service" && dispatch is not null)
            {
                dispatch.Entered.TrySetResult();
                await dispatch.Resume.Task.WaitAsync(token);
            }
            return role == "service" ? new(InternalActionOutcome.Uncertain, "fixture-lost-response") :
                new(InternalActionOutcome.Confirmed, "fixture-confirmed", "confirmed:" + payload);
        }
        public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (role == "service" && dispatch is not null && !dispatch.Resume.Task.IsCompleted)
                return ValueTask.FromResult(new InternalActionResult(InternalActionOutcome.NotConfirmed, "fixture-pending"));
            effects.Add("observe:" + role);
            return ValueTask.FromResult(new InternalActionResult(InternalActionOutcome.Confirmed, "fixture-confirmed", "observed:" + payload));
        }
    }

    private sealed class AdoptionJournalTarget(List<string> effects, ProviderInputSnapshotProbe? probe = null) : AdoptionJournalEffect("target", effects),
        IInternalActionHandler, IInternalReadinessHandler, IInternalWorkloadUpdatePlanner
    {
        public override async ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token)
        {
            if (probe?.CheckTarget is { } check) await check(context.Key);
            var response = await base.ExecuteAsync(context, payload, token);
            if (probe?.AfterTargetResponse is { } after) await after(context.Key);
            return response;
        }

        public InternalManagedTarget ManagedTarget(InternalActionContext context) => new("haby.logical-workload/v1", 1, "{}");

        public DurableActionPayload CaptureUpdate(InternalActionContext previous, DurablePlanningInputs target,
            string targetVersion, string intent, string receipt)
        {
            Assert.NotNull(previous.Inputs.Acquisitions.WorkloadAdoption);
            Assert.Null(target.Acquisitions.WorkloadAdoption);
            Assert.Equal("adoption-reference-successor", targetVersion);
            Assert.Equal(previous.Marker.ToString("N"), intent);
            Assert.Equal("confirmed:" + intent, receipt);
            return new("fixture.adoption-successor/v1", "{}");
        }

        public int ObservationSeconds(string intent, string receipt) => 30;
        public bool ValidateObservation(string intent, string receipt, RolloutObservation observation) => observation.Outcome == RolloutOutcome.Ready;
        public ValueTask<RolloutObservation> ReadinessAsync(InternalActionContext context, string intent, string receipt, CancellationToken token) =>
            ValueTask.FromResult(new RolloutObservation(RolloutOutcome.Ready, "ready"));
    }

    private sealed class AdoptionPreviewFinished : Exception;

    [Fact]
    public async Task Replacement_rechecks_fifth_member_before_resource_attempt_and_preserves_terminal_history()
    {
        var preview = new AdoptionPreviewReader { ExpectedResources = 1 };
        var effects = new List<string>();
        IInternalActionHandler[] handlers = [preview, new AdoptionJournalEffect("service", effects),
            new AdoptionJournalEffect("service-account", effects), new AdoptionJournalEffect("replacement-delete", effects),
            new AdoptionJournalTarget(effects)];
        var candidates = new[] { "api", "b", "c", "d", "e" }.Select(name =>
            new ProviderInput.Workload(ManifestLocalId.Create(name), ManifestLocalId.Create("main"))).ToArray();
        var scenario = await ReplacementScenarioAsync(candidates, handlers, true);
        await CheckResourceBarrierAsync(scenario, preview, handlers, candidates, effects);
    }

    private async Task<InternalScenario> ReplacementScenarioAsync(ProviderInput.Workload[] candidates, IInternalActionHandler[] handlers, bool resources)
    {
        return await InternalScenarioAsync(combinedInitial: resources, initialOnly: !resources, configureManifest: envelope =>
        {
            var components = envelope["manifest"]!["spec"]!["components"]!;
            foreach (var member in candidates.Skip(1))
                components[member.Component.Value] = components["api"]!.DeepClone();
            if (!resources)
            {
                components["f"] = components["api"]!.DeepClone();
                components["g"] = components["api"]!.DeepClone();
            }
        }, acceptGeneration: async (services, environment, revision) =>
        {
            var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            var plan = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, revision,
                new DeploymentPrecondition.ExpectedAbsence(), "planner", handlers, default,
                workloadMode: Haby.Application.WorkloadAcquisitionMode.AdoptOrCreate, replacements: candidates)).Plan);
            var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(services.GetRequiredService<IDurableDesiredStateCommitter>());
            foreach (var invalid in new[] { null, new string('0', 64) })
                Assert.IsType<DurableCommitResult.UnsupportedShape>(await committer.CommitDirectPlanAsync(plan.Id,
                    "operator", default, handlers, replacementApproval: invalid));
            var approval = plan.Graph.ReplacementApproval(plan.Id, plan.Fingerprint);
            return Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(plan.Id,
                "operator", default, handlers, replacementApproval: approval)).Commit;
        });
    }

    private static async Task CheckResourceBarrierAsync(InternalScenario scenario, AdoptionPreviewReader preview,
        IInternalActionHandler[] handlers, ProviderInput.Workload[] candidates, List<string> effects)
    {
        await using var restarted = Services(scenario.Connection, scenario.Time, internalActions: true, workloadHandlers: handlers);
        var journal = restarted.GetRequiredService<IDurableOperationJournal>();
        var deployment = scenario.Commit.DeploymentId;
        var generation = scenario.Commit.Generation;
        var before = (await journal.ProgressAsync(deployment, generation, default))!;
        var key = before.Nodes.First(x => x.BlockingDependencies.Count == 0).Operation.Key;
        preview.Observed.Clear();
        preview.Drift = "e";
        Assert.IsType<DurableBeginAttemptResult.InputUnavailable>(await journal.TryBeginAttemptAsync(key, scenario.Time.GetUtcNow(), default));
        Assert.Equal(candidates.Select(c => c.Component.Value), preview.Observed);
        preview.Observed.Clear();
        var stopped = await restarted.GetRequiredService<DurableGenerationRunner>().RunAsync(deployment, generation, default);
        Assert.Equal(DurableExecutionOutcome.InputUnavailable, stopped.StopOutcome);
        Assert.Equal(candidates.Select(c => c.Component.Value), preview.Observed);
        var contexts = restarted.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using (var verify = await contexts.CreateDbContextAsync())
        {
            Assert.False(await verify.DurableOperationAttempts.AnyAsync());
            Assert.False(await verify.ActionIntents.AnyAsync());
            Assert.All(await verify.DurableOperations.AsNoTracking().ToArrayAsync(), operation => Assert.Equal(0, operation.AttemptNumber));
        }
        Assert.Empty(effects);
        preview.Drift = null;
        preview.Observed.Clear();
        var started = Assert.IsType<DurableBeginAttemptResult.Started>(await journal.TryBeginAttemptAsync(key, scenario.Time.GetUtcNow(), default));
        Assert.Equal(candidates.Select(c => c.Component.Value), preview.Observed);
        Assert.IsType<DurableMarkerResult.Committed>(await journal.TryCommitDispatchMarkerAsync(key, started.AttemptId, scenario.Time.GetUtcNow(), default));
        preview.Observed.Clear();
        preview.RejectObservation = true;
        var pending = Assert.IsType<DurableBeginAttemptResult.Terminal>(await journal.TryBeginAttemptAsync(key, scenario.Time.GetUtcNow(), default));
        Assert.Equal(DurableOperationState.Dispatching, pending.Operation.State);
        Assert.Equal(started.AttemptId, pending.Operation.AttemptId);
        Assert.Empty(preview.Observed);
        Assert.Empty(effects);
    }

    [Fact]
    public async Task Replacement_reconciles_third_terminal_delete_on_resume_without_repeating_the_first_two()
    {
        var preview = new AdoptionPreviewReader { MixedReplacement = true };
        var effects = new List<string>();
        IInternalActionHandler[] handlers = [preview, new AdoptionJournalEffect("service", effects),
            new AdoptionJournalEffect("service-account", effects), new AdoptionJournalEffect("replacement-delete", effects),
            new AdoptionJournalTarget(effects)];
        var candidates = new[] { "api", "b", "c", "d", "e" }.Select(name =>
            new ProviderInput.Workload(ManifestLocalId.Create(name), ManifestLocalId.Create("main"))).ToArray();
        var scenario = await ReplacementScenarioAsync(candidates, handlers, false);
        var deployment = scenario.Commit.DeploymentId;
        var generation = scenario.Commit.Generation;
        await using (var setup = Services(scenario.Connection, scenario.Time, internalActions: true, workloadHandlers: handlers))
        {
            var claim = await setup.GetRequiredService<IDeploymentExecutionAdmission>().AdmitAsync(deployment, generation, "first", default);
            Assert.Equal(DeploymentExecutionAdmissionStatus.Admitted, claim.Status);
            using var scope = new DeploymentExecutionScope(deployment, generation, claim.ExecutionId!.Value);
            var ready = await setup.GetRequiredService<DurableGenerationRunner>().RunAsync(deployment, generation, default);
            Assert.NotNull(ready.Progress!.ResourcesReady);
        }
        async Task<WorkloadSubmissionResult> SubmitAsync(string actor, bool interrupt = false, bool generic = false)
        {
            await using var services = Services(scenario.Connection, scenario.Time, internalActions: true, workloadHandlers: handlers);
            var claim = await services.GetRequiredService<IDeploymentExecutionAdmission>().AdmitAsync(deployment, generation, actor, default);
            Assert.Equal(DeploymentExecutionAdmissionStatus.Existing, claim.Status);
            using var scope = new DeploymentExecutionScope(deployment, generation, claim.ExecutionId!.Value);
            var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            var serialization = services.GetRequiredService<DurableOperationSerialization>();
            var configuration = ConfigurationPreparation(services).Preparation;
            var actions = new InternalDurableActions(contexts, handlers, services.GetServices<IProviderConfigurationCodec>(),
                services.GetServices<IExternalOperationOutputContract>(), services.GetRequiredService<DurableActionAdmission>(), serialization,
                scenario.Time, stage =>
                {
                    if (interrupt && stage == InternalActionFault.AfterCompletionCommit && effects.LastOrDefault() == "c:replacement-delete")
                        throw new IOException("Simulated interruption after confirmed removal.");
                }, configuration);
            var publication = new InternalRuntimePublication(contexts, configuration, actions, scenario.Time);
            var submit = new PostgreSqlWorkloadSubmission(contexts, configuration, actions, new(contexts, configuration, actions,
                new IdentityFixture().Contract.Action), new(publication), serialization, new(), InternalDeploymentAction.Create);
            return generic ? await submit.SubmitWithHandoffAsync(deployment, generation, actor, default)
                : await submit.SubmitAsync(deployment, generation, actor, default);
        }

        Assert.Equal("unsupportedShape", (await SubmitAsync("first", generic: true)).Outcome);
        preview.Drift = "e";
        var unsafeFifth = await SubmitAsync("first");
        Assert.Equal("Documents", unsafeFifth.Stage);
        Assert.Equal("replacement-proof-unavailable", unsafeFifth.Reason);
        Assert.Empty(effects);
        preview.Drift = null;
        preview.DependencyDrift = "e";
        var changed = await SubmitAsync("first");
        Assert.Equal("Deployment", changed.Stage);
        Assert.Equal("replacement-proof-unavailable", changed.Reason);
        string[] dependencies = [.. candidates.Select(x => x.Component.Value + ":service"), "f:service",
            .. candidates.Select(x => x.Component.Value + ":service-account"), "f:service-account", "g:service", "g:service-account"];
        Assert.Equal(dependencies, effects);
        preview.DependencyDrift = null;
        var stopped = await SubmitAsync("first", interrupt: true);
        Assert.True(stopped.Reason == "storage-unavailable", stopped.Stage + "/" + stopped.Reason);
        string[] prefix = [.. dependencies, "api:replacement-delete", "api:target", "b:replacement-delete", "b:target", "c:replacement-delete"];
        Assert.Equal(prefix, effects);
        var resumed = await SubmitAsync("second");
        Assert.True(resumed.Outcome == "submitted", resumed.Stage + "/" + resumed.Reason);
        Assert.Equal([.. prefix, "c:target", "d:replacement-delete", "d:target", "e:replacement-delete", "e:target", "f:target", "g:target"], effects);
        Assert.Equal("submitted", (await SubmitAsync("third")).Outcome);
        await using (var restarted = Services(scenario.Connection, scenario.Time, internalActions: true, workloadHandlers: handlers))
        {
            var contexts = restarted.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            var configuration = ConfigurationPreparation(restarted).Preparation;
            var actions = new InternalDurableActions(contexts, handlers, restarted.GetServices<IProviderConfigurationCodec>(),
                restarted.GetServices<IExternalOperationOutputContract>(), restarted.GetRequiredService<DurableActionAdmission>(),
                restarted.GetRequiredService<DurableOperationSerialization>(), scenario.Time, null, configuration);
            var observer = new PostgreSqlOperatorRolloutObservation(contexts, configuration, actions, new(), scenario.Time,
                InternalDeploymentAction.Create, new IdentityFixture().Contract.Action);
            var ready = await observer.WaitAsync(deployment, generation, "replacement-ready", "third", null, null, default);
            Assert.True(ready.CurrentReady && ready.CurrentApplied && ready.AppliedGeneration == 1 && ready.Retirement is not null,
                $"{ready.Outcome}/{ready.CurrentReady}/{ready.CurrentApplied}/{ready.CompletionReason}");
            var replay = await observer.WaitAsync(deployment, generation, "replacement-ready", "third", null, null, default);
            Assert.True(replay.Replayed && replay.OriginalRequestApplied && !replay.CurrentApplied);
            Assert.Equal(ready.Retirement, replay.Retirement);
        }
        Assert.Equal(26, effects.Count);
        await using var verify = InternalServices(scenario.Connection, scenario.Time);
        await using var db = await verify.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(26, await db.ActionIntents.CountAsync());
        Assert.Equal(26, await db.DurableOperationAttempts.CountAsync());
        var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync();
        var completion = await InitialRetirementCompletion.RequireProofAsync(db, source, default);
        Assert.Equal(1, (await db.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        var removals = await db.ActionIntents.AsNoTracking().Where(row => row.ActionContract == "fixture.adopt-replacement-delete/v1")
            .OrderBy(row => row.Component).ToArrayAsync();
        Assert.Equal(new[] { "api", "b", "c", "d", "e" }, removals.Select(item => item.Component));
        var peer = await db.OperationOutputs.AsNoTracking().SingleAsync(row => row.OperationId == removals[1].OperationId && row.Key == "receipt");
        foreach (var missing in new[] { false, true })
        {
            var receipt = db.OperationOutputs.Where(row => row.OperationId == removals[0].OperationId && row.Key == "receipt");
            Assert.NotEqual(peer.Payload, (await receipt.AsNoTracking().SingleAsync()).Payload);
            Task<int> Damage() => missing ? receipt.ExecuteDeleteAsync() :
                receipt.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.Payload, peer.Payload));
            await RequireImmutableAsync(db, Damage);
            await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
            Assert.Equal(1, await Damage());
            await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = origin");
            await Assert.ThrowsAsync<InvalidDataException>(() => InitialRetirementCompletion.RequireProofAsync(db, source, default));
            await transaction.RollbackAsync();
        }
        // An unplanned deletion for the Adopt peer cannot be added to the sealed action inventory.
        await using (var fault = await verify.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            Assert.Matches("^haby_plan_[a-f0-9]{32}$", fault.Database.GetDbConnection().Database);
            var extra = removals[0];
            extra.Component = "f";
            extra.OperationId = extra.RequestId = "unexpected-removal";
            extra.Marker = Guid.NewGuid();
            await using var transaction = await fault.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            await fault.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
            fault.ActionIntents.Add(extra);
            Assert.Equal(1, await fault.SaveChangesAsync());
            await fault.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = origin");
            await Assert.ThrowsAsync<InvalidDataException>(() => InitialRetirementCompletion.RequireProofAsync(fault, source, default));
            await transaction.RollbackAsync();
        }
        Assert.Equal(completion.Id, (await InitialRetirementCompletion.RequireProofAsync(db, source, default)).Id);
        Assert.All(await db.DurableOperations.AsNoTracking().ToArrayAsync(), operation =>
        {
            Assert.Equal(1, operation.AttemptNumber);
            Assert.Equal("Succeeded", operation.State);
        });
    }

    private sealed class AdoptionPreviewReader : IInternalActionHandler, IInternalWorkloadAdoptionPlanner, IReplacementObserver
    {
        public ValueTask<ObservedWorkloadAcquisition> ObserveProgressAsync(ReplacementProgress progress, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var member = progress.Context.Inputs.Acquisitions.WorkloadAdoption!.RequireMember(progress.Context.Subject).Member;
            if (progress.Receipts.ContainsKey("target"))
                Assert.Equal(WorkloadAdoptionAction.Replaces(member), progress.Receipts.ContainsKey("replacement-delete"));
            return ValueTask.FromResult(new ObservedWorkloadAcquisition(member, DependencyDrift == member.Component
                ? new("fixture.adoption/v1", "{}") : progress.Context.Adoption!));
        }
        internal int ExpectedResources { get; set; }
        internal List<string> Observed { get; } = [];
        internal string? Drift { get; set; }
        internal string? DependencyDrift { get; set; }
        internal bool MixedReplacement { get; init; }
        internal bool IncludePeerDependency { get; init; }
        internal string Uid { get; set; } = "original";
        internal bool RejectObservation { get; set; }
        internal Func<CancellationToken, Task>? RequireReleasedCatalog { get; set; }

        public IReadOnlyList<ManifestLocalId> PreparationDocuments(InternalActionContext context) => [];

        public InternalActionContract Contract { get; } = new("kubernetes.workload/v1alpha1", KubernetesProviderConfigurationCodec.Kind,
            KubernetesProviderConfigurationCodec.Shape, KubernetesProviderConfigurationCodec.Implementation, InternalDeploymentAction.Create,
            "fixture.intent/v1", "fixture.result/v1");
        public bool ObservationRecovery => false;
        public async ValueTask<ObservedWorkloadAcquisition> ObserveAcquisitionAsync(InternalActionContext context,
            Haby.Application.WorkloadAcquisitionMode mode, CancellationToken token)
        {
            var creating = mode == Haby.Application.WorkloadAcquisitionMode.Create;
            if (creating && context.Inputs.Providers.Declaration.Spec.Resources.Count != 0)
                throw new InvalidDataException("Required creation name occupied.");
            var action = creating ? AdoptionObjectAction.Create : AdoptionObjectAction.Adopt;
            var subject = Assert.IsType<ProviderInput.Workload>(context.Subject);
            if (MixedReplacement && subject.Component.Value == "g") action = AdoptionObjectAction.Create;
            var member = new WorkloadAdoptionMember(subject.Component.Value, subject.Id.Value,
                Guid.Parse(context.Provider.Instance.ToString()), context.Provider.Configuration.Value, "test",
                [new("deployment", context.ReplacementCandidate ? AdoptionObjectAction.Replace : action), new("service", action), new("service-account", AdoptionObjectAction.Create),
                 .. (IncludePeerDependency && !creating ? new[] { new AdoptionObjectIntent("ingress", action) } : [])]);
            token.ThrowIfCancellationRequested();
            if (RejectObservation) throw new InvalidDataException("Kubernetes observation reached during Commit.");
            if (!creating) Assert.Equal(ExpectedResources, context.Inputs.Providers.Declaration.Spec.Resources.Count);
            if (RequireReleasedCatalog is { } requireReleased) await requireReleased(token);
            if (context.ReplacementCandidate) Observed.Add(subject.Component.Value);
            return new(member, new("fixture.adoption/v1",
                new JsonObject { ["uid"] = Drift == subject.Component.Value ? "changed" : Uid }.ToJsonString()));
        }
        public string Prepare(InternalActionContext context) => throw new InvalidOperationException("Runtime path reached.");
        public bool Validate(InternalActionContext context, string payload) => throw new InvalidOperationException("Runtime path reached.");
        public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation) => throw new InvalidOperationException("Runtime path reached.");
        public async ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token) => throw new InvalidOperationException("Runtime path reached.");
        public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token) => throw new InvalidOperationException("Runtime path reached.");
    }
}
