using System.Diagnostics;
using System.Net;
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
    public async Task Named_execution_pins_the_visible_target_and_resumes_only_outstanding_stages_across_processes()
    {
        var registry = new TargetRegistry();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        builder.Services.AddSingleton(registry);
        await using var host = builder.Build();
        host.MapGrpcService<TargetRegistry>();
        await host.StartAsync();

        async Task<(int Exit, string Text)> Run(string scenario, params string[] arguments)
        {
            registry.Calls.Clear();
            registry.Scenario = scenario;
            var directory = Directory.CreateTempSubdirectory("haby-target-");
            var config = Path.Combine(directory.FullName, "config.yaml");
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
                if (scenario is "multiple" or "unselected" or "declined" or "foreign" or "invalid-reason" or "lost-commit" or "found")
                {
                    using var output = new StringWriter();
                    using var error = new StringWriter();
                    using var input = new StringReader(scenario switch
                    {
                        "multiple" => TargetRegistry.Selected + "\nyes\n",
                        "unselected" => "yes\n",
                        "declined" => "no\n",
                        _ => "yes\n"
                    });
                    var cli = new CliApplication(new FixedEndpoint("http://localhost:1"), new GrpcRegistryClientFactory(),
                        output, error, approvalInput: input);
                    var exit = await cli.RunAsync([.. arguments, "--config", config]);
                    Assert.Equal(config, Assert.Single(Directory.GetFiles(directory.FullName)));
                    return (exit, output.ToString() + error);
                }
                var executable = AotBinary();
                var start = new ProcessStartInfo(executable ?? "dotnet")
                { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true };
                if (executable is null) start.ArgumentList.Add(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "cli.target")).Trim().TrimStart('\uFEFF'));
                start.Environment["HABYCTL_CONFIG"] = config;
                foreach (var argument in arguments) start.ArgumentList.Add(argument);
                using var process = Process.Start(start)!;
                process.StandardInput.Close();
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                await process.WaitForExitAsync(deadline.Token);
                Assert.Equal(config, Assert.Single(Directory.GetFiles(directory.FullName)));
                return (process.ExitCode, await stdout + await stderr);
            }
            finally { File.Delete(config); directory.Delete(); }
        }

        Assert.Equal(0, (await Run("create", "plan", "create", "orders", "--version", "1.0.3", "--supersede")).Exit);
        Assert.Equal(["plan"], registry.Calls);

        var first = await Run("fresh", "execute", "orders");
        Assert.True(first.Exit == 0, $"Expected successful named execution. Reached {string.Join(",", registry.Calls)}.");
        Assert.Equal(["resolve", "inspect", "execute", "submit", "wait"], registry.Calls);
        foreach (var value in new[] { "orders", "pilot", "1.0.3", TargetRegistry.Installation, "7" })
            Assert.Contains(value, first.Text);
        Assert.NotEqual(0, (await Run("stale", "execute", "orders")).Exit);
        Assert.Equal(["resolve", "inspect"], registry.Calls);
        Assert.Equal(3, (await Run("lost", "execute", "orders")).Exit);
        Assert.Equal(["resolve", "inspect", "submit"], registry.Calls);
        Assert.Equal(0, (await Run("submitted", "execute", "orders")).Exit);
        Assert.Equal(["resolve", "inspect", "wait"], registry.Calls);
        Assert.Equal(0, (await Run("applied", "execute", "orders")).Exit);
        Assert.Equal(["resolve", "inspect"], registry.Calls);
        Assert.Equal(0, (await Run("partial", "execute", "orders")).Exit);
        Assert.Equal(["resolve", "inspect", "submit", "wait"], registry.Calls);
        Assert.NotEqual(0, (await Run("unknown", "execute", "orders")).Exit);
        Assert.Equal(["resolve", "inspect"], registry.Calls);
        foreach (var scenario in new[] { "false-applied", "wrong-partial", "wrong-target", "unknown-member", "wrong-context" })
        {
            Assert.NotEqual(0, (await Run(scenario, "execute", "orders")).Exit);
            Assert.Equal(scenario == "wrong-context" ? ["resolve"] : ["resolve", "inspect"], registry.Calls);
        }
        Assert.Equal(1, (await Run("declined", "plan", "commit", "orders")).Exit);
        Assert.Equal(["resolve", "check"], registry.Calls);
        Assert.NotEqual(0, (await Run("unselected", "plan", "commit", "orders")).Exit);
        Assert.Equal(["resolve"], registry.Calls);
        Assert.Equal(CliApplication.UsageError, (await Run("invalid-reason", "plan", "commit", "orders")).Exit);
        Assert.Equal(["resolve", "check"], registry.Calls);
        Assert.NotEqual(0, (await Run("foreign", "plan", "commit", "orders")).Exit);
        Assert.Equal(["resolve", "check"], registry.Calls);
        Assert.Equal(3, (await Run("found", "plan", "commit", "orders")).Exit);
        Assert.Equal(["resolve", "check", "commit"], registry.Calls);
        var approval = await Run("multiple", "plan", "commit", "orders");
        Assert.Equal(0, approval.Exit);
        Assert.Equal(["resolve", "check", "commit"], registry.Calls);
        Assert.Contains(TargetRegistry.Rival, approval.Text);
        Assert.Contains("Fingerprint:", approval.Text);
        var lost = await Run("lost-commit", "plan", "commit", "orders");
        Assert.Equal(3, lost.Exit);
        Assert.Equal(["resolve", "check", "commit"], registry.Calls);
        Assert.Contains("plan commit " + TargetRegistry.Selected, lost.Text);
        Assert.DoesNotContain("transport-detail", lost.Text);
        Assert.Equal(0, (await Run("exact", "plan", "commit", TargetRegistry.Selected)).Exit);
        Assert.Equal(["commit"], registry.Calls);
        var unattended = await Run("review", "plan", "commit", "orders");
        Assert.Equal(2, unattended.Exit);
        Assert.Contains("exact Plan ID", unattended.Text);
        Assert.Empty(registry.Calls);
        await host.StopAsync();
    }

    private sealed class TargetRegistry : ReconfigureRegistry
    {
        internal const string Installation = Deployment;
        private const string Scope = "019a2b70-1234-7123-8123-123456789ab9";

        internal const string Selected = Plan;
        internal const string Rival = "019a2b70-1234-7123-8123-123456789ab8";
        private static DurablePlanSummary Proposal => new()
        {
            PlanId = Plan,
            EnvironmentId = "pilot",
            EnvironmentRecordId = Scope,
            Reference = new() { ApplicationRecordId = Application, RevisionNumber = 4 },
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = 6,
            Fingerprint = "v4:" + new string('A', 64),
            TechnicalActorId = "planner",
            CreatedAtUtc = "2026-12-01T10:00:00Z",
            ExpiresAtUtc = "2026-12-01T11:00:00Z",
            IntendedWork = new() { Status = PlanDescriptionStatus.OperationGraph }
        };

        public override Task<PlanningReply> CreatePlan(CreatePlanRequest request, ServerCallContext context)
        {
            Calls.Add("plan");
            Assert.True(request.Supersede);
            Assert.Equal("1.0.3", request.Version.ApplicationVersion);
            Assert.Equal("orders", request.Version.ApplicationId);
            Assert.Equal("pilot", request.EnvironmentId);
            var proposed = Proposal;
            proposed.Correction = new()
            {
                DeploymentId = Deployment,
                ExpectedIncompleteDesiredGeneration = 6,
                OriginalPlanId = Rival,
                ResourcesReadyCheckpointId = Scope,
                ResourcesReadyFingerprint = new('1', 64),
                InventoryFingerprint = new('2', 64),
                Members = { new CorrectiveMemberReview { ComponentId = "api", WorkloadId = "main",
                    State = CorrectiveMemberState.NeverConfirmedInitialCreate, PreviousImage = "example/app:bad", TargetImage = "example/app:v2" } }
            };
            return Task.FromResult(new PlanningReply { Status = PlanningStatus.Planned, Plan = proposed });
        }

        public override Task<PlanningReply> CheckPlan(PlanRequest request, ServerCallContext context)
        {
            Calls.Add("check");
            Assert.Equal(Plan, request.PlanId);
            var plan = Proposal;
            if (Scenario == "foreign") plan.EnvironmentRecordId = Rival;
            if (Scenario == "invalid-reason") return Task.FromResult(new PlanningReply
            {
                Status = PlanningStatus.PlanStale,
                Reason = PlanningReason.ImmutableSelectorMismatch
            });
            return Task.FromResult(new PlanningReply { Status = PlanningStatus.Current, Plan = plan });
        }

        public override async Task<CommitReply> CommitPlan(PlanRequest request, ServerCallContext context)
        {
            var reply = await base.CommitPlan(request, context);
            if (Scenario == "lost-commit") throw new RpcException(new Status(StatusCode.Unavailable, "transport-detail"));
            if (Scenario == "found") reply.Status = CommitStatus.Found;
            reply.DesiredGeneration = new()
            {
                EnvironmentId = "pilot",
                EnvironmentRecordId = Scope,
                Generation = 7,
                PlanId = Plan,
                DesiredPresence = "Present",
                DeploymentId = Deployment,
                Reference = Proposal.Reference
            };
            return reply;
        }

        public override Task<ApplicationTargetReply> ResolveApplicationTarget(ApplicationTargetRequest request, ServerCallContext context)
        {
            Calls.Add("resolve");
            Assert.Equal("orders", request.ApplicationId);
            Assert.Equal("pilot", request.EnvironmentId);
            if (request.Purpose == ApplicationTargetPurpose.ReviewPlans)
            {
                var old = new ApplicationTargetReply
                {
                    Status = ApplicationTargetStatus.Found,
                    ApplicationId = "orders",
                    EnvironmentId = "pilot",
                    ApplicationRecordId = Application,
                    EnvironmentRecordId = Scope,
                    Desired = new()
                    {
                        DeploymentId = Deployment,
                        Generation = 6,
                        AppliedGeneration = 6,
                        PlanId = Scope,
                        RevisionNumber = 3,
                        ApplicationVersion = "1.0.2"
                    }
                };
                var plan = Proposal;
                var choice = new ReviewPlanCandidate
                {
                    PlanId = Plan,
                    RevisionNumber = 4,
                    ApplicationVersion = "1.0.3",
                    CreatedAtUtc = plan.CreatedAtUtc,
                    ExpiresAtUtc = plan.ExpiresAtUtc,
                    TechnicalActorId = plan.TechnicalActorId,
                    Fingerprint = plan.Fingerprint
                };
                if (Scenario is "multiple" or "unselected") { var peer = choice.Clone(); peer.PlanId = Rival; old.Plans.Add(peer); }
                old.Plans.Add(choice);
                return Task.FromResult(old);
            }
            Assert.Equal(ApplicationTargetPurpose.ExecuteDesired, request.Purpose);
            return Task.FromResult(new ApplicationTargetReply
            {
                Status = ApplicationTargetStatus.Found,
                EnvironmentId = Scenario == "wrong-context" ? "development" : request.EnvironmentId,
                ApplicationId = request.ApplicationId,
                ApplicationRecordId = Application,
                EnvironmentRecordId = Scope,
                Desired = new()
                {
                    DeploymentId = Deployment,
                    Generation = 7,
                    AppliedGeneration = Scenario == "applied" ? 7 : 6,
                    PlanId = Plan,
                    RevisionNumber = 4,
                    ApplicationVersion = "1.0.3"
                }
            });
        }

        public override Task<CommitReply> GetGeneration(GenerationRequest request, ServerCallContext context)
        {
            Calls.Add("inspect");
            Assert.Equal(Deployment, request.DeploymentId);
            Assert.Equal(7, request.Generation);
            var submitted = Scenario is "submitted" or "applied";
            var progress = SubmittedProgress();
            progress.AppliedGeneration = Scenario == "applied" ? 7 : 6;
            if (Scenario == "stale") progress.DesiredGeneration++;
            if (!submitted)
            {
                progress.ClearSubmittedId();
                progress.Completed = 0;
                progress.Submission = Scenario switch { "partial" => "partial", "unknown" => "unknown", _ => "notSubmitted" };
                progress.Members[0].Submission = Scenario == "partial" ? "uncertain" : "notAttempted";
                if (Scenario is "fresh" or "unknown") progress.ClearResourcesReadyId();
            }
            if (Scenario == "false-applied") progress.AppliedGeneration = 7;
            if (Scenario == "wrong-partial") { progress.Submission = "partial"; progress.Completed = 1; }
            if (Scenario == "unknown-member") { progress.Submission = "partial"; progress.Members[0].Submission = "other"; }
            var desired = new DesiredGenerationSummary
            {
                EnvironmentId = "pilot",
                EnvironmentRecordId = Scope,
                Generation = 7,
                PlanId = Plan,
                DesiredPresence = "Present",
                DeploymentId = Deployment,
                Reference = Proposal.Reference
            };
            if (Scenario == "wrong-target") desired.PlanId = Rival;
            if (submitted) desired.ReusedResources.Add(new ReusedResourceSummary { ManagementId = Scope, ResourceId = "db", SourceGeneration = 1 });
            return Task.FromResult(new CommitReply
            {
                Status = CommitStatus.Found,
                DesiredGeneration = desired,
                WorkloadStage = new() { Submission = progress.Submission, AppliedGeneration = progress.AppliedGeneration },
                WorkloadSubmission = progress
            });
        }
    }
}