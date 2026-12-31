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
    public async Task Reconfigure_uses_the_installed_revision_and_stops_before_any_uncertain_repeat()
    {
        var registry = new ReconfigureRegistry();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(registry);
        await using var host = builder.Build();
        host.MapGrpcService<ReconfigureRegistry>();
        await host.StartAsync();
        var config = Path.GetTempFileName();
        var acquisitions = Path.GetTempFileName();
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
            await File.WriteAllTextAsync(acquisitions, """
                {"referenceGroups":[{"resources":["db","app-login"],"input":{"format":"haby.postgresql.existing-pair-names/v1",
                  "input":{"databaseName":"existing_db","loginName":"existing_login","schema":"public"}},
                  "credential":{"slot":"application-password","inputName":"candidate"}}]}
                """);
            var binary = AotBinary();
            foreach (var executable in binary is null ? new string?[] { null } : [null, binary])
            {
                foreach (var selector in new[] { new[] { "--all" }, new[] { "--profile", "logging" }, new[] { "--provider", "primary" }, new[] { "orders", "orders" } })
                {
                    registry.Calls.Clear();
                    var preview = await RunProfileCommandAsync(["reconfigure", .. selector, "--preview", "--config", config, "-o", "json"], executable);
                    Assert.Equal(0, preview.Exit);
                    Assert.Equal(["preview"], registry.Calls);
                    using var document = JsonDocument.Parse(preview.Output);
                    Assert.Equal("refresh", document.RootElement.GetProperty("data"u8).GetProperty("applications"u8)[0].GetProperty("action"u8).GetString());
                }
                registry.Calls.Clear();
                var textPreview = await RunProfileCommandAsync(["reconfigure", "orders", "--preview", "--config", config], executable);
                Assert.Equal(0, textPreview.Exit);
                Assert.Equal(["preview"], registry.Calls);
                Assert.Contains("logging (component) normal", textPreview.Output);
                registry.Calls.Clear();
                var unsupported = await RunProfileCommandAsync(["reconfigure", "orders", "--all", "--config", config], executable);
                Assert.Equal(CliApplication.UsageError, unsupported.Exit);
                Assert.Empty(registry.Calls);

                var desired = await Invoke("workload");
                Assert.Equal(0, desired.Exit);
                Assert.Equal(["plan", "commit", "execute", "submit", "wait"], registry.Calls);
                using (var json = JsonDocument.Parse(desired.Output))
                    Assert.Equal("applied", json.RootElement.GetProperty("data"u8).GetProperty("status"u8).GetString());

                var current = await Invoke("unchanged");
                Assert.Equal(0, current.Exit);
                Assert.Equal(["plan", "commit"], registry.Calls);

                var configured = await Invoke("configuration-only");
                Assert.Equal(0, configured.Exit);
                Assert.Equal(["plan", "commit", "execute"], registry.Calls);

                registry.Calls.Clear();
                var obsolete = await RunProfileCommandAsync(["reconfigure", "orders", "--replace-referenced-login", "app-login",
                    "--expected-applied-generation", "6", "--stdin", "--config", config], executable, "private-renewal-input"u8.ToArray());
                Assert.Equal(CliApplication.UsageError, obsolete.Exit);
                Assert.Empty(registry.Calls);
                Assert.DoesNotContain("private-renewal-input", obsolete.Output + obsolete.Error);

                var originalAcquisitions = await File.ReadAllTextAsync(acquisitions);
                foreach (var invalid in new[]
                {
                    originalAcquisitions.Replace("referenceGroups", "adoptGroups", StringComparison.Ordinal),
                    """{"provisions":["db"]}""",
                    """{"referenceGroups":[{"resources":["db"],"input":{"format":"fixture/v1","input":{}},"credentialless":true}]}""",
                    originalAcquisitions.Replace("\"db\",\"app-login\"", "\"db\",\"db\"", StringComparison.Ordinal),
                    originalAcquisitions.Replace("referenceGroups", "unknown", StringComparison.Ordinal)
                })
                {
                    await File.WriteAllTextAsync(acquisitions, invalid);
                    registry.Calls.Clear();
                    var rejected = await RunProfileCommandAsync(["reconfigure", "orders", "--acquisitions", acquisitions, "--stdin", "--config", config],
                        executable, "private-renewal-input"u8.ToArray());
                    Assert.Equal(CliApplication.UsageError, rejected.Exit);
                    Assert.Empty(registry.Calls);
                    Assert.DoesNotContain("private-renewal-input", rejected.Output + rejected.Error);
                }
                await File.WriteAllTextAsync(acquisitions, originalAcquisitions);
                foreach (var selector in new[] { new[] { "--all" }, new[] { "orders", "billing" }, new[] { "orders", "--preview" } })
                {
                    registry.Calls.Clear();
                    var rejected = await RunProfileCommandAsync(["reconfigure", .. selector, "--acquisitions", acquisitions, "--stdin", "--config", config],
                        executable, "private-renewal-input"u8.ToArray());
                    Assert.Equal(CliApplication.UsageError, rejected.Exit);
                    Assert.Empty(registry.Calls);
                }
                var replacement = await Invoke("replacement");
                Assert.Equal(0, replacement.Exit);
                Assert.Equal(["plan", "commit", "execute"], registry.Calls);
                Assert.DoesNotContain("private-renewal-input", replacement.Output + replacement.Error);
                var ignored = await Invoke("replacement-ignored");
                Assert.Equal(CliApplication.TransportError, ignored.Exit);
                Assert.Equal(["plan", "commit"], registry.Calls);
                Assert.DoesNotContain("private-renewal-input", ignored.Output + ignored.Error);

                var retained = await Invoke("retained-only");
                Assert.Equal(0, retained.Exit);
                Assert.Equal(["plan", "commit", "execute", "submit", "wait"], registry.Calls);
                using (var json = JsonDocument.Parse(retained.Output))
                    Assert.Equal(2, json.RootElement.GetProperty("data"u8).GetProperty("retainedWorkloads"u8).GetInt32());

                var mismatch = await Invoke("selector-mismatch");
                Assert.Equal(CliApplication.Rejected, mismatch.Exit);
                Assert.Equal(["plan"], registry.Calls);
                using (var json = JsonDocument.Parse(mismatch.Output))
                    Assert.Equal("immutableSelectorMismatch", json.RootElement.GetProperty("data"u8).GetProperty("reason"u8).GetString());
                var invalidReason = await Invoke("invalid-reason");
                Assert.Equal(CliApplication.TransportError, invalidReason.Exit);
                Assert.Equal(["plan"], registry.Calls);
                var pending = await Invoke("pending");
                Assert.Equal(1, pending.Exit);
                Assert.Equal(["plan"], registry.Calls);

                var stale = await Invoke("stale");
                Assert.Equal(1, stale.Exit);
                Assert.Equal(["plan", "commit"], registry.Calls);

                var lost = await Invoke("lost");
                Assert.Equal(CliApplication.TransportError, lost.Exit);
                Assert.Equal(["plan", "commit", "execute", "submit"], registry.Calls);
                Assert.DoesNotContain("private-transport-detail", lost.Error);
                Assert.DoesNotContain("private-transport-detail", lost.Output);

                async Task<(int Exit, string Output, string Error)> Invoke(string scenario)
                {
                    registry.Scenario = scenario;
                    registry.Calls.Clear();
                    string[] args = ["reconfigure", "orders", "--config", config, "-o", "json"];
                    return scenario.StartsWith("replacement", StringComparison.Ordinal)
                        ? await RunProfileCommandAsync([.. args, "--acquisitions", acquisitions, "--stdin"],
                            executable, "private-renewal-input"u8.ToArray())
                        : await RunProfileCommandAsync(args, executable);
                }
            }
        }
        finally { File.Delete(config); File.Delete(acquisitions); }
    }

    private class ReconfigureRegistry : ManifestOperator.ManifestOperatorBase
    {
        protected const string Plan = "019a2b70-1234-7123-8123-123456789ab1";
        protected const string Deployment = "019a2b70-1234-7123-8123-123456789ab2";
        protected const string Application = "019a2b70-1234-7123-8123-123456789ab3";
        internal string Scenario { get; set; } = "";
        internal List<string> Calls { get; } = [];

        public override Task<PreviewReconfigureReply> PreviewReconfigure(PreviewReconfigureRequest request, ServerCallContext context)
        {
            Calls.Add("preview");
            Assert.Equal("pilot", request.Environment);
            Assert.Equal(1, (request.All ? 1 : 0) + (request.Applications.Count > 0 ? 1 : 0) + (request.Profile.Length > 0 ? 1 : 0) + (request.Provider.Length > 0 ? 1 : 0));
            Assert.True(request.All || request.Applications.SequenceEqual(["orders"]) || request.Profile == "logging" || request.Provider == "primary");
            return Task.FromResult(new PreviewReconfigureReply
            {
                Status = ReconfigureImpactStatus.Found,
                Applications = { new ReconfigureApplicationImpact { ApplicationId = "orders", AppliedGeneration = 6, DesiredGeneration = 6, Action = ReconfigureImpactAction.Refresh,
                    Components = { new ReconfigureComponentImpact { Component = "api", Action = ReconfigureImpactAction.Current,
                        CurrentProfiles = { new ProfileInspectionSelection { ProfileId = "logging", Scope = "component", Variant = "normal", Revision = 1, Winning = true } } } } } }
            });
        }

        public override Task<PlanningReply> CreatePlan(CreatePlanRequest request, ServerCallContext context)
        {
            Calls.Add("plan");
            Assert.Equal("pilot", request.EnvironmentId);
            Assert.Null(request.Reference);
            Assert.Null(request.Version);
            Assert.Equal("orders", request.InstalledApplicationId);
            Assert.Equal(PlanningPrecondition.Unspecified, request.Precondition);
            Assert.False(request.HasExpectedGeneration);
            if (Scenario.StartsWith("replacement", StringComparison.Ordinal))
            {
                var selected = Assert.Single(request.Acquisitions.ReferenceGroups);
                Assert.Equal(new[] { "db", "app-login" }, selected.Resources);
                Assert.Equal("application-password", selected.Credential.Slot);
                Assert.Equal("candidate", selected.Credential.InputName);
                Assert.Equal("haby.postgresql.existing-pair-names/v1", selected.Input.Format);
                Assert.Equal("candidate", Assert.Single(request.Acquisitions.ProtectedInputs).Name);
                Assert.True(Assert.Single(request.Acquisitions.ProtectedInputs).Material.Span.SequenceEqual("private-renewal-input"u8));
            }
            else Assert.Null(request.Acquisitions);
            if (Scenario == "selector-mismatch") return Task.FromResult(new PlanningReply
            {
                Status = PlanningStatus.UnsupportedShape,
                Reason = PlanningReason.ImmutableSelectorMismatch
            });
            if (Scenario == "pending") return Task.FromResult(new PlanningReply { Status = PlanningStatus.DeploymentPending });
            var reply = new PlanningReply
            {
                Status = PlanningStatus.Planned,
                Plan = new()
                {
                    PlanId = Plan,
                    EnvironmentId = "pilot",
                    Reference = new() { ApplicationRecordId = Application, RevisionNumber = 4 },
                    Precondition = PlanningPrecondition.ExpectedGeneration,
                    ExpectedGeneration = 6
                }
            };
            if (Scenario == "invalid-reason") reply.Reason = PlanningReason.ImmutableSelectorMismatch;
            return Task.FromResult(reply);
        }

        public override Task<CommitReply> CommitPlan(PlanRequest request, ServerCallContext context)
        {
            Calls.Add("commit");
            Assert.Equal(Plan, request.PlanId);
            if (Scenario == "stale") return Task.FromResult(new CommitReply { Status = CommitStatus.PlanStale });
            return Task.FromResult(new CommitReply
            {
                Status = CommitStatus.Committed,
                Commit = new() { PlanId = Plan, DeploymentId = Deployment, Generation = Scenario is "unchanged" or "replacement-ignored" ? 6 : 7 }
            });
        }

        public override Task<GenerationExecutionReply> ExecuteGeneration(GenerationRequest request, ServerCallContext context)
        {
            Calls.Add("execute");
            Assert.Equal(Deployment, request.DeploymentId);
            Assert.Equal(7, request.Generation);
            var configurationOnly = Scenario is "configuration-only" or "replacement";
            var progress = new GenerationProgress
            {
                DeploymentId = Deployment,
                Generation = 7,
                DesiredGeneration = 7,
                RequiresSeparateWorkloadAdvance = !configurationOnly
            };
            if (configurationOnly) progress.AppliedGeneration = 7;
            if (Scenario == "fresh")
            {
                progress.ResourcesReady = ResourceCheckpoint();
                progress.ResourcesReady.ActiveResources = progress.ResourcesReady.OriginalResults = 0;
                progress.ResourcesReady.CheckpointId = Deployment;
            }
            return Task.FromResult(new GenerationExecutionReply
            {
                ExecutionId = Plan,
                Status = configurationOnly ? GenerationExecutionStatus.Succeeded : GenerationExecutionStatus.ResourcesReady,
                Progress = progress
            });
        }

        public override Task<WorkloadSubmissionReply> SubmitGeneration(GenerationRequest request, ServerCallContext context)
        {
            Calls.Add("submit");
            Assert.Equal(Deployment, request.DeploymentId);
            Assert.Equal(7, request.Generation);
            if (Scenario.StartsWith("withdraw-pending", StringComparison.Ordinal))
            {
                var progress = SubmittedProgress();
                progress.Submission = "partial";
                progress.ClearSubmittedId();
                if (Scenario != "withdraw-pending-missing")
                    progress.RemovedWorkloads = Scenario == "withdraw-pending-changed" ? 2 : 1;
                progress.AppliedGeneration = 6;
                if (Scenario == "withdraw-pending-foreign") progress.Generation++;
                if (Scenario == "withdraw-pending-source") progress.AppliedGeneration--;
                if (Scenario == "withdraw-pending-empty") progress.ClearAppliedGeneration();
                if (Scenario == "withdraw-pending-subject") progress.Members[0].Workload = "other";
                if (Scenario == "withdraw-pending-retained") progress.RetainedWorkloads++;
                if (Scenario == "withdraw-pending-none")
                {
                    progress.Members.Clear();
                    progress.Total = progress.Completed = 0;
                }
                if (Scenario == "withdraw-pending-early") progress.SubmittedId = Plan;
                if (Scenario == "withdraw-pending-checkpoint") progress.ResourcesReadyId = Plan;
                if (Scenario == "withdraw-pending-unconfirmed")
                {
                    progress.Completed = 0;
                    progress.Members[0].Submission = "pending";
                }
                return Task.FromResult(new WorkloadSubmissionReply
                {
                    Outcome = "stopped",
                    Progress = progress,
                    Stage = Scenario == "withdraw-pending-stage" ? "Documents" : "Deployment",
                    RequiresInspection = Scenario == "withdraw-pending-inspection",
                    Reason = "release-readiness-pending"
                });
            }
            if (Scenario == "interrupted") return Task.FromResult(new WorkloadSubmissionReply
            {
                Outcome = "stopped",
                RequiresInspection = true,
                Reason = "replacement-vacancy-unconfirmed"
            });
            if (Scenario == "lost") throw new RpcException(new Status(StatusCode.Unavailable, "private-transport-detail"));
            return Task.FromResult(new WorkloadSubmissionReply { Outcome = "submitted", Progress = SubmittedProgress() });
        }

        protected WorkloadSubmissionProgress SubmittedProgress() => new()
        {
            DeploymentId = Deployment,
            Generation = 7,
            DesiredGeneration = 7,
            Submission = "submitted",
            SubmittedId = Plan,
            ResourcesReadyId = Deployment,
            Members = { Scenario == "retained-only" ? [] : new[] { new WorkloadSubmissionMember
                { Component = "api", Workload = "main", Submission = "confirmed" } } },
            Completed = Scenario == "retained-only" ? 0 : 1,
            Total = Scenario == "retained-only" ? 0 : 1,
            RetainedWorkloads = Scenario == "retained-only" ? 2 : 1
        };

        public override Task<GenerationReadinessReply> WaitGeneration(GenerationWaitRequest request, ServerCallContext context)
        {
            Calls.Add("wait");
            Assert.Equal(Deployment, request.DeploymentId);
            Assert.Equal(7, request.Generation);
            return Task.FromResult(new GenerationReadinessReply
            {
                RequestId = request.RequestId,
                CurrentApplied = true,
                AppliedGeneration = 7,
                CurrentReady = true,
                Outcome = "observed",
                CompletionReason = "applied",
                RetirementCompleted = true,
                OriginalRequestReady = true,
                OriginalRequestApplied = true,
                Stop = "Complete",
                RetirementId = Application,
                SubmittedId = Plan,
                SavedReadyId = Deployment,
                RetainedWorkloads = Scenario == "retained-only" ? 2 : 1,
                Total = Scenario == "retained-only" ? 0 : 1,
                Members = { Scenario == "retained-only" ? [] : new[] { new GenerationReadinessMember
                    { Subject = "Workload/api/main", AttemptId = Plan, DeadlineUtc = "2026-12-17T00:00:00Z",
                        Outcome = "Ready", Budget = "Active", Code = "ready" } } }
            });
        }
    }
}
