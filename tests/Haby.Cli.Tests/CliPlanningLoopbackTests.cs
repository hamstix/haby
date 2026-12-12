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
    private sealed class PlanningRegistry : ManifestOperator.ManifestOperatorBase
    {
        internal const string ChangeId = "019a2b70-1234-7123-8123-123456789abc";
        internal const string PlanId = "019a2b70-1234-7123-8123-123456789abd";
        internal const string CorrectivePlanId = "019a2b70-1234-7123-8123-123456789abe";
        private static DurableChangeSetSummary Change => new()
        {
            ChangeSetId = ChangeId,
            EnvironmentRecordId = "environment-record",
            Reference = new RevisionReference { ApplicationRecordId = "application", RevisionNumber = 3 },
            Precondition = PlanningPrecondition.ExpectedAbsence,
            CreatedAtUtc = "2026-10-28T00:00:00Z",
            TechnicalActorId = "server-actor"
        };
        private static WorkloadReview Review => new()
        {
            Status = "available",
            Items = {
            new WorkloadReviewItem { ComponentId = "api", WorkloadId = "main", Contract = "sample.workload/v1", TargetName = "orders-api-main", ImageReference = "registry.example/app:v1" } }
        };
        private static DurablePlanSummary Plan => new()
        {
            WorkloadDescription = Review,
            PlanId = PlanningRegistry.PlanId,
            ChangeSetId = ChangeId,
            EnvironmentRecordId = "environment-record",
            EnvironmentId = "pilot",
            Reference = Change.Reference,
            ProviderInputs = {
                new FrozenProviderInput { Kind = "resource", ResourceId = "database", EnvironmentRecordId = "environment-record",
                    ProviderAlias = "postgresql.primary", ProviderInstanceId = "provider-instance", ConfigurationRevision = 4, ImplementationId = "implementation" },
                new FrozenProviderInput { Kind = "workload", ComponentId = "api", WorkloadId = "main", EnvironmentRecordId = "environment-record",
                    ProviderAlias = "runtime", ProviderInstanceId = "runtime-instance", ConfigurationRevision = 7, ImplementationId = "runtime-implementation" },
                new FrozenProviderInput { Kind = "workload", ComponentId = "worker", WorkloadId = "main", EnvironmentRecordId = "environment-record",
                    ProviderAlias = "runtime", ProviderInstanceId = "runtime-instance", ConfigurationRevision = 7, ImplementationId = "runtime-implementation" }
            },
            IntendedWork = new PlanDescription
            {
                Status = PlanDescriptionStatus.Available,
                Action = new IntendedPlanAction
                {
                    Kind = IntendedActionKind.Create,
                    ResourceId = "database",
                    ResourceType = "postgresql.database/v1alpha1",
                    Target = new IntendedActionTarget { Name = "sample_db" }
                }
            },
            Fingerprint = "v1:exact",
            CreatedAtUtc = "2026-10-28T00:00:00Z",
            ExpiresAtUtc = "2026-10-29T00:00:00Z",
            TechnicalActorId = "server-actor"
        };
        private static DurableCommitSummary Commit => new()
        {
            ChangeSetId = ChangeId,
            PlanId = PlanId,
            DeploymentId = ChangeId,
            Generation = 1,
            CommittedAtUtc = "2026-10-28T00:00:00Z",
            TechnicalActorId = "server-actor"
        };
        public override Task<CommitReply> CommitDesiredState(CommitDesiredStateRequest request, ServerCallContext context)
        {
            Assert.Equal(ChangeId, request.ChangeSetId);
            Assert.Equal(PlanId, request.PlanId);
            return Task.FromResult(new CommitReply { Status = CommitStatus.Committed, Commit = Commit });
        }
        public override Task<CommitReply> GetCommit(ChangeSetRequest request, ServerCallContext context)
        {
            Assert.Equal(ChangeId, request.ChangeSetId);
            return Task.FromResult(new CommitReply { Status = CommitStatus.Found, Commit = Commit });
        }
        public override Task<CommitReply> GetGeneration(GenerationRequest request, ServerCallContext context)
        {
            Assert.Equal(ChangeId, request.DeploymentId);
            Assert.Equal(1, request.Generation);
            return Task.FromResult(new CommitReply
            {
                Status = CommitStatus.Found,
                WorkloadStage = new() { Submission = "notSubmitted" },
                DesiredGeneration = new DesiredGenerationSummary
                {
                    WorkloadDescription = Review,
                    DeploymentId = ChangeId,
                    Generation = 1,
                    DesiredPresence = "Present",
                    ChangeSetId = ChangeId,
                    PlanId = PlanId,
                    Reference = Change.Reference,
                    EnvironmentId = "pilot",
                    ProviderInputs = { Plan.ProviderInputs }
                }
            });
        }
        public override Task<PlanningReply> CreateChangeSet(CreateChangeSetRequest request, ServerCallContext context)
        {
            Assert.Equal("pilot", request.EnvironmentId);
            Assert.Equal(3, request.Reference.RevisionNumber);
            if (request.Precondition == PlanningPrecondition.ExpectedGeneration)
            {
                Assert.Equal(1, request.ExpectedGeneration);
                Assert.Null(request.Acquisitions);
            }
            else
            {
                Assert.Equal(PlanningPrecondition.ExpectedAbsence, request.Precondition);
                if (request.Acquisitions is { } acquisitions)
                {
                    Assert.Null(acquisitions.WorkloadAdoption);
                    Assert.Collection(acquisitions.Resources,
                        x =>
                        {
                            Assert.Equal("db", x.Resource);
                            Assert.Equal(AcquisitionMode.ImportUseAndRetain, x.Mode);
                            Assert.Equal(ChangeId, x.ImportRequestId);
                            Assert.Null(x.Input);
                        },
                        x =>
                        {
                            Assert.Equal("shared", x.Resource);
                            Assert.Equal(AcquisitionMode.Reference, x.Mode);
                            Assert.Equal("sample.reference/v1", x.Input.Format);
                            Assert.Equal("""{"name":"shared"}""", x.Input.Json);
                            Assert.Equal("sample.sharing/v1", x.SharingRequest.Format);
                        });
                }
            }
            return Task.FromResult(new PlanningReply { Status = PlanningStatus.Created, ChangeSet = Change });
        }
        public override Task<PlanningReply> CreateCorrectiveChangeSet(CreateCorrectiveChangeSetRequest request, ServerCallContext context)
        {
            Assert.Equal("pilot", request.EnvironmentId);
            Assert.Equal(ChangeId, request.Reference.ApplicationRecordId);
            Assert.Equal(3, request.Reference.RevisionNumber);
            Assert.Equal(ChangeId, request.DeploymentId);
            Assert.Equal(2, request.ExpectedIncompleteDesiredGeneration);
            Assert.Equal(PlanId, request.RequestId);
            var change = Change;
            change.Reference.ApplicationRecordId = ChangeId;
            change.Precondition = PlanningPrecondition.ExpectedGeneration;
            change.ExpectedGeneration = 2;
            change.Correction = new() { DeploymentId = ChangeId, ExpectedIncompleteDesiredGeneration = 2 };
            return Task.FromResult(new PlanningReply { Status = PlanningStatus.Created, ChangeSet = change });
        }
        public override Task<PlanningReply> GetChangeSet(ChangeSetRequest request, ServerCallContext context)
        {
            Assert.Equal(ChangeId, request.ChangeSetId);
            return Task.FromResult(new PlanningReply { Status = PlanningStatus.Found, ChangeSet = Change });
        }
        public override Task<PlanningReply> CreatePlan(ChangeSetRequest request, ServerCallContext context)
        {
            if (request.ChangeSetId == "refused")
            {
                var refusal = new PlanningReply { Status = PlanningStatus.ConfigurationRefused };
                refusal.ConfigurationErrorCodes.AddRange(new[] { "profile.secret-reference.unavailable", "render.renderer.unknown",
                    "render.renderer.unavailable", "render.formatter.unavailable", "render.output.incompatible", "render.producer.unavailable", "render.options.invalid" });
                return Task.FromResult(refusal);
            }
            if (request.ChangeSetId == "unavailable") return Task.FromResult(new PlanningReply { Status = PlanningStatus.PlanInputUnavailable });
            Assert.Equal(ChangeId, request.ChangeSetId);
            return Task.FromResult(new PlanningReply { Status = PlanningStatus.Planned, Plan = Plan });
        }
        public override Task<PlanningReply> GetPlan(PlanRequest request, ServerCallContext context)
        {
            if (request.PlanId == CorrectivePlanId)
            {
                var plan = Plan;
                plan.PlanId = CorrectivePlanId;
                plan.Correction = new()
                {
                    DeploymentId = ChangeId,
                    ExpectedIncompleteDesiredGeneration = 2,
                    OriginalPlanId = PlanId,
                    OriginalChangeSetId = ChangeId,
                    ResourcesReadyCheckpointId = ChangeId,
                    ResourcesReadyFingerprint = new('1', 64),
                    InventoryFingerprint = new('2', 64),
                    Members =
                    {
                        new CorrectiveMemberReview { ComponentId = "api", WorkloadId = "main",
                            State = CorrectiveMemberState.NeverConfirmedInitialCreate,
                            PreviousImage = "registry.example/app:bad", TargetImage = "registry.example/app:v2", PreviousReplicas = 1, TargetReplicas = 2,
                            PreviousMinReadySeconds = 0, TargetMinReadySeconds = 1, PreviousRolloutSeconds = 600, TargetRolloutSeconds = 599 },
                        new CorrectiveMemberReview { ComponentId = "worker", WorkloadId = "main",
                            State = CorrectiveMemberState.ConfirmedOwned, ManagedIdentity = ChangeId, OriginGeneration = 2,
                            OperationId = "confirmed-worker", AttemptId = PlanId, ConfirmedObjectIdentity = "deployment-uid",
                            ConfirmedImage = "registry.example/worker:v1", PreviousImage = "registry.example/worker:v1",
                            TargetImage = "registry.example/worker:v1", Documents = { "settings" },
                            DocumentDelta = new() { DocumentId = "settings", PropertyFingerprint = new('3', 64),
                                PreviousFingerprint = new('4', 64), TargetFingerprint = new('5', 64) } }
                    }
                };
                return Task.FromResult(new PlanningReply { Status = PlanningStatus.Current, Plan = plan });
            }
            return Task.FromResult(request.PlanId == PlanId
                ? new PlanningReply { Status = PlanningStatus.Current, Plan = Plan }
                : new PlanningReply { Status = PlanningStatus.PlanNotFound });
        }
        public override Task<PlanningReply> CheckPlan(PlanRequest request, ServerCallContext context) =>
            Task.FromResult(new PlanningReply { Status = PlanningStatus.PlanStale, Plan = Plan });
        public override Task<PlanningReply> ClosePlan(PlanRequest request, ServerCallContext context)
        {
            var plan = Plan;
            plan.ClosedAtUtc = "2026-10-28T01:00:00Z";
            plan.ClosedByTechnicalActorId = "server-actor";
            return Task.FromResult(new PlanningReply { Status = PlanningStatus.Closed, Plan = plan });
        }
    }

    [Fact]
    public async Task Planning_commands_use_context_and_generated_client_in_text_json_and_native_binary()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0,
            listen => listen.Protocols = HttpProtocols.Http2));
        builder.Services.AddGrpc();
        await using var host = builder.Build();
        host.MapGrpcService<PlanningRegistry>();
        await host.StartAsync();
        var config = Path.Combine(Path.GetTempPath(), "haby-planning-cli-" + Guid.NewGuid().ToString("N") + ".yaml");
        await File.WriteAllTextAsync(config, $"""
            formatVersion: 1
            currentContext: wrong
            instances:
              local:
                endpoint: {host.Urls.Single()}
            contexts:
              wrong:
                instance: local
                environmentId: wrong
              pilot:
                instance: local
                environmentId: pilot
            """);
        var acquisitions = Path.Combine(Path.GetTempPath(), "haby-acquisitions-" + Guid.NewGuid().ToString("N") + ".json");
        try
        {
            await File.WriteAllTextAsync(acquisitions, $$$$"""
                {"resources":[{"resource":"db","mode":"importUseAndRetain","importRequestId":"{{{{PlanningRegistry.ChangeId}}}}"},
                {"resource":"shared","mode":"reference","input":{"format":"sample.reference/v1","input":{"name":"shared"}},
                 "sharingRequest":{"format":"sample.sharing/v1","input":{"name":"shared"}}}]}
                """);
            var binary = AotBinary();
            var cases = new (string[] Args, string Command, string Outcome, int Exit)[]
            {
                (["changeset", "create", "application", "3", "--expected-absence"], "changeset create", "created", 0),
                (["changeset", "create", "application", "3", "--expected-generation", "1"], "changeset create", "created", 0),
                (["changeset", "create", "application", "3", "--expected-absence", "--acquisitions", acquisitions], "changeset create", "created", 0),
                (["changeset", "correct", PlanningRegistry.ChangeId, "3", "--deployment", PlanningRegistry.ChangeId,
                    "--expected-incomplete-generation", "2", "--request-id", PlanningRegistry.PlanId], "changeset correct", "created", 0),
                (["changeset", "get", PlanningRegistry.ChangeId], "changeset get", "found", 0),
                (["changeset", "commit", PlanningRegistry.ChangeId, "--plan", PlanningRegistry.PlanId], "changeset commit", "committed", 0),
                (["changeset", "commit", "get", PlanningRegistry.ChangeId], "changeset commit get", "found", 0),
                (["deployment", "generation", "get", PlanningRegistry.ChangeId, "1"], "deployment generation get", "found", 0),
                (["plan", "create", PlanningRegistry.ChangeId], "plan create", "planned", 0),
                (["plan", "create", "refused"], "plan create", "configurationRefused", 1),
                (["plan", "create", "unavailable"], "plan create", "planInputUnavailable", 1),
                (["plan", "get", PlanningRegistry.PlanId], "plan get", "current", 0),
                (["plan", "get", PlanningRegistry.CorrectivePlanId], "plan get", "current", 0),
                (["plan", "check", PlanningRegistry.PlanId], "plan check", "planStale", 1),
                (["plan", "close", PlanningRegistry.PlanId], "plan close", "closed", 0),
                (["plan", "get", "unknown"], "plan get", "planNotFound", 1)
            };
            foreach (var (args, command, outcome, exit) in cases)
                foreach (var format in new[] { "text", "json" })
                {
                    var arguments = args.Concat(new[] { "--config", config, "--context", "pilot", "-o", format }).ToArray();
                    using var output = new StringWriter();
                    using var error = new StringWriter();
                    var cli = new CliApplication(new FixedEndpoint("http://localhost:1"), new GrpcRegistryClientFactory(), output, error);
                    Assert.Equal(exit, await cli.RunAsync(arguments));
                    Assert.Equal("", error.ToString());
                    Verify(output.ToString());
                    if (binary is not null)
                    {
                        var start = new ProcessStartInfo(binary) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
                        foreach (var argument in arguments) start.ArgumentList.Add(argument);
                        using var process = Process.Start(start)!;
                        var stdout = process.StandardOutput.ReadToEndAsync();
                        var stderr = process.StandardError.ReadToEndAsync();
                        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                        try { await process.WaitForExitAsync(deadline.Token); }
                        catch { process.Kill(entireProcessTree: true); throw; }
                        Assert.Equal(exit, process.ExitCode);
                        Assert.Equal("", await stderr);
                        Verify(await stdout);
                    }
                    void Verify(string text)
                    {
                        Assert.Contains(outcome, text);
                        if (outcome == "configurationRefused") Assert.Contains("render.options.invalid", text);
                        if (command.StartsWith("plan", StringComparison.Ordinal) && outcome is not ("planNotFound" or "configurationRefused" or "planInputUnavailable"))
                        {
                            Assert.Contains("sample_db", text);
                            Assert.Contains("postgresql.database/v1alpha1", text);
                            if (format == "text") Assert.Contains("Intended action: Create; Resource: database", text);
                        }
                        if (args.Contains(PlanningRegistry.CorrectivePlanId))
                        {
                            Assert.Contains("neverConfirmedInitialCreate", text);
                            Assert.Contains("registry.example/app:bad", text);
                            Assert.Contains("registry.example/app:v2", text);
                            Assert.Contains(format == "json" ? "previousReplicas" : "Replicas: 1 -> 2", text);
                            if (format == "json") Assert.Contains("targetReplicas", text);
                            Assert.Contains(format == "json" ? "previousMinReadySeconds" : "Minimum ready seconds: 0 -> 1", text);
                            Assert.Contains(format == "json" ? "previousRolloutSeconds" : "Rollout seconds: 600 -> 599", text);
                            Assert.Contains(format == "json" ? "documentDelta" : "Document settings", text);
                            Assert.Contains(new string('3', 64), text);
                            Assert.Contains(new string('4', 64), text);
                            Assert.Contains(new string('5', 64), text);
                        }
                        if (command == "changeset correct") Assert.Contains(format == "json" ? "expectedIncompleteDesiredGeneration" : "expected incomplete generation 2", text);
                        if (format != "json") return;
                        using var document = JsonDocument.Parse(text);
                        Assert.Equal(1, document.RootElement.GetProperty("formatVersion"u8).GetInt32());
                        Assert.Equal(command, document.RootElement.GetProperty("command"u8).GetString());
                        Assert.Equal(outcome, document.RootElement.GetProperty("outcome"u8).GetString());
                        var data = document.RootElement.GetProperty("data"u8);
                        foreach (var name in new[] { "plan", "desiredGeneration" })
                        {
                            if (!data.TryGetProperty(name, out var snapshot) || snapshot.ValueKind != JsonValueKind.Object) continue;
                            Assert.Equal("available", snapshot.GetProperty("workloadDescription"u8).GetProperty("status"u8).GetString());
                            Assert.Equal("orders-api-main", snapshot.GetProperty("workloadDescription"u8).GetProperty("items"u8)[0].GetProperty("targetName"u8).GetString());
                            if (name == "desiredGeneration") Assert.Equal("notSubmitted", data.GetProperty("workloadStage"u8).GetProperty("submission"u8).GetString());
                            Assert.False(snapshot.TryGetProperty("providerInstanceId"u8, out _));
                            var inputs = snapshot.GetProperty("providerInputs"u8).EnumerateArray().ToArray();
                            Assert.Equal(3, inputs.Length);
                            Assert.Equal("provider-instance", inputs.Single(x => x.GetProperty("kind"u8).GetString() == "resource").GetProperty("providerInstanceId"u8).GetString());
                            Assert.Equal(["api", "worker"], inputs.Where(x => x.GetProperty("kind"u8).GetString() == "workload")
                                .Select(x => x.GetProperty("componentId"u8).GetString()!).ToArray());
                            Assert.All(inputs.Where(x => x.GetProperty("kind"u8).GetString() == "workload"), x => Assert.Equal(7, x.GetProperty("configurationRevision"u8).GetInt64()));
                        }
                    }
                }
        }
        finally { File.Delete(acquisitions); File.Delete(config); await host.StopAsync(); }
    }

    [Fact]
    public async Task Planning_requires_context_and_explicit_precondition_before_transport()
    {
        using var output = new StringWriter();
        using var error = new StringWriter();
        var cli = new CliApplication(new FixedEndpoint("http://localhost:1"), new GrpcRegistryClientFactory(), output, error);
        Assert.Equal(2, await cli.RunAsync(["changeset", "create", "application", "1"]));
        // Explicit empty config prevents dependence on the developer's current context.
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllTextAsync(path, "formatVersion: 1\ninstances: {}\ncontexts: {}");
            Assert.Equal(2, await cli.RunAsync(["changeset", "create", "application", "1", "--expected-absence", "--config", path]));
            Assert.Contains("requires a selected context", error.ToString());
            Assert.Equal("", output.ToString());
        }
        finally { File.Delete(path); }
    }
}
