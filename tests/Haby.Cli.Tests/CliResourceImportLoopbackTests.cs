using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Haby.Cli;
using Haby.Operator.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.Cli.Tests;

public sealed partial class CliLoopbackTests
{
    private const string ImportApplication = "019d03cf-a000-7000-8000-000000000002";
    private const string ImportPlan = "019d03cf-a000-7000-8000-000000000003";
    private static readonly byte[] ImportPassword = Encoding.UTF8.GetBytes("\ufeffprotected-input\r\n");

    private sealed class ImportRegistry : ManifestOperator.ManifestOperatorBase
    {
        internal int Plans;
        internal int CommitCalls;
        internal string? Refusal;

        public override Task<PlanningReply> CreatePlan(CreatePlanRequest request, ServerCallContext context)
        {
            Plans++;
            Assert.Equal("pilot", request.EnvironmentId);
            Assert.Equal(ImportApplication, request.Reference.ApplicationRecordId);
            Assert.Equal(PlanningPrecondition.ExpectedAbsence, request.Precondition);
            var group = Assert.Single(request.Acquisitions.ReferenceGroups);
            Assert.Equal(["db"], group.Resources);
            Assert.Equal("haby.postgresql.existing-pair-names/v1", group.Input.Format);
            Assert.Equal("login", group.Credential.Slot);
            var protectedInput = Assert.Single(request.Acquisitions.ProtectedInputs);
            Assert.Equal(group.Credential.InputName, protectedInput.Name);
            Assert.True(protectedInput.Material.Span.SequenceEqual(ImportPassword), "Password bytes changed in transport.");
            using var input = JsonDocument.Parse(group.Input.Json);
            Assert.Equal("legacy_db", input.RootElement.GetProperty("databaseName").GetString());
            var plan = new DurablePlanSummary
            {
                PlanId = ImportPlan,
                EnvironmentId = "pilot",
                Reference = request.Reference,
                Precondition = request.Precondition,
                Fingerprint = "fixture",
                IntendedWork = new() { Status = PlanDescriptionStatus.OperationGraph },
                CreatedAtUtc = "2026-11-22T00:00:00Z",
                ExpiresAtUtc = "2026-11-22T01:00:00Z",
                TechnicalActorId = "operator"
            };
            var reply = new PlanningReply { Status = PlanningStatus.Planned, Plan = plan };
            if (Refusal == "unknown") reply.Status = (PlanningStatus)999;
            if (Refusal == "missing-metadata") reply.Plan = null;
            if (Refusal == "wrong-reference") plan.Reference = new() { ApplicationRecordId = ImportApplication, RevisionNumber = 2 };
            return Task.FromResult(reply);
        }

        public override Task<CommitReply> CommitPlan(PlanRequest request, ServerCallContext context)
        {
            Assert.Equal(ImportPlan, request.PlanId);
            if (++CommitCalls % 2 == 1) throw new RpcException(new Status(StatusCode.Unavailable, "unsafe-detail"));
            return Task.FromResult(new CommitReply
            {
                Status = CommitStatus.Committed,
                Commit = new()
                {
                    PlanId = ImportPlan,
                    DeploymentId = ImportApplication,
                    Generation = 1,
                    CommittedAtUtc = "2026-11-22T00:00:00Z",
                    TechnicalActorId = "operator"
                }
            });
        }
    }

    [Fact]
    public async Task Resource_import_plan_preserves_bytes_and_recovers_lost_commit_by_exact_plan_id()
    {
        var registry = new ImportRegistry();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(registry);
        await using var host = builder.Build();
        host.MapGrpcService<ImportRegistry>();
        await host.StartAsync();
        var path = Path.Combine(Path.GetTempPath(), "haby-direct-import-" + Guid.NewGuid().ToString("N") + ".json");
        var config = Path.ChangeExtension(path, ".yaml");
        try
        {
            await File.WriteAllTextAsync(path, """
                {"referenceGroups":[{"resources":["db"],"credential":{"slot":"login","inputName":"credential"},
                "input":{"format":"haby.postgresql.existing-pair-names/v1","input":{"databaseName":"legacy_db"}}}]}
                """);
            await File.WriteAllTextAsync(config, $"""
                formatVersion: 1
                currentContext: pilot
                instances:
                  local:
                    endpoint: {host.Urls.Single()}
                contexts:
                  pilot:
                    instance: local
                    environmentId: pilot
                """);
            foreach (var binary in new[] { null, AotBinary() }.Where((value, index) => index == 0 || value is not null))
            {
                var create = await Invoke(["plan", "create", ImportApplication, "1", "--expected-absence", "--acquisitions", path, "--stdin"], binary, ImportPassword);
                Assert.Equal(0, create.Exit);
                using var review = JsonDocument.Parse(create.Output);
                Assert.Equal(ImportPlan, review.RootElement.GetProperty("data"u8).GetProperty("plan"u8).GetProperty("planId"u8).GetString());
                var lost = await Invoke(["plan", "commit", ImportPlan], binary);
                Assert.Equal(3, lost.Exit);
                var accepted = await Invoke(["plan", "commit", ImportPlan], binary);
                Assert.Equal(0, accepted.Exit);
                using var result = JsonDocument.Parse(accepted.Output);
                Assert.Equal(ImportPlan, result.RootElement.GetProperty("data"u8).GetProperty("commit"u8).GetProperty("planId"u8).GetString());
            }

            foreach (var fault in new[] { "unknown", "missing-metadata", "wrong-reference" })
            {
                registry.Refusal = fault;
                var refused = await Invoke(["plan", "create", ImportApplication, "1", "--expected-absence", "--acquisitions", path, "--stdin"], null, ImportPassword);
                Assert.NotEqual(0, refused.Exit);
                Assert.DoesNotContain(ImportPlan, refused.Output, StringComparison.Ordinal);
            }
            var before = registry.Plans;
            var obsolete = await Invoke(["changeset", "import", "create"], null, ImportPassword);
            Assert.NotEqual(0, obsolete.Exit);
            Assert.Equal(before, registry.Plans);
        }
        finally
        {
            File.Delete(path);
            File.Delete(config);
            await host.StopAsync();
        }

        async Task<(int Exit, string Output)> Invoke(string[] arguments, string? binary, byte[]? protectedInput = null)
        {
            var args = new[] { "--config", config, "-o", "json" }.Concat(arguments).ToArray();
            if (binary is null)
            {
                using var output = new StringWriter();
                using var error = new StringWriter();
                var cli = new CliApplication(new FixedEndpoint(host.Urls.Single()), new GrpcRegistryClientFactory(), output, error,
                    secretTerminal: new SecretInputTests.Terminal(protectedInput ?? []));
                var exit = await cli.RunAsync(args);
                Redacted(output.ToString(), error.ToString());
                return (exit, output.ToString());
            }
            var start = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var argument in args) start.ArgumentList.Add(argument);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            if (protectedInput is not null) await process.StandardInput.BaseStream.WriteAsync(protectedInput);
            process.StandardInput.Close();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try { await process.WaitForExitAsync(deadline.Token); }
            catch { process.Kill(entireProcessTree: true); throw; }
            var text = await stdout;
            Redacted(text, await stderr);
            return (process.ExitCode, text);
        }

        static void Redacted(string output, string error)
        {
            Assert.DoesNotContain("protected-input", output + error, StringComparison.Ordinal);
            Assert.DoesNotContain("unsafe-detail", output + error, StringComparison.Ordinal);
        }
    }
}
