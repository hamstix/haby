using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task Public_maintenance_preserves_live_replica_count_and_waits_for_terminating_recipients()
    {
        var cluster = new MaintenanceDeploymentFixture();
        await using var kubernetes = new WorkloadPlanAbsenceFixture(cluster.HandleAsync);
        await kubernetes.StartAsync();
        JsonNode? manifest = null;
        string? profileToken = null;
        var scenario = await InternalScenarioAsync(initialOnly: true, twoComponents: true,
            suppliedConfiguration: kubernetes.ConfigureAsync, actualKubernetesProbe: kubernetes.CheckFixtureBindingAsync,
            configureManifest: envelope =>
            {
                cluster.Application = envelope["manifest"]!["metadata"]!["id"]!.GetValue<string>();
                ConfiguredDocuments(envelope);
                manifest = envelope.DeepClone();
            }, acceptGeneration: async (services, environment, revision) =>
            {
                await using var db = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + db.Database.GetConnectionString(), "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                await ImportProfileAsync(client, 1, "normal", "Information");
                await ImportProfileAsync(client, 2, "debug", "Debug");
                profileToken = await ChooseAsync(client, cluster.Application, "internal-target", "normal", null);
                var planned = await client.CreatePlanAsync(new() { EnvironmentId = "initial", Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value }, Precondition = PlanningPrecondition.ExpectedAbsence });
                Assert.Equal(PlanningStatus.Planned, planned.Status);
                var accepted = await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, accepted.Status);
                var target = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
                Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
                Assert.Equal("submitted", (await client.SubmitGenerationAsync(target)).Outcome);
                var applied = await client.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "initial-maintenance-applied" });
                Assert.True(applied.CurrentApplied, applied.Outcome + "/" + applied.CompletionReason);
                return new(DeploymentPlanId.Parse(accepted.Commit.PlanId), ApplicationDeploymentId.Parse(target.DeploymentId),
                    DeploymentGeneration.Create(target.Generation), DateTimeOffset.Parse(accepted.Commit.CommittedAtUtc), accepted.Commit.TechnicalActorId);
            });
        var stop = new WorkloadMaintenanceRequest { Environment = "initial", ApplicationId = cluster.Application, Component = "api", Action = WorkloadMaintenanceAction.Stop, RequestId = Guid.NewGuid().ToString("D") };
        Guid firstDocument;
        await using (var read = InternalServices(scenario.Connection, scenario.Time))
        await using (var catalog = await read.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            firstDocument = await catalog.ConfigurationDocuments.AsNoTracking().Where(row => row.Component == "api").Select(row => row.Id).SingleAsync();
        cluster.ExternalReplicas(5);
        cluster.KeepTerminating = true;
        string? reference = null;
        await using (var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]))
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var pending = await client.MaintainWorkloadsAsync(stop);
            Assert.True(pending.Status == "pending", pending.Status + "/" + string.Join(",", pending.Members.Select(row => row.Code)));
            var member = Assert.Single(pending.Members);
            reference = member.StopReference;
            Assert.Equal(5, member.SavedReplicas);
            Assert.Equal(0, cluster.Replicas("api"));
            Assert.Equal(1, cluster.Replicas("worker"));
            Assert.Equal(1, cluster.Patches);
        }
        cluster.KeepTerminating = false;
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var recovery = GrpcChannel.ForAddress(restarted.Urls.Single());
        var resumed = OperatorTestCredentials.Client(recovery);
        var completed = await resumed.MaintainWorkloadsAsync(stop);
        Assert.True(completed.Status == "completed", completed.Status + "/" + string.Join(",", completed.Members.Select(row => row.Code)));
        Assert.Equal(reference, Assert.Single(completed.Members).StopReference);
        var repeat = stop.Clone(); repeat.RequestId = Guid.NewGuid().ToString("D");
        Assert.Equal(reference, Assert.Single((await resumed.MaintainWorkloadsAsync(repeat)).Members).StopReference);
        Assert.Equal(1, cluster.Patches);
        var generation = scenario.Commit.Generation.Value;
        var uid = cluster.Uid("api");
        for (var index = 2; index <= 3; index++)
        {
            const string image = "registry.example/app:v2";
            CreatePlanRequest proposal;
            if (index == 2)
            {
                manifest!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = image;
                await using var importer = InternalServices(scenario.Connection, scenario.Time);
                var revision = await ImportUpdate(importer, manifest, "maintenance-image-update");
                proposal = new()
                {
                    EnvironmentId = "initial",
                    Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                    Precondition = PlanningPrecondition.ExpectedGeneration,
                    ExpectedGeneration = generation
                };
            }
            else
            {
                profileToken = await ChooseAsync(resumed, cluster.Application, "maintenance-image-update", "debug", profileToken);
                proposal = new() { EnvironmentId = "initial", InstalledApplicationId = cluster.Application };
            }
            var planned = await resumed.CreatePlanAsync(proposal);
            Assert.Equal(PlanningStatus.Planned, planned.Status);
            var committed = await resumed.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, committed.Status);
            Assert.Equal(++generation, committed.Commit.Generation);
            var target = new GenerationRequest { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await resumed.ExecuteGenerationAsync(target)).Status);
            var submitted = await resumed.SubmitGenerationAsync(target);
            Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Reason);
            var applied = await resumed.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = generation, RequestId = $"suspended-update-{index}" });
            Assert.True(applied.CurrentApplied, applied.Outcome + "/" + applied.CompletionReason + "/" + string.Join(",", applied.Members.Select(row => row.Outcome + "/" + row.Code)));
            Assert.False(applied.CurrentReady);
            Assert.Contains(applied.Members, row => row.Outcome == "Suspended");
            Assert.Equal(uid, cluster.Uid("api"));
            Assert.Equal(image, cluster.Image("api"));
            Assert.Equal(0, cluster.Replicas("api"));
            Assert.Equal(1, cluster.Replicas("worker"));
        }
        var beforeStart = cluster.Patches;
        var start = stop.Clone(); start.RequestId = Guid.NewGuid().ToString("D"); start.Action = WorkloadMaintenanceAction.Start;
        start.StopReference = reference; start.ExpectedGeneration = scenario.Commit.Generation.Value;
        Assert.Equal("refused", (await resumed.MaintainWorkloadsAsync(start)).Status);
        start.RequestId = Guid.NewGuid().ToString("D"); start.StopReference = Guid.NewGuid().ToString("D"); start.ExpectedGeneration = generation;
        Assert.Equal("refused", (await resumed.MaintainWorkloadsAsync(start)).Status);
        start.RequestId = Guid.NewGuid().ToString("D"); start.StopReference = reference;
        var started = await resumed.MaintainWorkloadsAsync(start);
        Assert.True(started.Status == "completed", started.Status + "/" + string.Join(",", started.Members.Select(row => row.Code)));
        Assert.Equal(5, cluster.Replicas("api"));
        Assert.Equal(1, cluster.Replicas("worker"));
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(start)).Status);
        Assert.Equal(beforeStart + 1, cluster.Patches);
        await using var final = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var managed = await final.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.Component == "api");
        var binding = await final.RuntimeIdentityBindings.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == managed.Id);
        var account = RuntimeIdentityCodec.Receipt((await final.OwnedObjects.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == managed.Id && row.Role == RuntimeIdentityCodec.Role)).Payload);
        var currentDocument = await final.ConfigurationDocuments.AsNoTracking().Where(row => row.Component == "api" && row.Generation == generation).Select(row => row.Id).SingleAsync();
        var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(recovery);
        var headers = new Metadata { { "authorization", "Bearer " + WorkloadPlanAbsenceFixture.ProjectedToken } };
        kubernetes.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid);
        var denied = await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverRuntimeAsync(new() { BindingId = binding.Id.ToString("D"), RevisionId = firstDocument.ToString("D") }, headers));
        Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
        kubernetes.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid);
        var delivered = await delivery.DeliverRuntimeAsync(new() { BindingId = binding.Id.ToString("D"), RevisionId = currentDocument.ToString("D") }, headers);
        using var content = JsonDocument.Parse(delivered.Json.Memory);
        Assert.Equal("Debug", content.RootElement.GetProperty("LogLevel"u8).GetString());
        Assert.Equal("frozen", content.RootElement.GetProperty("Mode"u8).GetString());
        var scale = stop.Clone(); scale.RequestId = Guid.NewGuid().ToString("D"); scale.Action = WorkloadMaintenanceAction.Scale; scale.Replicas = 2;
        var beforeScale = cluster.Patches;
        var scaled = await resumed.MaintainWorkloadsAsync(scale);
        Assert.True(scaled.Status == "completed", scaled.Status + "/" + string.Join(",", scaled.Members.Select(row => row.Code)));
        Assert.Equal(2, cluster.Replicas("api"));
        Assert.Equal(1, cluster.Replicas("worker"));
        Assert.Equal(beforeScale + 1, cluster.Patches);
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(scale)).Status);
        scale.RequestId = Guid.NewGuid().ToString("D");
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(scale)).Status);
        Assert.Equal(beforeScale + 1, cluster.Patches);
        scale.RequestId = Guid.NewGuid().ToString("D"); scale.Replicas = 0;
        var heldAgain = await resumed.MaintainWorkloadsAsync(scale);
        Assert.Equal("completed", heldAgain.Status);
        Assert.Equal(2, Assert.Single(heldAgain.Members).SavedReplicas);
        scale.RequestId = Guid.NewGuid().ToString("D"); scale.Replicas = 3;
        Assert.Equal("refused", (await resumed.MaintainWorkloadsAsync(scale)).Status);
        Assert.Equal(0, cluster.Replicas("api"));
        start.RequestId = Guid.NewGuid().ToString("D"); start.StopReference = Assert.Single(heldAgain.Members).StopReference;
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(start)).Status);
        Assert.Equal(2, cluster.Replicas("api"));
        Assert.Equal(beforeScale + 3, cluster.Patches);
        // The current generation still declares one replica. The successful maintenance
        // baseline is two, so an ordinary image-only update must preserve that count.
        manifest!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:v3";
        await using var updateImporter = InternalServices(scenario.Connection, scenario.Time);
        var workerUid = cluster.Uid("worker");
        var workerTemplate = cluster.Template("worker");
        var next = await ImportUpdate(updateImporter, manifest, "maintenance-after-start");
        var nextProposal = new CreatePlanRequest
        {
            EnvironmentId = "initial",
            Reference = new() { ApplicationRecordId = next.ApplicationRecordId.ToString(), RevisionNumber = next.RevisionNumber.Value },
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = generation
        };
        var nextPlan = await resumed.CreatePlanAsync(nextProposal);
        Assert.Equal(PlanningStatus.Planned, nextPlan.Status);
        var nextCommit = await resumed.CommitPlanAsync(new() { PlanId = nextPlan.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, nextCommit.Status);
        Assert.Equal(++generation, nextCommit.Commit.Generation);
        var nextTarget = new GenerationRequest { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await resumed.ExecuteGenerationAsync(nextTarget)).Status);
        Assert.Equal("submitted", (await resumed.SubmitGenerationAsync(nextTarget)).Outcome);
        var nextApplied = await resumed.WaitGenerationAsync(new() { DeploymentId = nextTarget.DeploymentId, Generation = generation, RequestId = "maintenance-after-start" });
        Assert.True(nextApplied.CurrentApplied && nextApplied.CurrentReady, nextApplied.Outcome + "/" + nextApplied.CompletionReason);
        Assert.Equal(2, cluster.Replicas("api"));
        Assert.Equal(uid, cluster.Uid("api"));
        Assert.Equal("registry.example/app:v3", cluster.Image("api"));
        Assert.Equal(workerUid, cluster.Uid("worker"));
        Assert.True(JsonNode.DeepEquals(workerTemplate, cluster.Template("worker")));
        Assert.Equal(1, cluster.Replicas("worker"));

        var ambiguous = stop.Clone(); ambiguous.Component = ""; ambiguous.Workload = "main"; ambiguous.RequestId = Guid.NewGuid().ToString("D");
        var patchCount = cluster.Patches;
        Assert.Equal("refused", (await resumed.MaintainWorkloadsAsync(ambiguous)).Status);
        Assert.Equal(patchCount, cluster.Patches);
        cluster.ExternalReplicas(0, "worker");
        var zero = stop.Clone(); zero.Component = "worker"; zero.RequestId = Guid.NewGuid().ToString("D");
        var stoppedZero = await resumed.MaintainWorkloadsAsync(zero);
        Assert.True(stoppedZero.Status == "completed", stoppedZero.Status + "/" + string.Join(",", stoppedZero.Members.Select(row => row.Code)));
        Assert.Equal(0, Assert.Single(stoppedZero.Members).SavedReplicas);
        var startZero = zero.Clone(); startZero.Action = WorkloadMaintenanceAction.Start; startZero.RequestId = Guid.NewGuid().ToString("D");
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(startZero)).Status);
        Assert.Equal(0, cluster.Replicas("worker"));
        Assert.Equal(patchCount, cluster.Patches);
        var restartZero = zero.Clone(); restartZero.Action = WorkloadMaintenanceAction.Restart; restartZero.RequestId = Guid.NewGuid().ToString("D");
        Assert.Equal("refused", (await resumed.MaintainWorkloadsAsync(restartZero)).Status);
        Assert.Equal(patchCount, cluster.Patches);
        var unchanged = await resumed.CreatePlanAsync(new() { EnvironmentId = "initial", InstalledApplicationId = cluster.Application });
        Assert.Equal(PlanningStatus.Planned, unchanged.Status);
        var unchangedCommit = await resumed.CommitPlanAsync(new() { PlanId = unchanged.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, unchangedCommit.Status);
        Assert.Equal(generation, unchangedCommit.Commit.Generation);
        Assert.Equal(patchCount, cluster.Patches);
        manifest["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/worker:v2";
        var refusedRevision = await ImportUpdate(updateImporter, manifest, "unheld-zero-update");
        var refusedUpdate = await resumed.CreatePlanAsync(new()
        {
            EnvironmentId = "initial",
            Reference = new() { ApplicationRecordId = refusedRevision.ApplicationRecordId.ToString(), RevisionNumber = refusedRevision.RevisionNumber.Value },
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = generation
        });
        Assert.Equal(PlanningStatus.UnsupportedShape, refusedUpdate.Status);
        Assert.Equal(generation, (await final.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
        Assert.Equal(patchCount, cluster.Patches);
        // A selective Profile update changes only the running configured API.
        // The worker is still the exact unheld zero incarnation and is not affected.
        var zeroTemplate = cluster.Template("worker");
        var zeroUid = cluster.Uid("worker");
        profileToken = await ChooseAsync(resumed, cluster.Application, "maintenance-after-start", "normal", profileToken);
        var selectivePlan = await resumed.CreatePlanAsync(new() { EnvironmentId = "initial", InstalledApplicationId = cluster.Application });
        Assert.Equal(PlanningStatus.Planned, selectivePlan.Status);
        var selectiveCommit = await resumed.CommitPlanAsync(new() { PlanId = selectivePlan.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, selectiveCommit.Status);
        Assert.Equal(++generation, selectiveCommit.Commit.Generation);
        var selectiveTarget = new GenerationRequest { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await resumed.ExecuteGenerationAsync(selectiveTarget)).Status);
        Assert.Equal("submitted", (await resumed.SubmitGenerationAsync(selectiveTarget)).Outcome);
        cluster.KeepInactiveTerminating = true;
        var incomplete = await resumed.WaitGenerationAsync(new() { DeploymentId = selectiveTarget.DeploymentId, Generation = generation, RequestId = "maintenance-inactive-peer-blocked" });
        Assert.False(incomplete.CurrentApplied);
        Assert.False(incomplete.CurrentReady);
        Assert.Equal(generation - 1, (await final.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        Assert.Equal(patchCount + 1, cluster.Patches);
        cluster.KeepInactiveTerminating = false;
        var selectiveApplied = await resumed.WaitGenerationAsync(new() { DeploymentId = selectiveTarget.DeploymentId, Generation = generation, RequestId = "maintenance-inactive-peer" });
        Assert.True(selectiveApplied.CurrentApplied, selectiveApplied.Outcome + "/" + selectiveApplied.CompletionReason);
        Assert.False(selectiveApplied.CurrentReady);
        Assert.Equal("applied-with-inactive-workload", selectiveApplied.CompletionReason);
        Assert.DoesNotContain(selectiveApplied.Members, member => member.Subject.Contains("/worker/", StringComparison.Ordinal));
        Assert.Equal(1, selectiveApplied.RetainedWorkloads);
        var inactiveReplay = await resumed.WaitGenerationAsync(new() { DeploymentId = selectiveTarget.DeploymentId, Generation = generation, RequestId = "maintenance-inactive-peer" });
        Assert.True(inactiveReplay.Replayed);
        Assert.True(inactiveReplay.OriginalRequestApplied);
        Assert.False(inactiveReplay.OriginalRequestReady);
        Assert.False(inactiveReplay.CurrentReady);
        Assert.Equal("applied-with-inactive-workload", inactiveReplay.CompletionReason);
        Assert.Equal(0, cluster.Replicas("worker"));
        Assert.Equal(zeroUid, cluster.Uid("worker"));
        Assert.True(JsonNode.DeepEquals(zeroTemplate, cluster.Template("worker")));
        Assert.Equal(patchCount + 1, cluster.Patches);
        patchCount = cluster.Patches;
        var scaleZero = zero.Clone(); scaleZero.Action = WorkloadMaintenanceAction.Scale; scaleZero.Replicas = 2; scaleZero.RequestId = Guid.NewGuid().ToString("D");
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(scaleZero)).Status);
        Assert.Equal(2, cluster.Replicas("worker"));
        Assert.Equal(patchCount + 1, cluster.Patches);
        var apiTemplate = cluster.Template("api");
        var documentCount = await final.ConfigurationDocuments.AsNoTracking().CountAsync();
        var current = await final.ConfigurationDocuments.AsNoTracking().Where(row => row.Component == "api" && row.Generation == generation).Select(row => row.Id).SingleAsync();
        cluster.HpaTarget = "worker";
        var batchScale = scaleZero.Clone(); batchScale.Component = ""; batchScale.Replicas = 3; batchScale.RequestId = Guid.NewGuid().ToString("D");
        var mixed = await resumed.MaintainWorkloadsAsync(batchScale);
        Assert.Equal("partial", mixed.Status);
        Assert.Equal("Completed", mixed.Members.Single(row => row.Component == "api").State);
        Assert.Equal("Refused", mixed.Members.Single(row => row.Component == "worker").State);
        Assert.Equal(3, cluster.Replicas("api"));
        Assert.Equal(2, cluster.Replicas("worker"));
        Assert.Equal(patchCount + 2, cluster.Patches);
        Assert.Equal("partial", (await resumed.MaintainWorkloadsAsync(batchScale)).Status);
        Assert.Equal(patchCount + 2, cluster.Patches);
        Assert.Equal(uid, cluster.Uid("api"));
        Assert.True(JsonNode.DeepEquals(apiTemplate, cluster.Template("api")));
        var newPod = cluster.PodName("api", 2);
        kubernetes.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid, pod: newPod);
        var scaledDelivery = await delivery.DeliverRuntimeAsync(new() { BindingId = binding.Id.ToString("D"), RevisionId = current.ToString("D") }, headers);
        using var scaledContent = JsonDocument.Parse(scaledDelivery.Json.Memory);
        Assert.Equal("Information", scaledContent.RootElement.GetProperty("LogLevel"u8).GetString());
        Assert.Equal(documentCount, await final.ConfigurationDocuments.AsNoTracking().CountAsync());

        cluster.HpaTarget = null;
        var restart = stop.Clone(); restart.Action = WorkloadMaintenanceAction.Restart; restart.RequestId = Guid.NewGuid().ToString("D");
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(restart)).Status);
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(restart)).Status);
        Assert.Equal(patchCount + 3, cluster.Patches);
        Assert.Equal(uid, cluster.Uid("api"));
        Assert.Equal(3, cluster.Replicas("api"));
        Assert.Equal(documentCount, await final.ConfigurationDocuments.AsNoTracking().CountAsync());
        var restartedTemplate = cluster.Template("api");
        Assert.Equal(Guid.Parse(restart.RequestId).ToString("N"), (string?)restartedTemplate["metadata"]!["annotations"]![DeploymentMaintenance.RestartKey]);
        restartedTemplate["metadata"]!["annotations"]!.AsObject().Remove(DeploymentMaintenance.RestartKey);
        if (restartedTemplate["metadata"]!["annotations"]!.AsObject().Count == 0) restartedTemplate["metadata"]!.AsObject().Remove("annotations");
        Assert.True(JsonNode.DeepEquals(apiTemplate, restartedTemplate));
        // The controller appears between capture and the effect preflight. This is a
        // positively known refusal before the patch, so it must not block later requests.
        cluster.HpaTarget = "api";
        cluster.HpaFirstVisibleRead = cluster.HpaReads + 2;
        var raced = scaleZero.Clone(); raced.Component = "api"; raced.Replicas = 4; raced.RequestId = Guid.NewGuid().ToString("D");
        var raceResult = await resumed.MaintainWorkloadsAsync(raced);
        Assert.Equal("refused", raceResult.Status);
        Assert.Equal(patchCount + 3, cluster.Patches);
        Assert.Equal("maintenance-authority-unavailable", Assert.Single(raceResult.Members).Code);
        cluster.HpaTarget = null;
        Assert.Equal("refused", (await resumed.MaintainWorkloadsAsync(raced)).Status);
        raced.RequestId = Guid.NewGuid().ToString("D");
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(raced)).Status);
        Assert.Equal(4, cluster.Replicas("api"));
        Assert.Equal(patchCount + 4, cluster.Patches);
    }

    private static async Task ImportProfileAsync(ManifestOperator.ManifestOperatorClient client, int revision, string variant, string value)
    {
        var profile = new JsonObject
        {
            ["apiVersion"] = "haby.dev/v1alpha1",
            ["kind"] = "ConfigurationProfile",
            ["metadata"] = new JsonObject { ["id"] = "logging", ["revision"] = revision, ["variant"] = variant },
            ["spec"] = new JsonObject { ["staticContributions"] = new JsonObject { ["level"] = new JsonObject { ["documentRef"] = "settings", ["path"] = "/LogLevel", ["value"] = value } } }
        };
        Assert.Equal(ProfileStatus.Created, (await client.ImportProfileAsync(new() { Payload = ByteString.CopyFromUtf8(profile.ToJsonString()) })).Status);
    }

    private static async Task<string> ChooseAsync(ManifestOperator.ManifestOperatorClient client, string application, string version, string variant, string? token)
    {
        var assignment = new JsonObject
        {
            ["apiVersion"] = "haby.dev/v1alpha1",
            ["kind"] = "ConfigurationProfileAssignment",
            ["spec"] = new JsonObject
            {
                ["target"] = new JsonObject { ["kind"] = "component", ["applicationId"] = application, ["componentRef"] = "api" },
                ["decisions"] = new JsonArray(new JsonObject { ["kind"] = "use", ["profileRef"] = new JsonObject { ["profileId"] = "logging", ["variant"] = variant } })
            }
        };
        var request = new ApplyProfileAssignmentRequest { Environment = "initial", ApplicationVersion = version, Payload = ByteString.CopyFromUtf8(assignment.ToJsonString()) };
        if (token is null) request.ExpectedAbsence = true;
        else request.ExpectedConcurrencyToken = token;
        var result = await client.ApplyProfileAssignmentAsync(request);
        Assert.Equal(token is null ? ProfileAssignmentStatus.Created : ProfileAssignmentStatus.Updated, result.Status);
        return result.Assignment.ConcurrencyToken;
    }

    private sealed class MaintenanceDeploymentFixture
    {
        private const string Apps = "/apis/apps/v1/namespaces/test/deployments";
        private const string Accounts = "/api/v1/namespaces/test/serviceaccounts";
        private JsonObject? account;
        private readonly Dictionary<string, JsonObject> objects = new(StringComparer.Ordinal);
        internal string Application { get; set; } = "";
        internal bool KeepTerminating { get; set; }
        internal bool KeepInactiveTerminating { get; set; }
        internal string? HpaTarget { get; set; }
        internal int HpaReads { get; private set; }
        internal int HpaFirstVisibleRead { get; set; }
        internal int Patches { get; private set; }
        internal string? Uid(string component) => (string?)objects[Application + "-" + component + "-main"]["metadata"]!["uid"];
        internal string? Image(string component) => (string?)objects[Application + "-" + component + "-main"]["spec"]!["template"]!["spec"]!["containers"]![0]!["image"];
        internal string PodName(string component, int ordinal)
        {
            var marker = (string?)Template(component)["metadata"]?["annotations"]?[DeploymentMaintenance.RestartKey];
            return Application + "-" + component + "-main-pod-" + (marker is null ? "" : marker[..8] + "-") + ordinal;
        }
        internal JsonNode Template(string component) => objects[Application + "-" + component + "-main"]["spec"]!["template"]!.DeepClone();
        internal int Replicas(string component) => objects[Application + "-" + component + "-main"]["spec"]!["replicas"]!.GetValue<int>();
        internal void ExternalReplicas(int count, string component = "api")
        {
            var obj = objects[Application + "-" + component + "-main"];
            obj["spec"]!["replicas"] = count;
            Advance(obj);
        }
        private static void Advance(JsonObject obj)
        {
            var meta = obj["metadata"]!;
            var generation = (meta["generation"]?.GetValue<int>() ?? 0) + 1;
            meta["generation"] = generation; meta["resourceVersion"] = generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var count = obj["spec"]!["replicas"]!.GetValue<int>();
            obj["status"] = new JsonObject
            {
                ["observedGeneration"] = generation,
                ["replicas"] = count,
                ["updatedReplicas"] = count,
                ["readyReplicas"] = count,
                ["availableReplicas"] = count,
                ["conditions"] = new JsonArray(new JsonObject { ["type"] = "Available", ["status"] = count > 0 ? "True" : "False" })
            };
        }
        internal async Task<bool> HandleAsync(HttpContext context)
        {
            if (context.Request.Headers.Authorization != "Bearer fixture-token") return false;
            var path = context.Request.Path.Value!;
            var names = new[] { Application + "-api-main", Application + "-worker-main" };
            context.Response.ContentType = "application/json";
            var accountName = names[0] + "-runtime";
            if (HttpMethods.IsPost(context.Request.Method) && path == "/apis/authentication.k8s.io/v1/selfsubjectreviews")
            {
                context.Response.StatusCode = 201;
                await context.Response.WriteAsync("""{"apiVersion":"authentication.k8s.io/v1","kind":"SelfSubjectReview","status":{"userInfo":{"username":"fixture-operator","groups":["system:authenticated"]}}}"""); return true;
            }
            if (HttpMethods.IsPost(context.Request.Method) && path == "/apis/authorization.k8s.io/v1/selfsubjectaccessreviews")
            {
                var request = (await JsonNode.ParseAsync(context.Request.Body))!["spec"]!["resourceAttributes"]!;
                var exact = ((string?)request["verb"], (string?)request["resource"], (string?)request["namespace"] ?? "", (string?)request["name"] ?? "");
                if ((string?)request["group"] is not (null or "") || exact != ("get", "serviceaccounts", "test", accountName) &&
                    exact is not (("get", "namespaces", "", "test") or ("create", "serviceaccounts", "test", ""))) return false;
                context.Response.StatusCode = 201;
                await context.Response.WriteAsync("""{"apiVersion":"authorization.k8s.io/v1","kind":"SelfSubjectAccessReview","status":{"allowed":true}}"""); return true;
            }
            if (HttpMethods.IsGet(context.Request.Method) && path == "/api/v1/namespaces/test")
            {
                await context.Response.WriteAsync("""{"apiVersion":"v1","kind":"Namespace","metadata":{"name":"test"},"status":{"phase":"Active"}}"""); return true;
            }
            if (HttpMethods.IsGet(context.Request.Method) && path == Accounts + "/" + accountName)
            {
                if (account is null) context.Response.StatusCode = 404;
                await context.Response.WriteAsync(account?.ToJsonString() ?? """{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"NotFound","code":404}"""); return true;
            }
            if (HttpMethods.IsPost(context.Request.Method) && path == Accounts)
            {
                Assert.Null(account); account = (await JsonNode.ParseAsync(context.Request.Body))!.AsObject();
                Assert.Equal(accountName, (string?)account["metadata"]!["name"]);
                account["metadata"]!["uid"] = accountName + "-uid"; account["metadata"]!["resourceVersion"] = "1";
                context.Response.StatusCode = 201; await context.Response.WriteAsync(account.ToJsonString()); return true;
            }
            if (HttpMethods.IsPost(context.Request.Method) && path == Apps)
            {
                var obj = (await JsonNode.ParseAsync(context.Request.Body))!.AsObject();
                var name = obj["metadata"]!["name"]!.GetValue<string>();
                Assert.Contains(name, names); Assert.True(objects.TryAdd(name, obj));
                obj["metadata"]!["uid"] = name + "-uid"; Advance(obj);
                context.Response.StatusCode = 201; await context.Response.WriteAsync(obj.ToJsonString()); return true;
            }
            var named = names.SingleOrDefault(name => path == Apps + "/" + name);
            if (named is not null && HttpMethods.IsGet(context.Request.Method))
            {
                if (!objects.TryGetValue(named, out var obj)) context.Response.StatusCode = 404;
                await context.Response.WriteAsync(obj?.ToJsonString() ?? """{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"NotFound","code":404}"""); return true;
            }
            if (named is not null && HttpMethods.IsPatch(context.Request.Method) && objects.TryGetValue(named, out var current))
            {
                var patch = (await JsonNode.ParseAsync(context.Request.Body))!.AsArray();
                foreach (var operation in patch)
                {
                    var parts = operation!["path"]!.GetValue<string>().Split('/').Skip(1).Select(part => part.Replace("~1", "/", StringComparison.Ordinal)).ToArray();
                    JsonNode target = current;
                    foreach (var part in parts[..^1]) target = target is JsonArray array ? array[int.Parse(part, System.Globalization.CultureInfo.InvariantCulture)]! : target[part]!;
                    var field = parts[^1];
                    var verb = operation["op"]!.GetValue<string>();
                    if (target is JsonArray values)
                    {
                        var index = field == "-" ? values.Count : int.Parse(field, System.Globalization.CultureInfo.InvariantCulture);
                        if (verb == "test") Assert.True(JsonNode.DeepEquals(values[index], operation["value"]));
                        else if (verb == "remove") values.RemoveAt(index);
                        else if (verb == "add") values.Insert(index, operation["value"]!.DeepClone());
                        else { Assert.Equal("replace", verb); values[index] = operation["value"]!.DeepClone(); }
                    }
                    else if (verb == "test") Assert.True(JsonNode.DeepEquals(target[field], operation["value"]));
                    else if (verb == "remove") Assert.True(target.AsObject().Remove(field));
                    else { Assert.Contains(verb, new[] { "add", "replace" }); target[field] = operation["value"]!.DeepClone(); }
                }
                Patches++; Advance(current); await context.Response.WriteAsync(current.ToJsonString()); return true;
            }
            if (!HttpMethods.IsGet(context.Request.Method)) return false;
            var list = new JsonArray();
            if (path == "/apis/apps/v1/namespaces/test/replicasets" || path == "/api/v1/namespaces/test/pods")
            {
                foreach (var (name, obj) in objects)
                {
                    var template = obj["spec"]!["template"]!;
                    var rs = name + "-rs";
                    if (path.EndsWith("replicasets", StringComparison.Ordinal)) list.Add(new JsonObject { ["metadata"] = new JsonObject { ["name"] = rs, ["namespace"] = "test", ["uid"] = rs + "-uid", ["ownerReferences"] = Owner("Deployment", name, name + "-uid") }, ["spec"] = new JsonObject { ["template"] = template.DeepClone() } });
                    else if (obj["spec"]!["replicas"]!.GetValue<int>() > 0 || KeepTerminating && name == names[0] || KeepInactiveTerminating && name == names[1])
                    {
                        var replicas = obj["spec"]!["replicas"]!.GetValue<int>();
                        var component = name == names[0] ? "api" : "worker";
                        for (var index = 0; index < Math.Max(replicas, 1); index++)
                        {
                            var podName = PodName(component, index);
                            var metadata = template["metadata"]!.DeepClone(); metadata["name"] = podName; metadata["namespace"] = "test"; metadata["uid"] = podName + "-uid"; metadata["ownerReferences"] = Owner("ReplicaSet", rs, rs + "-uid");
                            if (replicas == 0) metadata["deletionTimestamp"] = "2026-01-01T00:00:00Z";
                            list.Add(new JsonObject { ["metadata"] = metadata, ["spec"] = template["spec"]!.DeepClone() });
                        }
                    }
                }
            }
            else if (path == "/apis/autoscaling/v2/namespaces/test/horizontalpodautoscalers")
            {
                HpaReads++;
                if (HpaTarget is { } component && HpaReads >= HpaFirstVisibleRead)
                    list.Add(new JsonObject
                    {
                        ["apiVersion"] = "autoscaling/v2",
                        ["kind"] = "HorizontalPodAutoscaler",
                        ["metadata"] = new JsonObject { ["name"] = "fixture-hpa", ["namespace"] = "test" },
                        ["spec"] = new JsonObject { ["scaleTargetRef"] = new JsonObject { ["apiVersion"] = "apps/v1", ["kind"] = "Deployment", ["name"] = Application + "-" + component + "-main" }, ["minReplicas"] = 1, ["maxReplicas"] = 5 }
                    });
            }
            else return false;
            await context.Response.WriteAsync(new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = "5" }, ["items"] = list }.ToJsonString()); return true;
        }
        private static JsonArray Owner(string kind, string name, string uid) => new(new JsonObject { ["apiVersion"] = "apps/v1", ["kind"] = kind, ["name"] = name, ["uid"] = uid, ["controller"] = true });
    }
}
