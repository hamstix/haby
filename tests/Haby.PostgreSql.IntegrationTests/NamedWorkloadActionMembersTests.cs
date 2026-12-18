using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Grpc.Net.Client;
using Grpc.Core;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using System.Text.Json.Nodes;
using Haby.Kubernetes;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task Existing_singleton_action_survives_member_index_upgrade_and_retains_unique_admission()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true);
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var handler = new InternalDeploymentAction(services.GetRequiredService<ISecretStore>());
        var actions = Actions(services, handler);
        var key = await actions.AcceptAsync(scenario.Commit, InitialSubject, InternalDeploymentAction.Create, "legacy-singleton", default);
        var before = (await actions.HistoryAsync(key, default))!;
        Assert.Equal("", before.Intent.ActionMember);
        Assert.Equal(nameof(DurableOperationState.Pending), before.Operation.State);
        Assert.Empty(before.Attempts);
        const string previous = "20261217074234_PersistProfileVariantNames";
        await using (var downgrade = await contexts.CreateDbContextAsync())
        {
            await downgrade.GetService<IMigrator>().MigrateAsync(previous);
            Assert.Equal(previous, (await downgrade.Database.GetAppliedMigrationsAsync()).Last());
            // Seeded exact old shape: the only dropped field is the empty discriminator.
            Assert.Equal(1, await downgrade.Database.SqlQuery<int>($"SELECT count(*)::int AS \"Value\" FROM durable_action_intents").SingleAsync());
        }
        await using (var upgraded = await contexts.CreateDbContextAsync())
        {
            await upgraded.GetService<IMigrator>().MigrateAsync();
            Assert.Equal(upgraded.Database.GetMigrations(), await upgraded.Database.GetAppliedMigrationsAsync());
            var stored = await upgraded.ActionIntents.AsNoTracking().SingleAsync();
            Assert.Equal("", stored.ActionMember);
            Assert.Equal(before.Intent.OperationId, stored.OperationId);
            Assert.Equal(before.Intent.Marker, stored.Marker);
            Assert.Equal(before.Intent.ManagedIdentity, stored.ManagedIdentity);
            Assert.Equal(before.Intent.Payload, stored.Payload);
            Assert.Equal(before.Intent.CheckpointId, stored.CheckpointId);
        }
        await using var restarted = InternalServices(scenario.Connection, scenario.Time);
        var restored = Actions(restarted, new InternalDeploymentAction(restarted.GetRequiredService<ISecretStore>()));
        Assert.Equal(key, await restored.AcceptAsync(scenario.Commit, InitialSubject, InternalDeploymentAction.Create, "legacy-singleton", default));
        var conflict = await Assert.ThrowsAsync<DbUpdateException>(async () => await restored.AcceptAsync(scenario.Commit,
            InitialSubject, InternalDeploymentAction.Create, "duplicate-singleton", default));
        Assert.Equal(PostgresErrorCodes.UniqueViolation, Assert.IsType<PostgresException>(conflict.InnerException).SqlState);
        await using var verify = await contexts.CreateDbContextAsync();
        Assert.Single(await verify.ActionIntents.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.OwnedObjects.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public Task Public_named_network_acquisition_recovers_each_lost_service_reply_without_repeating_effects() => CheckNamedNetworkAsync(update: false);

    [Fact]
    public Task Public_network_only_update_preserves_Deployment_template_and_exact_network_identity() => CheckNamedNetworkAsync(update: true);

    [Fact]
    public Task Public_configured_network_only_update_retains_exact_authorized_publication() => CheckNamedNetworkAsync(update: true, configured: true);

    [Fact]
    public Task Public_configured_network_only_update_refuses_revoked_publication() => CheckNamedNetworkAsync(update: true, configured: true, revoke: true);

    [Fact]
    public Task Public_image_update_after_named_membership_retirement_preserves_current_network() => CheckNamedNetworkAsync(update: true, imageAfterRetirement: true);

    private async Task CheckNamedNetworkAsync(bool update, bool configured = false, bool revoke = false, bool imageAfterRetirement = false)
    {
        var network = new NamedNetworkFixture(configured);
        var initialEffects = configured ? 6 : 5;
        await using var kubernetes = new WorkloadPlanAbsenceFixture(network.HandleAsync);
        await kubernetes.StartAsync();
        string? environmentKey = null;
        JsonNode? manifest = null;
        var scenario = await InternalScenarioAsync(initialOnly: true, suppliedConfiguration: kubernetes.ConfigureAsync,
            actualKubernetesProbe: kubernetes.CheckFixtureBindingAsync,
            configureManifest: envelope =>
            {
                if (configured) ConfiguredDocuments(envelope);
                var properties = envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
                properties["nameOverride"] = "installed-api";
                properties["ports"] = JsonNode.Parse("""{"http":{"containerPort":5005},"grpc":{"containerPort":5006},"udp":{"containerPort":8125,"protocol":"UDP"}}"""u8);
                properties["services"] = JsonNode.Parse("""
                    {"primary":{"type":"ClusterIP","ports":{"http-local":{"port":80,"targetPort":"http"},"grpc-local":{"port":5006,"targetPort":"grpc"},"telemetry":{"port":8125,"targetPort":"http"}}},
                    "http-discovery":{"type":"Headless","ports":{"http":{"port":5005}}},"grpc-discovery":{"type":"Headless","ports":{"grpc":{"port":5006}}}}
                    """u8);
                properties["ingresses"] = JsonNode.Parse("""{"external":{"routes":[{"hostLabel":"orders","path":"/","serviceRef":"primary","port":"http-local"}]}}"""u8);
                manifest = envelope.DeepClone();
            }, configurePlacement: placement => placement["ingress"] = JsonNode.Parse("""{"enabled":true,"domain":"example.test","className":"private"}"""u8),
            acceptGeneration: async (services, environment, revision) =>
            {
                await using var read = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                environmentKey = (await read.Environments.AsNoTracking().SingleAsync()).EnvironmentId;
                await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + read.Database.GetConnectionString(), "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var planned = await client.CreatePlanAsync(new()
                {
                    EnvironmentId = environmentKey,
                    Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                    Precondition = PlanningPrecondition.ExpectedAbsence,
                    Acquisitions = new() { Workloads = new() { Mode = Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate } }
                });
                Assert.Equal(PlanningStatus.Planned, planned.Status);
                Assert.Empty(network.Writes);
                var accepted = await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, accepted.Status);
                Assert.Empty(network.Writes);
                var target = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
                Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
                Assert.Empty(network.Writes);
                Assert.Equal("adoption-manager-handoff-required", (await client.SubmitGenerationAsync(target)).Reason);
                Assert.Empty(network.Writes);
                target.AdoptionManagerHandoff = true;
                var first = await client.SubmitGenerationAsync(target);
                Assert.Equal("stopped", first.Outcome);
                Assert.True(network.Writes.Count == 1, first.Reason + "/" + first.Outcome + "/" + network.AttemptedPatches);
                return new(DeploymentPlanId.Parse(accepted.Commit.PlanId), ApplicationDeploymentId.Parse(target.DeploymentId),
                    DeploymentGeneration.Create(target.Generation), DateTimeOffset.Parse(accepted.Commit.CommittedAtUtc), accepted.Commit.TechnicalActorId);
            });
        var request = new GenerationRequest { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = scenario.Commit.Generation.Value, AdoptionManagerHandoff = true };
        await using (var second = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]))
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(second);
            using var channel = GrpcChannel.ForAddress(second.Urls.Single());
            var reply = await OperatorTestCredentials.Client(channel).SubmitGenerationAsync(request);
            Assert.Equal("stopped", reply.Outcome);
            Assert.Equal(2, network.Writes.Count);
        }
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var recovery = GrpcChannel.ForAddress(restarted.Urls.Single());
        var resumed = OperatorTestCredentials.Client(recovery);
        var submitted = await resumed.SubmitGenerationAsync(request);
        Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Reason + "/" + network.Writes.Values.Sum());
        Assert.Equal(initialEffects, network.Writes.Count);
        Assert.All(network.Writes.Values, count => Assert.Equal(1, count));
        var wait = await resumed.WaitGenerationAsync(new() { DeploymentId = request.DeploymentId, Generation = request.Generation, RequestId = "named-network-ready" });
        Assert.True(wait.CurrentApplied, wait.Outcome + "/" + wait.CompletionReason);
        Assert.Equal("submitted", (await resumed.SubmitGenerationAsync(request)).Outcome);
        Assert.Equal(initialEffects, network.Writes.Count);
        await using var verify = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var intents = await verify.ActionIntents.AsNoTracking().Where(item => item.ActionContract == "haby.kubernetes.adopt-service/v1").OrderBy(item => item.ActionMember).ToArrayAsync();
        Assert.Equal(new[] { "service:grpc-discovery", "service:http-discovery", "service:primary" }, intents.Select(item => item.ActionMember));
        Assert.Equal(3, intents.Select(item => item.Marker).Distinct().Count());
        Assert.Equal(3, intents.Select(item => item.OperationId).Distinct().Count());
        foreach (var intent in intents)
        {
            var attempts = await verify.DurableOperationAttempts.AsNoTracking().Where(item => item.OperationId == intent.OperationId).ToArrayAsync();
            Assert.Single(attempts);
            Assert.Equal(intent.ActionMember == "service:grpc-discovery" ? nameof(DurableAttemptOutcome.Succeeded) : nameof(DurableAttemptOutcome.Uncertain), attempts[0].Outcome);
        }
        Assert.Equal(1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        Assert.Equal("10.43.1.5", network.PrimaryAddress);
        Assert.Equal("primary-original", network.PrimaryUid);
        Guid? publication = null;
        RuntimeIdentityBindingRow? binding = null;
        RuntimeAccountReceipt? runtime = null;
        if (configured)
        {
            var permission = await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
            publication = permission.RevisionId;
            binding = await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync();
            runtime = RuntimeIdentityCodec.Receipt((await verify.OwnedObjects.AsNoTracking().SingleAsync(row => row.Role == RuntimeIdentityCodec.Role)).Payload);
            await Deliver(recovery, 1);
        }
        if (!update) return;
        var properties = manifest!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
        if (imageAfterRetirement)
        {
            var services = properties["services"]!.AsObject();
            Assert.True(services.Remove("http-discovery"));
            services["metrics"] = JsonNode.Parse("""{"type":"Headless","ports":{"http":{"port":5005}}}"""u8);
            await using var catalog = InternalServices(scenario.Connection, scenario.Time);
            var membershipRevision = await ImportUpdate(catalog, manifest, "image-after-membership");
            var membership = await resumed.CreatePlanAsync(new()
            {
                EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = membershipRevision.ApplicationRecordId.ToString(), RevisionNumber = membershipRevision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = request.Generation
            });
            Assert.Equal(PlanningStatus.Planned, membership.Status);
            var accepted = await resumed.CommitPlanAsync(new() { PlanId = membership.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, accepted.Status);
            var generation = new GenerationRequest { DeploymentId = request.DeploymentId, Generation = accepted.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await resumed.ExecuteGenerationAsync(generation)).Status);
            Assert.Equal("stopped", (await resumed.SubmitGenerationAsync(generation)).Outcome);
            await using var imageHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(imageHost);
            using var imageChannel = GrpcChannel.ForAddress(imageHost.Urls.Single());
            var imageClient = OperatorTestCredentials.Client(imageChannel);
            var recoveredMembership = await imageClient.SubmitGenerationAsync(generation);
            Assert.True(recoveredMembership.Outcome == "submitted", recoveredMembership.Outcome + "/" + recoveredMembership.Reason);
            var appliedMembership = await imageClient.WaitGenerationAsync(new() { DeploymentId = generation.DeploymentId, Generation = generation.Generation, RequestId = "image-membership" });
            Assert.True(appliedMembership.CurrentApplied, appliedMembership.Outcome + "/" + appliedMembership.CompletionReason);
            Assert.False(network.HasService("http-discovery"));
            Assert.True(network.HasService("metrics"));
            Assert.Equal(initialEffects + 2, network.Writes.Values.Sum());
            properties["image"]!["reference"] = "registry.example/app:v2";
            var imageRevision = await ImportUpdate(catalog, manifest, "image-after-retirement");
            var imagePlan = await imageClient.CreatePlanAsync(new()
            {
                EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = imageRevision.ApplicationRecordId.ToString(), RevisionNumber = imageRevision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = generation.Generation
            });
            Assert.Equal(PlanningStatus.Planned, imagePlan.Status);
            Assert.Empty(imagePlan.Plan.WorkloadCompanions);
            Assert.Equal(initialEffects + 2, network.Writes.Values.Sum());
            var imageAccepted = await imageClient.CommitPlanAsync(new() { PlanId = imagePlan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, imageAccepted.Status);
            var imageGeneration = new GenerationRequest { DeploymentId = generation.DeploymentId, Generation = imageAccepted.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await imageClient.ExecuteGenerationAsync(imageGeneration)).Status);
            var unchanged = JsonNode.Parse(network.DeploymentTemplate!)!;
            unchanged["spec"]!["containers"]![0]!["image"] = "registry.example/app:v2";
            var imageSubmitted = await imageClient.SubmitGenerationAsync(imageGeneration);
            Assert.True(imageSubmitted.Outcome == "submitted", imageSubmitted.Outcome + "/" + imageSubmitted.Reason);
            Assert.Equal(initialEffects + 3, network.Writes.Values.Sum());
            Assert.Equal("installed-api-uid", network.DeploymentUid);
            Assert.True(JsonNode.DeepEquals(unchanged, JsonNode.Parse(network.DeploymentTemplate!)));
            var retiring = await imageClient.WaitGenerationAsync(new() { DeploymentId = imageGeneration.DeploymentId, Generation = imageGeneration.Generation, RequestId = "image-membership-old-recipient" });
            Assert.False(retiring.CurrentApplied);
            Assert.Equal("old-recipients-present", retiring.CompletionReason);
            Assert.Equal(generation.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            network.RetireOldImageRecipients();
            var appliedImage = await imageClient.WaitGenerationAsync(new() { DeploymentId = imageGeneration.DeploymentId, Generation = imageGeneration.Generation, RequestId = "image-membership-applied" });
            Assert.True(appliedImage.CurrentApplied, appliedImage.Outcome + "/" + appliedImage.CompletionReason);
            Assert.Equal(imageGeneration.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.False(network.HasService("http-discovery"));
            Assert.True(network.HasService("metrics"));
            Assert.Equal("primary-original", network.PrimaryUid);
            Assert.Equal("submitted", (await imageClient.SubmitGenerationAsync(imageGeneration)).Outcome);
            Assert.Equal(initialEffects + 3, network.Writes.Values.Sum());
            return;
        }
        properties["services"]!["primary"]!["ports"]!["http-local"]!["port"] = 81;
        await using var catalogServices = InternalServices(scenario.Connection, scenario.Time);
        var revision = await ImportUpdate(catalogServices, manifest, "named-network-successor");
        var planned = await resumed.CreatePlanAsync(new()
        {
            EnvironmentId = environmentKey,
            Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = request.Generation
        });
        Assert.Equal(PlanningStatus.Planned, planned.Status);
        Assert.Equal(initialEffects, network.Writes.Values.Sum());
        var commit = await resumed.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, commit.Status);
        Assert.Equal(initialEffects, network.Writes.Values.Sum());
        var successor = new GenerationRequest { DeploymentId = request.DeploymentId, Generation = commit.Commit.Generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await resumed.ExecuteGenerationAsync(successor)).Status);
        var template = network.DeploymentTemplate;
        if (revoke)
        {
            var permission = await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
            var original = InternalRuntimePublication.ReadReceipt(await verify.RuntimePublicationReceipts.AsNoTracking().SingleAsync(row => row.RequestKey == permission.LastRequest));
            var revoked = await restarted.Services.GetRequiredService<InternalRuntimePublication>().ApplyAsync(original.Request with
            {
                Key = "revoke-before-named-network-update",
                Operation = RuntimePublicationOperation.RevokePermission,
                ExpectedToken = permission.ConcurrencyToken,
                Origin = null
            }, default);
            Assert.Equal("Revoked", revoked.CurrentPermission!.Status);
            var stopped = await resumed.SubmitGenerationAsync(successor);
            Assert.Equal("stopped", stopped.Outcome);
            Assert.Equal(initialEffects, network.Writes.Values.Sum());
            Assert.Equal(80, network.PrimaryPort);
            Assert.Equal(template, network.DeploymentTemplate);
            Assert.Equal(request.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Empty(await verify.ActionIntents.AsNoTracking().Where(item => item.Generation == successor.Generation).ToArrayAsync());
            Assert.Empty(await verify.ManagedObjectStates.AsNoTracking().ToArrayAsync());
            Assert.Single(await verify.ConfigurationDocuments.AsNoTracking().ToArrayAsync());
            await Deliver(recovery, 2, denied: true);
            return;
        }
        var firstUpdate = await resumed.SubmitGenerationAsync(successor);
        Assert.True(firstUpdate.Outcome == "stopped" && network.Writes.Values.Sum() == initialEffects + 1, firstUpdate.Outcome + "/" + firstUpdate.Reason);
        Assert.Equal(81, network.PrimaryPort);
        Assert.Equal(template, network.DeploymentTemplate);
        await using var updateHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(updateHost);
        using var updateChannel = GrpcChannel.ForAddress(updateHost.Urls.Single());
        var updateClient = OperatorTestCredentials.Client(updateChannel);
        var recovered = await updateClient.SubmitGenerationAsync(successor);
        Assert.True(recovered.Outcome == "submitted", recovered.Outcome + "/" + recovered.Reason);
        Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
        network.ChangePrimaryPort(82);
        var drift = await updateClient.WaitGenerationAsync(new() { DeploymentId = successor.DeploymentId, Generation = successor.Generation, RequestId = "named-network-drift" });
        Assert.False(drift.CurrentReady);
        Assert.False(drift.CurrentApplied);
        Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
        network.ChangePrimaryPort(81);
        var completed = await updateClient.WaitGenerationAsync(new() { DeploymentId = successor.DeploymentId, Generation = successor.Generation, RequestId = "named-network-update" });
        Assert.True(completed.CurrentApplied, completed.Outcome + "/" + completed.CompletionReason);
        Assert.Equal(81, network.PrimaryPort);
        Assert.Equal("10.43.1.5", network.PrimaryAddress);
        Assert.Equal("primary-original", network.PrimaryUid);
        Assert.Equal(template, network.DeploymentTemplate);
        Assert.Equal("submitted", (await updateClient.SubmitGenerationAsync(successor)).Outcome);
        Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
        await using var current = await updateHost.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(successor.Generation, (await current.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        var updated = Assert.Single(await current.ActionIntents.AsNoTracking().Where(item => item.Generation == successor.Generation).ToArrayAsync());
        Assert.Equal("service:primary", updated.ActionMember);
        var state = Assert.Single(await current.ManagedObjectStates.AsNoTracking().ToArrayAsync());
        Assert.Equal("adopted-service:primary", state.Role);
        Assert.Equal(successor.Generation, state.Generation);
        Assert.Equal(updated.OperationId, state.OperationId);
        if (configured)
        {
            var permission = await current.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
            Assert.Equal(publication, permission.RevisionId);
            Assert.Equal("Published", permission.Status);
            Assert.Single(await current.RuntimePublicationReceipts.AsNoTracking().ToArrayAsync());
            Assert.Single(await current.ConfigurationDocuments.AsNoTracking().ToArrayAsync());
            await Deliver(updateChannel, 2);
        }

        if (!configured)
        {
            properties["services"]!["primary"]!["ports"]!["http-local"]!["port"] = 82;
            var laterRevision = await ImportUpdate(catalogServices, manifest, "named-network-later-successor");
            var later = await updateClient.CreatePlanAsync(new()
            {
                EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = laterRevision.ApplicationRecordId.ToString(), RevisionNumber = laterRevision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = successor.Generation
            });
            Assert.Equal(PlanningStatus.Planned, later.Status);
            Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
            var laterCommit = await updateClient.CommitPlanAsync(new() { PlanId = later.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, laterCommit.Status);
            var laterRequest = new GenerationRequest { DeploymentId = successor.DeploymentId, Generation = laterCommit.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await updateClient.ExecuteGenerationAsync(laterRequest)).Status);
            var laterSubmitted = await updateClient.SubmitGenerationAsync(laterRequest);
            Assert.True(laterSubmitted.Outcome == "submitted", laterSubmitted.Outcome + "/" + laterSubmitted.Reason);
            var final = await updateClient.WaitGenerationAsync(new() { DeploymentId = laterRequest.DeploymentId, Generation = laterRequest.Generation, RequestId = "named-network-later-update" });
            Assert.True(final.CurrentApplied, final.Outcome + "/" + final.CompletionReason);
            Assert.Equal(82, network.PrimaryPort);
            Assert.Equal("primary-original", network.PrimaryUid);
            Assert.Equal("10.43.1.5", network.PrimaryAddress);
            Assert.Equal(template, network.DeploymentTemplate);
            Assert.Equal("submitted", (await updateClient.SubmitGenerationAsync(laterRequest)).Outcome);
            Assert.Equal(initialEffects + 2, network.Writes.Values.Sum());
            var finalState = Assert.Single(await current.ManagedObjectStates.AsNoTracking().ToArrayAsync());
            Assert.Equal(laterRequest.Generation, finalState.Generation);
            Assert.Equal(successor.Generation, finalState.OriginGeneration);
            Assert.Equal(updated.OperationId, finalState.OriginOperation);
            Assert.Equal(laterRequest.Generation, (await current.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);

            var services = properties["services"]!.AsObject();
            Assert.True(services.Remove("grpc-discovery"));
            Assert.True(services.Remove("http-discovery"));
            services["metrics"] = JsonNode.Parse("""{"type":"Headless","ports":{"http":{"port":5005}}}"""u8);
            var membershipRevision = await ImportUpdate(catalogServices, manifest, "named-network-membership-successor");
            var membership = await updateClient.CreatePlanAsync(new()
            {
                EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = membershipRevision.ApplicationRecordId.ToString(), RevisionNumber = membershipRevision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = laterRequest.Generation
            });
            Assert.Equal(PlanningStatus.Planned, membership.Status);
            Assert.Equal(new[] { ("service:metrics", "Create", "installed-api-metrics"), ("service:grpc-discovery", "Retire", "installed-api-grpc-discovery"), ("service:http-discovery", "Retire", "installed-api-http-discovery") },
                membership.Plan.WorkloadCompanions.Select(item => (item.Member, item.Action, item.TargetName)));
            Assert.False(membership.Plan.WorkloadCompanions[0].HasTargetIdentity);
            Assert.Equal("installed-api-grpc-discovery-uid", membership.Plan.WorkloadCompanions[1].TargetIdentity);
            Assert.Equal("http-original", membership.Plan.WorkloadCompanions[2].TargetIdentity);
            Assert.Equal(initialEffects + 2, network.Writes.Values.Sum());
            var membershipCommit = await updateClient.CommitPlanAsync(new() { PlanId = membership.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, membershipCommit.Status);
            var membershipRequest = new GenerationRequest { DeploymentId = successor.DeploymentId, Generation = membershipCommit.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await updateClient.ExecuteGenerationAsync(membershipRequest)).Status);
            var membershipSubmit = await updateClient.SubmitGenerationAsync(membershipRequest);
            Assert.True(membershipSubmit.Outcome == "stopped" && membershipSubmit.Reason == "companion-lifecycle-unavailable", membershipSubmit.Outcome + "/" + membershipSubmit.Reason);
            Assert.True(network.HasService("metrics"));
            Assert.False(network.HasService("grpc-discovery"));
            Assert.True(network.HasService("http-discovery"));
            await using var retireHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(retireHost);
            using var retireChannel = GrpcChannel.ForAddress(retireHost.Urls.Single());
            var retireClient = OperatorTestCredentials.Client(retireChannel);
            var membershipRecovered = await retireClient.SubmitGenerationAsync(membershipRequest);
            Assert.True(membershipRecovered.Outcome == "stopped" && membershipRecovered.Reason == "companion-lifecycle-unavailable", membershipRecovered.Outcome + "/" + membershipRecovered.Reason);
            Assert.False(network.HasService("http-discovery"));
            await using var finalHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(finalHost);
            using var finalChannel = GrpcChannel.ForAddress(finalHost.Urls.Single());
            var finalClient = OperatorTestCredentials.Client(finalChannel);
            var membershipFinal = await finalClient.SubmitGenerationAsync(membershipRequest);
            Assert.True(membershipFinal.Outcome == "submitted", membershipFinal.Outcome + "/" + membershipFinal.Reason);
            var membershipApplied = await finalClient.WaitGenerationAsync(new() { DeploymentId = membershipRequest.DeploymentId, Generation = membershipRequest.Generation, RequestId = "named-membership-retire" });
            Assert.True(membershipApplied.CurrentApplied, membershipApplied.Outcome + "/" + membershipApplied.CompletionReason);
            Assert.Equal(initialEffects + 5, network.Writes.Values.Sum());
            Assert.Equal(template, network.DeploymentTemplate);
            Assert.Equal("primary-original", network.PrimaryUid);
            Assert.Equal(82, network.PrimaryPort);
            Assert.True(network.HasService("metrics"));
            Assert.False(network.HasService("grpc-discovery"));
            Assert.False(network.HasService("http-discovery"));
            Assert.Equal("submitted", (await finalClient.SubmitGenerationAsync(membershipRequest)).Outcome);
            Assert.Equal(initialEffects + 5, network.Writes.Values.Sum());
            Assert.Equal(membershipRequest.Generation, (await current.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);

            services["extra"] = JsonNode.Parse("""{"type":"Headless","ports":{"http":{"port":5005}}}"""u8);
            var adoptionRevision = await ImportUpdate(catalogServices, manifest, "named-network-adopt-successor");
            var adoptionRequest = new CreatePlanRequest
            {
                EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = adoptionRevision.ApplicationRecordId.ToString(), RevisionNumber = adoptionRevision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = membershipRequest.Generation
            };
            Assert.Equal(PlanningStatus.PlanInputUnavailable, (await finalClient.CreatePlanAsync(adoptionRequest)).Status);
            adoptionRequest.Acquisitions = new() { Workloads = new() { Mode = Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate } };
            network.SetExtraForeign(true);
            Assert.Equal(PlanningStatus.PlanInputUnavailable, (await finalClient.CreatePlanAsync(adoptionRequest)).Status);
            network.SetExtraForeign(false);
            Assert.Equal(initialEffects + 5, network.Writes.Values.Sum());
            var adoptionPlan = await finalClient.CreatePlanAsync(adoptionRequest);
            Assert.Equal(PlanningStatus.Planned, adoptionPlan.Status);
            var adoptionMember = Assert.Single(adoptionPlan.Plan.WorkloadCompanions);
            Assert.Equal("service:extra", adoptionMember.Member);
            Assert.Equal("Adopt", adoptionMember.Action);
            Assert.Equal("installed-api-extra", adoptionMember.TargetName);
            Assert.Equal("extra-original", adoptionMember.TargetIdentity);
            var adoptionCommit = await finalClient.CommitPlanAsync(new() { PlanId = adoptionPlan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, adoptionCommit.Status);
            var adoptionGeneration = new GenerationRequest { DeploymentId = successor.DeploymentId, Generation = adoptionCommit.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await finalClient.ExecuteGenerationAsync(adoptionGeneration)).Status);
            Assert.Equal("adoption-manager-handoff-required", (await finalClient.SubmitGenerationAsync(adoptionGeneration)).Reason);
            Assert.Equal(initialEffects + 5, network.Writes.Values.Sum());
            adoptionGeneration.AdoptionManagerHandoff = true;
            var adoptionSubmit = await finalClient.SubmitGenerationAsync(adoptionGeneration);
            Assert.Equal("stopped", adoptionSubmit.Outcome);
            Assert.Equal(initialEffects + 6, network.Writes.Values.Sum());
            await using var adoptionHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(adoptionHost);
            using var adoptionChannel = GrpcChannel.ForAddress(adoptionHost.Urls.Single());
            var adoptionClient = OperatorTestCredentials.Client(adoptionChannel);
            var adoptionRecovered = await adoptionClient.SubmitGenerationAsync(adoptionGeneration);
            Assert.True(adoptionRecovered.Outcome == "submitted", adoptionRecovered.Outcome + "/" + adoptionRecovered.Reason);
            var adoptionApplied = await adoptionClient.WaitGenerationAsync(new() { DeploymentId = adoptionGeneration.DeploymentId, Generation = adoptionGeneration.Generation, RequestId = "named-membership-adopt" });
            Assert.True(adoptionApplied.CurrentApplied, adoptionApplied.Outcome + "/" + adoptionApplied.CompletionReason);
            Assert.Equal(adoptionGeneration.Generation, (await current.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Equal(template, network.DeploymentTemplate);
            Assert.Equal(initialEffects + 6, network.Writes.Values.Sum());
            Assert.Equal("extra-original", network.ExtraUid);

            var primaryPorts = services["primary"]!["ports"]!.AsObject();
            Assert.True(primaryPorts.Remove("grpc-local"));
            primaryPorts["http-local"]!["targetPort"] = "grpc";
            primaryPorts["telemetry"]!["targetPort"] = "udp";
            primaryPorts["new-http"] = JsonNode.Parse("""{"port":5005,"targetPort":"http"}"""u8);
            properties["ingresses"]!["external"]!["routes"]![0]!["path"] = "/v2";
            var portsRevision = await ImportUpdate(catalogServices, manifest, "named-network-ports-successor");
            var portsPlan = await adoptionClient.CreatePlanAsync(new()
            {
                EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = portsRevision.ApplicationRecordId.ToString(), RevisionNumber = portsRevision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = adoptionGeneration.Generation
            });
            Assert.Equal(PlanningStatus.Planned, portsPlan.Status);
            Assert.Equal(initialEffects + 6, network.Writes.Values.Sum());
            Assert.Equal(new[] { ("service:primary", "Update"), ("ingress:external", "Update") }, portsPlan.Plan.WorkloadCompanions.Select(item => (item.Member, item.Action)));
            var portsCommit = await adoptionClient.CommitPlanAsync(new() { PlanId = portsPlan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, portsCommit.Status);
            var portsGeneration = new GenerationRequest { DeploymentId = successor.DeploymentId, Generation = portsCommit.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await adoptionClient.ExecuteGenerationAsync(portsGeneration)).Status);
            var portsSubmitted = await adoptionClient.SubmitGenerationAsync(portsGeneration);
            Assert.True(portsSubmitted.Outcome == "submitted", portsSubmitted.Outcome + "/" + portsSubmitted.Reason + "/" + portsSubmitted.Subject);
            var portsApplied = await adoptionClient.WaitGenerationAsync(new() { DeploymentId = portsGeneration.DeploymentId, Generation = portsGeneration.Generation, RequestId = "named-membership-ports" });
            Assert.True(portsApplied.CurrentApplied, portsApplied.Outcome + "/" + portsApplied.CompletionReason);
            Assert.Equal(template, network.DeploymentTemplate);
            Assert.Equal("primary-original", network.PrimaryUid);
            Assert.Equal("10.43.1.5", network.PrimaryAddress);
            Assert.Equal(new[] { ("http-local", "grpc"), ("new-http", "http"), ("telemetry", "udp") }, network.PrimaryTargets);
            Assert.Equal("UDP", network.TelemetryProtocol);
            Assert.Equal("/v2", network.IngressPath);
            Assert.Equal("installed-api-external-uid", network.IngressUid);
            Assert.Equal(initialEffects + 8, network.Writes.Values.Sum());
            Assert.Equal(portsGeneration.Generation, (await current.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Equal("submitted", (await adoptionClient.SubmitGenerationAsync(portsGeneration)).Outcome);
            Assert.Equal(initialEffects + 8, network.Writes.Values.Sum());

            var ingresses = properties["ingresses"]!.AsObject();
            Assert.True(ingresses.Remove("external"));
            ingresses["existing"] = JsonNode.Parse("""{"routes":[{"hostLabel":"adopt","path":"/","serviceRef":"primary","port":"new-http"}]}"""u8);
            ingresses["fresh"] = JsonNode.Parse("""{"routes":[{"hostLabel":"fresh","path":"/","serviceRef":"primary","port":"http-local"}]}"""u8);
            var ingressRevision = await ImportUpdate(catalogServices, manifest, "named-ingress-membership-successor");
            var ingressPlan = await adoptionClient.CreatePlanAsync(new()
            {
                EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = ingressRevision.ApplicationRecordId.ToString(), RevisionNumber = ingressRevision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = portsGeneration.Generation,
                Acquisitions = new() { Workloads = new() { Mode = Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate } }
            });
            Assert.Equal(PlanningStatus.Planned, ingressPlan.Status);
            Assert.Equal(new[] { ("ingress:existing", "Adopt"), ("ingress:fresh", "Create"), ("ingress:external", "Retire") }, ingressPlan.Plan.WorkloadCompanions.Select(item => (item.Member, item.Action)));
            var ingressCommit = await adoptionClient.CommitPlanAsync(new() { PlanId = ingressPlan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, ingressCommit.Status);
            var ingressGeneration = new GenerationRequest { DeploymentId = successor.DeploymentId, Generation = ingressCommit.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await adoptionClient.ExecuteGenerationAsync(ingressGeneration)).Status);
            Assert.Equal("adoption-manager-handoff-required", (await adoptionClient.SubmitGenerationAsync(ingressGeneration)).Reason);
            ingressGeneration.AdoptionManagerHandoff = true;
            var ingressSubmit = await adoptionClient.SubmitGenerationAsync(ingressGeneration);
            Assert.True(ingressSubmit.Outcome == "stopped" && ingressSubmit.Reason == "companion-lifecycle-unavailable", ingressSubmit.Outcome + "/" + ingressSubmit.Reason);
            Assert.Equal(initialEffects + 11, network.Writes.Values.Sum());
            Assert.False(network.HasIngress("external"));
            await using var ingressHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(ingressHost);
            using var ingressChannel = GrpcChannel.ForAddress(ingressHost.Urls.Single());
            var ingressClient = OperatorTestCredentials.Client(ingressChannel);
            var ingressRecovered = await ingressClient.SubmitGenerationAsync(ingressGeneration);
            Assert.True(ingressRecovered.Outcome == "submitted", ingressRecovered.Outcome + "/" + ingressRecovered.Reason);
            var ingressApplied = await ingressClient.WaitGenerationAsync(new() { DeploymentId = ingressGeneration.DeploymentId, Generation = ingressGeneration.Generation, RequestId = "named-ingress-membership" });
            Assert.True(ingressApplied.CurrentApplied, ingressApplied.Outcome + "/" + ingressApplied.CompletionReason);
            Assert.Equal("existing-ingress-uid", network.IngressIdentity("existing"));
            Assert.Equal("installed-api-fresh-uid", network.IngressIdentity("fresh"));
            Assert.Equal(template, network.DeploymentTemplate);
            Assert.Equal(initialEffects + 11, network.Writes.Values.Sum());

            Assert.True(ingresses.Remove("existing"));
            var retireRevision = await ImportUpdate(catalogServices, manifest, "named-adopted-ingress-retire");
            var retireRequest = new CreatePlanRequest
            {
                EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = retireRevision.ApplicationRecordId.ToString(), RevisionNumber = retireRevision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = ingressGeneration.Generation
            };
            network.SetIngressPath("existing", "/foreign");
            Assert.Equal(PlanningStatus.PlanInputUnavailable, (await ingressClient.CreatePlanAsync(retireRequest)).Status);
            Assert.Equal(initialEffects + 11, network.Writes.Values.Sum());
            network.SetIngressPath("existing", "/");
            var retirePlan = await ingressClient.CreatePlanAsync(retireRequest);
            Assert.Equal(PlanningStatus.Planned, retirePlan.Status);
            var retireMember = Assert.Single(retirePlan.Plan.WorkloadCompanions);
            Assert.Equal("Retire", retireMember.Action);
            Assert.Equal("existing-ingress-uid", retireMember.TargetIdentity);
            var retireCommit = await ingressClient.CommitPlanAsync(new() { PlanId = retirePlan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, retireCommit.Status);
            var retireGeneration = new GenerationRequest { DeploymentId = successor.DeploymentId, Generation = retireCommit.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await ingressClient.ExecuteGenerationAsync(retireGeneration)).Status);
            var retiredIngress = await ingressClient.SubmitGenerationAsync(retireGeneration);
            Assert.True(retiredIngress.Outcome == "stopped" && retiredIngress.Reason == "companion-lifecycle-unavailable", retiredIngress.Outcome + "/" + retiredIngress.Reason);
            Assert.False(network.HasIngress("existing"));
            await using var lastHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(lastHost);
            using var lastChannel = GrpcChannel.ForAddress(lastHost.Urls.Single());
            var lastClient = OperatorTestCredentials.Client(lastChannel);
            var retiredRecovered = await lastClient.SubmitGenerationAsync(retireGeneration);
            Assert.True(retiredRecovered.Outcome == "submitted", retiredRecovered.Outcome + "/" + retiredRecovered.Reason);
            var retiredApplied = await lastClient.WaitGenerationAsync(new() { DeploymentId = retireGeneration.DeploymentId, Generation = retireGeneration.Generation, RequestId = "named-ingress-retired" });
            Assert.True(retiredApplied.CurrentApplied, retiredApplied.Outcome + "/" + retiredApplied.CompletionReason);
            Assert.Equal("installed-api-fresh-uid", network.IngressIdentity("fresh"));
            Assert.Equal(initialEffects + 12, network.Writes.Values.Sum());
            Assert.Equal(retireGeneration.Generation, (await current.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Equal("submitted", (await lastClient.SubmitGenerationAsync(retireGeneration)).Outcome);
            Assert.Equal(initialEffects + 12, network.Writes.Values.Sum());

            Assert.True(ingresses.Remove("fresh"));
            var refusalRevision = await ImportUpdate(catalogServices, manifest, "named-ingress-retire-conflict");
            var refusalPlan = await lastClient.CreatePlanAsync(new()
            {
                EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = refusalRevision.ApplicationRecordId.ToString(), RevisionNumber = refusalRevision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = retireGeneration.Generation
            });
            Assert.Equal(PlanningStatus.Planned, refusalPlan.Status);
            var refusalCommit = await lastClient.CommitPlanAsync(new() { PlanId = refusalPlan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, refusalCommit.Status);
            var refusalGeneration = new GenerationRequest { DeploymentId = successor.DeploymentId, Generation = refusalCommit.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await lastClient.ExecuteGenerationAsync(refusalGeneration)).Status);
            network.SetIngressIdentity("fresh", "substituted-uid");
            var refusedRetirement = await lastClient.SubmitGenerationAsync(refusalGeneration);
            Assert.True(refusedRetirement.Outcome == "stopped" && refusedRetirement.Reason == "companion-lifecycle-refused", refusedRetirement.Outcome + "/" + refusedRetirement.Reason);
            Assert.Equal("substituted-uid", network.IngressIdentity("fresh"));
            Assert.True(refusedRetirement.RequiresInspection);
            var deniedIntent = Assert.Single(await current.ActionIntents.AsNoTracking().Where(item => item.Generation == refusalGeneration.Generation).ToArrayAsync());
            Assert.Equal("ingress:fresh", deniedIntent.ActionMember);
            Assert.Empty(await current.OperationOutputs.AsNoTracking().Where(item => item.Generation == refusalGeneration.Generation).ToArrayAsync());
            Assert.Empty(await current.ManagedObjectStates.AsNoTracking().Where(item => item.Generation == refusalGeneration.Generation).ToArrayAsync());
            Assert.Equal(initialEffects + 12, network.Writes.Values.Sum());
            Assert.Equal(retireGeneration.Generation, (await current.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Equal(template, network.DeploymentTemplate);
        }

        async Task Deliver(GrpcChannel channel, int expectedReviews, bool denied = false)
        {
            Assert.NotNull(runtime); Assert.NotNull(binding); Assert.NotNull(publication);
            kubernetes.ExpectTokenReview(binding.Audience, runtime.Intent.Namespace, runtime.Intent.Name, runtime.Uid);
            var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
            var target = new DeliverRuntimeConfigurationRequest { BindingId = binding.Id.ToString("D"), RevisionId = publication.Value.ToString("D") };
            var headers = new Metadata { { "authorization", "Bearer " + WorkloadPlanAbsenceFixture.ProjectedToken } };
            if (denied)
            {
                Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverRuntimeAsync(target, headers))).StatusCode);
                return;
            }
            var delivered = await delivery.DeliverRuntimeAsync(target, headers);
            Assert.Equal(publication.Value.ToString("D"), delivered.RevisionId);
            using var json = JsonDocument.Parse(delivered.Json.Memory);
            Assert.Equal("frozen", json.RootElement.GetProperty("Mode"u8).GetString());
            kubernetes.AssertTokenReviewed(expectedReviews);
        }
    }

    private sealed class NamedNetworkFixture
    {
        private const string Core = "/api/v1/namespaces/test/services";
        private const string Apps = "/apis/apps/v1/namespaces/test/deployments";
        private const string Accounts = "/api/v1/namespaces/test/serviceaccounts";
        private const string Ingresses = "/apis/networking.k8s.io/v1/namespaces/test/ingresses";
        private readonly Dictionary<string, JsonObject?> objects = new(StringComparer.Ordinal)
        {
            [Core + "/installed-api-primary"] = JsonNode.Parse("""
                {"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api-primary","namespace":"test","uid":"primary-original","resourceVersion":"1"},
                 "spec":{"clusterIP":"10.43.1.5","clusterIPs":["10.43.1.5"],"selector":{"app":"installed"},"ports":[{"name":"http-local","port":80,"targetPort":"http"},{"name":"grpc-local","port":5006,"targetPort":"grpc"},{"name":"telemetry","port":8125,"targetPort":"http"}]}}
                """u8)!.AsObject(),
            [Core + "/installed-api-http-discovery"] = JsonNode.Parse("""
                {"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api-http-discovery","namespace":"test","uid":"http-original","resourceVersion":"1"},
                 "spec":{"clusterIP":"None","clusterIPs":["None"],"selector":{"app":"installed"},"ports":[{"name":"http","port":5005,"targetPort":"http"}]}}
                """u8)!.AsObject(),
            [Core + "/installed-api-grpc-discovery"] = null,
            [Core + "/installed-api-metrics"] = null,
            [Core + "/installed-api-extra"] = JsonNode.Parse("""{"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api-extra","namespace":"test","uid":"extra-original","resourceVersion":"1"},"spec":{"clusterIP":"None","clusterIPs":["None"],"selector":{"app":"installed"},"ports":[{"name":"http","port":5005,"targetPort":"http"}]}}"""u8)!.AsObject(),
            [Apps + "/installed-api"] = null,
            [Ingresses + "/installed-api-external"] = null,
            [Ingresses + "/installed-api-fresh"] = null,
            [Ingresses + "/installed-api-existing"] = JsonNode.Parse("""{"apiVersion":"networking.k8s.io/v1","kind":"Ingress","metadata":{"name":"installed-api-existing","namespace":"test","uid":"existing-ingress-uid","resourceVersion":"1"},"spec":{"ingressClassName":"private","rules":[{"host":"adopt.example.test","http":{"paths":[{"path":"/","pathType":"Prefix","backend":{"service":{"name":"installed-api-primary","port":{"name":"new-http"}}}}]}}]}}"""u8)!.AsObject()
        };
        private readonly bool configured;
        internal NamedNetworkFixture(bool configured)
        {
            this.configured = configured;
            if (configured) objects.Add(Accounts + "/installed-api-runtime", null);
        }
        private JsonNode? previousImageTemplate;
        private bool keepOldImageRecipients;
        internal string? DeploymentUid => (string?)objects[Apps + "/installed-api"]?["metadata"]?["uid"];
        internal void RetireOldImageRecipients() => keepOldImageRecipients = false;
        internal int AttemptedPatches { get; private set; }
        internal Dictionary<string, int> Writes { get; } = new(StringComparer.Ordinal);
        internal string? PrimaryAddress => (string?)objects[Core + "/installed-api-primary"]?["spec"]?["clusterIP"];
        internal void ChangePrimaryPort(int number) => objects[Core + "/installed-api-primary"]!["spec"]!["ports"]![0]!["port"] = number;
        internal string? ExtraUid => (string?)objects[Core + "/installed-api-extra"]?["metadata"]?["uid"];
        internal void SetExtraForeign(bool value) => objects[Core + "/installed-api-extra"]!["metadata"]!["labels"] = value ? new JsonObject { ["haby.dev/owner"] = "foreign" } : null;
        internal bool HasService(string key) => objects[Core + "/installed-api-" + key] is not null;
        internal string? TelemetryProtocol => (string?)objects[Core + "/installed-api-primary"]!["spec"]!["ports"]!.AsArray().Single(item => (string?)item!["name"] == "telemetry")!["protocol"];
        internal (string, string)[] PrimaryTargets => objects[Core + "/installed-api-primary"]!["spec"]!["ports"]!.AsArray().Select(item => (item!["name"]!.GetValue<string>(), item["targetPort"]!.GetValue<string>())).ToArray();
        internal string? IngressPath => (string?)objects[Ingresses + "/installed-api-external"]?["spec"]?["rules"]?[0]?["http"]?["paths"]?[0]?["path"];
        internal bool HasIngress(string key) => objects[Ingresses + "/installed-api-" + key] is not null;
        internal string? IngressIdentity(string key) => (string?)objects[Ingresses + "/installed-api-" + key]?["metadata"]?["uid"];
        internal void SetIngressIdentity(string key, string uid) => objects[Ingresses + "/installed-api-" + key]!["metadata"]!["uid"] = uid;
        internal void SetIngressPath(string key, string path) => objects[Ingresses + "/installed-api-" + key]!["spec"]!["rules"]![0]!["http"]!["paths"]![0]!["path"] = path;
        internal string? IngressUid => (string?)objects[Ingresses + "/installed-api-external"]?["metadata"]?["uid"];
        internal int PrimaryPort => (int)objects[Core + "/installed-api-primary"]!["spec"]!["ports"]![0]!["port"]!;
        internal string? DeploymentTemplate => objects[Apps + "/installed-api"]?["spec"]?["template"]?.ToJsonString();
        internal string? PrimaryUid => (string?)objects[Core + "/installed-api-primary"]?["metadata"]?["uid"];
        private JsonObject ReplicaSet(string version, JsonNode template) => new()
        {
            ["metadata"] = new JsonObject
            {
                ["name"] = "rs-" + version,
                ["namespace"] = "test",
                ["uid"] = "rs-" + version + "-uid",
                ["ownerReferences"] = new JsonArray(new JsonObject { ["apiVersion"] = "apps/v1", ["kind"] = "Deployment", ["name"] = "installed-api", ["uid"] = DeploymentUid, ["controller"] = true })
            },
            ["spec"] = new JsonObject { ["template"] = template.DeepClone() }
        };
        private static JsonObject Pod(string version, JsonNode template, bool terminating)
        {
            var metadata = template["metadata"]!.DeepClone().AsObject();
            metadata["name"] = "pod-" + version; metadata["namespace"] = "test"; metadata["uid"] = "pod-" + version + "-uid";
            metadata["ownerReferences"] = new JsonArray(new JsonObject { ["apiVersion"] = "apps/v1", ["kind"] = "ReplicaSet", ["name"] = "rs-" + version, ["uid"] = "rs-" + version + "-uid", ["controller"] = true });
            if (terminating) metadata["deletionTimestamp"] = "2026-01-01T00:00:00Z";
            return new JsonObject { ["metadata"] = metadata, ["spec"] = template["spec"]!.DeepClone() };
        }
        internal async Task<bool> HandleAsync(HttpContext context)
        {
            if (context.Request.Headers.Authorization != "Bearer fixture-token") return false;
            var path = context.Request.Path.Value!;
            context.Response.ContentType = "application/json";
            if (configured && HttpMethods.IsPost(context.Request.Method) && path == "/apis/authentication.k8s.io/v1/selfsubjectreviews")
            {
                context.Response.StatusCode = 201;
                await context.Response.WriteAsync("""{"apiVersion":"authentication.k8s.io/v1","kind":"SelfSubjectReview","status":{"userInfo":{"username":"fixture-operator","groups":["system:authenticated"]}}}""");
                return true;
            }
            if (configured && HttpMethods.IsPost(context.Request.Method) && path == "/apis/authorization.k8s.io/v1/selfsubjectaccessreviews")
            {
                using var reviewReader = new StreamReader(context.Request.Body);
                var review = JsonNode.Parse(await reviewReader.ReadToEndAsync())!["spec"]!["resourceAttributes"]!;
                var requested = ((string?)review["verb"], (string?)review["resource"], (string?)review["namespace"] ?? "", (string?)review["name"] ?? "");
                if ((string?)review["group"] is not (null or "") || requested is not (("get", "namespaces", "", "test") or
                    ("get", "serviceaccounts", "test", "installed-api-runtime") or ("create", "serviceaccounts", "test", ""))) return false;
                context.Response.StatusCode = 201;
                await context.Response.WriteAsync("""{"apiVersion":"authorization.k8s.io/v1","kind":"SelfSubjectAccessReview","status":{"allowed":true}}""");
                return true;
            }
            if (configured && HttpMethods.IsGet(context.Request.Method) && path == "/api/v1/namespaces/test")
            {
                await context.Response.WriteAsync("""{"apiVersion":"v1","kind":"Namespace","metadata":{"name":"test"},"status":{"phase":"Active"}}""");
                return true;
            }
            if (HttpMethods.IsGet(context.Request.Method) && path is (Apps or "/apis/apps/v1/namespaces/test/replicasets" or "/api/v1/namespaces/test/pods" or
                "/apis/apps/v1/namespaces/test/statefulsets" or "/apis/apps/v1/namespaces/test/daemonsets" or "/apis/batch/v1/namespaces/test/jobs" or
                "/apis/batch/v1/namespaces/test/cronjobs" or "/api/v1/namespaces/test/replicationcontrollers"))
            {
                var items = new JsonArray();
                if (path == Apps && objects[Apps + "/installed-api"] is { } deployed) items.Add(deployed.DeepClone());
                if (previousImageTemplate is not null && path is "/apis/apps/v1/namespaces/test/replicasets" or "/api/v1/namespaces/test/pods")
                {
                    var currentTemplate = objects[Apps + "/installed-api"]!["spec"]!["template"]!;
                    if (path.EndsWith("replicasets", StringComparison.Ordinal))
                    {
                        items.Add(ReplicaSet("old", previousImageTemplate));
                        items.Add(ReplicaSet("new", currentTemplate));
                    }
                    else
                    {
                        if (keepOldImageRecipients) items.Add(Pod("old", previousImageTemplate, true));
                        items.Add(Pod("new", currentTemplate, false));
                    }
                }
                await context.Response.WriteAsync(new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = "5" }, ["items"] = items }.ToJsonString());
                return true;
            }
            if (HttpMethods.IsGet(context.Request.Method) && objects.TryGetValue(path, out var current))
            {
                context.Response.StatusCode = current is null ? 404 : 200;
                await context.Response.WriteAsync(current?.ToJsonString() ?? """{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"NotFound","code":404}""");
                return true;
            }
            if (HttpMethods.IsGet(context.Request.Method) && path == Ingresses)
            {
                var items = new JsonArray(objects.Where(item => item.Key.StartsWith(Ingresses + "/", StringComparison.Ordinal) && item.Value is not null).Select(item => item.Value!.DeepClone()).ToArray());
                await context.Response.WriteAsync(new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = "5" }, ["items"] = items }.ToJsonString());
                return true;
            }
            if (HttpMethods.IsDelete(context.Request.Method) && path is (Core + "/installed-api-grpc-discovery" or Core + "/installed-api-http-discovery" or Ingresses + "/installed-api-external" or Ingresses + "/installed-api-existing") && objects[path] is { } deleting)
            {
                using var deleteReader = new StreamReader(context.Request.Body);
                var options = JsonNode.Parse(await deleteReader.ReadToEndAsync())!;
                Assert.Equal((string?)deleting["metadata"]!["uid"], (string?)options["preconditions"]!["uid"]);
                Assert.Equal((string?)deleting["metadata"]!["resourceVersion"], (string?)options["preconditions"]!["resourceVersion"]);
                objects[path] = null;
                Assert.InRange(Writes[path], 1, 2); Writes[path]++;
                context.Response.StatusCode = 500;
                await context.Response.WriteAsync("""{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"InternalError","code":500}""");
                return true;
            }
            if (HttpMethods.IsPatch(context.Request.Method) && path == Apps + "/installed-api" && objects[path] is { } deployment)
            {
                using var input = new StreamReader(context.Request.Body);
                var patch = JsonNode.Parse(await input.ReadToEndAsync())!.AsArray();
                var ports = deployment["spec"]!["template"]!["spec"]!["containers"]![0]!["ports"]!.AsArray();
                Assert.Equal(6 + 3 * ports.Count, patch.Count);
                Assert.Equal("/metadata/uid", (string?)patch[0]!["path"]);
                Assert.Equal((string?)deployment["metadata"]!["uid"], (string?)patch[0]!["value"]);
                Assert.Equal("/metadata/resourceVersion", (string?)patch[1]!["path"]);
                Assert.Equal((string?)deployment["metadata"]!["resourceVersion"], (string?)patch[1]!["value"]);
                Assert.Equal("/spec/template/spec/containers/0/name", (string?)patch[2]!["path"]);
                Assert.Equal("/spec/template/spec/containers/0/image", (string?)patch[3]!["path"]);
                Assert.Equal("registry.example/app:v2", (string?)patch[3]!["value"]);
                previousImageTemplate = deployment["spec"]!["template"]!.DeepClone();
                keepOldImageRecipients = true;
                deployment["spec"]!["template"]!["spec"]!["containers"]![0]!["image"] = patch[3]!["value"]!.DeepClone();
                foreach (var operation in patch.Skip(4))
                {
                    var pathParts = ((string)operation!["path"]!).Split('/');
                    if (pathParts[1] == "spec")
                    {
                        Assert.Equal(new[] { "", "spec", "template", "spec", "containers", "0", "ports" }, pathParts.Take(7));
                        var port = ports[int.Parse(pathParts[7], System.Globalization.CultureInfo.InvariantCulture)]!;
                        Assert.Contains(pathParts[8], new[] { "name", "containerPort", "protocol" });
                        Assert.Equal(pathParts[8] == "name" ? "test" : "add", (string?)operation["op"]);
                        Assert.True(JsonNode.DeepEquals(port[pathParts[8]], operation["value"]));
                        continue;
                    }
                    Assert.Equal("metadata", pathParts[1]);
                    Assert.Equal("annotations", pathParts[2]);
                    var annotation = pathParts[3].Replace("~1", "/", StringComparison.Ordinal);
                    Assert.Contains(annotation, new[] { DeploymentIntents.OperationKey, DeploymentIntents.GenerationKey });
                    deployment["metadata"]!["annotations"]![annotation] = operation["value"]!.DeepClone();
                }
                deployment["metadata"]!["resourceVersion"] = "2";
                deployment["metadata"]!["generation"] = 2;
                deployment["status"]!["observedGeneration"] = 2;
                Assert.Equal(1, Writes[path]); Writes[path]++;
                await context.Response.WriteAsync(deployment.ToJsonString());
                return true;
            }
            if (HttpMethods.IsPatch(context.Request.Method) && path == Ingresses + "/installed-api-existing" && objects[path] is { } adoptedIngress)
            {
                using var input = new StreamReader(context.Request.Body);
                var patch = JsonNode.Parse(await input.ReadToEndAsync())!.AsArray();
                Assert.Equal(4, patch.Count);
                Assert.Equal("/metadata/uid", (string?)patch[0]!["path"]);
                Assert.Equal((string?)adoptedIngress["metadata"]!["uid"], (string?)patch[0]!["value"]);
                Assert.Equal("/metadata/resourceVersion", (string?)patch[1]!["path"]);
                Assert.Equal((string?)adoptedIngress["metadata"]!["resourceVersion"], (string?)patch[1]!["value"]);
                Assert.Equal("/metadata/labels", (string?)patch[2]!["path"]);
                Assert.Equal("/metadata/annotations", (string?)patch[3]!["path"]);
                adoptedIngress["metadata"]!["labels"] = patch[2]!["value"]!.DeepClone();
                adoptedIngress["metadata"]!["annotations"] = patch[3]!["value"]!.DeepClone();
                adoptedIngress["metadata"]!["resourceVersion"] = "2";
                Assert.True(Writes.TryAdd(path, 1));
                await context.Response.WriteAsync(adoptedIngress.ToJsonString());
                return true;
            }
            if (HttpMethods.IsPatch(context.Request.Method) && path == Ingresses + "/installed-api-external" && objects[path] is { } ingress)
            {
                using var input = new StreamReader(context.Request.Body);
                var patch = JsonNode.Parse(await input.ReadToEndAsync())!.AsArray();
                Assert.Equal(7, patch.Count);
                Assert.Equal("/metadata/uid", (string?)patch[0]!["path"]);
                Assert.Equal((string?)ingress["metadata"]!["uid"], (string?)patch[0]!["value"]);
                Assert.Equal("/metadata/resourceVersion", (string?)patch[1]!["path"]);
                Assert.Equal((string?)ingress["metadata"]!["resourceVersion"], (string?)patch[1]!["value"]);
                Assert.Equal("/spec/rules", (string?)patch[2]!["path"]);
                ingress["spec"]!["rules"] = patch[2]!["value"]!.DeepClone();
                Assert.Equal("/v2", IngressPath);
                Assert.Equal("installed-api-primary", (string?)ingress["spec"]!["rules"]![0]!["http"]!["paths"]![0]!["backend"]!["service"]!["name"]);
                foreach (var operation in patch.Skip(3))
                {
                    var parts = ((string)operation!["path"]!).Split('/');
                    Assert.Equal("metadata", parts[1]);
                    Assert.Contains(parts[2], new[] { "labels", "annotations" });
                    ingress["metadata"]![parts[2]]![parts[3].Replace("~1", "/", StringComparison.Ordinal)] = operation["value"]!.DeepClone();
                }
                ingress["metadata"]!["resourceVersion"] = "2";
                Assert.Equal(1, Writes[path]); Writes[path]++;
                await context.Response.WriteAsync(ingress.ToJsonString());
                return true;
            }
            if (HttpMethods.IsPatch(context.Request.Method) && objects.TryGetValue(path, out var existing) && existing is not null && path.StartsWith(Core, StringComparison.Ordinal))
            {
                AttemptedPatches++;
                using var reader = new StreamReader(context.Request.Body);
                var patch = JsonNode.Parse(await reader.ReadToEndAsync())!.AsArray();
                if (Writes.ContainsKey(path))
                {
                    Assert.Equal(Core + "/installed-api-primary", path);
                    Assert.Equal(7, patch.Count);
                    Assert.Equal("/metadata/uid", (string?)patch[0]!["path"]);
                    Assert.Equal((string?)existing["metadata"]!["uid"], (string?)patch[0]!["value"]);
                    Assert.Equal("/metadata/resourceVersion", (string?)patch[1]!["path"]);
                    Assert.Equal((string?)existing["metadata"]!["resourceVersion"], (string?)patch[1]!["value"]);
                    Assert.Equal("replace", (string?)patch[2]!["op"]);
                    Assert.InRange(Writes[path], 1, 3);
                    if (Writes[path] == 3)
                    {
                        Assert.Equal("/spec/ports", (string?)patch[2]!["path"]);
                        existing["spec"]!["ports"] = patch[2]!["value"]!.DeepClone();
                        Assert.Equal(new[] { ("http-local", "grpc"), ("new-http", "http"), ("telemetry", "udp") }, PrimaryTargets);
                    }
                    else
                    {
                        Assert.Equal("/spec/ports/0/port", (string?)patch[2]!["path"]);
                        var nextPort = 80 + Writes[path];
                        Assert.Equal(nextPort, (int)patch[2]!["value"]!);
                        existing["spec"]!["ports"]![0]!["port"] = nextPort;
                    }
                    foreach (var operation in patch.Skip(3))
                    {
                        Assert.Equal("add", (string?)operation!["op"]);
                        var parts = ((string)operation["path"]!).Split('/');
                        Assert.Equal("metadata", parts[1]);
                        Assert.Contains(parts[2], new[] { "labels", "annotations" });
                        existing["metadata"]![parts[2]]![parts[3].Replace("~1", "/", StringComparison.Ordinal)] = operation["value"]!.DeepClone();
                    }
                    existing["metadata"]!["resourceVersion"] = (Writes[path] + 2).ToString(System.Globalization.CultureInfo.InvariantCulture);
                    Writes[path]++;
                    if (Writes[path] == 2)
                    {
                        context.Response.StatusCode = 500;
                        await context.Response.WriteAsync("""{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"InternalError","code":500}""");
                    }
                    else
                    {
                        context.Response.StatusCode = 200;
                        await context.Response.WriteAsync(existing.ToJsonString());
                    }
                    return true;
                }
                Assert.Equal(4, patch.Count);
                Assert.Equal("/metadata/uid", (string?)patch[0]!["path"]);
                Assert.Equal((string?)existing["metadata"]!["uid"], (string?)patch[0]!["value"]);
                Assert.Equal("/metadata/resourceVersion", (string?)patch[1]!["path"]);
                Assert.Equal((string?)existing["metadata"]!["resourceVersion"], (string?)patch[1]!["value"]);
                Assert.Equal("/metadata/labels", (string?)patch[2]!["path"]);
                Assert.Equal("/metadata/annotations", (string?)patch[3]!["path"]);
                Assert.Equal(new[] { "test", "test", "add", "add" }, patch.Select(item => (string?)item!["op"]));
                existing["metadata"]!["labels"] = patch[2]!["value"]!.DeepClone();
                existing["metadata"]!["annotations"] = patch[3]!["value"]!.DeepClone();
                existing["metadata"]!["resourceVersion"] = "2";
                Assert.True(Writes.TryAdd(path, 1));
                context.Response.StatusCode = 500;
                await context.Response.WriteAsync("""{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"InternalError","code":500}""");
                return true;
            }
            if (!HttpMethods.IsPost(context.Request.Method) || path is not (Core or Apps or Ingresses or Accounts)) return false;
            using (var reader = new StreamReader(context.Request.Body))
            {
                var created = JsonNode.Parse(await reader.ReadToEndAsync())!.AsObject();
                var name = (string?)created["metadata"]!["name"];
                var target = path + "/" + name;
                if (!objects.TryGetValue(target, out var occupied) || occupied is not null) return false;
                created["metadata"]!["uid"] = name + "-uid";
                created["metadata"]!["resourceVersion"] = "1";
                if (path == Apps)
                {
                    created["metadata"]!["generation"] = 1;
                    created["status"] = JsonNode.Parse("""{"observedGeneration":1,"replicas":1,"updatedReplicas":1,"readyReplicas":1,"availableReplicas":1,"conditions":[{"type":"Available","status":"True"}]}"""u8);
                }
                if (path == Core) Assert.Equal("None", (string?)created["spec"]!["clusterIP"]);
                if (path == Ingresses) Assert.Equal("installed-api-primary", (string?)created["spec"]!["rules"]![0]!["http"]!["paths"]![0]!["backend"]!["service"]!["name"]);
                objects[target] = created;
                Assert.True(Writes.TryAdd(target, 1));
                context.Response.StatusCode = 201;
                await context.Response.WriteAsync(created.ToJsonString());
                return true;
            }
        }
    }

}
