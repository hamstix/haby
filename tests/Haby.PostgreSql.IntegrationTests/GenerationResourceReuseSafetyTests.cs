using System.Text.Json.Nodes;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ApplicationGenerationTests
{
    // Keep the duplicate columns consistent with the admission envelope so readers see the intended broken link.
    private static async Task DamageManagementAsync(Scenario scenario, string resource, Func<ResourceAdmissionFact, ResourceAdmissionFact> damage)
    {
        await using var read = Context(scenario.Connection);
        var deployment = Guid.Parse(scenario.Commit.DeploymentId.ToString());
        var row = await read.ResourceManagement.AsNoTracking().SingleAsync(x => x.Deployment == deployment && x.Resource == resource);
        var fact = damage(ResourceAdmissionFactCodec.Decode(row.AdmissionJson).Fact);
        var json = System.Text.Json.JsonSerializer.Serialize(fact, ResourceAdmissionJsonContext.Default.ResourceAdmissionFact);
        await DurableDeploymentPlanningTests.CorruptImmutableAsync(scenario.Connection, scenario.Commit, db =>
            db.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE resource_management SET id = {fact.Management}, source_generation = {fact.Generation},
                    environment_record_id = {fact.Environment}, resource_local_id = {fact.Member.Acquisition.Resource},
                    admission_json = {json} WHERE id = {row.Id}
                """));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task Resource_reuse_commit_revalidates_significant_continuity_and_missing_evidence_atomically(bool continuityChange, bool mixed)
    {
        var scenario = await Prepare(full: true, render: true); await AccessReady(scenario); await AccessExecute(scenario);
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host); using var channel = GrpcChannel.ForAddress(host.Urls.Single()); var client = OperatorTestCredentials.Client(channel);
        var revision = await ImportUpdate(client, mixed ? MixedEnvelope(scenario, 2, "mixed_stale_" + Guid.NewGuid().ToString("N")) : UpdateEnvelope(scenario, 2)); var plan = await UpdatePlan(client, revision, 1, created: mixed ? 1 : 0);
        if (continuityChange)
            await DamageManagementAsync(scenario, "app-login", fact => fact with { Management = Guid.Parse("00000000-0000-0000-0000-000000000158"u8) });
        else await Sql(scenario.Connection, "SET session_replication_role = replica; DELETE FROM operation_outputs WHERE operation_id = 'app-login-access'");
        var history = await ReuseHistory(scenario.Connection);
        var result = await client.CommitPlanAsync(new() { PlanId = plan.PlanId });
        // Both mutations invalidate the saved checkpoint before the later stale-plan comparison.
        Assert.Equal(CommitStatus.PlanInputUnavailable, result.Status);
        Assert.Equal(history, await ReuseHistory(scenario.Connection));
        await using var verify = Context(scenario.Connection); Assert.Equal(1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
        Assert.Equal(1, await verify.DeploymentGenerations.CountAsync()); await host.StopAsync();
    }

    [Theory]
    [InlineData("database")]
    [InlineData("schema")]
    [InlineData("delete")]
    [InlineData("database-ref")]
    [InlineData("resource-add")]
    [InlineData("login-add")]
    [InlineData("two-pairs-add")]
    [InlineData("multiple-additions")]
    [InlineData("resource-rename")]
    [InlineData("resource-remove")]
    public async Task Resource_reuse_checks_additions_and_rejects_incompatible_changes_without_effects(string mutation)
    {
        var scenario = await Prepare(full: true, render: true); await AccessReady(scenario); await AccessExecute(scenario);
        var history = await ReuseHistory(scenario.Connection);
        var envelope = UpdateEnvelope(scenario, 2);
        var spec = envelope["manifest"]!["spec"]!;
        switch (mutation)
        {
            case "database": spec["resources"]!["db"]!["properties"]!["name"] = "unsupported_replacement"; break;
            case "schema": spec["resources"]!["app-login"]!["properties"]!["schema"] = "other_schema"; break;
            case "delete": spec["resources"]!["db"]!["lifecycle"] = new JsonObject { ["deletionPolicy"] = "delete" }; break;
            case "database-ref":
                spec["resources"]!["other"] = spec["resources"]!["db"]!.DeepClone();
                spec["resources"]!["other"]!["properties"]!["name"] = "unsupported_other";
                spec["resources"]!["app-login"]!["properties"]!["databaseRef"] = "other"; break;
            case "resource-add": spec["resources"]!["other"] = spec["resources"]!["db"]!.DeepClone(); break;
            case "login-add": spec["resources"]!["other-login"] = spec["resources"]!["app-login"]!.DeepClone(); break;
            case "two-pairs-add":
                spec["resources"]!["other-db"] = spec["resources"]!["db"]!.DeepClone();
                spec["resources"]!["other-db"]!["properties"]!["name"] = "unsupported_extra_pair";
                spec["resources"]!["other-login"] = spec["resources"]!["app-login"]!.DeepClone();
                spec["resources"]!["other-login"]!["properties"]!["databaseRef"] = "other-db";
                spec["resources"]!["third-db"] = spec["resources"]!["other-db"]!.DeepClone();
                spec["resources"]!["third-db"]!["properties"]!["name"] = "unsupported_third_pair";
                spec["resources"]!["third-login"] = spec["resources"]!["other-login"]!.DeepClone();
                spec["resources"]!["third-login"]!["properties"]!["databaseRef"] = "third-db"; break;
            case "multiple-additions":
                foreach (var id in new[] { "other", "another" })
                { spec["resources"]![id] = spec["resources"]!["db"]!.DeepClone(); spec["resources"]![id]!["properties"]!["name"] = "unsupported_" + id; }
                break;
            case "resource-rename":
                spec["resources"]!["renamed"] = spec["resources"]!["db"]!.DeepClone();
                spec["resources"]!.AsObject().Remove("db");
                spec["resources"]!["app-login"]!["properties"]!["databaseRef"] = "renamed"; break;
            case "resource-remove": spec["resources"]!.AsObject().Remove("app-login"); spec["components"]!.AsObject().Clear(); break;
        }
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host); using var channel = GrpcChannel.ForAddress(host.Urls.Single()); var client = OperatorTestCredentials.Client(channel);
        var probe = await PrepareRefusalProbe(scenario, client, channel);
        var revision = await ImportUpdate(client, envelope);
        var proposal = new CreatePlanRequest() { EnvironmentId = "pilot", Reference = revision, Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = 1 };
        await VerifyPlan(client);
        await VerifyPlan(client);
        await VerifyRefusalProbe(scenario, channel, probe);
        Assert.Equal(history, await ReuseHistory(scenario.Connection));
        await using (var verify = Context(scenario.Connection))
        {
            var deployment = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Equal(1, deployment.DesiredGeneration); Assert.Equal(1, deployment.AppliedGeneration);
        }
        await host.StopAsync();
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var restartedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
        await VerifyPlan(OperatorTestCredentials.Client(restartedChannel));
        await VerifyRefusalProbe(scenario, restartedChannel, probe);
        await restarted.StopAsync();

        async Task VerifyPlan(ManifestOperator.ManifestOperatorClient operatorClient)
        {
            var result = await operatorClient.CreatePlanAsync(proposal);
            if (mutation is "two-pairs-add" or "multiple-additions")
            {
                Assert.Equal(PlanningStatus.Planned, result.Status);
                Assert.Equal(mutation == "two-pairs-add" ? 10 : 2, result.Plan.Operations.Count);
                Assert.Equal(new[] { "app-login", "db" }, result.Plan.ReusedResources.Select(r => r.ResourceId));
                Assert.All(result.Plan.ReusedResources, resource => Assert.Equal(1, resource.SourceGeneration));
                Assert.Equal(PlanningStatus.Current, (await operatorClient.CheckPlanAsync(new() { PlanId = result.Plan.PlanId })).Status);
            }
            else
            {
                Assert.Equal(PlanningStatus.UnsupportedShape, result.Status);
                Assert.Null(result.Plan);
            }
        }
    }

    [Theory]
    [InlineData("missing-management", false)]
    [InlineData("foreign-management", false)]
    [InlineData("missing-output", false)]
    [InlineData("corrupt-output", false)]
    [InlineData("missing-attempt", false)]
    [InlineData("manual-success", false)]
    [InlineData("missing-material", false)]
    [InlineData("foreign-secret", false)]
    [InlineData("wrong-contract", false)]
    [InlineData("missing-slot", false)]
    [InlineData("missing-source", false)]
    [InlineData("missing-registration-and-output", false)]
    [InlineData("missing-management", true)]
    [InlineData("foreign-management", true)]
    [InlineData("missing-output", true)]
    [InlineData("corrupt-output", true)]
    [InlineData("missing-attempt", true)]
    [InlineData("manual-success", true)]
    [InlineData("missing-material", true)]
    [InlineData("foreign-secret", true)]
    [InlineData("wrong-contract", true)]
    [InlineData("missing-slot", true)]
    [InlineData("missing-source", true)]
    [InlineData("corrupt-material", true)]
    public async Task Resource_reuse_missing_corrupt_and_foreign_original_evidence_never_advances(string fault, bool afterCommit)
    {
        var scenario = await Prepare(full: true, render: true); await AccessReady(scenario); await AccessExecute(scenario);
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"],
            services =>
            {
                if (fault == "missing-registration-and-output")
                    foreach (var registration in services.Where(x => x.ServiceType == typeof(IExternalOperationOutputContract) &&
                        x.ImplementationType == typeof(PostgreSqlApplicationConnectionContract)).ToArray()) services.Remove(registration);
            });
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host); using var channel = GrpcChannel.ForAddress(host.Urls.Single()); var client = OperatorTestCredentials.Client(channel);
        var revision = await ImportUpdate(client, UpdateEnvelope(scenario, 2));
        DurablePlanSummary? plan = afterCommit ? await UpdatePlan(client, revision, 1) : null;
        if (plan is not null) Assert.Equal(CommitStatus.Committed, (await client.CommitPlanAsync(new() { PlanId = plan.PlanId })).Status);
        if (fault == "foreign-management")
            await DamageManagementAsync(scenario, "app-login", fact => fact with { Environment = Guid.Parse("00000000-0000-0000-0000-000000000001"u8) });
        else if (fault == "missing-source")
            await DamageManagementAsync(scenario, "app-login", fact => fact with { Generation = 999 });
        else await Sql(scenario.Connection, "SET session_replication_role = replica; " + (fault switch
        {
            "missing-management" => "DELETE FROM resource_management WHERE resource_local_id = 'app-login'",
            "missing-output" or "missing-registration-and-output" => "DELETE FROM operation_outputs WHERE operation_id = 'app-login-access'",
            "corrupt-output" => "UPDATE operation_outputs SET payload = '{}' WHERE operation_id = 'app-login-access'",
            "missing-attempt" => "DELETE FROM durable_create_operation_attempts WHERE operation_id = 'app-login-access'",
            "manual-success" => "UPDATE durable_create_operation_attempts SET outcome = 'Uncertain' WHERE operation_id = 'db-create'",
            "foreign-secret" => "UPDATE secrets SET application_record_id = '00000000-0000-0000-0000-000000000001' WHERE resource_local_id = 'app-login'",
            "wrong-contract" => "UPDATE operation_outputs SET output_contract = 'sample.wrong-output/v1' WHERE operation_id = 'app-login-access'",
            "missing-slot" => "DELETE FROM generated_credential_slots",
            "corrupt-material" => "UPDATE secret_payloads SET bytes = decode(repeat('00', 43), 'hex') WHERE secret_version_id IN (SELECT version_id FROM generated_credential_slots)",
            _ => "DELETE FROM secret_payloads WHERE secret_version_id IN (SELECT version_id FROM generated_credential_slots)"
        }));
        var history = await ReuseHistory(scenario.Connection);
        if (afterCommit)
        {
            var execution = await client.ExecuteGenerationAsync(new() { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = 2 });
            Assert.Equal(GenerationExecutionStatus.InputUnavailable, execution.Status);
            Assert.Equal(1, execution.Progress.AppliedGeneration);
        }
        else
        {
            var proposal = new CreatePlanRequest() { EnvironmentId = "pilot", Reference = revision, Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = 1 };
            Assert.Equal(PlanningStatus.PlanInputUnavailable, (await client.CreatePlanAsync(proposal)).Status);
        }
        Assert.Equal(history, await ReuseHistory(scenario.Connection));
        await using var verify = Context(scenario.Connection); var owner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
        Assert.Equal(afterCommit ? 2 : 1, owner.DesiredGeneration); Assert.Equal(1, owner.AppliedGeneration);
        await host.StopAsync();
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Resource_reuse_competing_commits_wait_on_real_database_lock_then_have_one_atomic_winner(bool mixed, bool pair)
    {
        var scenario = await Prepare(full: true, render: true); await AccessReady(scenario); await AccessExecute(scenario);
        var history = await ReuseHistory(scenario.Connection);
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host); using var channel = GrpcChannel.ForAddress(host.Urls.Single()); var client = OperatorTestCredentials.Client(channel);
        var revision = await ImportUpdate(client, pair ? IndependentEnvelope(scenario, 2, "pair_race_" + Guid.NewGuid().ToString("N")) : mixed ? MixedEnvelope(scenario, 2, "mixed_race_" + Guid.NewGuid().ToString("N")) : UpdateEnvelope(scenario, 2));
        var first = pair ? await IndependentPlan(client, revision, 1, host.Urls.Single(), 5) : await UpdatePlan(client, revision, 1, created: mixed ? 1 : 0);
        var second = pair ? await IndependentPlan(client, revision, 1, host.Urls.Single(), 5) : await UpdatePlan(client, revision, 1, created: mixed ? 1 : 0);
        Assert.NotEqual(first.PlanId, second.PlanId);
        // Existing-deployment commits serialize within a Host. Use another Host to test the shared catalog lock.
        await using var peerHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(peerHost);
        using var peerChannel = GrpcChannel.ForAddress(peerHost.Urls.Single());
        var peer = OperatorTestCredentials.Client(peerChannel);
        var lockKey = $"haby-deployment:{Guid.Parse(scenario.Plan.Inputs.Environment.ToString()):N}:{Guid.Parse(scenario.Plan.Inputs.Revision.ApplicationRecordId.ToString()):N}";
        await using var blocker = new NpgsqlConnection(scenario.Connection); await blocker.OpenAsync(); await using var tx = await blocker.BeginTransactionAsync();
        await using (var hold = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1, 0))", blocker, tx))
        { hold.Parameters.AddWithValue(lockKey); await hold.ExecuteNonQueryAsync(); }
        var one = client.CommitPlanAsync(new() { PlanId = first.PlanId }).ResponseAsync;
        var two = peer.CommitPlanAsync(new() { PlanId = second.PlanId }).ResponseAsync;
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using (var observer = new NpgsqlConnection(scenario.Connection))
        {
            await observer.OpenAsync(deadline.Token);
            while (true)
            {
                await using var waiting = new NpgsqlCommand("SELECT count(*) FROM pg_locks WHERE locktype = 'advisory' AND NOT granted AND database = (SELECT oid FROM pg_database WHERE datname = current_database())", observer);
                if ((long)(await waiting.ExecuteScalarAsync(deadline.Token))! >= 2) break;
                Assert.False(one.IsCompleted); Assert.False(two.IsCompleted);
                await Task.Delay(10, deadline.Token);
            }
        }
        await tx.CommitAsync();
        var results = await Task.WhenAll(one, two);
        Assert.Single(results, x => x.Status == CommitStatus.Committed); Assert.Single(results, x => x.Status == CommitStatus.PlanStale);
        await using var verify = Context(scenario.Connection);
        Assert.Equal(2, await verify.DeploymentGenerations.CountAsync()); Assert.Equal(2, await verify.DeploymentPlanCommits.CountAsync());
        var owner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync(); Assert.Equal(2, owner.DesiredGeneration); Assert.Equal(1, owner.AppliedGeneration);
        if (!mixed && !pair) Assert.Equal(history, await ReuseHistory(scenario.Connection));
        Assert.Equal(pair ? 10 : mixed ? 6 : 5, await verify.DurableOperations.CountAsync());
        Assert.Equal(5, await verify.DurableOperationAttempts.CountAsync());
        Assert.Equal(pair ? 4 : mixed ? 3 : 2, await verify.ResourceManagement.CountAsync());
        await host.StopAsync();
    }

}
