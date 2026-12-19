using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Grpc.Core;
using Haby.Operator.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.Cli.Tests;

public sealed partial class CliLoopbackTests
{
    private sealed class RecoveryRegistry : ManifestOperator.ManifestOperatorBase
    {
        internal const string CanonicalAttempt = CliRecoveryTests.CanonicalAttempt;
        internal static int Assignments;
        internal static int Inspections;
        public override Task<ProvisionRecoveryReply> InspectProvisionRecovery(OperationRequest request, ServerCallContext context)
        {
            Interlocked.Increment(ref Inspections);
            var reply = CliRecoveryTests.Reply(ProvisionRecoveryOutcome.Found);
            reply.Inspection.Operation.Key = request.Clone();
            if (request.OperationId.StartsWith("reason-", StringComparison.Ordinal))
                reply.Inspection.Operation.Reason = (OperationReason)int.Parse(request.OperationId[7..], System.Globalization.CultureInfo.InvariantCulture);
            return Task.FromResult(reply);
        }
        public override Task<ProvisionRecoveryReply> AcceptProvisionRecovery(ProvisionRecoveryDecisionRequest request, ServerCallContext context)
        {
            Interlocked.Increment(ref Assignments);
            Assert.True(request.Acknowledged);
            Assert.Equal("environment", request.EnvironmentRecordId);
            Assert.Equal(request.Key.OperationId is "uuid-assignment" or "uuid-retry"
                ? CanonicalAttempt.ToUpperInvariant() : CanonicalAttempt, request.ExpectedAttemptId);
            Assert.Equal(CliRecoveryTests.ObservationId, request.ObservationId);
            Assert.Equal(ProvisionDecisionBasis.OperatorAccepted, request.Basis);
            Assert.Equal("note-secret-sentinel", request.Note);
            if (request.Key.OperationId == "transport") throw new RpcException(new Status(StatusCode.Unavailable, "note-secret-sentinel"));
            var reply = CliRecoveryTests.Reply(request.Key.OperationId switch
            {
                "stale" or "absent" or "unavailable" => ProvisionRecoveryOutcome.Rejected,
                "unsupported" => ProvisionRecoveryOutcome.Unsupported,
                "retry" or "uuid-retry" => ProvisionRecoveryOutcome.AlreadyRecorded,
                _ => ProvisionRecoveryOutcome.Recorded
            });
            if (reply.Receipt is { } receipt) receipt.Key = request.Key.Clone();
            return Task.FromResult(reply);
        }
    }

