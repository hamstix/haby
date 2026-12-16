using System.Text.Json;
using System.Text.Json.Nodes;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public abstract partial class ApplicationLoginScenario
{
    private protected static JsonObject IndependentEnvelope(Scenario scenario, int version, string database)
    {
        var envelope = UpdateEnvelope(scenario, version);
        var spec = envelope["manifest"]!["spec"]!;
        spec["resources"]!["db-b"] = spec["resources"]!["db"]!.DeepClone();
        spec["resources"]!["db-b"]!["properties"]!["name"] = database;
        spec["resources"]!["login-b"] = spec["resources"]!["app-login"]!.DeepClone();
        spec["resources"]!["login-b"]!["properties"]!["databaseRef"] = "db-b";
        spec["components"]!["consumer-b"] = spec["components"]!["worker"]!.DeepClone();
        spec["components"]!["consumer-b"]!["bindings"]!["storage"]!["target"]!["resourceRef"] = "login-b";
        spec["components"]!["consumer-b"]!["bindings"]!["storage"]!["options"] = new JsonObject { ["timeout"] = 73 };
        return envelope;
    }
    private protected static async Task<DurablePlanSummary> IndependentPlan(ManifestOperator.ManifestOperatorClient client,
            RevisionReference revision, int expected, string endpoint, int created, bool retainedPair = false)
    {
        var native = await NativeReuseCommand(endpoint, "plan", "create", revision.ApplicationRecordId,
            revision.RevisionNumber.ToString(), "--expected-generation", expected.ToString());
        var planned = native is { } n ? await client.GetPlanAsync(new() { PlanId = n.GetProperty("data"u8).GetProperty("plan"u8).GetProperty("planId"u8).GetString()! }) :
            await client.CreatePlanAsync(new() { EnvironmentId = "pilot", Reference = revision, Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = expected });
        Assert.Equal(native is null ? PlanningStatus.Planned : PlanningStatus.Current, planned.Status);
        Assert.Equal(created, planned.Plan.Operations.Count);
        Assert.Equal(expected == 1 || retainedPair ? 2 : 4, planned.Plan.ReusedResources.Count);
        Assert.Equal(retainedPair ? 2 : 0, planned.Plan.RetainedResources.Count);
        Assert.All(planned.Plan.RetainedResources, r => Assert.Equal(2, r.SourceGeneration));
        Assert.All(planned.Plan.ReusedResources, r => Assert.Equal(r.ResourceId is "db-b" or "login-b" ? 2 : 1, r.SourceGeneration));
        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = planned.Plan.PlanId })).Status);
        if (await NativeReuseCommand(endpoint, "plan", "get", planned.Plan.PlanId) is { } described)
        {
            var saved = described.GetProperty("data"u8).GetProperty("plan"u8);
            Assert.Equal(planned.Plan.ReusedResources.Count, saved.GetProperty("reusedResources"u8).GetArrayLength());
            Assert.Equal(planned.Plan.RetainedResources.Count, saved.GetProperty("retainedResources"u8).GetArrayLength());
            Assert.All(saved.GetProperty("retainedResources"u8).EnumerateArray(), r => Assert.Equal(2, r.GetProperty("sourceGeneration"u8).GetInt64()));
        }
        return planned.Plan;
    }

}

