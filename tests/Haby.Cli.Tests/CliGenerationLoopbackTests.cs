using System.Diagnostics;
using System.Net;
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
    private static ResourceStageCheckpointSummary ResourceCheckpoint() => new()
    {
        CheckpointId = "019d0000-0000-7000-8000-000000000001",
        FormatVersion = 2,
        InputFingerprint = "v4:" + new string('A', 64),
        ConfirmedAtUtc = "2026-11-12T00:00:00.0000000+00:00",
        ActiveResources = 1,
        OriginalResults = 1
    };
    private const string AdmittedExecutionId = "019d0000-0000-7000-8000-000000000002";

    private sealed class GenerationRegistry : ManifestOperator.ManifestOperatorBase
    {
        internal static int Executions;
        public override async Task<GenerationExecutionReply> ExecuteGeneration(GenerationRequest request, ServerCallContext context)
        {
            Interlocked.Increment(ref Executions);
            Assert.Equal(1, request.Generation);
            if (request.DeploymentId == "cancel") await Task.Delay(Timeout.Infinite, context.CancellationToken);
            if (request.DeploymentId == "transport")
                throw new RpcException(new Status(StatusCode.Unavailable, "secret-transport-sentinel"));
            var status = Enum.Parse<GenerationExecutionStatus>(request.DeploymentId);
            var reply = new GenerationExecutionReply { Status = status };
            if (status == GenerationExecutionStatus.AlreadyAdmitted)
                reply.ExecutionId = AdmittedExecutionId;
            else if (status is GenerationExecutionStatus.Succeeded or GenerationExecutionStatus.ResourcesReady)
            {
                reply.Progress = new()
                {
                    DeploymentId = "deployment",
                    Generation = 1,
                    DesiredGeneration = 1,
                    ResourcesReady = ResourceCheckpoint(),
                    Completed = 1,
                    Total = 1
                };
                if (status == GenerationExecutionStatus.Succeeded) reply.Progress.AppliedGeneration = 1;
                else reply.Progress.RequiresSeparateWorkloadAdvance = true;
                reply.Progress.Nodes.Add(new GenerationNodeProgress
                {
                    Operation = CliOperationTests.Snapshot(OperationStatus.Succeeded, OperationState.Succeeded).Operation,
                    LastAttemptOutcome = OperationAttemptOutcome.Succeeded
                });
            }
            else if (status is GenerationExecutionStatus.RetryableFailure or GenerationExecutionStatus.Canceled)
            {
                reply.Progress = new() { DeploymentId = "deployment", Generation = 1, DesiredGeneration = 1, Total = 1 };
                reply.Progress.Nodes.Add(new GenerationNodeProgress
                {
                    Operation = CliOperationTests.Snapshot(OperationStatus.RetryableFailure, OperationState.Preparing).Operation,
                    LastAttemptOutcome = OperationAttemptOutcome.FailedBeforeDispatch
                });
                reply.StoppedOperationId = "db";
                reply.StopOutcome = OperationStatus.RetryableFailure;
            }
            return reply;
        }
        public override Task<OperationReply> ExecuteOperation(OperationRequest request, ServerCallContext context) =>
            throw new InvalidOperationException("Generation CLI must not execute individual operations.");
    }

    [Fact]
    public async Task Generation_command_makes_one_RPC_and_native_formats_all_outcomes_without_retries()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        await using var host = builder.Build(); host.MapGrpcService<GenerationRegistry>(); await host.StartAsync();
        var binary = AotBinary();
        var endpoint = host.Urls.Single();
        var config = Path.GetTempFileName();
        await File.WriteAllTextAsync(config, "formatVersion: 1\ninstances: {}\ncontexts: {}");
        try
        {
            foreach (var status in Enum.GetValues<GenerationExecutionStatus>().Where(s => s != GenerationExecutionStatus.Unspecified))
                foreach (var format in new[] { "text", "json" })
                {
                    var exit = status switch
                    {
                        GenerationExecutionStatus.Succeeded or GenerationExecutionStatus.ResourcesReady or GenerationExecutionStatus.AlreadyAdmitted => 0,
                        GenerationExecutionStatus.HandlerUnavailable => 2,
                        GenerationExecutionStatus.Canceled => 3,
                        _ => 1
                    };
                    var args = new[] { "deployment", "generation", "execute", status.ToString(), "1", "--config", config, "-o", format };
                    using var output = new StringWriter(); using var error = new StringWriter();
                    var cli = new CliApplication(new FixedEndpoint(endpoint), new GrpcRegistryClientFactory(), output, error);
                    var callsBefore = GenerationRegistry.Executions;
                    Assert.Equal(exit, await cli.RunAsync(args));
                    Assert.Equal(1, GenerationRegistry.Executions - callsBefore);
                    Verify(output.ToString());
                    Assert.Equal("", error.ToString());
                    if (binary is not null)
                    {
                        var start = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                        foreach (var argument in args) start.ArgumentList.Add(argument);
                        start.Environment["HABY_OPERATOR_URL"] = endpoint;
                        using var process = Process.Start(start)!;
                        var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
                        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(entireProcessTree: true); throw; }
                        Assert.Equal(exit, process.ExitCode); Verify(await stdout);
                        Assert.Equal("", await stderr);
                    }
                    void Verify(string text)
                    {
                        Assert.Contains(GenerationPresentation.Outcome(status), text);
                        if (format != "json")
                        {
                            if (status == GenerationExecutionStatus.AlreadyAdmitted)
                                Assert.Contains("Execution: " + AdmittedExecutionId, text);
                            return;
                        }
                        Assert.EndsWith(Environment.NewLine, text);
                        using var json = JsonDocument.Parse(text);
                        Assert.Equal("deployment generation execute", json.RootElement.GetProperty("command").GetString());
                        Assert.Equal(GenerationPresentation.Outcome(status), json.RootElement.GetProperty("outcome").GetString());
                        if (status == GenerationExecutionStatus.AlreadyAdmitted)
                            Assert.Equal(AdmittedExecutionId, json.RootElement.GetProperty("data").GetProperty("executionId").GetString());
                        if (status == GenerationExecutionStatus.ResourcesReady)
                            Assert.False(json.RootElement.GetProperty("data").GetProperty("progress").TryGetProperty("appliedGeneration", out _));
                        if (status is GenerationExecutionStatus.RetryableFailure or GenerationExecutionStatus.Canceled)
                        {
                            var data = json.RootElement.GetProperty("data");
                            Assert.Equal("retryableFailure", data.GetProperty("stopOutcome").GetString());
                            Assert.False(data.GetProperty("progress").TryGetProperty("appliedGeneration", out _));
                        }
                    }
                }
            foreach (var id in new[] { "transport", "cancel" })
            {
                using var output = new StringWriter(); using var error = new StringWriter();
                using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(300));
                var cli = new CliApplication(new FixedEndpoint(endpoint), new GrpcRegistryClientFactory(), output, error);
                var before = GenerationRegistry.Executions;
                Assert.Equal(3, await cli.RunAsync(["deployment", "generation", "execute", id, "1", "--config", config, "-o", "json"], cancellation.Token));
                Assert.Equal(1, GenerationRegistry.Executions - before);
                Assert.Equal("", output.ToString());
                Assert.Contains("does not prove rollback", error.ToString());
                Assert.Contains("deployment generation get", error.ToString());
                Assert.DoesNotContain("secret-transport-sentinel", error.ToString());
                if (id == "transport" && binary is not null)
                {
                    var start = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                    foreach (var arg in new[] { "deployment", "generation", "execute", id, "1", "--config", config, "-o", "json" }) start.ArgumentList.Add(arg);
                    start.Environment["HABY_OPERATOR_URL"] = endpoint;
                    var nativeBefore = GenerationRegistry.Executions;
                    using var process = Process.Start(start)!;
                    var stdout = process.StandardOutput.ReadToEndAsync();
                    var stderr = process.StandardError.ReadToEndAsync();
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                    try { await process.WaitForExitAsync(timeout.Token); } catch { process.Kill(entireProcessTree: true); throw; }
                    Assert.Equal(3, process.ExitCode);
                    Assert.Equal(1, GenerationRegistry.Executions - nativeBefore);
                    Assert.Equal("", await stdout);
                    var message = await stderr;
                    Assert.Contains("deployment generation get", message);
                    Assert.DoesNotContain("secret-transport-sentinel", message);
                }
            }
        }
        finally { File.Delete(config); await host.StopAsync(); }
    }

    [Fact]
    public void Generation_success_requires_exact_applied_generation_and_all_nodes_succeeded()
    {
        var reply = new GenerationExecutionReply { Status = GenerationExecutionStatus.Succeeded };
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.Progress = new() { Generation = 1, DesiredGeneration = 1, Total = 1, Completed = 1 };
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.Progress.AppliedGeneration = 1;
        reply.Progress.Nodes.Add(new GenerationNodeProgress { Operation = CliOperationTests.Snapshot(OperationStatus.Found, OperationState.Dispatching).Operation });
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.Progress.Nodes[0].Operation.State = OperationState.Succeeded;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.Progress.ResourcesReady = ResourceCheckpoint();
        Assert.Equal(0, GenerationPresentation.Exit(reply));
        foreach (var invalidVersion in new[] { 1, 3 })
        {
            reply.Progress.ResourcesReady.FormatVersion = invalidVersion;
            Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        }
        reply.Progress.ResourcesReady.FormatVersion = 2;
        reply.Status = GenerationExecutionStatus.ResourcesReady;
        reply.Progress.RequiresSeparateWorkloadAdvance = true;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.Progress.Generation = reply.Progress.DesiredGeneration = 2;
        Assert.Equal(0, GenerationPresentation.Exit(reply));
        Assert.Equal(1, GenerationPresentation.Progress(reply.Progress)!.AppliedGeneration);
        reply.Progress.DesiredGeneration = 3;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.Progress.DesiredGeneration = 2;
        reply.Progress.AppliedGeneration = 3;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.Progress.Generation = reply.Progress.DesiredGeneration = 1;
        reply.Progress.ClearAppliedGeneration();
        Assert.Equal(0, GenerationPresentation.Exit(reply));
        reply.Progress.Nodes.Clear();
        reply.Progress.Total = reply.Progress.Completed = 0;
        reply.Progress.ResourcesReady.ActiveResources = reply.Progress.ResourcesReady.OriginalResults = 0;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.ExecutionId = Guid.NewGuid().ToString();
        Assert.Equal(0, GenerationPresentation.Exit(reply));
        reply.Status = GenerationExecutionStatus.AlreadyAdmitted;
        Assert.Equal(0, GenerationPresentation.Exit(reply));
        reply.ClearExecutionId();
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        Assert.Equal(1, GenerationPresentation.Exit(new() { Status = GenerationExecutionStatus.ExecutionInProgress }));

        var retained = new GenerationExecutionReply
        {
            Status = GenerationExecutionStatus.Succeeded,
            ExecutionId = AdmittedExecutionId,
            Progress = new()
            {
                Generation = 3,
                DesiredGeneration = 3,
                AppliedGeneration = 3,
                ConfigurationOnly = true,
                RetainedResources = 6,
                ResourcesReady = ResourceCheckpoint()
            }
        };
        var checkpoint = retained.Progress.ResourcesReady;
        checkpoint.ActiveResources = 0;
        checkpoint.RetainedResources = 6;
        checkpoint.OriginalResults = 15;
        Assert.Equal(0, GenerationPresentation.Exit(retained));

        var invalid = retained.Clone();
        invalid.Progress.ResourcesReady.RetainedResources--;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(invalid));
        invalid = retained.Clone();
        invalid.Progress.ResourcesReady.OriginalResults = 5;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(invalid));
        invalid = retained.Clone();
        invalid.Progress.RequiresSeparateWorkloadAdvance = true;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(invalid));
        invalid = retained.Clone();
        invalid.Progress.RetainedResources = invalid.Progress.ResourcesReady.RetainedResources = 0;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(invalid));
        invalid.Progress.ResourcesReady.OriginalResults = 0;
        Assert.Equal(0, GenerationPresentation.Exit(invalid));
    }

    [Fact]
    public void Superseded_generation_preserves_metadata_without_claiming_selected_applied_success()
    {
        var reply = new GenerationExecutionReply
        {
            Status = GenerationExecutionStatus.InputUnavailable,
            Progress = new() { Generation = 1, DesiredGeneration = 2, AppliedGeneration = 2, SupersededByGeneration = 2, Total = 1 }
        };
        reply.Progress.Nodes.Add(new GenerationNodeProgress { Operation = CliOperationTests.Snapshot(OperationStatus.Found, OperationState.Failed).Operation });
        Assert.Equal(2, GenerationPresentation.Progress(reply.Progress)!.SupersededByGeneration);
        Assert.Null(GenerationPresentation.Progress(reply.Progress)!.ResourcesReady);
        Assert.Equal(1, GenerationPresentation.Exit(reply));
        reply.Status = GenerationExecutionStatus.Succeeded;
        reply.Progress.Completed = 1;
        reply.Progress.Nodes[0].Operation.State = OperationState.Succeeded;
        reply.Progress.ResourcesReady = ResourceCheckpoint();
        // GetGeneration is outside the live execution scope, including for previously submitted Workloads.
        reply.Progress.DeploymentId = AdmittedExecutionId;
        reply.Progress.Nodes[0].Operation.Key.DeploymentId = AdmittedExecutionId;
        Assert.False(reply.Progress.RequiresSeparateWorkloadAdvance);
        Assert.Equal(reply.Progress.ResourcesReady.CheckpointId, GenerationPresentation.Progress(reply.Progress)!.ResourcesReady!.CheckpointId);
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.Progress.ResourcesReady.FormatVersion = 1;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Progress(reply.Progress));
        reply.Progress.ResourcesReady = ResourceCheckpoint();
        reply.Progress.Nodes.Clear();
        reply.Progress.Completed = reply.Progress.Total = 0;
        reply.Progress.ResourcesReady.ActiveResources = reply.Progress.ResourcesReady.OriginalResults = 0;
        Assert.NotNull(GenerationPresentation.Progress(reply.Progress)!.ResourcesReady);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, false)]
    [InlineData(3, false)]
    [InlineData(2, true)]
    public void Supersession_metadata_rejects_invalid_lineage_or_a_fabricated_completion_checkpoint(long successor, bool checkpoint)
    {
        var progress = new GenerationProgress { Generation = 1, DesiredGeneration = 2, AppliedGeneration = 2, SupersededByGeneration = successor };
        if (checkpoint) progress.ResourcesReady = ResourceCheckpoint();
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Progress(progress));
    }

    [Fact]
    public void Mixed_completed_nodes_cannot_hide_missing_aggregate_reuse_completion()
    {
        var reply = new GenerationExecutionReply
        {
            Status = GenerationExecutionStatus.Succeeded,
            Progress = new() { Generation = 2, DesiredGeneration = 2, AppliedGeneration = 1, ReusedResources = 2, Total = 1, Completed = 1 }
        };
        reply.Progress.Nodes.Add(new GenerationNodeProgress { Operation = CliOperationTests.Snapshot(OperationStatus.Succeeded, OperationState.Succeeded).Operation });
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.Status = GenerationExecutionStatus.InputUnavailable;
        Assert.Equal(1, GenerationPresentation.Exit(reply));
        reply.Status = GenerationExecutionStatus.Succeeded; reply.Progress.AppliedGeneration = 2;
        reply.Progress.ResourcesReady = ResourceCheckpoint();
        Assert.Equal(0, GenerationPresentation.Exit(reply));
    }

    [Fact]
    public void Reuse_only_success_requires_explicit_reuse_and_an_applied_target_without_fake_nodes()
    {
        var reply = new GenerationExecutionReply
        {
            Status = GenerationExecutionStatus.Succeeded,
            Progress = new() { Generation = 2, DesiredGeneration = 2, AppliedGeneration = 1, ReusedResources = 2 }
        };
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
        reply.Progress.AppliedGeneration = 2;
        reply.Progress.ResourcesReady = ResourceCheckpoint();
        Assert.Equal(0, GenerationPresentation.Exit(reply));
        Assert.Equal(2, GenerationPresentation.Progress(reply.Progress)!.ReusedResources);
        reply.Progress.ReusedResources = 0;
        Assert.Throws<InvalidDataException>(() => GenerationPresentation.Exit(reply));
    }
}
