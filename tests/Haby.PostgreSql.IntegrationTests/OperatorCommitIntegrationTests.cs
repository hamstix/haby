using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class OperatorHostIntegrationTests
{
    [Fact]
    public async Task Desired_commit_retries_and_competition_survive_Host_restart_without_execution_or_secret_reads()
    {
        var connection = await NewDatabaseAsync();
        using var providerTrap = new TcpListener(IPAddress.Loopback, 0);
        providerTrap.Start();
        var providerPort = ((IPEndPoint)providerTrap.LocalEndpoint).Port;
        var providerContact = providerTrap.AcceptTcpClientAsync();
        const string material = "commit-secret-sentinel";
        await using var setup = new ServiceCollection().AddPostgreSqlManifestCatalog(connection)
            .AddPostgreSqlPlaintextSecretStore().AddPostgreSqlProviderConfigurationCodec()
            .AddPostgreSqlProviderConfigurationStore().AddPostgreSqlProviderAliasStore()
            .AddSingleton<IProviderRevisionPreflight, SeedPreflight>()
            .AddSingleton<ICheckpointProviderCapability, PostgreSqlDatabaseCheckpointCapability>()
            .AddPostgreSqlDurableDeploymentPlanner().BuildServiceProvider();
        await setup.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        var secrets = setup.GetRequiredService<ISecretStore>();
        var environment = await secrets.CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
        var secret = new SecretRef(SecretId.New(), SecretVersionId.New());
        await secrets.CreateAsync(new SecretDefinition(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator), secret, Encoding.UTF8.GetBytes(material), default);
        var configuration = new PostgreSqlProviderConfiguration(PostgreSqlProviderConfiguration.CurrentShapeVersion, "127.0.0.1", providerPort,
            "postgres", "never-connect", secret, PostgreSqlDatabaseCheckpointCapability.ImplementationId, PostgreSqlTransportMode.Disable);
        var providers = setup.GetRequiredService<IProviderConfigurationStore>();
        var instance = await providers.CreateInstanceAsync(environment, configuration, default);
        await providers.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(1), configuration, default);
        await providers.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(2), configuration, default);
        var aliasStore = setup.GetRequiredService<IProviderAliasStore>();
        var alias = ProviderAlias.Create("postgresql.primary");
        var firstBinding = new ProviderAliasBinding(instance, ProviderConfigurationRevisionNumber.Create(1));
        var nextBinding = new ProviderAliasBinding(instance, ProviderConfigurationRevisionNumber.Create(2));
        using var certificate = Certificate();
        var certificatePath = Path.Combine(Path.GetTempPath(), "haby-commit-" + Guid.NewGuid().ToString("N") + ".pfx");
        await File.WriteAllBytesAsync(certificatePath, certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, "test-only"));

        Assert.Equal(ProviderAliasChangeOutcome.Changed,
            (await aliasStore.ChangeAsync(environment, alias, null, firstBinding, "fixture", default)).Outcome);
        // A catalog role can read metadata and write desired state, but cannot read secret material.
        // Startup migrations are already applied by fixture setup; the production Host still checks them.
        var role = "commit_host_" + Guid.NewGuid().ToString("N");
        await using (var admin = new NpgsqlConnection(connection))
        {
            await admin.OpenAsync();
            await new NpgsqlCommand($"CREATE ROLE {role}; GRANT ALL ON SCHEMA public TO {role}; GRANT ALL ON ALL TABLES IN SCHEMA public TO {role}; REVOKE SELECT ON secret_payloads FROM {role}", admin).ExecuteNonQueryAsync();
        }
        var restricted = new NpgsqlConnectionStringBuilder(connection) { Options = "-c role=" + role }.ConnectionString;
        await using (var denied = new NpgsqlConnection(restricted))
        {
            await denied.OpenAsync();
            var error = await Assert.ThrowsAsync<PostgresException>(async () =>
                await new NpgsqlCommand("SELECT * FROM secret_payloads", denied).ExecuteNonQueryAsync());
            Assert.Equal(PostgresErrorCodes.InsufficientPrivilege, error.SqlState);
        }
        DurableCommitSummary original;
        DesiredGenerationSummary generation;
        try
        {
            await using (var host = await StartAsync(restricted, certificatePath))
            {
                Assert.NotNull(host.Services.GetService<ISecretStore>());
                Assert.IsType<ExactProviderRevisionPreflight>(host.Services.GetRequiredService<IProviderRevisionPreflight>());
                Assert.Same(host.Services.GetRequiredService<IDurableOperationExecutor>(),
                    host.Services.GetRequiredService<IDurableOperationExecutor>());
                using var channel = Channel(host, certificate);
                var client = OperatorTestCredentials.Client(channel);
                var imported = await client.ImportAsync(new EnvelopeRequest { OriginalEnvelope = ByteString.CopyFrom(Envelope("durable-commit")) });
                var reference = imported.Created.Revision.Reference;
                async Task<string> Plan() => (await client.CreatePlanAsync(new CreatePlanRequest
                {
                    EnvironmentId = "pilot",
                    Reference = reference,
                    Precondition = PlanningPrecondition.ExpectedAbsence
                })).Plan.PlanId;
                async Task<CommitReply> Commit(string plan) => await client.CommitPlanAsync(new PlanRequest { PlanId = plan },
                    headers: new Grpc.Core.Metadata { { "x-actor-id", "untrusted-client" } });
                var firstPlan = await Plan();
                var unknown = Guid.CreateVersion7().ToString();
                Assert.Equal(CommitStatus.PlanNotFound, (await Commit(unknown)).Status);
                foreach (var malformed in new[] { "", "bad", Guid.NewGuid().ToString(), Guid.CreateVersion7().ToString().ToUpperInvariant() })
                {
                    Assert.Equal(CommitStatus.InvalidRequest, (await Commit(malformed)).Status);
                    Assert.Equal(CommitStatus.InvalidRequest, (await client.GetGenerationAsync(new GenerationRequest { DeploymentId = malformed, Generation = 1 })).Status);
                }
                foreach (var number in new long[] { 0, -1 })
                    Assert.Equal(CommitStatus.InvalidRequest, (await client.GetGenerationAsync(new GenerationRequest { DeploymentId = unknown, Generation = number })).Status);
                Assert.Equal(CommitStatus.GenerationNotFound, (await client.GetGenerationAsync(new GenerationRequest { DeploymentId = unknown, Generation = 1 })).Status);
                await using (var past = new ServiceCollection().AddPostgreSqlManifestCatalog(connection)
                    .AddSingleton<TimeProvider, PastClock>().AddPostgreSqlProviderConfigurationCodec()
                    .AddSingleton<IProviderAliasResolver, PostgreSqlProviderAliasResolver>()
                    .AddSingleton<ICheckpointProviderCapability, PostgreSqlDatabaseCheckpointCapability>()
                    .AddPostgreSqlPlaintextSecretStore().AddPostgreSqlProviderConfigurationStore()
                    .AddPostgreSqlDurableOperationJournal().AddPostgreSqlDurableOperationExecution()
                    .AddPostgreSqlDurableDeploymentPlanner().BuildServiceProvider())
                {
                    var revision = ManifestRevisionRef.Create(ApplicationRecordId.Parse(reference.ApplicationRecordId),
                        ManifestRevisionNumber.Create(reference.RevisionNumber));
                    var expired = (await past.GetRequiredService<PostgreSqlDurableDeploymentPlanner>().CreateDirectPlanAsync(
                        environment, revision, new DeploymentPrecondition.ExpectedAbsence(), "fixture", [], default)).Plan!;
                    Assert.Equal(CommitStatus.Expired, (await Commit(expired.Id.ToString())).Status);
                }
                // Remove only the mutable alias through a fresh setup connection to model unavailable input.
                await using (var mutableSetup = new NpgsqlConnection(connection))
                {
                    await mutableSetup.OpenAsync();
                    await new NpgsqlCommand("DELETE FROM provider_aliases", mutableSetup).ExecuteNonQueryAsync();
                }
                Assert.Equal(CommitStatus.PlanInputUnavailable, (await Commit(firstPlan)).Status);
                var unavailableCheck = await client.GetPlanAsync(new PlanRequest { PlanId = firstPlan });
                Assert.Equal(PlanningStatus.PlanInputUnavailable, unavailableCheck.Status);
                AssertIntendedDatabase(unavailableCheck.Plan);
                Assert.Equal(ProviderAliasChangeOutcome.Changed,
                    (await aliasStore.ChangeAsync(environment, alias, null, nextBinding, "fixture", default)).Outcome);
                var drift = await Commit(firstPlan);
                Assert.Equal(CommitStatus.PlanStale, drift.Status);
                Assert.Equal(CommitPlanStaleReason.FrozenInputsChanged, drift.StaleReason);
                await AssertCommitCatalog(connection, 0);
                firstPlan = await Plan();
                var competingPlan = await Plan();
                var results = await Task.WhenAll(Commit(firstPlan), Commit(competingPlan));
                var accepted = Assert.Single(results, r => r.Status == CommitStatus.Committed);
                Assert.Equal(CommitPlanStaleReason.DeploymentPreconditionChanged, Assert.Single(results, r => r.Status == CommitStatus.PlanStale).StaleReason);
                original = accepted.Commit;
                Assert.Equal(1, original.Generation);
                Assert.StartsWith("operator-grant:", original.TechnicalActorId);
                Assert.DoesNotContain(material, accepted.ToString());
                var retries = await Task.WhenAll(Commit(original.PlanId), Commit(original.PlanId));
                Assert.All(retries, r => { Assert.Equal(CommitStatus.Committed, r.Status); Assert.Equal(original, r.Commit); Assert.Equal(CommitPlanStaleReason.Unspecified, r.StaleReason); });
                // A no-longer-current alias cannot invalidate an existing Plan receipt.
                Assert.Equal(ProviderAliasChangeOutcome.Changed,
                    (await aliasStore.ChangeAsync(environment, alias, nextBinding, firstBinding, "fixture", default)).Outcome);
                Assert.Equal(original, (await Commit(original.PlanId)).Commit);
                var loser = original.PlanId == firstPlan ? competingPlan : firstPlan;
                Assert.Equal(CommitStatus.PlanStale, (await Commit(loser)).Status);
                var staleDescription = await client.GetPlanAsync(new PlanRequest { PlanId = loser });
                Assert.Equal(PlanningStatus.PlanStale, staleDescription.Status);
                AssertIntendedDatabase(staleDescription.Plan);
                generation = (await client.GetGenerationAsync(new GenerationRequest { DeploymentId = original.DeploymentId, Generation = 1 })).DesiredGeneration;
                Assert.Equal(original.PlanId, generation.PlanId);
                Assert.Equal(2, generation.ProviderInputs.Single().ConfigurationRevision);
                Assert.Equal(reference, generation.Reference);
                Assert.Equal("Present", generation.DesiredPresence);
            }
            await using (var restarted = await StartAsync(restricted, certificatePath))
            {
                using var channel = Channel(restarted, certificate);
                var client = OperatorTestCredentials.Client(channel);
                Assert.Equal(original, (await client.CommitPlanAsync(new PlanRequest { PlanId = original.PlanId })).Commit);
                Assert.Equal(generation, (await client.GetGenerationAsync(new GenerationRequest { DeploymentId = original.DeploymentId, Generation = 1 })).DesiredGeneration);
                Assert.Equal(CommitStatus.GenerationNotFound, (await client.GetGenerationAsync(new GenerationRequest { DeploymentId = original.DeploymentId, Generation = 2 })).Status);
                await NativeCommitSmoke(restarted.Urls.Single(), original, material);
            }
            Assert.False(providerContact.IsCompleted, "Desired-state acceptance must never contact a Provider.");
            await AssertCommitCatalog(connection, 1);
        }
        finally { File.Delete(certificatePath); }
    }

    [Fact]
    public async Task Published_native_CLI_imports_plans_commits_and_reads_after_Host_restart_when_supplied()
    {
        var binary = Environment.GetEnvironmentVariable("HABY_AOT_CLI_PATH");
        if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrEmpty(binary));
        if (binary is null) return;
        var connection = await NewDatabaseAsync();
        using var providerTrap = new TcpListener(IPAddress.Loopback, 0);
        providerTrap.Start();
        var providerPort = ((IPEndPoint)providerTrap.LocalEndpoint).Port;
        var providerContact = providerTrap.AcceptTcpClientAsync();
        const string material = "commit-secret-sentinel";
        await using var setup = new ServiceCollection().AddPostgreSqlManifestCatalog(connection)
            .AddPostgreSqlPlaintextSecretStore().AddPostgreSqlProviderConfigurationCodec()
            .AddPostgreSqlProviderConfigurationStore().AddPostgreSqlProviderAliasStore()
            .AddSingleton<IProviderRevisionPreflight, SeedPreflight>()
            .AddSingleton<ICheckpointProviderCapability, PostgreSqlDatabaseCheckpointCapability>()
            .AddPostgreSqlDurableDeploymentPlanner().BuildServiceProvider();
        await setup.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        var secrets = setup.GetRequiredService<ISecretStore>();
        var environment = await secrets.CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
        var secret = new SecretRef(SecretId.New(), SecretVersionId.New());
        await secrets.CreateAsync(new SecretDefinition(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator), secret, Encoding.UTF8.GetBytes(material), default);
        var configuration = new PostgreSqlProviderConfiguration(PostgreSqlProviderConfiguration.CurrentShapeVersion, "127.0.0.1", providerPort,
            "postgres", "never-connect", secret, PostgreSqlDatabaseCheckpointCapability.ImplementationId, PostgreSqlTransportMode.Disable);
        var providers = setup.GetRequiredService<IProviderConfigurationStore>();
        var instance = await providers.CreateInstanceAsync(environment, configuration, default);
        await providers.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(1), configuration, default);
        await providers.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(2), configuration, default);
        var aliasStore = setup.GetRequiredService<IProviderAliasStore>();
        var alias = ProviderAlias.Create("postgresql.primary");
        var firstBinding = new ProviderAliasBinding(instance, ProviderConfigurationRevisionNumber.Create(1));
        var nextBinding = new ProviderAliasBinding(instance, ProviderConfigurationRevisionNumber.Create(2));
        using var certificate = Certificate();
        var certificatePath = Path.Combine(Path.GetTempPath(), "haby-commit-" + Guid.NewGuid().ToString("N") + ".pfx");
        await File.WriteAllBytesAsync(certificatePath, certificate.Export(System.Security.Cryptography.X509Certificates.X509ContentType.Pfx, "test-only"));


        Assert.Equal(ProviderAliasChangeOutcome.Changed,
            (await aliasStore.ChangeAsync(environment, alias, null, firstBinding, "fixture", default)).Outcome);
        var envelope = Path.Combine(Path.GetTempPath(), "haby-native-envelope-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllBytesAsync(envelope, Envelope("native-commit"));
        DurableCommitSummary commit;
        string plan;
        try
        {
            await using (var host = await StartAsync(connection, certificatePath))
            {
                async Task<JsonDocument> Run(params string[] args) => JsonDocument.Parse(await RunNativeCommitCli(binary, host.Urls.Single(), args));
                using var imported = await Run("manifest", "import", envelope);
                var reference = imported.RootElement.GetProperty("data"u8).GetProperty("revision"u8).GetProperty("reference"u8);
                using var planned = await Run("plan", "create", reference.GetProperty("applicationRecordId"u8).GetString()!,
                    reference.GetProperty("revisionNumber"u8).GetInt64().ToString(), "--expected-absence");
                plan = planned.RootElement.GetProperty("data"u8).GetProperty("plan"u8).GetProperty("planId"u8).GetString()!;
                using var accepted = await Run("plan", "commit", plan);
                Assert.Equal("committed", accepted.RootElement.GetProperty("outcome"u8).GetString());
                using var channel = Channel(host, certificate);
                commit = (await OperatorTestCredentials.Client(channel).CommitPlanAsync(new PlanRequest { PlanId = plan })).Commit;
                Assert.Equal(plan, commit.PlanId);
                Assert.StartsWith("operator-grant:", commit.TechnicalActorId);
            }
            await using (var restarted = await StartAsync(connection, certificatePath))
                await NativeCommitSmoke(restarted.Urls.Single(), commit, material);
            Assert.False(providerContact.IsCompleted);
            await AssertCommitCatalog(connection, 1);
        }
        finally { File.Delete(envelope); File.Delete(certificatePath); }
    }

    private static async Task AssertCommitCatalog(string connection, long count)
    {
        await using var check = new NpgsqlConnection(connection);
        await check.OpenAsync();
        foreach (var table in new[] { "application_deployments", "application_deployment_generations", "deployment_plan_commits", "durable_create_operations" })
            Assert.Equal(count, await new NpgsqlCommand("SELECT count(*) FROM " + table, check).ExecuteScalarAsync());
        foreach (var table in new[] { "durable_create_operation_attempts", "postgresql_database_recovery_decisions" })
            Assert.Equal(0L, await new NpgsqlCommand("SELECT count(*) FROM " + table, check).ExecuteScalarAsync());
        Assert.Equal(0L, await new NpgsqlCommand("SELECT count(*) FROM pg_database WHERE datname = 'sample_db'", check).ExecuteScalarAsync());
        if (count == 0) return;
        Assert.Equal(1L, await new NpgsqlCommand("SELECT desired_generation FROM application_deployments", check).ExecuteScalarAsync());
        Assert.Equal(DBNull.Value, await new NpgsqlCommand("SELECT applied_generation FROM application_deployments", check).ExecuteScalarAsync());
        Assert.Equal(1L, await new NpgsqlCommand("SELECT generation FROM application_deployment_generations", check).ExecuteScalarAsync());
        Assert.Equal(1L, await new NpgsqlCommand("SELECT generation FROM deployment_plan_commits", check).ExecuteScalarAsync());
        Assert.Equal("Pending", await new NpgsqlCommand("SELECT state FROM durable_create_operations", check).ExecuteScalarAsync());
        Assert.Equal(0L, await new NpgsqlCommand("SELECT attempt_number FROM durable_create_operations", check).ExecuteScalarAsync());
        Assert.Equal(DBNull.Value, await new NpgsqlCommand("SELECT dispatched_at FROM durable_create_operations", check).ExecuteScalarAsync());
    }

    internal static Task WriteNativeCommitConfiguration(string path, string endpoint, string environment, string? credential = null)
    {
        credential ??= OperatorTestCredentials.Credential(endpoint);
        ArgumentException.ThrowIfNullOrWhiteSpace(credential);
        return File.WriteAllTextAsync(path, $"""
            formatVersion: 1
            currentContext: pilot
            instances:
              local:
                endpoint: {endpoint}
                token: {credential}
            contexts:
              pilot:
                instance: local
                environmentId: {environment}
            """);
    }

    internal static async Task<string> RunNativeCommitCli(string binary, string endpoint, string[] args, int expectedExit = 0, string format = "json", string environment = "pilot", string? credential = null)
    {
        var config = Path.Combine(Path.GetTempPath(), "haby-native-commit-" + Guid.NewGuid().ToString("N") + ".yaml");
        await WriteNativeCommitConfiguration(config, endpoint, environment, credential);
        try
        {
            var start = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in args.Concat(new[] { "--config", config, "-o", format })) start.ArgumentList.Add(argument);
            start.Environment["HABY_OPERATOR_SKIP_TLS_VALIDATION"] = "true";
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(timeout.Token); }
            catch { process.Kill(entireProcessTree: true); throw; }
            Assert.Equal(expectedExit, process.ExitCode);
            Assert.Equal("", await stderr);
            var result = await stdout;
            Assert.DoesNotContain("commit-secret-sentinel", result);
            Assert.DoesNotContain("never-connect", result);
            return result;
        }
        finally { File.Delete(config); }
    }

    private static async Task NativeCommitSmoke(string endpoint, DurableCommitSummary commit, string material)
    {
        var binary = Environment.GetEnvironmentVariable("HABY_AOT_CLI_PATH");
        if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrEmpty(binary));
        if (binary is null) return;
        Assert.True(File.Exists(binary));
        var config = Path.Combine(Path.GetTempPath(), "haby-native-commit-" + Guid.NewGuid().ToString("N") + ".yaml");
        await File.WriteAllTextAsync(config, $"""
            formatVersion: 1
            currentContext: pilot
            instances:
              local:
                endpoint: {endpoint}
                token: {OperatorTestCredentials.Credential(endpoint)}
            contexts:
              pilot:
                instance: local
                environmentId: pilot
            """);
        try
        {
            foreach (var format in new[] { "text", "json" })
                foreach (var args in new string[][]
                {
                    ["plan", "commit", commit.PlanId],
                    ["deployment", "generation", "get", commit.DeploymentId, "1"]
                })
                {
                    var start = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                    foreach (var argument in args.Concat(new[] { "--config", config, "-o", format })) start.ArgumentList.Add(argument);
                    start.Environment["HABY_OPERATOR_SKIP_TLS_VALIDATION"] = "true";
                    using var process = Process.Start(start)!;
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    try { await process.WaitForExitAsync(timeout.Token); }
                    catch { process.Kill(entireProcessTree: true); throw; }
                    Assert.Equal(0, process.ExitCode);
                    Assert.Equal("", await stderr);
                    var text = await stdout;
                    Assert.DoesNotContain(material, text);
                    Assert.DoesNotContain("never-connect", text);
                    Assert.Contains(commit.PlanId, text);
                    Assert.Contains(commit.DeploymentId, text);
                    if (format == "json")
                    {
                        using var json = JsonDocument.Parse(text);
                        var data = json.RootElement.GetProperty("data"u8);
                        Assert.Equal("desiredStateOnly", data.GetProperty("stateMeaning"u8).GetString());
                        var snapshot = data.GetProperty(args[0] == "deployment" ? "desiredGeneration" : "commit");
                        Assert.Equal(commit.PlanId, snapshot.GetProperty("planId"u8).GetString());
                        Assert.Equal(1, snapshot.GetProperty("generation"u8).GetInt64());
                    }
                }
        }
        finally { File.Delete(config); }
    }
}
