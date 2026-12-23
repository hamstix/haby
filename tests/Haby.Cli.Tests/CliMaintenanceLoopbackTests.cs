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
    [Fact]
    public async Task Maintenance_waits_for_confirmed_rollout_with_same_request_and_surfaces_uncertainty()
    {
        // Shared pure wire options, independent from the transport and server authority.
        var options = new WorkloadMaintenanceRequest { RequestId = Guid.NewGuid().ToString("D"), Action = WorkloadMaintenanceAction.Start };
        Assert.True(options.TryReadOptions(out _, out _));
        options.ExpectedGeneration = 1;
        Assert.False(options.TryReadOptions(out _, out _));
        options.StopReference = Guid.NewGuid().ToString("D");
        Assert.True(options.TryReadOptions(out _, out var stop));
        Assert.Equal(Guid.Parse(options.StopReference), stop);
        options.Action = WorkloadMaintenanceAction.Stop;
        Assert.False(options.TryReadOptions(out _, out _));
        options.ClearStopReference(); options.Action = WorkloadMaintenanceAction.Scale;
        Assert.False(options.TryReadOptions(out _, out _));
        options.Replicas = -1;
        Assert.False(options.TryReadOptions(out _, out _));
        options.Replicas = 10001;
        Assert.False(options.TryReadOptions(out _, out _));
        options.Replicas = 0;
        Assert.True(options.TryReadOptions(out _, out _));
        options.RequestId = "invalid";
        Assert.False(options.TryReadOptions(out _, out _));

        var registry = new MaintenanceRegistry { Mode = "inactive" };
        var inactive = await registry.WaitGeneration(new() { Generation = 7 }, null!);
        var member = new GenerationBatchMember { DeploymentId = Guid.CreateVersion7().ToString("D"), Generation = 7, RequestId = "member" };
        var batch = new GenerationBatchWaitRequest { RequestId = "batch", Members = { member } };
        var summary = new GenerationBatchSummary
        {
            Member = member,
            CurrentApplied = true,
            OriginalRequestApplied = true,
            AppliedGeneration = 7,
            Outcome = BatchReadinessOutcome.Observed,
            CompletionReason = inactive.CompletionReason,
            Stop = BatchReadinessStop.Complete,
            SubmittedId = inactive.SubmittedId,
            SavedReadyId = inactive.SavedReadyId,
            RetirementId = inactive.RetirementId,
            RetirementCompleted = true
        };
        var reply = new GenerationBatchReadinessReply { RequestId = batch.RequestId, CurrentApplied = true, Total = 1, Members = { summary } };
        Assert.Equal(CliApplication.Success, BatchObservationPresentation.Exit(batch, reply));
        inactive.Stop = "Canceled";
        summary.Outcome = BatchReadinessOutcome.Refused;
        summary.ClearSubmittedId();
        summary.ClearSavedReadyId();
        var singleError = Record.Exception(() => ObservationPresentation.Exit(false, inactive));
        var batchError = Record.Exception(() => BatchObservationPresentation.Exit(batch, reply));
        Assert.All(new[] { singleError, batchError }, failure => Assert.IsType<InvalidDataException>(failure));
        inactive.Stop = "Complete";
        inactive.ClearSubmittedId();
        Assert.Throws<InvalidDataException>(() => ObservationPresentation.Exit(false, inactive));
        summary.Outcome = BatchReadinessOutcome.Observed;
        Assert.Throws<InvalidDataException>(() => BatchObservationPresentation.Exit(batch, reply));
        registry.Mode = "pending";
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(registry);
        await using var host = builder.Build();
        host.MapGrpcService<MaintenanceRegistry>();
        await host.StartAsync();
        var config = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(config, $"""
                formatVersion: 1
                currentContext: chosen
                instances:
                  local:
                    endpoint: {host.Urls.Single()}
                contexts:
                  chosen:
                    instance: local
                    environmentId: pilot
                """);
            var binary = AotBinary();
            foreach (var executable in binary is null ? new string?[] { null } : [null, binary])
            {
                registry.Requests.Clear(); registry.Mode = "pending";
                var scaled = await RunProfileCommandAsync(["scale", "orders", "--component", "worker", "--workload", "main", "--replicas", "3", "--config", config, "-o", "json"], executable);
                Assert.Equal(CliApplication.Success, scaled.Exit);
                Assert.Equal(2, registry.Requests.Count);
                var sent = registry.Requests[0];
                Assert.Equal(sent, registry.Requests[1]);
                Assert.Equal("pilot", sent.Environment);
                Assert.Equal("orders", sent.ApplicationId);
                Assert.Equal("worker", sent.Component);
                Assert.Equal("main", sent.Workload);
                Assert.Equal(WorkloadMaintenanceAction.Scale, sent.Action);
                Assert.Equal(3, sent.Replicas);
                using (var json = JsonDocument.Parse(scaled.Output))
                {
                    var data = json.RootElement.GetProperty("data"u8);
                    Assert.Equal(sent.RequestId, data.GetProperty("requestId"u8).GetString());
                    Assert.Equal("completed", data.GetProperty("status"u8).GetString());
                }
                registry.Requests.Clear(); registry.Mode = "uncertain";
                var uncertain = await RunProfileCommandAsync(["restart", "orders", "--component", "worker", "--config", config], executable);
                Assert.Equal(CliApplication.Rejected, uncertain.Exit);
                var request = Assert.Single(registry.Requests);
                Assert.Contains(request.RequestId, uncertain.Output);
                Assert.Contains("maintenance-dispatch-uncertain", uncertain.Output);
                registry.Requests.Clear(); registry.Mode = "lost";
                var lost = await RunProfileCommandAsync(["restart", "orders", "--config", config], executable);
                Assert.Equal(CliApplication.TransportError, lost.Exit);
                Assert.Contains(Assert.Single(registry.Requests).RequestId, lost.Error);
                registry.Requests.Clear(); registry.Mode = "foreign";
                var invalid = await RunProfileCommandAsync(["scale", "orders", "--replicas", "1", "--config", config, "-o", "json"], executable);
                Assert.Equal(CliApplication.TransportError, invalid.Exit);
                Assert.Empty(invalid.Output);
                Assert.Single(registry.Requests);
                registry.Mode = "inactive";
                var applied = await RunProfileCommandAsync(["deployment", "generation", "wait", "019a2b70-1234-7123-8123-123456789abc", "7", "--config", config, "-o", "json"], executable);
                Assert.Equal(CliApplication.Success, applied.Exit);
                using (var json = JsonDocument.Parse(applied.Output))
                {
                    var data = json.RootElement.GetProperty("data"u8);
                    Assert.True(data.GetProperty("currentApplied"u8).GetBoolean());
                    Assert.False(data.GetProperty("currentReady"u8).GetBoolean());
                    Assert.Equal("applied-with-inactive-workload", data.GetProperty("completionReason"u8).GetString());
                    Assert.Equal(1, data.GetProperty("retainedWorkloads"u8).GetInt32());
                    Assert.Single(data.GetProperty("members"u8).EnumerateArray());
                }
                registry.Mode = "inactive-without-retained";
                var invalidApplied = await RunProfileCommandAsync(["deployment", "generation", "wait", "019a2b70-1234-7123-8123-123456789abc", "7", "--config", config, "-o", "json"], executable);
                Assert.Equal(CliApplication.UsageError, invalidApplied.Exit);
                Assert.Empty(invalidApplied.Output);
            }
        }
        finally { File.Delete(config); }
    }

    private sealed class MaintenanceRegistry : ManifestOperator.ManifestOperatorBase
    {
        internal List<WorkloadMaintenanceRequest> Requests { get; } = [];
        internal string Mode { get; set; } = "pending";

        public override Task<GenerationReadinessReply> WaitGeneration(GenerationWaitRequest request, ServerCallContext context)
        {
            var reply = new GenerationReadinessReply
            {
                RequestId = request.RequestId,
                Outcome = "observed",
                CurrentApplied = true,
                OriginalRequestApplied = true,
                CompletionReason = "applied-with-inactive-workload",
                RetirementId = Guid.NewGuid().ToString("D"),
                RetirementCompleted = true,
                AppliedGeneration = request.Generation,
                SubmittedId = Guid.NewGuid().ToString("D"),
                SavedReadyId = Guid.NewGuid().ToString("D"),
                Stop = "Complete",
                Total = 1,
                RetainedWorkloads = Mode == "inactive" ? 1 : 0
            };
            reply.Members.Add(new GenerationReadinessMember
            {
                Subject = "Workload/api/main",
                AttemptId = Guid.NewGuid().ToString("D"),
                DeadlineUtc = DateTimeOffset.UtcNow.ToString("O"),
                Budget = "Active",
                Outcome = "Ready",
                Code = "ready"
            });
            return Task.FromResult(reply);
        }
        public override Task<WorkloadMaintenanceReply> MaintainWorkloads(WorkloadMaintenanceRequest request, ServerCallContext context)
        {
            Requests.Add(request.Clone());
            if (Mode == "lost") throw new RpcException(new Status(StatusCode.Unavailable, "private fixture response"));
            var pending = Mode == "uncertain" || Mode == "pending" && Requests.Count == 1;
            var reply = new WorkloadMaintenanceReply
            {
                RequestId = Mode == "foreign" ? Guid.NewGuid().ToString("D") : request.RequestId,
                Status = pending ? "pending" : "completed",
                DeploymentId = "019a2b70-1234-7123-8123-123456789abc",
                Generation = 7
            };
            reply.Members.Add(new WorkloadMaintenanceMember
            {
                Component = "worker",
                Workload = "main",
                State = pending ? "Dispatched" : "Completed",
                Code = Mode == "uncertain" ? "maintenance-dispatch-uncertain" : pending ? "maintenance-rollout-pending" : "maintenance-confirmed"
            });
            return Task.FromResult(reply);
        }
    }
}
