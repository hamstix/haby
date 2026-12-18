using System.Collections.Concurrent;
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
    public async Task Reconfigure_batch_preserves_independent_success_and_retries_only_outstanding_work()
    {
        var registry = new BatchReconfigureRegistry();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(registry);
        await using var host = builder.Build();
        host.MapGrpcService<BatchReconfigureRegistry>();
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
                registry.Reset();
                var partial = await Invoke();
                Assert.Equal(CliApplication.Rejected, partial.Exit);
                Assert.Equal("stale", Result(partial.Output, "owner"));
                Assert.Equal("blocked", Result(partial.Output, "consumer"));
                Assert.Equal("applied", Result(partial.Output, "independent"));
                Assert.DoesNotContain("plan:consumer", registry.Calls);
                Assert.Equal(1, registry.Calls.Count(call => call == "execute:independent"));
                registry.AllowOwner = true;
                var pending = await Invoke();
                Assert.Equal(CliApplication.Rejected, pending.Exit);
                Assert.Equal("pending", Result(pending.Output, "owner"));
                Assert.Equal("blocked", Result(pending.Output, "consumer"));
                Assert.Equal("unchanged", Result(pending.Output, "independent"));
                Assert.Equal(1, registry.Calls.Count(call => call == "submit:owner"));
                registry.OwnerReady = true;
                var resumed = await Invoke();
                Assert.Equal(CliApplication.Success, resumed.Exit);
                Assert.Equal("applied", Result(resumed.Output, "owner"));
                Assert.Equal("applied", Result(resumed.Output, "consumer"));
                Assert.Equal("unchanged", Result(resumed.Output, "independent"));
                Assert.Equal(1, registry.Calls.Count(call => call == "execute:independent"));
                Assert.Equal(1, registry.Calls.Count(call => call == "execute:owner"));
                Assert.Equal(1, registry.Calls.Count(call => call == "execute:consumer"));
                Assert.Equal(1, registry.Calls.Count(call => call == "submit:owner"));
                Assert.Equal(1, registry.Calls.Count(call => call == "inspect:owner"));
                Assert.True(Array.LastIndexOf(registry.Calls.ToArray(), "wait:owner") < Array.IndexOf(registry.Calls.ToArray(), "plan:consumer"));

                registry.Reset();
                registry.AllowOwner = true;
                registry.LoseOwnerSubmitReply = true;
                var uncertain = await Invoke();
                Assert.Equal(CliApplication.TransportError, uncertain.Exit);
                Assert.Equal("failed", Result(uncertain.Output, "owner"));
                Assert.Equal("blocked", Result(uncertain.Output, "consumer"));
                Assert.Equal("applied", Result(uncertain.Output, "independent"));
                Assert.DoesNotContain("private-transport-detail", uncertain.Output + uncertain.Error);
                var inspect = await Invoke();
                Assert.Equal(CliApplication.Rejected, inspect.Exit);
                Assert.Equal("pending", Result(inspect.Output, "owner"));
                Assert.Equal("blocked", Result(inspect.Output, "consumer"));
                Assert.Equal("unchanged", Result(inspect.Output, "independent"));
                Assert.Equal(1, registry.Calls.Count(call => call == "submit:owner"));
                Assert.Equal(1, registry.Calls.Count(call => call == "execute:owner"));

                registry.Reset();
                var outside = await Invoke("--profile", "consumers");
                Assert.Equal(CliApplication.Rejected, outside.Exit);
                Assert.Equal("blocked", Result(outside.Output, "consumer"));
                Assert.Equal("applied", Result(outside.Output, "independent"));
                Assert.DoesNotContain("plan:owner", registry.Calls);

                // Same two independent Workload applications, same starting state and effects.
                // Compare two individually selected invocations to one explicitly selected batch.
                registry.Reset(); registry.AllowOwner = true; registry.OwnerReady = true;
                var start = System.Diagnostics.Stopwatch.StartNew();
                Assert.Equal(0, (await Invoke("--provider", "independent")).Exit);
                Assert.Equal(0, (await Invoke("--provider", "owner")).Exit);
                var sequentialMilliseconds = start.Elapsed.TotalMilliseconds;
                var sequentialCalls = registry.Calls.Count(call => !call.StartsWith("wait:", StringComparison.Ordinal));
                Assert.Equal(2, registry.Calls.Count(call => call == "batchwait"));
                registry.Reset(); registry.AllowOwner = true; registry.OwnerReady = true;
                start.Restart();
                Assert.Equal(0, (await Invoke("--provider", "pair")).Exit);
                var batchMilliseconds = start.Elapsed.TotalMilliseconds;
                var batchCalls = registry.Calls.Count(call => !call.StartsWith("wait:", StringComparison.Ordinal));
                Assert.Equal(1, registry.Calls.Count(call => call == "batchwait"));
                Assert.Equal(2, registry.Calls.Count(call => call.StartsWith("execute:", StringComparison.Ordinal)));
                Assert.Equal(12, sequentialCalls);
                Assert.Equal(10, batchCalls);
                Console.WriteLine(FormattableString.Invariant($"Reconfigure matched two Workloads: independent requests {sequentialCalls}, {sequentialMilliseconds:F3} ms; batch requests {batchCalls}, {batchMilliseconds:F3} ms."));

                Task<(int Exit, string Output, string Error)> Invoke(params string[] selector) => RunProfileCommandAsync(
                    ["reconfigure", .. (selector.Length == 0 ? new[] { "--all" } : selector), "--config", config, "-o", "json"], executable);
            }
        }
        finally { File.Delete(config); }

        static string? Result(string text, string application)
        {
            using var json = JsonDocument.Parse(text);
            return json.RootElement.GetProperty("data"u8).GetProperty("applications"u8).EnumerateArray()
                .Single(item => item.GetProperty("application"u8).GetString() == application).GetProperty("status"u8).GetString();
        }
    }

    private sealed class BatchReconfigureRegistry : ManifestOperator.ManifestOperatorBase
    {
        internal ConcurrentQueue<string> Calls { get; } = new();
        internal bool AllowOwner { get; set; }
        internal bool OwnerReady { get; set; }
        internal bool LoseOwnerSubmitReply { get; set; }
        private readonly ConcurrentDictionary<string, long> applied = new();
        private readonly ConcurrentDictionary<string, long> submitted = new();
        private static readonly string[] Names = ["consumer", "independent", "owner"];
        private static string Id(string application, int kind) => $"019a2b70-1234-7123-8123-123456789a{Array.IndexOf(Names, application) + 1}{kind}";
        internal void Reset()
        {
            Calls.Clear();
            applied.Clear();
            submitted.Clear();
            AllowOwner = false;
            OwnerReady = false;
            LoseOwnerSubmitReply = false;
        }

        public override Task<PreviewReconfigureReply> PreviewReconfigure(PreviewReconfigureRequest request, ServerCallContext context)
        {
            Assert.Equal("pilot", request.Environment);
            Calls.Enqueue("preview");
            var selection = request.All ? Names : request.Profile == "consumers" ? ["consumer", "independent"] :
                request.Provider == "pair" ? ["independent", "owner"] : request.Provider is "independent" or "owner" ? [request.Provider] : throw new InvalidDataException();
            var reply = new PreviewReconfigureReply { Status = ReconfigureImpactStatus.Found };
            reply.Applications.AddRange(selection.Select(name => new ReconfigureApplicationImpact
            {
                ApplicationId = name,
                DeploymentId = Id(name, 3),
                TargetRevision = new() { ApplicationRecordId = Id(name, 2), RevisionNumber = 4 },
                SelectionToken = new string('a', 64),
                Owners = { name == "consumer" ? new[] { new ReconfigureOwnerExpectation
                    { ApplicationId = "owner", DeploymentId = Id("owner", 3), AppliedGeneration = applied.GetValueOrDefault("owner", 6), RequiresRefresh = request.Profile == "consumers" } } : [] },
                AppliedGeneration = applied.GetValueOrDefault(name, 6),
                DesiredGeneration = submitted.GetValueOrDefault(name, applied.GetValueOrDefault(name, 6)),
                Action = applied.ContainsKey(name) ? ReconfigureImpactAction.Current : submitted.ContainsKey(name) ? ReconfigureImpactAction.Pending : ReconfigureImpactAction.Refresh
            }));
            return Task.FromResult(reply);
        }

        public override Task<PlanningReply> CreatePlan(CreatePlanRequest request, ServerCallContext context)
        {
            var name = request.InstalledApplicationId;
            Assert.Contains(name, Names);
            Calls.Enqueue("plan:" + name);
            Assert.NotNull(request.ReconfigureExpectation);
            Assert.Equal(Id(name, 3), request.ReconfigureExpectation.DeploymentId);
            Assert.Equal(6, request.ReconfigureExpectation.AppliedGeneration);
            Assert.Equal(Id(name, 2), request.ReconfigureExpectation.Revision.ApplicationRecordId);
            Assert.Equal(new string('a', 64), request.ReconfigureExpectation.SelectionToken);
            if (name == "consumer")
            {
                Assert.Equal(7, applied.GetValueOrDefault("owner"));
                var expected = Assert.Single(request.ReconfigureExpectation.Owners);
                Assert.Equal("owner", expected.ApplicationId);
                Assert.Equal(7, expected.AppliedGeneration);
                Assert.Equal(Id("owner", 3), expected.DeploymentId);
            }
            else Assert.Empty(request.ReconfigureExpectation.Owners);
            if (name == "owner" && !AllowOwner) return Task.FromResult(new PlanningReply { Status = PlanningStatus.PlanStale });
            Assert.False(applied.ContainsKey(name));
            return Task.FromResult(new PlanningReply
            {
                Status = PlanningStatus.Planned,
                Plan = new()
                {
                    PlanId = Id(name, 1),
                    EnvironmentId = "pilot",
                    Reference = new() { ApplicationRecordId = Id(name, 2), RevisionNumber = 4 },
                    Precondition = PlanningPrecondition.ExpectedGeneration,
                    ExpectedGeneration = 6
                }
            });
        }

        public override Task<CommitReply> CommitPlan(PlanRequest request, ServerCallContext context)
        {
            var name = Names.Single(name => Id(name, 1) == request.PlanId);
            Calls.Enqueue("commit:" + name);
            return Task.FromResult(new CommitReply
            {
                Status = CommitStatus.Committed,
                Commit = new() { PlanId = request.PlanId, DeploymentId = Id(name, 3), Generation = 7 }
            });
        }

        public override Task<GenerationExecutionReply> ExecuteGeneration(GenerationRequest request, ServerCallContext context)
        {
            var name = Names.Single(name => Id(name, 3) == request.DeploymentId);
            Assert.Equal(7, request.Generation);
            Calls.Enqueue("execute:" + name);
            var separate = name != "consumer";
            var progress = new GenerationProgress
            {
                DeploymentId = request.DeploymentId,
                Generation = 7,
                DesiredGeneration = 7,
                RequiresSeparateWorkloadAdvance = separate
            };
            if (!separate)
            {
                Assert.True(applied.TryAdd(name, 7));
                progress.AppliedGeneration = 7;
            }
            return Task.FromResult(new GenerationExecutionReply
            {
                Status = separate ? GenerationExecutionStatus.ResourcesReady : GenerationExecutionStatus.Succeeded,
                Progress = progress
            });
        }

        public override Task<WorkloadSubmissionReply> SubmitGeneration(GenerationRequest request, ServerCallContext context)
        {
            var name = Names.Single(name => Id(name, 3) == request.DeploymentId);
            Assert.True(submitted.TryAdd(name, request.Generation));
            Calls.Enqueue("submit:" + name);
            if (name == "owner" && LoseOwnerSubmitReply) throw new RpcException(new Status(StatusCode.Unavailable, "private-transport-detail"));
            return Task.FromResult(new WorkloadSubmissionReply
            {
                Outcome = "submitted",
                Progress = new()
                {
                    DeploymentId = request.DeploymentId,
                    Generation = 7,
                    DesiredGeneration = 7,
                    Submission = "submitted",
                    SubmittedId = Id(name, 1),
                    ResourcesReadyId = Id(name, 3),
                    Members = { new WorkloadSubmissionMember { Component = "api", Workload = "main", Submission = "confirmed" } },
                    Completed = 1,
                    Total = 1
                }
            });
        }

        public override Task<CommitReply> GetGeneration(GenerationRequest request, ServerCallContext context)
        {
            var name = Names.Single(name => Id(name, 3) == request.DeploymentId);
            Calls.Enqueue("inspect:" + name);
            Assert.Equal(7, request.Generation);
            Assert.Equal(7, submitted.GetValueOrDefault(name));
            Assert.False(applied.ContainsKey(name));
            var ambiguous = name == "owner" && LoseOwnerSubmitReply;
            var result = new CommitReply
            {
                Status = CommitStatus.Found,
                DesiredGeneration = new()
                {
                    DeploymentId = request.DeploymentId,
                    Generation = 7,
                    EnvironmentId = "pilot",
                    PlanId = Id(name, 1),
                    DesiredPresence = "Present",
                    Reference = new() { ApplicationRecordId = Id(name, 2), RevisionNumber = 4 }
                },
                Progress = new()
                {
                    DeploymentId = request.DeploymentId,
                    Generation = 7,
                    DesiredGeneration = 7,
                    AppliedGeneration = 6,
                    RequiresSeparateWorkloadAdvance = true,
                    ResourcesReady = new() { CheckpointId = Id(name, 3) }
                },
                WorkloadStage = new() { Submission = ambiguous ? "partial" : "submitted", AppliedGeneration = 6 },
                WorkloadSubmission = new()
                {
                    DeploymentId = request.DeploymentId,
                    Generation = 7,
                    DesiredGeneration = 7,
                    AppliedGeneration = 6,
                    Submission = "submitted",
                    SubmittedId = Id(name, 1),
                    ResourcesReadyId = Id(name, 3),
                    Completed = 1,
                    Total = 1,
                    Members = { new WorkloadSubmissionMember { Component = "api", Workload = "main", Submission = "confirmed" } }
                }
            };
            if (ambiguous)
            {
                result.WorkloadSubmission.Submission = "partial";
                result.WorkloadSubmission.ClearSubmittedId();
                result.WorkloadSubmission.Completed = 0;
                result.WorkloadSubmission.Members[0].Submission = "uncertain";
            }
            return Task.FromResult(result);
        }

        public override Task<GenerationBatchReadinessReply> WaitGenerationBatch(GenerationBatchWaitRequest request, ServerCallContext context)
        {
            BatchObservationWire.Validate(request);
            Calls.Enqueue("batchwait");
            var reply = new GenerationBatchReadinessReply { RequestId = request.RequestId, CurrentReady = true, CurrentApplied = true, Total = request.Members.Count };
            foreach (var member in request.Members)
            {
                var name = Names.Single(name => Id(name, 3) == member.DeploymentId);
                Assert.Equal(7, submitted.GetValueOrDefault(name));
                Calls.Enqueue("wait:" + name);
                if (name == "owner" && !OwnerReady)
                {
                    reply.CurrentReady = false; reply.CurrentApplied = false;
                    reply.Members.Add(new GenerationBatchSummary
                    {
                        Member = member,
                        Outcome = BatchReadinessOutcome.Observed,
                        CompletionReason = "not-ready",
                        Stop = BatchReadinessStop.CallLimit
                    });
                    continue;
                }
                Assert.True(applied.TryAdd(name, 7));
                reply.Members.Add(new GenerationBatchSummary()
                {
                    Member = member,
                    Outcome = BatchReadinessOutcome.Observed,
                    CurrentReady = true,
                    OriginalRequestReady = true,
                    CurrentApplied = true,
                    OriginalRequestApplied = true,
                    RetirementCompleted = true,
                    AppliedGeneration = 7,
                    CompletionReason = "applied",
                    Stop = BatchReadinessStop.Complete,
                    RetirementId = Id(name, 2),
                    SubmittedId = Id(name, 1),
                    SavedReadyId = Id(name, 3)
                });
            }
            return Task.FromResult(reply);
        }
    }
}
