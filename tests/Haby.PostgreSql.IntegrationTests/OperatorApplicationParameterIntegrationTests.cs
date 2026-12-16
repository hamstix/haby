using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Net.Client;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class OperatorHostIntegrationTests
{
    [Fact]
    public async Task Application_parameter_assignments_are_scoped_atomic_versioned_and_restart_safe()
    {
        var connection = await NewDatabaseAsync();
        var args = new[] { "--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
        var scope = new ApplicationParameterScope { Environment = "production", ApplicationId = "parameters-demo", ApplicationVersion = "1" };
        var worker = new ApplicationParameterListRequest { Scope = scope, Component = "worker" };
        RevisionReference secondRevision;
        ApplicationParameterAssignmentVersion confirmed;
        int winningTimeout;
        await using (var host = await ProfileHost(args, new ProfileLog()))
        {
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var anonymous = new ManifestOperator.ManifestOperatorClient(channel);
            await AuthDenied(async () => await anonymous.ListApplicationParametersAsync(worker));
            await AuthDenied(async () => await anonymous.ApplyApplicationParametersAsync(new()
            { Context = ParameterWrite(scope), AssignmentsJson = ByteString.CopyFromUtf8("{}") }));

            await client.CreateEnvironmentAsync(new() { Name = "production" });
            await client.CreateEnvironmentAsync(new() { Name = "staging" });
            var firstRevision = await ImportParameters(client, scope.ApplicationId, "1");
            secondRevision = await ImportParameters(client, scope.ApplicationId, "2");
            await ImportParameters(client, "other-parameters", "1");
            var initial = await client.ListApplicationParametersAsync(worker);
            Assert.Equal(ApplicationParameterStatus.Found, initial.Status);
            Assert.Null(initial.Assignment);
            Assert.Equal(firstRevision, initial.Revision);
            Assert.Equal(300, ParameterValue(initial, "timeout").GetInt32());

            var created = await ApplyParameters(client, scope, """
                {"parameters":{"timeout":120,"batch":{"Size":500},"legacy":true},"components":{"worker":{"parameters":{"timeout":600}}}}
                """);
            Assert.Equal(ApplicationParameterStatus.Created, created.Status);
            Assert.Equal(firstRevision, created.Assignment.CheckedRevision);
            Assert.False(string.IsNullOrWhiteSpace(created.Assignment.Actor));
            var current = await client.ListApplicationParametersAsync(worker);
            Assert.Equal(created.Assignment, current.Assignment);
            Assert.Equal(600, ParameterValue(current, "timeout").GetInt32());
            Assert.Equal(500, ParameterValue(current, "batch").GetProperty("Size"u8).GetInt32());
            Assert.False(ParameterValue(current, "batch").TryGetProperty("Enabled"u8, out _));

            var oldToken = created.Assignment.ConcurrencyToken;
            var invalid = await ApplyParameters(client, scope, """
                {"parameters":{"timeout":900},"components":{"worker":{"parameters":{"timeout":3601}}}}
                """, oldToken);
            Assert.Equal(ApplicationParameterStatus.InvalidValue, invalid.Status);
            var nullValue = await client.SetApplicationParameterAsync(new()
            { Context = ParameterWrite(scope, oldToken), Parameter = "batch", ValueJson = ByteString.CopyFromUtf8("null") });
            Assert.Equal(ApplicationParameterStatus.InvalidRequest, nullValue.Status);
            var duplicate = await ApplyParameters(client, scope, """
                {"parameters":{"batch":{"nested":{"duplicate":1,"duplicate":2}}}}
                """, oldToken);
            Assert.Equal(ApplicationParameterStatus.InvalidRequest, duplicate.Status);
            Assert.Equal(current, await client.ListApplicationParametersAsync(worker));

            var differentEnvironment = scope.Clone(); differentEnvironment.Environment = "staging";
            var differentApp = scope.Clone(); differentApp.ApplicationId = "other-parameters";
            foreach (var independent in new[] { differentEnvironment, differentApp })
            {
                var defaults = await client.ListApplicationParametersAsync(new() { Scope = independent, Component = "worker" });
                Assert.Null(defaults.Assignment);
                Assert.Equal(300, ParameterValue(defaults, "timeout").GetInt32());
            }

            var contenders = await Task.WhenAll(new[] { "121", "122" }.Select(async number =>
                await client.SetApplicationParameterAsync(new()
                { Context = ParameterWrite(scope, oldToken), Parameter = "timeout", ValueJson = ByteString.CopyFromUtf8(number) })));
            Assert.Single(contenders, item => item.Status == ApplicationParameterStatus.Conflict);
            confirmed = Assert.Single(contenders, item => item.Status == ApplicationParameterStatus.Updated).Assignment;
            winningTimeout = contenders[0].Status == ApplicationParameterStatus.Updated ? 121 : 122;
            Assert.NotEqual(oldToken, confirmed.ConcurrencyToken);
        }

        scope.ApplicationVersion = "2";
        await using (var host = await ProfileHost(args, new ProfileLog()))
        {
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var current = await client.ListApplicationParametersAsync(worker);
            Assert.Equal(secondRevision, current.Revision);
            Assert.Equal(confirmed, current.Assignment);
            Assert.Equal(600, ParameterValue(current, "timeout").GetInt32());
            Assert.Equal(500, ParameterValue(current, "batch").GetProperty("Size"u8).GetInt32());
            var orphan = Assert.Single(current.Parameters, item => item.Parameter == "legacy");
            Assert.False(orphan.Declared);
            Assert.False(orphan.HasEffectiveLayer);
            Assert.False(Assert.Single(orphan.Layers).Compatible);
            var reset = await client.ResetApplicationParameterAsync(new()
            { Context = ParameterWrite(scope, confirmed.ConcurrencyToken), Parameter = "legacy" });
            Assert.Equal(ApplicationParameterStatus.Updated, reset.Status);
            Assert.Equal(secondRevision, reset.Assignment.CheckedRevision);
            Assert.Equal(ApplicationParameterStatus.ParameterNotFound, (await client.GetApplicationParameterAsync(new()
            { Selection = worker, Parameter = "legacy" })).Status);
            var cleared = await client.ResetApplicationParameterAsync(new()
            { Context = ParameterWrite(scope, reset.Assignment.ConcurrencyToken), Component = "worker", Parameter = "timeout" });
            Assert.Equal(ApplicationParameterStatus.Updated, cleared.Status);
            var workerNow = await client.GetApplicationParameterAsync(new() { Selection = worker, Parameter = "timeout" });
            Assert.Equal(winningTimeout, ParameterValue(workerNow, "timeout").GetInt32());
            Assert.Equal(ApplicationParameterOrigin.ApplicationAssignment, Assert.Single(workerNow.Parameters).Layers[^1].Origin);
            var unchanged = await client.ResetApplicationParameterAsync(new()
            { Context = ParameterWrite(scope, cleared.Assignment.ConcurrencyToken), Component = "worker", Parameter = "timeout" });
            Assert.Equal(ApplicationParameterStatus.Unchanged, unchanged.Status);
            Assert.Equal(cleared.Assignment, unchanged.Assignment);
            await VerifyParameterNative(host, scope, cleared.Assignment.ConcurrencyToken);

            var factory = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            await using var verify = await factory.CreateDbContextAsync();
            Assert.Equal(1, await verify.ApplicationParameterAssignments.AsNoTracking().CountAsync());
            Assert.Equal(3, await verify.Revisions.AsNoTracking().CountAsync());
            Assert.Empty(await verify.DurablePlans.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.ApplicationDeployments.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.SecretVersions.AsNoTracking().ToArrayAsync());
        }
    }

    private static async Task<RevisionReference> ImportParameters(ManifestOperator.ManifestOperatorClient client, string application, string version)
    {
        var envelope = JsonNode.Parse("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"parameters-demo"},"spec":{
              "parameters":{"timeout":{"type":"integer","minimum":1,"maximum":3600,"default":30},
                "batch":{"type":"object","default":{"Size":100,"Enabled":true}},"legacy":{"type":"boolean"}},
              "components":{"api":{"parameterDefaults":{"timeout":10}},"worker":{"parameterDefaults":{"timeout":300}}}
            }}}
            """u8)!;
        envelope["applicationVersion"] = version;
        envelope["manifest"]!["metadata"]!["id"] = application;
        if (version == "2") envelope["manifest"]!["spec"]!["parameters"]!.AsObject().Remove("legacy");
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        return imported.Created.Revision.Reference;
    }

    private static ApplicationParameterWriteContext ParameterWrite(ApplicationParameterScope scope, string? token = null)
    {
        var context = new ApplicationParameterWriteContext { Scope = scope };
        if (token is null) context.ExpectedAbsence = true;
        else context.ExpectedConcurrencyToken = token;
        return context;
    }

    private static Task<ApplicationParameterWriteReply> ApplyParameters(ManifestOperator.ManifestOperatorClient client,
        ApplicationParameterScope scope, string json, string? token = null) =>
        client.ApplyApplicationParametersAsync(new() { Context = ParameterWrite(scope, token), AssignmentsJson = ByteString.CopyFromUtf8(json) }).ResponseAsync;

    private static JsonElement ParameterValue(ApplicationParameterInspectionReply reply, string name)
    {
        var item = Assert.Single(reply.Parameters, parameter => parameter.Parameter == name);
        Assert.True(item.HasEffectiveLayer);
        using var value = JsonDocument.Parse(item.Layers[item.EffectiveLayer].ValueJson.Memory);
        return value.RootElement.Clone();
    }

    private static async Task VerifyParameterNative(WebApplication host, ApplicationParameterScope scope, string token)
    {
        var binary = Environment.GetEnvironmentVariable("HABY_AOT_CLI_PATH");
        if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrWhiteSpace(binary));
        if (binary is null) return;
        Assert.True(File.Exists(binary));
        var folder = Directory.CreateTempSubdirectory("haby-parameter-");
        var config = Path.Combine(folder.FullName, "config.yaml");
        var file = Path.Combine(folder.FullName, "value.json");
        try
        {
            await File.WriteAllTextAsync(config, $"""
                formatVersion: 1
                currentContext: selected
                instances:
                  local:
                    endpoint: {host.Urls.Single()}
                    token: {OperatorTestCredentials.Credential(host.Urls.Single())}
                contexts:
                  selected:
                    instance: local
                    environmentId: {scope.Environment}
                """);
            await File.WriteAllTextAsync(file, """{"Size":700}""");
            var changed = await Run("updated", 0, "set", "batch", file, "--if-match", token);
            var currentToken = changed.GetProperty("assignment"u8).GetProperty("concurrencyToken"u8).GetString()!;
            var found = await Run("found", 0, "get", "batch");
            Assert.Equal(700, found.GetProperty("parameters"u8)[0].GetProperty("value"u8).GetProperty("Size"u8).GetInt32());
            await Run("conflict", 1, "set", "batch", file, "--if-match", token);
            var reset = await Run("updated", 0, "reset", "batch", "--if-match", currentToken);
            var resetToken = reset.GetProperty("assignment"u8).GetProperty("concurrencyToken"u8).GetString()!;
            await File.WriteAllTextAsync(file, """{"components":{"worker":{"parameters":{"timeout":700}}}}""");
            await Run("updated", 0, "apply", file, "--if-match", resetToken);
            var all = await Run("found", 0, "list", "--component", "worker");
            Assert.Equal("worker", all.GetProperty("component"u8).GetString());
            var timeout = Assert.Single(all.GetProperty("parameters"u8).EnumerateArray(),
                item => item.GetProperty("parameter"u8).GetString() == "timeout");
            Assert.Equal(700, timeout.GetProperty("value"u8).GetInt32());

            async Task<JsonElement> Run(string outcome, int exit, params string[] args)
            {
                var start = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in new[] { "parameter" }.Concat(args).Concat(
                    ["--application", scope.ApplicationId, "--application-version", scope.ApplicationVersion, "--config", config, "-o", "json"]))
                    start.ArgumentList.Add(arg);
                using var process = Process.Start(start)!;
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await process.WaitForExitAsync(deadline.Token); }
                catch { if (!process.HasExited) process.Kill(true); throw; }
                Assert.Equal(exit, process.ExitCode);
                Assert.Empty(await stderr);
                using var json = JsonDocument.Parse(await stdout);
                Assert.Equal(outcome, json.RootElement.GetProperty("outcome"u8).GetString());
                return json.RootElement.GetProperty("data"u8).Clone();
            }
        }
        finally
        {
            File.Delete(file);
            File.Delete(config);
            folder.Delete();
        }
    }
}