    [Fact]
    public async Task Recovery_native_and_managed_commands_require_consent_note_and_exact_observation_without_retries()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, 0, l => l.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        await using var host = builder.Build(); host.MapGrpcService<RecoveryRegistry>(); await host.StartAsync();
        var binary = AotBinary(); var endpoint = host.Urls.Single();
        var config = Path.GetTempFileName(); var note = Path.GetTempFileName();
        await File.WriteAllTextAsync(config, "formatVersion: 1\ninstances: {}\ncontexts: {}");
        await File.WriteAllTextAsync(note, "note-secret-sentinel", new UTF8Encoding(false));
        try
        {
            foreach (var format in new[] { "text", "json" })
                foreach (var resource in new[] { "db", "retry", "uuid-assignment", "uuid-retry", "stale", "absent", "unavailable", "unsupported", "transport" })
                {
                    var args = AssignmentArgs(resource);
                    var expected = resource switch { "stale" or "absent" or "unavailable" or "unsupported" => 1, "transport" => 3, _ => 0 };
                    await Run(args, format, expected, assigns: true, inspects: false);
                }
            await Run(["operation", "inspect", "deployment", "1", "db"], "json", 0, false, inspects: true);
            await Run(["operation", "recovery", "inspect", "deployment", "1", "db"], "json", 2, false, inspects: false);
            foreach (var format in new[] { "text", "json" })
                foreach (var number in new[] { 0, 2, 5, 6, 7, 8, 9, 10, 11 })
                    await Run(["operation", "inspect", "deployment", "1", "reason-" + number], format, 0, false, inspects: true);
            var valid = AssignmentArgs("db");
            foreach (var option in new[] { "--acknowledge", "--note-file", "--expected-attempt-id", "--environment-record-id", "--basis", "--observation-id" })
            {
                var args = valid.ToList(); var index = args.IndexOf(option);
                args.RemoveRange(index, option == "--acknowledge" ? 1 : 2);
                await Run([.. args], "json", 2, false, inspects: false);
            }
            await Run([.. valid, "--acknowledge=false"], "json", 2, false, inspects: false);
            foreach (var bytes in new[] { new byte[2049], new byte[] { 0xff, 0xfe, 0xff }, Encoding.UTF8.GetBytes(new string('x', 513)), Array.Empty<byte>() })
            {
                await File.WriteAllBytesAsync(note, bytes);
                await Run(valid, "json", 2, false, inspects: false);
            }

            string[] AssignmentArgs(string resource) => ["operation", "accept", "deployment", "1", resource,
                "--environment-record-id", "environment", "--expected-attempt-id",
                resource is "uuid-assignment" or "uuid-retry" ? RecoveryRegistry.CanonicalAttempt.ToUpperInvariant() : RecoveryRegistry.CanonicalAttempt,
                "--observation-id", CliRecoveryTests.ObservationId, "--acknowledge", "--basis", "operatorAccepted", "--note-file", note];

            async Task Run(string[] args, string format, int exit, bool assigns, bool inspects)
            {
                args = [.. args, "--config", config, "-o", format];
                using var stdout = new StringWriter(); using var stderr = new StringWriter();
                var before = RecoveryRegistry.Assignments;
                var reads = RecoveryRegistry.Inspections;
                var cli = new CliApplication(new FixedEndpoint(endpoint), new GrpcRegistryClientFactory(), stdout, stderr);
                Assert.Equal(exit, await cli.RunAsync(args));
                Assert.Equal(assigns ? 1 : 0, RecoveryRegistry.Assignments - before);
                Assert.Equal(inspects ? 1 : 0, RecoveryRegistry.Inspections - reads);
                Verify(stdout.ToString(), stderr.ToString());
                if (binary is null) return;
                var start = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var arg in args) start.ArgumentList.Add(arg);
                start.Environment["HABY_OPERATOR_URL"] = endpoint;
                before = RecoveryRegistry.Assignments;
                reads = RecoveryRegistry.Inspections;
                using var process = Process.Start(start)!;
                var output = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync();
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(entireProcessTree: true); throw; }
                Assert.Equal(exit, process.ExitCode);
                Assert.Equal(assigns ? 1 : 0, RecoveryRegistry.Assignments - before);
                Assert.Equal(inspects ? 1 : 0, RecoveryRegistry.Inspections - reads);
                Verify(await output, await errors);
                void Verify(string text, string error)
                {
                    Assert.DoesNotContain("note-secret-sentinel", text + error);
                    if (inspects && format == "text") { Assert.Contains("example_db", text); Assert.Contains("Pinned Provider", text); }
                    var resource = args[4];
                    if (resource.StartsWith("reason-", StringComparison.Ordinal))
                    {
                        string?[] spellings = [null, "providerInputUnavailable", "secretUnavailable", "unsupportedShape",
                            "databaseNameInvalid", "connectivity", "conflict", "serverRejected", "uncertainAfterDispatch",
                            "inputInvalid", "inputUnavailable", "handlerUnavailable"];
                        var expectedReason = spellings[int.Parse(resource[7..], System.Globalization.CultureInfo.InvariantCulture)];
                        if (expectedReason is not null) Assert.Contains(expectedReason, text);
                        if (format == "json")
                        {
                            using var json = JsonDocument.Parse(text);
                            var operation = json.RootElement.GetProperty("data").GetProperty("inspection").GetProperty("operation");
                            if (expectedReason is null) Assert.False(operation.TryGetProperty("reason", out _));
                            else Assert.Equal(expectedReason, operation.GetProperty("reason").GetString());
                        }
                    }
                    if (exit >= 2) { Assert.Equal("", text); return; }
                    if (format == "json") { using var document = JsonDocument.Parse(text); Assert.Equal(1, document.RootElement.GetProperty("formatVersion"u8).GetInt32()); }
                }
            }
        }
        finally { File.Delete(note); File.Delete(config); await host.StopAsync(); }
    }
}