public sealed partial class ApplicationGenerationTests
{

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "staging_")]
    [InlineData(true, "staging_shard_")]
    public async Task Independent_pair_native_runtime_direct_sources_configuration_only_restart_restore_and_old_exact_grants(bool retainPair, string? namingPrefix)
    {
        const string sentinelA = "pair-a-before-generation-2";
        const string sentinelB = "pair-b-created-in-generation-2";
        var scenario = await Prepare(full: true, render: true, namingPrefix: namingPrefix);
        var declaredB = "pair_b_" + Guid.NewGuid().ToString("N");
        var databaseB = PostgreSqlResourceNaming.Database(declaredB, scenario.Plan.Inputs.Providers.RequireUniformResourceProvider().ResourceNaming().Policy)!;
        var roleB = PostgreSqlResourceNaming.Role(scenario.Owner with { ResourceLocalId = ManifestLocalId.Create("login-b") }, scenario.Plan.Inputs.Providers.RequireUniformResourceProvider().ResourceNaming().Policy)!;
        var retained = new List<(ConfigurationDocumentReply Document, ConfigurationAccessReply Grant, bool B, int Timeout, int Command)>();
        string? identityA = null, historyA = null, completeHistory = null, identityB = null;
        RevisionReference? revision = null;
        for (var phase = 1; phase <= 2; phase++)
        {
            await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single()); var client = OperatorTestCredentials.Client(channel);
            if (phase == 1)
            {
                Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new() { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = 1 })).Status);
                await Save(1, false, 200, 30, seed: true);
                identityA = await ExternalIdentity(scenario); historyA = await OriginalPairHistory();
                revision = await ImportUpdate(client, IndependentEnvelope(scenario, 2, declaredB));
                var plan = await IndependentPlan(client, revision, 1, host.Urls.Single(), 5);
                Assert.Equal(new[] { "db-b-create", "db-b-restrict", "login-b-access", "login-b-create", "login-b-material" }, plan.Operations.Select(o => o.OperationId));
                await Commit(plan);
                Assert.Null(await DatabaseOid(databaseB));
                await using var verify = Context(scenario.Connection);
                Assert.Equal(1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.Equal(2, await verify.ResourceManagement.CountAsync(r => r.SourceGeneration == 2));
                Assert.Empty(await verify.DurableOperationAttempts.AsNoTracking().Where(x => x.Generation == 2).ToArrayAsync());
            }
            else
            {
                for (var generation = 2; generation <= (retainPair ? 6 : 4); generation++)
                {
                    if (generation > 2)
                    {
                        if (generation == 3) revision = await ImportUpdate(client, retainPair ? UpdateEnvelope(scenario, 3) : IndependentEnvelope(scenario, 3, declaredB));
                        else if (generation == 4) _ = await SelectConfigurationRevision(client, scenario, 2);
                        else revision = await ImportUpdate(client, IndependentEnvelope(scenario, generation, declaredB));
                        var plan = await IndependentPlan(client, revision!, generation - 1, host.Urls.Single(), 0, retainPair && generation is 3 or 4);
                        if (retainPair && generation == 5) Assert.All(plan.ReusedResources.Where(r => r.SourceGeneration == 2), r => Assert.True(r.Reintroduced));
                        await Commit(plan);
                    }
                    var native = await NativeReuseCommand(host.Urls.Single(), "deployment", "generation", "execute", scenario.Commit.DeploymentId.ToString(), generation.ToString());
                    if (native is { } n) Assert.Equal(generation == 2 ? 5 : 0, n.GetProperty("data"u8).GetProperty("progress"u8).GetProperty("total"u8).GetInt32());
                    var request = new GenerationRequest { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = generation };
                    AssertAppliedExecution(request, await client.ExecuteGenerationAsync(request), native);
                    Assert.Equal(identityA, await ExternalIdentity(scenario)); Assert.Equal(historyA, await OriginalPairHistory());
                    _ = await NativeReuseCommand(host.Urls.Single(), "configuration", "materialize", DocumentRequest(scenario).ApplicationId, "--all", "--generation", generation.ToString());
                    var batch = await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = DocumentRequest(scenario).ApplicationId, Generation = generation });
                    var absent = retainPair && generation is 3 or 4;
                    Assert.Equal(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, batch.Status); Assert.Equal(absent ? 2 : 3, batch.Items.Count);
                    await Save(generation, false, 210, generation >= 4 ? 40 : 30);
                    if (!absent) await Save(generation, true, 73, generation >= 4 ? 40 : 30, seed: generation == 2);
                    foreach (var item in retained) await Receive(channel, item);
                    if (retainPair && generation == 4)
                    {
                        // Restore an actually absent generation, then use OLD B's
                        // exact grant and read its original sentinel before runtime DML.
                        var restoredAbsent = _catalogPools.Register(new NpgsqlConnectionStringBuilder(await Database("pair_absent_restore_")));
                        var absentDump = "/tmp/haby-pair-absent-" + Guid.NewGuid().ToString("N") + ".dump";
                        try
                        {
                            await fixture.RunClientUtilityAsync("pg_dump", "-U", "postgres", "--format=custom", "--file=" + absentDump, "--dbname=" + new NpgsqlConnectionStringBuilder(scenario.Connection).Database);
                            await fixture.RunClientUtilityAsync("pg_restore", "-U", "postgres", "--exit-on-error", "--no-owner", "--no-privileges", "--dbname=" + new NpgsqlConnectionStringBuilder(restoredAbsent).Database, absentDump);
                            await using var absentHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + restoredAbsent, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
                            await OperatorTestCredentials.StartWithIssuedOperatorAsync(absentHost);
                            using var absentChannel = GrpcChannel.ForAddress(absentHost.Urls.Single());
                            foreach (var item in retained) await Receive(absentChannel, item);
                            Assert.Equal(await ReuseHistory(scenario.Connection), await ReuseHistory(restoredAbsent));
                            await absentHost.StopAsync();
                        }
                        finally { await fixture.RunClientUtilityAsync("rm", "-f", absentDump); }
                    }
                    completeHistory ??= await ReuseHistory(scenario.Connection);
                    Assert.Equal(completeHistory, await ReuseHistory(scenario.Connection));
                    identityB ??= await PairBIdentity(); Assert.Equal(identityB, await PairBIdentity());
                    await using (var verify = Context(scenario.Connection))
                    {
                        var slots = await verify.GeneratedCredentialSlots.AsNoTracking().ToArrayAsync();
                        Assert.Equal(2, slots.Length); Assert.Equal(2, slots.Select(s => s.SecretId).Distinct().Count());
                        Assert.Equal(2, slots.Select(s => s.VersionId).Distinct().Count());
                        Assert.Equal(10, await verify.DurableOperations.CountAsync());
                        var saved = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(g => g.Generation == generation);
                        var frozen = ConfigurationPlanningSnapshotCodec.Decode(saved.ConfigurationJson,
                            ManifestRevisionRef.Create(scenario.Plan.Inputs.Revision.ApplicationRecordId, ManifestRevisionNumber.Create(saved.RevisionNumber)));
                        Assert.Equal("app-login-access", frozen.RenderPins.Single(p => p.Component.Value == "api").Producer.Value);
                        if (!absent) Assert.Equal("login-b-access", frozen.RenderPins.Single(p => p.Component.Value == "consumer-b").Producer.Value);
                        else Assert.DoesNotContain(frozen.RenderPins, p => p.Component.Value == "consumer-b");
                        Assert.Single(frozen.RenderPins.Select(p => p.Renderer).Distinct());
                        if (generation == 4) Assert.Equal(revision!.RevisionNumber, saved.RevisionNumber);
                    }
                    var denial = await Assert.ThrowsAsync<RpcException>(async () => await new Haby.Configuration.Contracts.ConfigurationDelivery.ConfigurationDeliveryClient(channel)
                        .DeliverAsync(new() { RevisionId = retained.Last(x => x.B).Document.Artifact.RevisionId }, Bearer(retained[0].Grant.Credential)));
                    Assert.Equal(StatusCode.PermissionDenied, denial.StatusCode);
                    if (retainPair && generation >= 5)
                    {
                        var oldB = retained.First(x => x.B); var returnedB = retained.Last(x => x.B);
                        Assert.NotEqual(oldB.Document.Artifact.RevisionId, returnedB.Document.Artifact.RevisionId);
                        var oldDenial = await Assert.ThrowsAsync<RpcException>(async () => await new Haby.Configuration.Contracts.ConfigurationDelivery.ConfigurationDeliveryClient(channel)
                            .DeliverAsync(new() { RevisionId = returnedB.Document.Artifact.RevisionId }, Bearer(oldB.Grant.Credential)));
                        Assert.Equal(StatusCode.PermissionDenied, oldDenial.StatusCode);
                    }
                }
            }
            if (phase == 2)
            {
                var last = retainPair ? 6 : 4;
                var noop = await IndependentPlan(client, revision!, last, host.Urls.Single(), 0);
                var receipt = await client.CommitPlanAsync(new() { PlanId = noop.PlanId });
                Assert.Equal(CommitStatus.Committed, receipt.Status); Assert.Equal(last, receipt.Commit.Generation);
                Assert.Equal(completeHistory, await ReuseHistory(scenario.Connection));
            }
            await host.StopAsync();

            async Task Commit(DurablePlanSummary plan)
            {
                _ = await NativeReuseCommand(host.Urls.Single(), "plan", "commit", plan.PlanId);
                Assert.Equal(CommitStatus.Committed, (await client.CommitPlanAsync(new() { PlanId = plan.PlanId })).Status);
            }
            async Task Save(int generation, bool b, int timeout, int command, bool seed = false)
            {
                var selector = DocumentRequest(scenario, b ? "consumer-b" : "api"); selector.Generation = generation;
                var doc = await client.MaterializeConfigurationAsync(selector);
                Assert.Contains(doc.Status, new[] { Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, Haby.Operator.Contracts.ConfigurationDocumentStatus.Existing });
                var grant = await client.CreateConfigurationAccessAsync(new() { Selector = selector });
                var item = (doc, grant, b, timeout, command);
                if (seed) await Seed(channel, item);
                retained.Add(item); await Receive(channel, item);
            }
        }
        var restored = _catalogPools.Register(new NpgsqlConnectionStringBuilder(await Database("pair_restore_")));
        var directory = "/tmp/haby-pairs-" + Guid.NewGuid().ToString("N"); var dump = directory + "/catalog.dump";
        await fixture.RunClientUtilityAsync("mkdir", "-m", "700", directory);
        try
        {
            await fixture.RunClientUtilityAsync("pg_dump", "-U", "postgres", "--format=custom", "--file=" + dump, "--dbname=" + new NpgsqlConnectionStringBuilder(scenario.Connection).Database);
            await fixture.RunClientUtilityAsync("pg_restore", "-U", "postgres", "--exit-on-error", "--no-owner", "--no-privileges", "--dbname=" + new NpgsqlConnectionStringBuilder(restored).Database, dump);
            await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + restored, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single()); var client = OperatorTestCredentials.Client(channel);
            foreach (var item in retained) await Receive(channel, item);
            for (var g = 2; g <= (retainPair ? 6 : 4); g++)
            {
                var request = new GenerationRequest { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = g };
                AssertAppliedExecution(request, await client.ExecuteGenerationAsync(request), restored: true);
            }
            Assert.Equal(completeHistory, await ReuseHistory(restored));
            await host.StopAsync();
        }
        finally { await fixture.RunClientUtilityAsync("rm", "-f", dump); await fixture.RunClientUtilityAsync("rmdir", directory); }

        async Task<NpgsqlConnectionStringBuilder> DeliveredSettings(GrpcChannel channel, (ConfigurationDocumentReply Document, ConfigurationAccessReply Grant, bool B, int Timeout, int Command) item)
        {
            var result = await new Haby.Configuration.Contracts.ConfigurationDelivery.ConfigurationDeliveryClient(channel)
                .DeliverAsync(new() { RevisionId = item.Document.Artifact.RevisionId }, Bearer(item.Grant.Credential));
            using var json = JsonDocument.Parse(result.Json.Memory);
            var settings = new NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("PostgreSQL"u8).GetProperty("DefaultConnection"u8).GetProperty("ConnectionString"u8).GetString());
            var database = item.B ? databaseB : scenario.Database; var role = item.B ? roleB : scenario.Role;
            Assert.Equal(database, settings.Database); Assert.Equal(role, settings.Username);
            Assert.Equal(item.Timeout, settings.Timeout); Assert.Equal(item.Command, settings.CommandTimeout); Assert.Equal(SslMode.Disable, settings.SslMode);
            return settings;
        }
        async Task Seed(GrpcChannel channel, (ConfigurationDocumentReply Document, ConfigurationAccessReply Grant, bool B, int Timeout, int Command) item)
        {
            var settings = await DeliveredSettings(channel, item);
            await using var runtime = new NpgsqlConnection(settings.ConnectionString); await runtime.OpenAsync();
            // Each pair is seeded only at its creation generation; repeat checks never repair data.
            await new NpgsqlCommand("CREATE TABLE app.pair_probe(id integer PRIMARY KEY, value text NOT NULL); CREATE TABLE app.pair_runtime_writes(id bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY, value text NOT NULL)", runtime).ExecuteNonQueryAsync();
            await using var insert = new NpgsqlCommand("INSERT INTO app.pair_probe VALUES (168, $1)", runtime);
            insert.Parameters.AddWithValue(item.B ? sentinelB : sentinelA);
            await insert.ExecuteNonQueryAsync();
        }
        async Task Receive(GrpcChannel channel, (ConfigurationDocumentReply Document, ConfigurationAccessReply Grant, bool B, int Timeout, int Command) item)
        {
            var settings = await DeliveredSettings(channel, item);
            var role = item.B ? roleB : scenario.Role;
            await using var runtime = new NpgsqlConnection(settings.ConnectionString); await runtime.OpenAsync();
            Assert.Equal(role, await new NpgsqlCommand("SELECT current_user", runtime).ExecuteScalarAsync());
            Assert.Equal(role, await new NpgsqlCommand("SELECT pg_get_userbyid(nspowner) FROM pg_namespace WHERE nspname = 'app'", runtime).ExecuteScalarAsync());
            // Read the original sentinel before any write, including old-grant and restore checks.
            Assert.Equal(item.B ? sentinelB : sentinelA, await new NpgsqlCommand("SELECT value FROM app.pair_probe WHERE id = 168", runtime).ExecuteScalarAsync());
            // Runtime write capability is a separate probe and cannot replace the preserved row.
            Assert.Equal(role, await new NpgsqlCommand("INSERT INTO app.pair_runtime_writes(value) VALUES (current_user) RETURNING value", runtime).ExecuteScalarAsync());
            if (await DatabaseOid(databaseB) is not null)
            {
                await using var query = new NpgsqlCommand("SELECT has_database_privilege(current_user, $1, 'CONNECT')", runtime);
                query.Parameters.AddWithValue(item.B ? scenario.Database : databaseB);
                Assert.Equal(false, await query.ExecuteScalarAsync());
                settings.Database = item.B ? scenario.Database : databaseB; settings.Pooling = false;
                var refused = false;
                try { await using var cross = new NpgsqlConnection(settings.ConnectionString); await cross.OpenAsync(); }
                catch (PostgresException e) when (e.SqlState == PostgresErrorCodes.InsufficientPrivilege) { refused = true; }
                Assert.True(refused, "Cross-pair database access was admitted.");
            }
        }
        async Task<string> PairBIdentity()
        {
            await using var db = new NpgsqlConnection(fixture.ConnectionString); await db.OpenAsync();
            await using var query = new NpgsqlCommand("SELECT json_build_array(d.oid, d.datdba, d.datacl, r.oid, r.rolname)::text FROM pg_database d JOIN pg_roles r ON r.oid = d.datdba WHERE d.datname = $1 AND r.rolcanlogin AND NOT (r.rolsuper OR r.rolcreatedb OR r.rolcreaterole OR r.rolreplication OR r.rolbypassrls) AND r.rolname = $2 AND NOT EXISTS (SELECT 1 FROM pg_auth_members WHERE member = r.oid)", db);
            query.Parameters.AddWithValue(databaseB); query.Parameters.AddWithValue(roleB); var value = await query.ExecuteScalarAsync(); Assert.NotNull(value); return (string)value;
        }
        async Task<string> OriginalPairHistory()
        {
            await using var db = Context(scenario.Connection);
            var nodes = await db.DurableOperations.AsNoTracking().Where(x => x.Generation == 1).OrderBy(x => x.OperationId).Select(x => x.OperationId + ":" + x.State + ":" + x.CurrentAttemptId).ToArrayAsync();
            var attempts = await db.DurableOperationAttempts.AsNoTracking().Where(x => x.Generation == 1).OrderBy(x => x.OperationId).Select(x => x.AttemptId + ":" + x.Outcome).ToArrayAsync();
            var outputs = await db.OperationOutputs.AsNoTracking().Where(x => x.Generation == 1).OrderBy(x => x.OperationId).Select(x => x.OperationId + ":" + x.Payload).ToArrayAsync();
            return string.Join("\n", nodes.Concat(attempts).Concat(outputs));
        }
    }
    [Fact]
    public async Task Independent_update_retains_and_restores_exact_pairs_through_an_empty_generation()
    {
        var scenario = await Prepare(full: true, render: true);
        await AccessReady(scenario);
        await AccessExecute(scenario);
        var original = await ExternalIdentity(scenario);
        var suffix = Guid.NewGuid().ToString("N");
        var b = "update_b_" + suffix;
        var c = "update_c_" + suffix;
        var d = "update_d_" + suffix;
        var args = new[] { "--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
        var deployment = scenario.Commit.DeploymentId.ToString();

        async Task<GenerationExecutionReply> Apply(ManifestOperator.ManifestOperatorClient client, RevisionReference revision, long generation,
            int nodes, string[] retained, string[] reused, string? cliEndpoint = null)
        {
            var proposed = await client.CreatePlanAsync(new()
            {
                EnvironmentId = "pilot",
                Reference = revision,
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = generation - 1
            });
            Assert.Equal(PlanningStatus.Planned, proposed.Status);
            var plan = proposed.Plan;
            Assert.Equal(nodes, plan.Operations.Count);
            Assert.Equal(retained, plan.RetainedResources.Select(resource => resource.ResourceId).Order(StringComparer.Ordinal));
            Assert.Equal(reused, plan.ReusedResources.Select(resource => resource.ResourceId).Order(StringComparer.Ordinal));
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = plan.PlanId })).Status);
            var committed = await client.CommitPlanAsync(new() { PlanId = plan.PlanId });
            Assert.Equal(CommitStatus.Committed, committed.Status);
            var request = new GenerationRequest { DeploymentId = deployment, Generation = generation };
            var cli = cliEndpoint is not null ? await NativeReuseCommand(cliEndpoint, "deployment", "generation",
                "execute", deployment, generation.ToString()) : null;
            var applied = await client.ExecuteGenerationAsync(request);
            AssertAppliedExecution(request, applied, cli);
            if (cli is { } executed)
            {
                Assert.Equal("succeeded", executed.GetProperty("outcome"u8).GetString());
                var progress = executed.GetProperty("data"u8).GetProperty("progress"u8);
                Assert.True(progress.GetProperty("configurationOnly"u8).GetBoolean());
                Assert.Equal(retained.Length, progress.GetProperty("retainedResources"u8).GetInt32());
                var proof = progress.GetProperty("resourcesReady"u8);
                Assert.Equal(0, proof.GetProperty("activeResources"u8).GetInt32());
                Assert.Equal(retained.Length, proof.GetProperty("retainedResources"u8).GetInt32());
                Assert.Equal(applied.Progress.ResourcesReady.OriginalResults, proof.GetProperty("originalResults"u8).GetInt32());
            }
            await using var catalog = Context(scenario.Connection);
            Assert.Equal(generation, (await catalog.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Equal(nodes, await catalog.DurableOperationAttempts.AsNoTracking().CountAsync(attempt => attempt.Generation == generation));
            Assert.Equal(original, await ExternalIdentity(scenario));
            return applied;
        }

        JsonObject Proposal(int version, bool includeOriginal, params (string Key, string Name)[] newPairs)
        {
            var envelope = UpdateEnvelope(scenario, version);
            var spec = envelope["manifest"]!["spec"]!;
            var resources = spec["resources"]!.AsObject();
            var components = spec["components"]!.AsObject();
            foreach (var (key, name) in newPairs)
            {
                resources["db-" + key] = resources["db"]!.DeepClone();
                resources["db-" + key]!["properties"]!["name"] = name;
                resources["login-" + key] = resources["app-login"]!.DeepClone();
                resources["login-" + key]!["properties"]!["databaseRef"] = "db-" + key;
                components["consumer-" + key] = components["worker"]!.DeepClone();
                components["consumer-" + key]!["bindings"]!["storage"]!["target"]!["resourceRef"] = "login-" + key;
            }
            if (!includeOriginal)
            {
                resources.Remove("db");
                resources.Remove("app-login");
                components.Remove("api");
                components.Remove("worker");
            }
            return envelope;
        }

        long? beforeB;
        long? beforeC;
        GenerationExecutionReply empty;
        await using (var host = OperatorHostApplication.Build(args))
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            await Apply(client, await ImportUpdate(client, Proposal(2, false, ("b", b), ("c", c))), 2, 10, ["app-login", "db"], []);
            beforeB = await DatabaseOid(b);
            beforeC = await DatabaseOid(c);
            Assert.NotNull(beforeB);
            Assert.NotNull(beforeC);
            empty = await Apply(client, await ImportUpdate(client, Proposal(3, false)), 3, 0,
                ["app-login", "db", "db-b", "db-c", "login-b", "login-c"], [], host.Urls.Single());
            Assert.Equal(15, empty.Progress.ResourcesReady.OriginalResults);
            await host.StopAsync();
        }

        await using (var restarted = OperatorHostApplication.Build(args))
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
            using var channel = GrpcChannel.ForAddress(restarted.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var repeated = await client.ExecuteGenerationAsync(new() { DeploymentId = deployment, Generation = 3 });
            Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, repeated.Status);
            Assert.Equal(empty.ExecutionId, repeated.ExecutionId);
            Assert.Equal(empty.Progress, repeated.Progress);

            var earlier = await ImportUpdate(client, Proposal(4, false, ("d", d)));
            await Apply(client, earlier, 4, 5,
                ["app-login", "db", "db-b", "db-c", "login-b", "login-c"], []);
            await Apply(client, await ImportUpdate(client, Proposal(5, true, ("d", d))), 5, 0,
                ["db-b", "db-c", "login-b", "login-c"], ["app-login", "db", "db-d", "login-d"]);

            // Select the exact prior revision as a new ordinary generation against today's managed state.
            await Apply(client, earlier, 6, 0,
                ["app-login", "db", "db-b", "db-c", "login-b", "login-c"], ["db-d", "login-d"]);
            var selected = await client.GetGenerationAsync(new() { DeploymentId = deployment, Generation = 6 });
            Assert.Equal(earlier, selected.DesiredGeneration.Reference);
            Assert.Equal(beforeB, await DatabaseOid(b));
            Assert.Equal(beforeC, await DatabaseOid(c));
            await restarted.StopAsync();
        }
    }

    [Fact]
    public async Task Independent_pairs_coexist_with_standalone_addition_retention_and_reintroduction()
    {
        var scenario = await Prepare(full: true, render: true); await AccessReady(scenario); await AccessExecute(scenario);
        var b = "pair_coexist_" + Guid.NewGuid().ToString("N"); var extra = "pair_extra_" + Guid.NewGuid().ToString("N");
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single()); var client = OperatorTestCredentials.Client(channel);
        long? oid = null; string? identity = null;
        for (var generation = 2; generation <= 5; generation++)
        {
            var envelope = IndependentEnvelope(scenario, generation, b);
            if (generation is 3 or 5) envelope["manifest"]!["spec"]!["resources"]!["extra"] = new JsonObject
            {
                ["type"] = "postgresql.database/v1alpha1",
                ["providerRef"] = "postgresql.primary",
                ["properties"] = new JsonObject { ["name"] = extra }
            };
            var reference = await ImportUpdate(client, envelope);
            var proposal = new CreatePlanRequest() { EnvironmentId = "pilot", Reference = reference, Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = generation - 1 };
            var planned = await client.CreatePlanAsync(proposal);
            Assert.Equal(PlanningStatus.Planned, planned.Status); var plan = planned.Plan;
            Assert.Equal(generation == 2 ? 5 : generation == 3 ? 1 : 0, plan.Operations.Count);
            Assert.All(plan.ReusedResources, r => Assert.Equal(r.ResourceId == "extra" ? 3 : r.ResourceId is "db-b" or "login-b" ? 2 : 1, r.SourceGeneration));
            Assert.Equal(generation == 4 ? 1 : 0, plan.RetainedResources.Count);
            Assert.Equal(CommitStatus.Committed, (await client.CommitPlanAsync(new() { PlanId = plan.PlanId })).Status);
            Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new() { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = generation })).Status);
            var batch = await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = DocumentRequest(scenario).ApplicationId, Generation = generation });
            Assert.Equal(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, batch.Status);
            identity ??= await ExternalIdentity(scenario); Assert.Equal(identity, await ExternalIdentity(scenario));
            if (generation >= 3) { oid ??= await DatabaseOid(extra); Assert.NotNull(oid); Assert.Equal(oid, await DatabaseOid(extra)); }
            if (generation == 5) Assert.True(plan.ReusedResources.Single(r => r.ResourceId == "extra").Reintroduced);
        }
        await using var verify = Context(scenario.Connection);
        Assert.Equal(11, await verify.DurableOperationAttempts.CountAsync());
        Assert.Equal(5, await verify.ResourceManagement.CountAsync());
        await host.StopAsync();
    }

}
