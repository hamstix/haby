using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Configuration.Contracts;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ApplicationConfigurationTests
{
    [Fact]
    public async Task Developer_pull_uses_one_current_Applied_snapshot_for_three_components_and_checks_live_authority()
    {
        var scenario = await Prepare(full: true, render: true, configureManifest: envelope =>
        {
            var components = envelope["manifest"]!["spec"]!["components"]!;
            components["compiler"] = components["worker"]!.DeepClone();
        });
        var clock = new DeliveryClock();
        var trap = new DeliveryReadTrap();
        var logs = new DeliveryLogs();
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], services => services.AddSingleton<TimeProvider>(clock)
                .AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(trap))
                .AddLogging(logging => logging.AddProvider(logs).SetMinimumLevel(LogLevel.Information)));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var admin = OperatorTestCredentials.Client(channel);
        var delivery = new DeveloperConfigurationDelivery.DeveloperConfigurationDeliveryClient(channel);
        var legacy = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
        var request = new PullDeveloperConfigurationRequest { Environment = "pilot", Application = DocumentRequest(scenario).ApplicationId };
        request.Documents.AddRange(new[] { "api", "worker", "compiler" }.Select(c => new DeveloperDocumentSelection { Component = c, Document = "settings" }));
        var issued = await admin.CreateDeveloperAccessAsync(new()
        { Environment = request.Environment, ExpiresAtUtc = clock.Now.AddHours(1).ToString("O") });
        Assert.NotNull(issued.Grant);
        Assert.True(issued.HasCredential);
        Assert.False(issued.ToString().Contains(issued.Credential, StringComparison.Ordinal));
        var headers = Bearer(issued.Credential);
        await Refused(request, headers, StatusCode.FailedPrecondition);
        await AssertOperatorAndRuntimeRemainSeparate();

        Assert.Equal(GenerationExecutionStatus.Succeeded, (await admin.ExecuteGenerationAsync(new()
        { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = 1 })).Status);
        // Developer access must never create missing configuration documents.
        await Refused(request, headers, StatusCode.FailedPrecondition);
        await using (var verify = Context(scenario.Connection))
            Assert.Empty(await verify.ConfigurationDocuments.AsNoTracking().ToArrayAsync());
        await Materialize();
        var first = await delivery.PullDeveloperAsync(request, headers);
        var password = await CheckGeneration(first, 1, "Information", 30);
        await Denied(legacy, first.Documents[0].RevisionId, issued.Credential);
        var operatorView = await admin.GetConfigurationAsync(DocumentRequest(scenario));
        Assert.False(operatorView.ToString().Contains(password, StringComparison.Ordinal));

        var revision = await SelectConfigurationRevision(admin, scenario, 2);
        var plan = await UpdatePlan(admin, revision, 1);
        Assert.Equal(CommitStatus.Committed, (await admin.CommitPlanAsync(new() { PlanId = plan.PlanId })).Status);
        var pending = await delivery.PullDeveloperAsync(request, headers);
        Assert.True(first.Equals(pending));
        Assert.Equal(GenerationExecutionStatus.Succeeded, (await admin.ExecuteGenerationAsync(new()
        { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = 2 })).Status);
        await Refused(request, headers, StatusCode.FailedPrecondition);
        await Materialize();
        var second = await delivery.PullDeveloperAsync(request, headers);
        Assert.True(password == await CheckGeneration(second, 2, "Debug", 40));
        Assert.Equal(6, first.Documents.Concat(second.Documents).Select(d => d.RevisionId).Distinct().Count());

        var missing = request.Clone();
        missing.Documents[^1].Document = "missing";
        await Refused(missing, headers, StatusCode.FailedPrecondition);
        var wrong = request.Clone();
        wrong.Environment = "outside";
        trap.Enabled = true;
        await Refused(wrong, headers, StatusCode.PermissionDenied);
        var expired = await admin.CreateDeveloperAccessAsync(new()
        { Environment = request.Environment, ExpiresAtUtc = clock.Now.AddMinutes(1).ToString("O") });
        Assert.NotNull(expired.Grant);
        clock.Now = clock.Now.AddMinutes(2);
        await Refused(request, Bearer(expired.Credential), StatusCode.PermissionDenied);
        var revoked = await admin.RevokeDeveloperAccessAsync(new() { GrantId = issued.Grant.GrantId });
        Assert.True(revoked.Grant.HasRevokedAtUtc);
        Assert.False(revoked.HasCredential);
        await Refused(request, headers, StatusCode.PermissionDenied);
        var confidentialLogEntry = logs.Lines.Any(line => line.Contains(issued.Credential, StringComparison.Ordinal) ||
            line.Contains(expired.Credential, StringComparison.Ordinal) || line.Contains(password, StringComparison.Ordinal));
        Assert.False(confidentialLogEntry);
        Assert.Contains(logs.Lines, line => line.Contains("Developer configuration pull grant", StringComparison.Ordinal) &&
            line.Contains(issued.Grant.GrantId, StringComparison.Ordinal) && line.Contains("generation 2", StringComparison.Ordinal));
        await host.StopAsync();

        async Task AssertOperatorAndRuntimeRemainSeparate()
        {
            await Refused(request, Bearer(OperatorTestCredentials.Credential(host.Urls.Single())), StatusCode.Unauthenticated);
            using var operatorCall = new ManifestOperator.ManifestOperatorClient(channel)
                .RevokeDeveloperAccessAsync(new() { GrantId = issued.Grant.GrantId }, headers);
            var foreignOperator = await Assert.ThrowsAsync<RpcException>(async () => await operatorCall.ResponseAsync);
            Assert.Equal(StatusCode.Unauthenticated, foreignOperator.StatusCode);
            var runtime = await Assert.ThrowsAsync<RpcException>(async () =>
                await legacy.DeliverRuntimeAsync(new() { BindingId = Guid.NewGuid().ToString("D"), RevisionId = Guid.NewGuid().ToString("D") }, headers));
            Assert.Equal(StatusCode.Unauthenticated, runtime.StatusCode);
        }

        async Task Refused(PullDeveloperConfigurationRequest input, Metadata credential, StatusCode expected)
        {
            var failure = await Assert.ThrowsAsync<RpcException>(async () => await delivery.PullDeveloperAsync(input, credential));
            Assert.Equal(expected, failure.StatusCode);
            Assert.False(failure.ToString().Contains(issued.Credential, StringComparison.Ordinal));
        }

        async Task Materialize()
        {
            var batch = await admin.MaterializeApplicationConfigurationAsync(BatchRequest(scenario));
            Assert.Equal(ConfigurationApplicationStatus.Succeeded, batch.Status);
            Assert.Equal(3, batch.Items.Count);
        }

        async Task<string> CheckGeneration(PullDeveloperConfigurationReply snapshot, int generation, string level, int timeout)
        {
            Assert.Equal(scenario.Commit.DeploymentId.ToString(), snapshot.DeploymentId);
            Assert.Equal(generation, snapshot.Generation);
            Assert.Equal(new[] { "api", "worker", "compiler" }, snapshot.Documents.Select(d => d.Selection.Component));
            string? verified = null;
            foreach (var document in snapshot.Documents)
            {
                using var settings = JsonDocument.Parse(document.Json.Memory);
                var connection = settings.RootElement.GetProperty("PostgreSQL"u8).GetProperty("DefaultConnection"u8).GetProperty("ConnectionString"u8).GetString();
                var login = new NpgsqlConnectionStringBuilder(connection!);
                Assert.Equal(level, settings.RootElement.GetProperty("Logging"u8).GetProperty("Level"u8).GetString());
                Assert.Equal(timeout, login.CommandTimeout);
                Assert.False(string.IsNullOrEmpty(login.Password));
                Assert.False(snapshot.ToString().Contains(login.Password, StringComparison.Ordinal));
                Assert.False(document.ToString().Contains(login.Password, StringComparison.Ordinal));
                verified ??= login.Password;
                Assert.True(verified == login.Password);
                await using var database = new NpgsqlConnection(connection);
                await database.OpenAsync();
                Assert.Equal(scenario.Database, database.Database);
                Assert.Equal(scenario.Role, login.Username);
            }
            return verified!;
        }
    }
}
