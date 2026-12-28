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
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    private async Task<(InternalScenario Scenario, JsonNode Manifest)> ConfiguredScaleBaselineAsync(
        MaintenanceDeploymentFixture cluster, WorkloadPlanAbsenceFixture kubernetes, int? declared = null)
    {
        JsonNode? manifest = null;
        var scenario = await InternalScenarioAsync(initialOnly: true, suppliedConfiguration: kubernetes.ConfigureAsync,
            actualKubernetesProbe: kubernetes.CheckFixtureBindingAsync, configureManifest: envelope =>
            {
                cluster.Application = envelope["manifest"]!["metadata"]!["id"]!.GetValue<string>();
                ConfiguredDocuments(envelope);
                if (declared.HasValue)
                    envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["overrides"] = new JsonObject { ["replicas"] = declared.Value };
                manifest = envelope.DeepClone();
            }, acceptGeneration: async (services, environment, revision) =>
            {
                await using var db = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + db.Database.GetConnectionString(), "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var accepted = await PlanCommitSubmitAsync(client, new()
                {
                    EnvironmentId = "initial",
                    Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                    Precondition = PlanningPrecondition.ExpectedAbsence
                });
                var applied = await client.WaitGenerationAsync(new() { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation, RequestId = "configured-initial" });
                Assert.True(applied.CurrentApplied && applied.CurrentReady, applied.Outcome + "/" + applied.CompletionReason);
                return new(DeploymentPlanId.Parse(accepted.Commit.PlanId), ApplicationDeploymentId.Parse(accepted.Commit.DeploymentId),
                    DeploymentGeneration.Create(accepted.Commit.Generation), DateTimeOffset.Parse(accepted.Commit.CommittedAtUtc), accepted.Commit.TechnicalActorId);
            });
        return (scenario, manifest!);
    }

    [Fact]
    public Task Direct_held_count_change_requires_verified_quiescence_and_preserves_the_physical_origin() =>
        VerifyHeldDeclarationAsync([3], 4);

    [Fact]
    public Task Changed_declaration_while_stopped_takes_effect_only_on_explicit_Start() =>
        VerifyHeldDeclarationAsync([2, 3, 4], 4);

    [Fact]
    public Task Unchanged_declaration_while_stopped_preserves_the_Scale_target() =>
        VerifyHeldDeclarationAsync([2], 2);

    [Fact]
    public Task Combined_count_and_image_edit_preserves_the_new_Start_target_through_later_updates() =>
        VerifyHeldDeclarationAsync([6, 7], 6);

    private async Task VerifyHeldDeclarationAsync(int[] edits, int target)
    {
        var cluster = new MaintenanceDeploymentFixture();
        await using var kubernetes = new WorkloadPlanAbsenceFixture(cluster.HandleAsync);
        await kubernetes.StartAsync();
        var (scenario, manifest) = await ConfiguredScaleBaselineAsync(cluster, kubernetes, 3);
        var uid = cluster.Uid("api");
        var generation = scenario.Commit.Generation.Value;
        var deployment = scenario.Commit.DeploymentId.ToString();
        await using var importer = InternalServices(scenario.Connection, scenario.Time);
        var properties = manifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
        WorkloadMaintenanceRequest Request(WorkloadMaintenanceAction action) => new()
        {
            Environment = "initial",
            ApplicationId = cluster.Application,
            Component = "api",
            Action = action,
            RequestId = Guid.NewGuid().ToString("D")
        };
        var reference = "";
        var direct = edits is [3];
        foreach (var version in edits.Append(0))
        {
            await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            if (reference.Length == 0)
            {
                Assert.Equal(3, cluster.Replicas("api"));
                var scale = Request(WorkloadMaintenanceAction.Scale);
                scale.Replicas = 2;
                Assert.Equal("completed", (await client.MaintainWorkloadsAsync(scale)).Status);
                Assert.Equal(2, cluster.Replicas("api"));
            }
            var stop = await client.MaintainWorkloadsAsync(Request(WorkloadMaintenanceAction.Stop));
            Assert.Equal("completed", stop.Status);
            var held = Assert.Single(stop.Members);
            Assert.Equal(2, held.SavedReplicas);
            if (reference.Length == 0) reference = held.StopReference;
            Assert.Equal(reference, held.StopReference);
            Assert.Equal(0, cluster.Replicas("api"));
            var writes = cluster.PatchRequests;
            if (version == 0)
            {
                var start = Request(WorkloadMaintenanceAction.Start);
                start.ExpectedGeneration = generation;
                start.StopReference = reference;
                if (direct)
                {
                    cluster.DropPatchReply = true;
                    Assert.Equal("pending", (await client.MaintainWorkloadsAsync(start)).Status);
                    Assert.Equal(writes + 1, cluster.PatchRequests);
                    cluster.DropPatchReply = false;
                    await host.StopAsync();
                    await using var recovery = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
                    await OperatorTestCredentials.StartWithIssuedOperatorAsync(recovery);
                    using var restored = GrpcChannel.ForAddress(recovery.Urls.Single());
                    var recovered = OperatorTestCredentials.Client(restored);
                    await StartAndUpdateAsync(recovered);
                }
                else await StartAndUpdateAsync(client);
                break;

                async Task StartAndUpdateAsync(ManifestOperator.ManifestOperatorClient client)
                {
                    Assert.Equal("completed", (await client.MaintainWorkloadsAsync(start)).Status);
                    Assert.Equal("completed", (await client.MaintainWorkloadsAsync(start)).Status);
                    Assert.Equal("submitted", (await client.SubmitGenerationAsync(new() { DeploymentId = deployment, Generation = generation })).Outcome);
                    Assert.Equal(target, cluster.Replicas("api"));
                    Assert.Equal(writes + 1, cluster.PatchRequests);
                    properties["image"]!["reference"] = "registry.example/app:resumed";
                    var resumed = await ImportUpdate(importer, manifest, "held-resumed");
                    await PlanCommitSubmitAsync(client, new()
                    {
                        EnvironmentId = "initial",
                        Reference = new() { ApplicationRecordId = resumed.ApplicationRecordId.ToString(), RevisionNumber = resumed.RevisionNumber.Value },
                        Precondition = PlanningPrecondition.ExpectedGeneration,
                        ExpectedGeneration = generation
                    }, deployment, ++generation);
                    var ready = await client.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = generation, RequestId = "held-resumed" });
                    Assert.True(ready.CurrentApplied && ready.CurrentReady, ready.Outcome + "/" + ready.CompletionReason);
                    Assert.Equal(target, cluster.Replicas("api"));
                    Assert.Equal(writes + 2, cluster.PatchRequests);
                }
            }
            if (version is 3 or 6) properties["overrides"]!["replicas"] = target;
            if (version != 3) properties["image"]!["reference"] = $"registry.example/app:v{version}";
            var revision = await ImportUpdate(importer, manifest, $"held-v{version}");
            var proposal = new CreatePlanRequest
            {
                EnvironmentId = "initial",
                Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = generation
            };
            if (direct)
            {
                cluster.HpaTarget = "api";
                var conflict = await client.CreatePlanAsync(proposal);
                Assert.Equal(PlanningStatus.PlanInputUnavailable, conflict.Status);
                Assert.Null(conflict.Plan);
                Assert.Equal(writes, cluster.PatchRequests);
                cluster.HpaTarget = null;
            }
            var commit = await PlanCommitSubmitAsync(client, proposal, deployment, ++generation);
            var review = (await client.GetPlanAsync(new() { PlanId = commit.Commit.PlanId })).Plan.WorkloadDescription;
            Assert.Equal("available", review.Status);
            var proposed = Assert.Single(review.Items);
            Assert.True(proposed.HasLiveReplicas && proposed.HasStartReplicas);
            Assert.Equal(0, proposed.LiveReplicas);
            Assert.Equal(version == 2 ? 2 : target, proposed.StartReplicas);
            Assert.Equal(version == 3 ? WorkloadDeploymentEffect.NoChange : WorkloadDeploymentEffect.TemplateRollout, proposed.DeploymentEffect);
            Assert.Equal(review, commit.DesiredGeneration.WorkloadDescription);
            if (direct)
            {
                await using var catalog = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                var accepted = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == generation);
                var graph = DurableOperationGraphCodec.Decode(accepted.GraphJson);
                var document = graph.WorkloadUpdate!.Document;
                var member = Assert.Single(document.Members);
                var actions = host.Services.GetRequiredService<InternalDurableActions>();
                await actions.RequireUpdateMaintenanceAsync(catalog, accepted, graph, default);
                foreach (var invalid in new[] { member with { StartReplicas = 5 }, member with { Maintenance = member.Maintenance! with { Request = Guid.NewGuid() } } })
                {
                    var substituted = graph.WithWorkloadUpdate(new(document with { Members = [invalid] }));
                    await Assert.ThrowsAsync<InvalidDataException>(() => actions.RequireUpdateMaintenanceAsync(catalog, accepted, substituted, default));
                }
                cluster.HpaTarget = "api";
                var blocked = await client.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = generation, RequestId = "held-hpa" });
                Assert.False(blocked.CurrentApplied);
                Assert.Equal("recipient-evidence-incomplete", blocked.CompletionReason);
                Assert.Equal(generation - 1, (await catalog.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.Equal(writes, cluster.PatchRequests);
                cluster.HpaTarget = null;
            }
            var applied = await client.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = generation, RequestId = $"held-v{version}" });
            Assert.True(applied.CurrentApplied && !applied.CurrentReady, applied.Outcome + "/" + applied.CompletionReason);
            Assert.Equal("applied-suspended", applied.CompletionReason);
            if (version == 3) Assert.Equal(1, applied.RetainedWorkloads);
            else Assert.Contains(applied.Members, row => row.Outcome == "Suspended");
            Assert.Equal(uid, cluster.Uid("api"));
            Assert.Equal(0, cluster.Replicas("api"));
            Assert.Equal(writes + (version == 3 ? 0 : 1), cluster.PatchRequests);
        }
    }

    [Fact]
    public async Task Declared_replica_edit_equal_to_manual_scale_retains_the_original_action_across_later_scale()
    {
        var cluster = new MaintenanceDeploymentFixture();
        await using var kubernetes = new WorkloadPlanAbsenceFixture(cluster.HandleAsync);
        await kubernetes.StartAsync();
        var (scenario, manifest) = await ConfiguredScaleBaselineAsync(cluster, kubernetes);
        var uid = cluster.Uid("api");
        var generation = scenario.Commit.Generation.Value;
        var deployment = scenario.Commit.DeploymentId.ToString();
        await using var importer = InternalServices(scenario.Connection, scenario.Time);
        var contexts = importer.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var properties = manifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
        var scale = new WorkloadMaintenanceRequest
        {
            Environment = "initial",
            ApplicationId = cluster.Application,
            Component = "api",
            Action = WorkloadMaintenanceAction.Scale,
            Replicas = 3,
            RequestId = Guid.NewGuid().ToString("D")
        };
        foreach (var generationStep in new[] { 1, 2 })
        {
            await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            if (generationStep == 2)
            {
                scale.RequestId = Guid.NewGuid().ToString("D");
                scale.Replicas = 5;
            }
            Assert.Equal("completed", (await client.MaintainWorkloadsAsync(scale)).Status);
            Assert.Equal(scale.Replicas, cluster.Replicas("api"));
            if (generationStep == 1)
                properties["overrides"] = new JsonObject { ["replicas"] = 3 };
            else
                properties["image"]!["reference"] = "registry.example/app:v2";
            var revision = await ImportUpdate(importer, manifest, $"same-v{generationStep}");
            await PlanCommitSubmitAsync(client, new()
            {
                EnvironmentId = "initial",
                Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = generation
            }, deployment, ++generation);
            if (generationStep == 1)
            {
                cluster.ExternalReplicas(2);
                var drift = await client.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = generation, RequestId = "scale-drift" });
                Assert.False(drift.CurrentApplied);
                Assert.Equal("recipient-evidence-incomplete", drift.CompletionReason);
                await using var stopped = await contexts.CreateDbContextAsync();
                Assert.True((await stopped.WorkloadMaintenanceMembers.AsNoTracking().SingleAsync()).CurrentReplicaBaseline);
                Assert.Equal(generation - 1, (await stopped.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.Equal(1, cluster.PatchRequests);
                cluster.ExternalReplicas(3);
            }
            var ready = await client.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = generation, RequestId = $"same-v{generationStep}" });
            Assert.True(ready.CurrentApplied && ready.CurrentReady, ready.Outcome + "/" + ready.CompletionReason);
            Assert.Equal(uid, cluster.Uid("api"));
            Assert.Equal(scale.Replicas, cluster.Replicas("api"));
            if (generationStep == 1)
            {
                var reread = await client.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = generation, RequestId = "fresh-same" });
                Assert.True(reread.CurrentApplied && reread.CurrentReady, "fresh/" + reread.Outcome + "/" + reread.CompletionReason);
            }
            Assert.Equal(generationStep == 1 ? 1 : 3, cluster.PatchRequests);
            await using var db = await contexts.CreateDbContextAsync();
            var active = await db.WorkloadMaintenanceMembers.AsNoTracking().Where(row => row.CurrentReplicaBaseline).ToArrayAsync();
            if (generationStep == 1) Assert.Empty(active);
            else Assert.Equal(Guid.Parse(scale.RequestId), Assert.Single(active).RequestId);
        }

        // The last physical write already incorporated Scale(5). Its earlier
        // request names another operation, so verify this writer's own receipt.
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var recovery = GrpcChannel.ForAddress(restarted.Urls.Single());
        var resumed = OperatorTestCredentials.Client(recovery);
        properties["overrides"]!["replicas"] = 5;
        foreach (var step in new[] { "declared-five", "retain-first", "image-three", "retain-second", "retain-again" })
        {
            if (step == "image-three") properties["image"]!["reference"] = "registry.example/app:v3";
            if (step is "retain-first" or "retain-again") properties["overrides"]!["minReadySeconds"] = 0;
            if (step == "retain-second") properties["overrides"]!.AsObject().Remove("minReadySeconds");
            var revision = await ImportUpdate(importer, manifest, step);
            await PlanCommitSubmitAsync(resumed, new()
            {
                EnvironmentId = "initial",
                Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = generation
            }, deployment, ++generation);
            if (step == "declared-five")
            {
                cluster.HpaTarget = "api";
                var denied = await resumed.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = generation, RequestId = "hpa" });
                Assert.False(denied.CurrentApplied);
                Assert.Equal("recipient-evidence-incomplete", denied.CompletionReason);
                Assert.Equal(3, cluster.PatchRequests);
                cluster.HpaTarget = null;
            }
            var ready = await resumed.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = generation, RequestId = step });
            Assert.True(ready.CurrentApplied && ready.CurrentReady, step + "/" + ready.Outcome + "/" + ready.CompletionReason);
            Assert.Equal(uid, cluster.Uid("api"));
            Assert.Equal(5, cluster.Replicas("api"));
            Assert.Equal(generation < 6 ? 3 : 4, cluster.PatchRequests);
            await using var db = await contexts.CreateDbContextAsync();
            Assert.False(await db.WorkloadMaintenanceMembers.AnyAsync(row => row.CurrentReplicaBaseline));
            var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == generation);
            var member = Assert.Single(DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate!.Document.Members);
            Assert.Equal(step != "image-three", member.RetainsDeployment);
            // G5 retains the G3 writer. G6 replaces it, G7 uses its immediate
            // baseline and G8 must carry only the G6 fingerprint.
            var writer = generation < 6 ? 3L : 6L;
            var expected = generation == writer + 2 ? await db.DeploymentGenerations.AsNoTracking()
                .Where(row => row.Generation == writer).Select(row => row.Fingerprint).SingleAsync() : null;
            Assert.Equal(expected, member.RetainedOriginFingerprint);
            Assert.Equal(writer, (await db.AppliedMemberFacts.AsNoTracking().SingleAsync(row =>
                row.Generation == generation && row.Role == AppliedMemberFacts.PrimaryRole)).FactGeneration);
        }
    }

    [Fact]
    public async Task Declared_replica_edit_supersedes_manual_scale_only_when_Applied()
    {
        var cluster = new MaintenanceDeploymentFixture();
        await using var kubernetes = new WorkloadPlanAbsenceFixture(cluster.HandleAsync);
        await kubernetes.StartAsync();
        var (scenario, manifest) = await ConfiguredScaleBaselineAsync(cluster, kubernetes);
        var uid = cluster.Uid("api");
        var generation = scenario.Commit.Generation.Value;
        var deployment = scenario.Commit.DeploymentId.ToString();
        await using var importer = InternalServices(scenario.Connection, scenario.Time);
        var contexts = importer.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var properties = manifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
        var scale = new WorkloadMaintenanceRequest
        {
            Environment = "initial",
            ApplicationId = cluster.Application,
            Component = "api",
            Action = WorkloadMaintenanceAction.Scale,
            Replicas = 3,
            RequestId = Guid.NewGuid().ToString("D")
        };
        async Task AssertBaselineAsync(bool active)
        {
            await using var db = await contexts.CreateDbContextAsync();
            var member = await db.WorkloadMaintenanceMembers.AsNoTracking().SingleAsync();
            Assert.Equal(Guid.Parse(scale.RequestId), member.RequestId);
            Assert.Equal("Completed", member.State);
            Assert.Equal(active, member.CurrentReplicaBaseline);
            Assert.False(member.ActiveHold);
        }
        foreach (var version in new[] { 2, 3, 4 })
        {
            await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            if (version == 2)
            {
                Assert.Equal("completed", (await client.MaintainWorkloadsAsync(scale)).Status);
                Assert.Equal(3, cluster.Replicas("api"));
            }
            if (version == 3)
                properties["overrides"] = new JsonObject { ["replicas"] = 4, ["minReadySeconds"] = 2 };
            var image = $"registry.example/app:v{version}";
            properties["image"]!["reference"] = image;
            var revision = await ImportUpdate(importer, manifest, $"declared-v{version}");
            var commit = await PlanCommitSubmitAsync(client, new()
            {
                EnvironmentId = "initial",
                Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = generation
            }, deployment, ++generation);
            var proposed = (await client.GetPlanAsync(new() { PlanId = commit.Commit.PlanId })).Plan.WorkloadDescription;
            Assert.Equal("available", proposed.Status);
            var effects = Assert.Single(proposed.Items);
            Assert.Equal(WorkloadDeploymentEffect.TemplateRollout, effects.DeploymentEffect);
            Assert.Equal(WorkloadDeliveryEffect.Reuse, effects.DeliveryEffect);
            Assert.Equal(proposed, commit.DesiredGeneration.WorkloadDescription);
            await AssertBaselineAsync(version < 4);
            var target = new GenerationRequest { DeploymentId = deployment, Generation = commit.Commit.Generation };
            Assert.Equal("submitted", (await client.SubmitGenerationAsync(target)).Outcome);
            var ready = await client.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = generation, RequestId = $"declared-v{version}" });
            Assert.True(ready.CurrentApplied && ready.CurrentReady, ready.Outcome + "/" + ready.CompletionReason);
            await AssertBaselineAsync(version == 2);
            Assert.Equal(uid, cluster.Uid("api"));
            Assert.Equal(image, cluster.Image("api"));
            Assert.Equal(version == 2 ? 3 : 4, cluster.Replicas("api"));
            Assert.Equal(version == 2 ? 0 : 2, cluster.MinReadySeconds("api"));
            Assert.Equal(version, cluster.PatchRequests);
            Assert.Equal(version, cluster.Patches);
        }
    }

    [Fact]
    public async Task Declared_replica_change_reuses_exact_runtime_delivery_for_existing_and_new_Pods()
    {
        var cluster = new MaintenanceDeploymentFixture();
        await using var kubernetes = new WorkloadPlanAbsenceFixture(cluster.HandleAsync);
        await kubernetes.StartAsync();
        var (scenario, manifest) = await ConfiguredScaleBaselineAsync(cluster, kubernetes);
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var recovery = GrpcChannel.ForAddress(restarted.Urls.Single());
        var client = OperatorTestCredentials.Client(recovery);
        var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(recovery);
        var contexts = restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using var before = await contexts.CreateDbContextAsync();
        var binding = await before.RuntimeIdentityBindings.AsNoTracking().SingleAsync();
        var account = RuntimeIdentityCodec.Receipt((await before.OwnedObjects.AsNoTracking().SingleAsync(row => row.Role == RuntimeIdentityCodec.Role)).Payload);
        var permission = await before.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
        Assert.Equal("Published", permission.Status);
        Assert.Equal(binding.Id, permission.BindingId);
        Assert.Equal((await before.ConfigurationDocuments.AsNoTracking().SingleAsync()).Id, permission.RevisionId);
        var uid = cluster.Uid("api");
        var template = cluster.Template("api");
        Assert.Equal(1, cluster.Replicas("api"));
        var originalPod = cluster.PodName("api", 0);
        async Task ReadAsync(int pod)
        {
            var name = cluster.PodName("api", pod);
            var token = WorkloadPlanAbsenceFixture.ProjectedToken + "-" + pod;
            kubernetes.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid, token, name);
            var headers = new Metadata { { "authorization", "Bearer " + token } };
            var result = await delivery.DeliverRuntimeAsync(new() { BindingId = binding.Id.ToString("D"), RevisionId = permission.RevisionId.ToString("D") }, headers);
            using var document = JsonDocument.Parse(result.Json.Memory);
            Assert.Equal("frozen", document.RootElement.GetProperty("Mode"u8).GetString());
        }
        await ReadAsync(0);
        var unchanged = await client.CreatePlanAsync(new() { EnvironmentId = "initial", InstalledApplicationId = cluster.Application });
        Assert.Equal(PlanningStatus.Planned, unchanged.Status);
        static WorkloadReviewItem Review(WorkloadReview review, WorkloadDeploymentEffect effect)
        {
            Assert.Equal("available", review.Status);
            var item = Assert.Single(review.Items);
            Assert.Equal(effect, item.DeploymentEffect);
            Assert.Equal(WorkloadDeliveryEffect.Reuse, item.DeliveryEffect);
            return item;
        }
        var noChange = Review(unchanged.Plan.WorkloadDescription, WorkloadDeploymentEffect.NoChange);
        var unchangedCommit = await client.CommitPlanAsync(new() { PlanId = unchanged.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, unchangedCommit.Status);
        Assert.Equal(noChange, Review(unchangedCommit.DesiredGeneration.WorkloadDescription, WorkloadDeploymentEffect.NoChange));
        Assert.Equal(scenario.Commit.Generation.Value, unchangedCommit.Commit.Generation);
        Assert.Equal(unchangedCommit, await client.CommitPlanAsync(new() { PlanId = unchanged.Plan.PlanId }));
        Assert.Equal(0, cluster.Patches);
        await using var importer = InternalServices(scenario.Connection, scenario.Time);
        var deployment = scenario.Commit.DeploymentId.ToString();
        var generation = scenario.Commit.Generation.Value;
        var properties = manifest!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
        properties["overrides"] = new JsonObject { ["replicas"] = 1 };
        var equivalent = await ImportUpdate(importer, manifest, "explicit-default");
        await PlanCommitSubmitAsync(client, new()
        {
            EnvironmentId = "initial",
            Reference = new() { ApplicationRecordId = equivalent.ApplicationRecordId.ToString(), RevisionNumber = equivalent.RevisionNumber.Value },
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = generation
        }, deployment, ++generation);
        var retained = await client.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = generation, RequestId = "same-count" });
        Assert.True(retained.CurrentApplied && retained.CurrentReady, retained.Outcome + "/" + retained.CompletionReason);
        Assert.Equal(0, cluster.Patches);
        properties["overrides"] = new JsonObject { ["replicas"] = 2 };
        var revision = await ImportUpdate(importer, manifest, "declared-scale");
        var plan = await client.CreatePlanAsync(new()
        {
            EnvironmentId = "initial",
            Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = generation
        });
        Assert.Equal(PlanningStatus.Planned, plan.Status);
        var commit = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, commit.Status);
        Assert.Equal(generation + 1, commit.Commit.Generation);
        var patch = Review(plan.Plan.WorkloadDescription, WorkloadDeploymentEffect.PatchInPlace);
        Assert.Equal(patch, Review(commit.DesiredGeneration.WorkloadDescription, WorkloadDeploymentEffect.PatchInPlace));
        Assert.Equal(patch, Review((await client.GetPlanAsync(new() { PlanId = plan.Plan.PlanId })).Plan.WorkloadDescription, WorkloadDeploymentEffect.PatchInPlace));
        var target = new GenerationRequest { DeploymentId = deployment, Generation = commit.Commit.Generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
        cluster.DropPatchReply = true;
        var stopped = await client.SubmitGenerationAsync(target);
        Assert.Equal("stopped", stopped.Outcome);
        Assert.Equal("dispatch-uncertain", stopped.Reason);
        Assert.Equal(1, cluster.Patches);
        await restarted.StopAsync();
        await using var resumed = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(resumed);
        using var reconnected = GrpcChannel.ForAddress(resumed.Urls.Single());
        client = OperatorTestCredentials.Client(reconnected);
        delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(reconnected);
        contexts = resumed.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var recovered = await client.SubmitGenerationAsync(target);
        Assert.True(recovered.Outcome == "submitted", recovered.Outcome + "/" + recovered.Reason);
        var wait = await client.WaitGenerationAsync(new() { DeploymentId = deployment, Generation = commit.Commit.Generation, RequestId = "declared-scale" });
        Assert.True(wait.CurrentApplied && wait.CurrentReady, wait.Outcome + "/" + wait.CompletionReason);
        Assert.Equal(2, cluster.Replicas("api"));
        Assert.Equal(uid, cluster.Uid("api"));
        Assert.True(JsonNode.DeepEquals(template, cluster.Template("api")));
        Assert.Equal(originalPod, cluster.PodName("api", 0));
        Assert.NotEqual(originalPod, cluster.PodName("api", 1));
        await ReadAsync(0);
        await ReadAsync(1);
        kubernetes.AssertTokenReviewed(3);
        var alias = await client.CreatePlanAsync(new() { EnvironmentId = "initial", InstalledApplicationId = cluster.Application });
        Assert.Equal(PlanningStatus.Planned, alias.Status);
        var aliasReview = Review(alias.Plan.WorkloadDescription, WorkloadDeploymentEffect.NoChange);
        var acceptedAlias = await client.CommitPlanAsync(new() { PlanId = alias.Plan.PlanId });
        Assert.Equal(target.Generation, acceptedAlias.Commit.Generation);
        Assert.Equal(aliasReview, Review(acceptedAlias.DesiredGeneration.WorkloadDescription, WorkloadDeploymentEffect.NoChange));
        Assert.Equal(patch, Review((await client.GetGenerationAsync(target)).DesiredGeneration.WorkloadDescription, WorkloadDeploymentEffect.PatchInPlace));
        Assert.Equal(unchangedCommit.Commit, (await client.CommitPlanAsync(new() { PlanId = unchanged.Plan.PlanId })).Commit);
        await using var after = await contexts.CreateDbContextAsync();
        var accepted = await after.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == target.Generation);
        var inventory = DurableOperationGraphCodec.Decode(accepted.GraphJson).WorkloadUpdate!.Document;
        var member = Assert.Single(inventory.Members);
        Assert.False(member.RetainsDeployment);
        Assert.True(member.RetainsDelivery);
        Assert.Empty(member.PrepareDocuments);
        Assert.Empty(inventory.ObsoletePublications);
        Assert.Equal(permission.Id, Assert.Single(inventory.RetainedPublications).Permission);
        var published = await after.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
        Assert.Equal(permission.Id, published.Id);
        Assert.Equal(permission.ConcurrencyToken, published.ConcurrencyToken);
        Assert.Equal(permission.RevisionId, (await after.ConfigurationDocuments.AsNoTracking().SingleAsync()).Id);
        Assert.Equal(binding.Id, (await after.RuntimeIdentityBindings.AsNoTracking().SingleAsync()).Id);
        Assert.Equal(1, cluster.Patches);
        Assert.Equal(1, cluster.PatchRequests);

        // A later scale cannot rely on permission that was revoked after planning.
        properties["overrides"] = new JsonObject { ["replicas"] = 3 };
        var proposed = await ImportUpdate(importer, manifest, "revoked-scale");
        var blocked = await client.CreatePlanAsync(new()
        {
            EnvironmentId = "initial",
            Reference = new() { ApplicationRecordId = proposed.ApplicationRecordId.ToString(), RevisionNumber = proposed.RevisionNumber.Value },
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = target.Generation
        });
        Assert.Equal(PlanningStatus.Planned, blocked.Status);
        var original = InternalRuntimePublication.ReadReceipt(await after.RuntimePublicationReceipts.AsNoTracking()
            .SingleAsync(row => row.RequestKey == published.LastRequest));
        var revoked = await resumed.Services.GetRequiredService<InternalRuntimePublication>().ApplyAsync(original.Request with
        {
            Key = "declared-scale-revocation",
            Operation = RuntimePublicationOperation.RevokePermission,
            ExpectedToken = published.ConcurrencyToken,
            Origin = null
        }, default);
        Assert.Equal(RuntimePublicationOutcome.Revoked, revoked.Receipt.Outcome);
        var refusal = await client.CommitPlanAsync(new() { PlanId = blocked.Plan.PlanId });
        Assert.Equal(CommitStatus.PlanStale, refusal.Status);
        Assert.Equal(CommitPlanStaleReason.FrozenInputsChanged, refusal.StaleReason);
        Assert.Null(refusal.Commit);
        await using var verify = await contexts.CreateDbContextAsync();
        var owner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
        Assert.Equal(target.Generation, owner.DesiredGeneration);
        Assert.Equal(target.Generation, owner.AppliedGeneration);
        Assert.Equal(1, cluster.PatchRequests);
    }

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
                var accepted = await PlanCommitSubmitAsync(client, new() { EnvironmentId = "initial", Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value }, Precondition = PlanningPrecondition.ExpectedAbsence });
                var target = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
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
        var phases = new MaintenancePhaseProbe();
        var history = new SupersededGenerationReads { MeasureRows = true };
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"],
            services => services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(phases, history)));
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
            var committed = await PlanCommitSubmitAsync(resumed, proposal, scenario.Commit.DeploymentId.ToString(), ++generation);
            var review = (await resumed.GetPlanAsync(new() { PlanId = committed.Commit.PlanId })).Plan.WorkloadDescription;
            Assert.Equal("available", review.Status);
            Assert.Equal(review, committed.DesiredGeneration.WorkloadDescription);
            var api = Assert.Single(review.Items, item => item.ComponentId == "api");
            Assert.Equal(WorkloadDeploymentEffect.TemplateRollout, api.DeploymentEffect);
            Assert.Equal(index == 2 ? WorkloadDeliveryEffect.Reuse : WorkloadDeliveryEffect.Prepare, api.DeliveryEffect);
            var target = new GenerationRequest { DeploymentId = committed.Commit.DeploymentId, Generation = generation };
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
        var nextCommit = await PlanCommitSubmitAsync(resumed, nextProposal, scenario.Commit.DeploymentId.ToString(), ++generation);
        var nextTarget = new GenerationRequest { DeploymentId = nextCommit.Commit.DeploymentId, Generation = generation };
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
        var selectiveCommit = await PlanCommitSubmitAsync(resumed, new() { EnvironmentId = "initial", InstalledApplicationId = cluster.Application },
            scenario.Commit.DeploymentId.ToString(), ++generation);
        var selectiveTarget = new GenerationRequest { DeploymentId = selectiveCommit.Commit.DeploymentId, Generation = generation };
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
        history.SupersededIds = (await final.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation < generation)
            .Select(row => row.Id).Concat(final.DeploymentGenerations.Where(row => row.Generation < generation).Select(row => row.PlanId))
            .ToArrayAsync()).ToHashSet();
        async Task<Haby.Operator.Contracts.WorkloadMaintenanceReply> MeasureAsync(string phase, WorkloadMaintenanceRequest request)
        {
            history.Phase = phase;
            history.MinimumGeneration = generation;
            try { return await resumed.MaintainWorkloadsAsync(request); }
            finally { history.MinimumGeneration = 0; }
        }
        Assert.Equal("completed", (await MeasureAsync("Scale", scaleZero)).Status);
        Assert.Equal(2, cluster.Replicas("worker"));
        Assert.Equal(patchCount + 1, cluster.Patches);
        var apiTemplate = cluster.Template("api");
        var documentCount = await final.ConfigurationDocuments.AsNoTracking().CountAsync();
        var current = await final.ConfigurationDocuments.AsNoTracking().Where(row => row.Component == "api" && row.Generation == generation).Select(row => row.Id).SingleAsync();
        cluster.HpaTarget = "worker";
        var batchScale = scaleZero.Clone(); batchScale.Component = ""; batchScale.Replicas = 3; batchScale.RequestId = Guid.NewGuid().ToString("D");
        var mixed = await MeasureAsync("ScaleBatch", batchScale);
        Assert.Equal("partial", mixed.Status);
        Assert.Equal("Completed", mixed.Members.Single(row => row.Component == "api").State);
        Assert.Equal("Refused", mixed.Members.Single(row => row.Component == "worker").State);
        Assert.Equal(3, cluster.Replicas("api"));
        Assert.Equal(2, cluster.Replicas("worker"));
        Assert.Equal(patchCount + 2, cluster.Patches);
        Assert.Equal("partial", (await MeasureAsync("ScaleReplay", batchScale)).Status);
        Console.WriteLine($"Maintenance {history.Totals} {history.RowSummary} history={history.Count} {history.Summary} outside={history.Outside}");
        Assert.True(history.CommandsFor("Scale") > 0 && history.CommandsFor("ScaleBatch") > 0 && history.CommandsFor("ScaleReplay") > 0);
        Assert.True(history.Count == 0 && history.Outside == 0, history.Summary + history.OutsideSummary);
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
        var raced = scaleZero.Clone(); raced.Component = "api"; raced.Replicas = 4; raced.RequestId = Guid.NewGuid().ToString("D");
        phases.BeforeEffect(Guid.Parse(raced.RequestId), () => cluster.HpaTarget = "api");
        var raceResult = await resumed.MaintainWorkloadsAsync(raced);
        Assert.True(phases.Injected);
        Assert.Equal("refused", raceResult.Status);
        Assert.Equal(patchCount + 3, cluster.Patches);
        Assert.Equal("maintenance-authority-unavailable", Assert.Single(raceResult.Members).Code);
        cluster.HpaTarget = null;
        Assert.Equal("refused", (await resumed.MaintainWorkloadsAsync(raced)).Status);
        raced.RequestId = Guid.NewGuid().ToString("D");
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(raced)).Status);
        Assert.Equal(4, cluster.Replicas("api"));
        Assert.Equal(patchCount + 4, cluster.Patches);

        // Both independently selected Workloads can succeed under one request.
        batchScale.Replicas = 6; batchScale.RequestId = Guid.NewGuid().ToString("D");
        var beforeBatch = cluster.Patches;
        var beforeApi = cluster.Template("api");
        var beforeWorker = cluster.Template("worker");
        var all = await resumed.MaintainWorkloadsAsync(batchScale);
        Assert.Equal("completed", all.Status);
        Assert.Equal(2, all.Members.Count);
        Assert.All(all.Members, item => Assert.Equal("Completed", item.State));
        Assert.Equal(6, cluster.Replicas("api"));
        Assert.Equal(6, cluster.Replicas("worker"));
        Assert.Equal(uid, cluster.Uid("api"));
        Assert.Equal(workerUid, cluster.Uid("worker"));
        Assert.True(JsonNode.DeepEquals(beforeApi, cluster.Template("api")));
        Assert.True(JsonNode.DeepEquals(beforeWorker, cluster.Template("worker")));
        Assert.Equal(beforeBatch + 2, cluster.Patches);
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(batchScale)).Status);
        Assert.Equal(beforeBatch + 2, cluster.Patches);
        Assert.Equal(documentCount, await final.ConfigurationDocuments.AsNoTracking().CountAsync());

        // All changes were confined to api. The worker keeps the exact initial
        // physical action without reconstructing the original generation.
        var worker = await final.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.Component == "worker");
        var retained = await final.AppliedMemberFacts.AsNoTracking().SingleAsync(row => row.Generation == generation &&
            row.ManagedWorkloadId == worker.Id && row.Role == AppliedMemberFacts.PrimaryRole);
        var firstWorker = await final.AppliedMemberFacts.AsNoTracking().SingleAsync(row =>
            row.Generation == scenario.Commit.Generation.Value && row.ManagedWorkloadId == worker.Id &&
            row.Role == AppliedMemberFacts.PrimaryRole);
        var peers = await final.AppliedMemberFacts.AsNoTracking().Where(row => row.ManagedWorkloadId == worker.Id &&
            row.Role == AppliedMemberFacts.PrimaryRole).OrderBy(row => row.Generation).ToArrayAsync();
        Assert.Equal(Enumerable.Range(1, (int)generation).Select(value => (long)value), peers.Select(row => row.Generation));
        Assert.All(peers, row =>
        {
            Assert.Equal(scenario.Commit.Generation.Value, row.FactGeneration);
            Assert.Equal(firstWorker.OperationId, row.OperationId);
            Assert.Equal(firstWorker.AttemptId, row.AttemptId);
            Assert.Equal(firstWorker.ConfirmationId, row.ConfirmationId);
        });
        Assert.False(await final.ActionIntents.AsNoTracking().AnyAsync(row => row.Generation > 1 &&
            row.Component == "worker" && row.ActionContract == InternalDeploymentAction.Update));
        IQueryable<DurableActionIntentRow> RetainedIntent(ManifestCatalogDbContext db) => db.ActionIntents.Where(row =>
            row.DeploymentId == retained.DeploymentId && row.Generation == retained.FactGeneration && row.OperationId == retained.OperationId);
        var beforeDamage = cluster.PatchRequests;
        var originalFingerprint = await RetainedIntent(final).AsNoTracking().Select(row => row.InputFingerprint).SingleAsync();
        var graphs = await final.DeploymentGenerations.AsNoTracking().OrderBy(row => row.Generation).ToArrayAsync();
        Assert.Equal(graphs[0].Fingerprint, originalFingerprint);
        foreach (var successor in graphs.Skip(1))
        {
            var update = DurableOperationGraphCodec.Decode(successor.GraphJson).WorkloadUpdate!.Document;
            var savedWorker = update.Members.Single(row => row.ManagedIdentity == worker.Id);
            Assert.True(savedWorker.RetainsDeployment);
            Assert.Equal(successor.Generation == 2 ? null : originalFingerprint, savedWorker.RetainedOriginFingerprint);
        }
        var latest = DurableOperationGraphCodec.Decode(graphs[^1].GraphJson).WorkloadUpdate!.Document;
        var saved = latest.Members.Single(row => row.ManagedIdentity == worker.Id);
        var terminal = await AppliedMemberFacts.ReadActionAsync(final, retained.DeploymentId, retained.FactGeneration,
            retained.OperationId, worker.Id, retained.OutputContract, default);
        AppliedMemberFacts.RequireRetainedOrigin(latest, saved, terminal);
        foreach (var damaged in new[]
        {
            saved with { RetainedOriginFingerprint = null },
            saved with { RetainedOriginFingerprint = graphs[^1].Fingerprint },
            saved with { OriginGeneration = 2 },
            saved with { Operation = "foreign" },
            saved with { Attempt = Guid.NewGuid() }
        })
            Assert.Throws<InvalidDataException>(() => AppliedMemberFacts.RequireRetainedOrigin(latest, damaged, terminal));
        var foreignFingerprint = await final.DeploymentGenerations.AsNoTracking().Where(row => row.Generation == generation)
            .Select(row => row.Fingerprint).SingleAsync();
        Assert.NotEqual(originalFingerprint, foreignFingerprint);
        await CorruptImmutableAsync(scenario, db => RetainedIntent(db).ExecuteUpdateAsync(set =>
            set.SetProperty(row => row.InputFingerprint, foreignFingerprint)));
        scaleZero.RequestId = Guid.NewGuid().ToString("D");
        Assert.Equal("unavailable", (await resumed.MaintainWorkloadsAsync(scaleZero)).Status);
        Assert.Equal(beforeBatch + 2, cluster.Patches);
        Assert.Equal(beforeDamage, cluster.PatchRequests);
        Assert.False(await final.WorkloadMaintenanceRequests.AsNoTracking().AnyAsync(row => row.Id == Guid.Parse(scaleZero.RequestId)));
        await CorruptImmutableAsync(scenario, db => RetainedIntent(db).ExecuteUpdateAsync(set =>
            set.SetProperty(row => row.InputFingerprint, originalFingerprint).SetProperty(row => row.RequestId, "different-request")));
        scaleZero.RequestId = Guid.NewGuid().ToString("D");
        Assert.Equal("unavailable", (await resumed.MaintainWorkloadsAsync(scaleZero)).Status);
        Assert.Equal(beforeBatch + 2, cluster.Patches);
        Assert.Equal(beforeDamage, cluster.PatchRequests);
        Assert.False(await final.WorkloadMaintenanceRequests.AsNoTracking().AnyAsync(row => row.Id == Guid.Parse(scaleZero.RequestId)));
    }

    [Fact]
    public async Task Public_supersession_preserves_confirmed_scale_for_both_deployments()
    {
        var cluster = new MaintenanceDeploymentFixture();
        await using var kubernetes = new WorkloadPlanAbsenceFixture(cluster.HandleAsync);
        await kubernetes.StartAsync();
        JsonNode? manifest = null;
        var scenario = await InternalScenarioAsync(initialOnly: true, twoComponents: true,
            suppliedConfiguration: kubernetes.ConfigureAsync, actualKubernetesProbe: kubernetes.CheckFixtureBindingAsync,
            configureManifest: envelope =>
            {
                cluster.Application = envelope["manifest"]!["metadata"]!["id"]!.GetValue<string>();
                manifest = envelope.DeepClone();
            });
        var history = new SupersededGenerationReads { MeasureRows = true };
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"],
            services => services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(history)));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var target = new GenerationRequest { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = 1 };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
        Assert.Equal("submitted", (await client.SubmitGenerationAsync(target)).Outcome);
        Assert.True((await client.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = 1, RequestId = "initial" })).CurrentApplied);
        var scale = new WorkloadMaintenanceRequest
        {
            Environment = "initial", ApplicationId = cluster.Application, Action = WorkloadMaintenanceAction.Scale,
            Replicas = 6, RequestId = Guid.NewGuid().ToString("D")
        };
        Assert.Equal("completed", (await client.MaintainWorkloadsAsync(scale)).Status);
        var initialScale = Guid.Parse(scale.RequestId);
        var prior = cluster.Patches;
        var api = cluster.Uid("api");
        var worker = cluster.Uid("worker");
        await using var importer = InternalServices(scenario.Connection, scenario.Time);
        async Task<CreatePlanRequest> ProposalAsync(string version, bool supersede, string? workerVersion = null)
        {
            foreach (var component in new[] { "api", "worker" })
                manifest!["manifest"]!["spec"]!["components"]![component]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:" + (component == "worker" ? workerVersion ?? version : version);
            await ImportUpdate(importer, manifest!, version);
            var proposal = new CreatePlanRequest
            {
                EnvironmentId = "initial", Version = new() { ApplicationId = cluster.Application, ApplicationVersion = version },
                Supersede = supersede
            };
            if (!supersede)
            {
                proposal.Precondition = PlanningPrecondition.ExpectedGeneration;
                proposal.ExpectedGeneration = target.Generation;
            }
            return proposal;
        }
        var planned = await client.CreatePlanAsync(await ProposalAsync("1.0.2", false));
        Assert.Equal(PlanningStatus.Planned, planned.Status);
        var committed = await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, committed.Status);
        target.Generation = 2;
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
        Assert.Equal(prior, cluster.Patches);
        var successor = await client.CreatePlanAsync(await ProposalAsync("1.0.3", true));
        Assert.Equal(PlanningStatus.Planned, successor.Status);
        Assert.Equal(CommitStatus.Committed, (await client.CommitPlanAsync(new() { PlanId = successor.Plan.PlanId })).Status);
        target.Generation = 3;
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
        var factory = importer.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using (var probe = await factory.CreateDbContextAsync())
        {
            var id = Guid.Parse(scale.RequestId);
            var workerId = await probe.ManagedWorkloads.AsNoTracking().Where(row => row.Component == "worker").Select(row => row.Id).SingleAsync();
            var member = probe.WorkloadMaintenanceMembers.Where(row => row.RequestId == id && row.ManagedWorkloadId == workerId);
            Assert.Equal(1, await member.ExecuteUpdateAsync(set => set.SetProperty(row => row.CurrentReplicaBaseline, false)));
            Assert.NotEqual("submitted", (await client.SubmitGenerationAsync(target)).Outcome);
            Assert.Equal(prior, cluster.Patches);
            Assert.False(await probe.ActionIntents.AsNoTracking().AnyAsync(row => row.Generation == target.Generation));
            Assert.Equal(1, await member.ExecuteUpdateAsync(set => set.SetProperty(row => row.CurrentReplicaBaseline, true)));
        }
        Assert.Equal("submitted", (await client.SubmitGenerationAsync(target)).Outcome);
        Assert.Equal(6, cluster.Replicas("api"));
        Assert.Equal(6, cluster.Replicas("worker"));
        Assert.Equal(api, cluster.Uid("api"));
        Assert.Equal(worker, cluster.Uid("worker"));
        var wait = new GenerationWaitRequest { DeploymentId = target.DeploymentId, Generation = 3, RequestId = "superseded-scale" };
        Assert.True((await client.WaitGenerationAsync(wait)).CurrentApplied);
        Assert.True((await client.WaitGenerationAsync(wait)).OriginalRequestApplied);
        Assert.Equal(prior + 2, cluster.Patches);

        // G3 wrote six replicas. A later Scale changes live state only. The
        // superseding target returns the worker to its G3 image without writing it.
        scale.RequestId = Guid.NewGuid().ToString("D");
        scale.Component = "worker";
        scale.Replicas = 4;
        Assert.Equal("completed", (await client.MaintainWorkloadsAsync(scale)).Status);
        var stable = cluster.Template("worker");
        planned = await client.CreatePlanAsync(await ProposalAsync("1.0.4", false));
        Assert.Equal(PlanningStatus.Planned, planned.Status);
        Assert.Equal(CommitStatus.Committed, (await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId })).Status);
        target.Generation = 4;
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
        var correction = await ProposalAsync("1.0.5", true, "1.0.3");
        cluster.ExternalReplicas(5, "worker");
        Assert.NotEqual(PlanningStatus.Planned, (await client.CreatePlanAsync(correction)).Status);
        Assert.Equal(prior + 3, cluster.Patches);
        cluster.ExternalReplicas(4, "worker");
        await using var catalog = await factory.CreateDbContextAsync();
        var workerKey = await catalog.ManagedWorkloads.AsNoTracking().Where(row => row.Component == "worker").Select(row => row.Id).SingleAsync();
        var original = catalog.WorkloadMaintenanceMembers.Where(row => row.RequestId == initialScale && row.ManagedWorkloadId == workerKey);
        var effect = await original.AsNoTracking().Select(row => row.Effect).SingleAsync();
        Assert.Equal(1, await original.Where(row => !row.CurrentReplicaBaseline).ExecuteUpdateAsync(set => set.SetProperty(row => row.Effect, (string?)null)));
        Assert.NotEqual(PlanningStatus.Planned, (await client.CreatePlanAsync(correction)).Status);
        Assert.Equal(prior + 3, cluster.Patches);
        Assert.Equal(1, await original.ExecuteUpdateAsync(set => set.SetProperty(row => row.Effect, effect)));
        history.SupersededIds = (await catalog.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation < 3)
            .Select(row => row.Id).Concat(catalog.DeploymentGenerations.Where(row => row.Generation < 3).Select(row => row.PlanId))
            .ToArrayAsync()).ToHashSet();
        var applied = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == 3);
        var handoff = DurableOperationGraphCodec.Decode(applied.GraphJson).IncompleteSupersession!;
        var ready = await catalog.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row => row.Generation == 2 && row.Stage == "ResourcesReady");
        Assert.Equal(ready.Id, handoff.Checkpoint);
        Assert.Equal(ready.EvidenceFingerprint, handoff.CheckpointHash);
        history.DirectCorrectiveCheckpoint = handoff.Checkpoint;
        history.Phase = "Plan";
        history.MinimumGeneration = 3;
        var current = await client.CreatePlanAsync(correction);
        Assert.Equal(PlanningStatus.Planned, current.Status);
        history.Phase = "Commit";
        Assert.Equal(CommitStatus.Committed, (await client.CommitPlanAsync(new() { PlanId = current.Plan.PlanId })).Status);
        target.Generation = 5;
        history.Phase = "Execute";
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
        history.Phase = "Submit";
        Assert.Equal("submitted", (await client.SubmitGenerationAsync(target)).Outcome);
        history.Phase = "Wait";
        wait.Generation = 5;
        wait.RequestId = "retained-scale";
        Assert.True((await client.WaitGenerationAsync(wait)).CurrentApplied);
        Assert.Equal(6, cluster.Replicas("api"));
        Assert.Equal(4, cluster.Replicas("worker"));
        Assert.Equal(worker, cluster.Uid("worker"));
        Assert.True(JsonNode.DeepEquals(stable, cluster.Template("worker")));
        Assert.Equal(prior + 4, cluster.Patches);
        history.MinimumGeneration = 0;
        Console.WriteLine($"Supersession direct={history.DirectCorrectiveCheckpointQueries} {history.Totals} {history.RowSummary} history={history.Count} {history.Summary} outside={history.Outside}");
        Assert.True(history.DirectCorrectiveCheckpointQueries > 0);
        scale.RequestId = Guid.NewGuid().ToString("D");
        scale.Replicas = 3;
        history.SupersededIds = (await catalog.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation < 5)
            .Select(row => row.Id).Concat(catalog.DeploymentGenerations.Where(row => row.Generation < 5).Select(row => row.PlanId))
            .ToArrayAsync()).ToHashSet();
        var currentGraph = DurableOperationGraphCodec.Decode((await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == 5)).GraphJson);
        history.DirectCorrectiveCheckpoint = currentGraph.IncompleteSupersession!.Checkpoint;
        var workerMember = currentGraph.WorkloadUpdate!.Document.Members.Single(member => member.Component == "worker");
        Assert.Equal(initialScale, workerMember.RetainedMaintenanceRequest);
        Assert.NotEqual(initialScale, workerMember.Maintenance!.Request);
        Assert.Null(currentGraph.WorkloadUpdate.Document.Members.Single(member => member.Component == "api").RetainedMaintenanceRequest);
        var beforeDirect = history.DirectCorrectiveCheckpointQueries;
        history.Phase = "Scale";
        history.MinimumGeneration = 5;
        var after = await client.MaintainWorkloadsAsync(scale);
        history.MinimumGeneration = 0;
        Console.WriteLine($"Retained maintenance direct={history.DirectCorrectiveCheckpointQueries - beforeDirect} {history.Totals} {history.RowSummary} history={history.Count} {history.Summary} outside={history.Outside}");
        Assert.True(after.Status == "completed", after.Status + "/" + string.Join(",", after.Members.Select(row => row.Code)));
        Assert.Equal(3, cluster.Replicas("worker"));
        Assert.Equal(worker, cluster.Uid("worker"));
        Assert.True(JsonNode.DeepEquals(stable, cluster.Template("worker")));
        Assert.Equal("completed", (await client.MaintainWorkloadsAsync(scale)).Status);
        Assert.Equal(prior + 5, cluster.Patches);
        Assert.True(history.Count == 0 && history.Outside == 0, history.Summary + history.OutsideSummary);

        await host.StopAsync();
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var recovery = GrpcChannel.ForAddress(restarted.Urls.Single());
        var resumed = OperatorTestCredentials.Client(recovery);
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(scale)).Status);
        Assert.Equal(prior + 5, cluster.Patches);

        var stop = new WorkloadMaintenanceRequest
        {
            Environment = "initial", ApplicationId = cluster.Application, Component = "worker",
            Action = WorkloadMaintenanceAction.Stop, RequestId = Guid.NewGuid().ToString("D")
        };
        var stopped = await resumed.MaintainWorkloadsAsync(stop);
        Assert.Equal("completed", stopped.Status);
        Assert.Equal(3, Assert.Single(stopped.Members).SavedReplicas);
        Assert.Equal(0, cluster.Replicas("worker"));
        var start = stop.Clone();
        start.Action = WorkloadMaintenanceAction.Start;
        start.RequestId = Guid.NewGuid().ToString("D");
        start.StopReference = Assert.Single(stopped.Members).StopReference;
        start.ExpectedGeneration = 5;
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(start)).Status);
        Assert.Equal("completed", (await resumed.MaintainWorkloadsAsync(start)).Status);
        Assert.Equal(3, cluster.Replicas("worker"));
        Assert.Equal(worker, cluster.Uid("worker"));
        Assert.Equal(prior + 7, cluster.Patches);

        // G3 was written using the first Scale. Subsequent maintenance must
        // authenticate that association even after the active baseline rotates.

        var foreign = await catalog.WorkloadMaintenanceMembers.AsNoTracking().Where(row => row.RequestId == initialScale && row.ManagedWorkloadId != workerKey)
            .Select(row => row.Effect).SingleAsync();
        async Task RefuseDamagedOriginAsync()
        {
            scale.RequestId = Guid.NewGuid().ToString("D");
            scale.Replicas = 5;
            Assert.Equal("unavailable", (await resumed.MaintainWorkloadsAsync(scale)).Status);
            Assert.False(await catalog.WorkloadMaintenanceRequests.AsNoTracking().AnyAsync(row => row.Id == Guid.Parse(scale.RequestId)));
            Assert.Equal(prior + 7, cluster.Patches);
        }
        foreach (var damaged in new[] { null, foreign, "{}" })
        {
            Assert.Equal(1, await original.ExecuteUpdateAsync(set => set.SetProperty(row => row.Effect, damaged)));
            await RefuseDamagedOriginAsync();
        }
        Assert.Equal(1, await original.ExecuteUpdateAsync(set => set.SetProperty(row => row.Effect, effect)));
        var request = catalog.WorkloadMaintenanceRequests.Where(row => row.Id == initialScale);
        Assert.Equal(1, await request.ExecuteUpdateAsync(set => set.SetProperty(row => row.Generation, 3)));
        await RefuseDamagedOriginAsync();
    }

    private static async Task<CommitReply> PlanCommitSubmitAsync(ManifestOperator.ManifestOperatorClient client, CreatePlanRequest proposal,
        string? deployment = null, long? generation = null)
    {
        var planned = await client.CreatePlanAsync(proposal);
        Assert.True(planned.Status == PlanningStatus.Planned, $"Generation {generation}: {planned.Status}");
        var committed = await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, committed.Status);
        if (deployment is not null) Assert.Equal(deployment, committed.Commit.DeploymentId);
        if (generation is not null) Assert.Equal(generation.Value, committed.Commit.Generation);
        var target = new GenerationRequest { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
        var submitted = await client.SubmitGenerationAsync(target);
        Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Reason);
        return committed;
    }

    private sealed class MaintenancePhaseProbe : SaveChangesInterceptor
    {
        private Guid request;
        private Action? beforeEffect;
        internal bool Injected { get; private set; }
        internal void BeforeEffect(Guid target, Action inject) { request = target; beforeEffect = inject; }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (beforeEffect is not null && eventData.Context!.ChangeTracker.Entries<WorkloadMaintenanceMemberRow>()
                .Any(entry => entry.Entity.RequestId == request && entry.Entity.State == "Dispatched"))
            {
                beforeEffect(); beforeEffect = null; Injected = true;
            }
            return ValueTask.FromResult(result);
        }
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
        internal bool DropPatchReply { get; set; }
        internal int PatchRequests { get; private set; }
        internal bool KeepInactiveTerminating { get; set; }
        internal string? HpaTarget { get; set; }
        internal int Patches { get; private set; }
        internal string? Uid(string component) => (string?)objects[Application + "-" + component + "-main"]["metadata"]!["uid"];
        internal string? Image(string component) => (string?)objects[Application + "-" + component + "-main"]["spec"]!["template"]!["spec"]!["containers"]![0]!["image"];
        internal string PodName(string component, int ordinal)
        {
            var marker = (string?)Template(component)["metadata"]?["annotations"]?[DeploymentMaintenance.RestartKey];
            return Application + "-" + component + "-main-pod-" + (marker is null ? "" : marker[..8] + "-") + ordinal;
        }
        internal JsonNode Template(string component) => objects[Application + "-" + component + "-main"]["spec"]!["template"]!.DeepClone();
        internal int MinReadySeconds(string component) => objects[Application + "-" + component + "-main"]["spec"]!["minReadySeconds"]?.GetValue<int>() ?? 0;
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
                PatchRequests++;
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
                Patches++; Advance(current);
                if (DropPatchReply) { context.Abort(); return true; }
                await context.Response.WriteAsync(current.ToJsonString()); return true;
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
                if (HpaTarget is { } component)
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
