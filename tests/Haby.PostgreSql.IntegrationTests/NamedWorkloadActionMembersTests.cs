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
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task Unconfigured_Create_replay_requires_the_original_Deployment_uid()
    {
        var network = new NamedNetworkFixture(false);
        await using var kubernetes = new WorkloadPlanAbsenceFixture(network.HandleAsync);
        await kubernetes.StartAsync();
        var scenario = await InternalScenarioAsync(initialOnly: true, suppliedConfiguration: kubernetes.ConfigureAsync,
            actualKubernetesProbe: kubernetes.CheckFixtureBindingAsync,
            configureManifest: envelope => envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["nameOverride"] = "installed-api");
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        var actions = Actions(services, new InternalDeploymentAction(services.GetRequiredService<ISecretStore>()));
        var key = await actions.AcceptAsync(scenario.Commit, InitialSubject, InternalDeploymentAction.Create, "plain-create", default);
        var original = await actions.ExecuteAsync(key, default);
        Assert.True(original.Outcome == InternalActionOutcome.Confirmed, original.Code);
        await using var restarted = InternalServices(scenario.Connection, scenario.Time);
        var restored = Actions(restarted, new InternalDeploymentAction(restarted.GetRequiredService<ISecretStore>()));
        Assert.Equal(original.Receipt, (await restored.ExecuteAsync(key, default)).Receipt);
        Assert.Equal("installed-api-uid", network.DeploymentUid);
        network.SetDeploymentUid("recreated-uid");
        var refused = await restored.ExecuteAsync(key, default);
        Assert.Equal(InternalActionOutcome.Refused, refused.Outcome);
        Assert.Equal("managed-object-conflict", refused.Code);
        Assert.Equal("recreated-uid", network.DeploymentUid);
        Assert.Equal(1, network.Writes.Values.Sum());
        await using var read = await restarted.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var owned = await read.OwnedObjects.AsNoTracking().SingleAsync();
        Assert.Equal("deployment", owned.Role);
        Assert.Equal(original.Receipt, owned.Payload);
        Assert.Equal("installed-api-uid", DeploymentIntents.DecodeReceipt(owned.Payload).Uid);
        Assert.Single(await read.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public async Task Singleton_action_survives_restart_and_retains_unique_admission()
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
        await using (var read = await contexts.CreateDbContextAsync())
        {
            var stored = await read.ActionIntents.AsNoTracking().SingleAsync();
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

    [Fact]
    public Task Public_image_update_after_named_membership_retirement_refuses_surviving_Service_drift() => CheckNamedNetworkAsync(update: true, imageAfterRetirement: true, driftBeforeImage: true);

    [Fact]
    public Task Public_image_update_after_legacy_Service_adoption_preserves_current_network() => CheckNamedNetworkAsync(update: true, legacyNetwork: LegacyNetwork.Service);

    [Fact]
    public Task Public_image_update_after_legacy_Service_adoption_refuses_Service_drift() => CheckNamedNetworkAsync(update: true, legacyNetwork: LegacyNetwork.Service, driftBeforeImage: true);

    [Fact]
    public Task Public_configured_image_update_after_legacy_network_adoption_preserves_live_dependencies() =>
        CheckNamedNetworkAsync(update: true, configured: true, legacyNetwork: LegacyNetwork.Complete);

    [Fact]
    public Task Public_correction_of_undispatched_UPDATE_after_Applied_adoption_preserves_exact_target() =>
        CheckNamedNetworkAsync(update: true, legacyNetwork: LegacyNetwork.Service, correctUndispatched: true);

    [Fact]
    public Task Public_superseding_UPDATE_after_Applied_adoption_refuses_legacy_Service_drift() =>
        CheckNamedNetworkAsync(update: true, legacyNetwork: LegacyNetwork.Service, driftBeforeImage: true, correctUndispatched: true);

    [Fact]
    public Task Public_superseding_plan_is_stale_after_old_ordinary_UPDATE_progresses() =>
        CheckNamedNetworkAsync(update: true, legacyNetwork: LegacyNetwork.Service, correctUndispatched: true, progressBeforeSupersede: true);

    private enum LegacyNetwork { None, Service, Complete }

    [Fact]
    public Task Public_superseding_UPDATE_to_confirmed_Adopted_image_has_no_physical_effect() =>
        CheckNamedNetworkAsync(update: true, legacyNetwork: LegacyNetwork.Service, correctUndispatched: true, returnToApplied: true);

    [Fact]
    public Task Public_superseding_UPDATE_to_confirmed_configured_Adopted_image_retains_delivery() =>
        CheckNamedNetworkAsync(update: true, configured: true, legacyNetwork: LegacyNetwork.Complete, correctUndispatched: true, returnToApplied: true);

    [Fact]
    public Task Public_superseding_UPDATE_to_changed_configured_Adopted_image_reuses_delivery() =>
        CheckNamedNetworkAsync(update: true, configured: true, legacyNetwork: LegacyNetwork.Complete, correctUndispatched: true);

    [Fact]
    public Task Public_superseding_confirmed_UPDATE_uses_the_current_physical_member_in_one_transition() =>
        CheckNamedNetworkAsync(update: true, legacyNetwork: LegacyNetwork.Service, correctUndispatched: true, confirmedBeforeSupersede: true);

    [Fact]
    public Task Public_superseding_named_UPDATE_preserves_unchanged_network_for_retention_and_image_change() =>
        CheckNamedNetworkAsync(update: true, correctUndispatched: true, returnToApplied: true);

    private static async Task VerifyRecoveredEvidenceAsync(ManifestCatalogDbContext verify)
    {
        // Recovering two lost replies leaves mixed confirmed and ordinary
        // actions. Reconstruct the original canonical order independently.
        var completed = await verify.DeploymentGenerations.AsNoTracking().SingleAsync();
        var proof = await InitialRetirementCompletion.RequireProofAsync(verify, completed, default);
        var all = await verify.ActionIntents.AsNoTracking().OrderBy(row => row.OperationId).ToArrayAsync();
        var operations = await verify.DurableOperations.AsNoTracking().ToDictionaryAsync(row => row.OperationId);
        var attempts = await verify.DurableOperationAttempts.AsNoTracking().ToDictionaryAsync(row => row.AttemptId);
        var confirmations = await verify.ActionObservations.AsNoTracking().Where(row => row.Confirmed).ToDictionaryAsync(row => row.OperationId);
        var outputs = await verify.OperationOutputs.AsNoTracking().ToDictionaryAsync(row => row.OperationId);
        var evidence = new CompletedCatalogEvidence(all.Select(row => new CompletedActionEvidence(row, operations[row.OperationId],
            attempts[operations[row.OperationId].CurrentAttemptId!.Value], confirmations.GetValueOrDefault(row.OperationId),
            outputs[row.OperationId], row.ActionMember.Length == 0 ? null : row.ActionMember)).ToArray(),
            await verify.ManagedWorkloads.AsNoTracking().OrderBy(row => row.Id).ToArrayAsync(),
            await verify.OwnedObjects.AsNoTracking().OrderBy(row => row.ManagedWorkloadId).ThenBy(row => row.Role).ToArrayAsync(), [], [], [], []);
        Assert.Equal(proof.CatalogHash, ResourcesReadyCheckpointCodec.Hash(JsonSerializer.Serialize(evidence, InitialCompletionMetadata.Default.CompletedCatalogEvidence)));

        var member = Assert.Single(proof.FreshReady.Members);
        var samples = new CompletedSamplesEvidence([await verify.ObservationRecords.AsNoTracking().SingleAsync(row => row.Id == member.Observation)],
            [await verify.ObservationAttempts.AsNoTracking().SingleAsync(row => row.Id == member.Attempt)]);
        Assert.Equal(proof.FreshSamplesHash, ResourcesReadyCheckpointCodec.Hash(JsonSerializer.Serialize(samples, InitialCompletionMetadata.Default.CompletedSamplesEvidence)));
        await Assert.ThrowsAsync<InvalidDataException>(() => InitialRetirementCompletion.RequireFreshSamplesAsync(verify, completed,
            proof.FreshReady with { Members = [member with { Attempt = Guid.NewGuid() }] }, proof.Request, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => InitialRetirementCompletion.RequireFreshSamplesAsync(verify, completed,
            proof.FreshReady, "another-request", default));
    }

    [Fact]
    public Task Public_release_replays_shared_adopted_service_after_adding_peer() =>
        CheckNamedNetworkAsync(update: true, legacyNetwork: LegacyNetwork.Service, addPeer: true);

    [Fact]
    public Task Public_release_requires_handoff_for_a_newly_adopted_deployment_alongside_create_and_update() =>
        CheckNamedNetworkAsync(update: true, legacyNetwork: LegacyNetwork.Service, addPeer: true, adoptExisting: true);

    private async Task CheckNamedNetworkAsync(bool update, bool configured = false, bool revoke = false, bool imageAfterRetirement = false, bool driftBeforeImage = false, LegacyNetwork legacyNetwork = LegacyNetwork.None, bool correctUndispatched = false, bool progressBeforeSupersede = false, bool returnToApplied = false, bool confirmedBeforeSupersede = false, bool addPeer = false, bool adoptExisting = false)
    {
        var network = new NamedNetworkFixture(configured) { ExpectedImageUpdates = confirmedBeforeSupersede ? 2 : 1 };
        var legacyService = legacyNetwork != LegacyNetwork.None;
        var completeLegacy = legacyNetwork == LegacyNetwork.Complete;
        if (legacyService) network.UseLegacyService(completeLegacy);
        var initialEffects = legacyService ? (completeLegacy ? configured ? 5 : 4 : 2) : configured ? 6 : 5;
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
                if (legacyService)
                {
                    properties.AsObject().Remove("services");
                    properties.AsObject().Remove("ingresses");
                    properties["ports"] = JsonNode.Parse("""{"http":{"containerPort":5005}}"""u8);
                    properties["overrides"] = JsonNode.Parse(completeLegacy
                        ? """{"service":{"enabled":true},"headlessService":{"enabled":true}}"""
                        : """{"service":{"enabled":true},"ingress":{"enabled":false}}""");
                    if (completeLegacy)
                        properties["routes"] = JsonNode.Parse("""[{"hostLabel":"orders","path":"/","port":"http"}]"""u8);
                }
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
                if (imageAfterRetirement && !driftBeforeImage)
                {
                    var mismatch = manifest!.DeepClone();
                    mismatch["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["selector"] =
                        new JsonObject { ["app"] = "other" };
                    var changed = await ImportUpdate(services, mismatch, "adopt-selector");
                    foreach (var existingDeployment in new[] { false, true })
                    {
                        network.ShowUnmanagedDeployment(existingDeployment);
                        var refusal = await client.CreatePlanAsync(new()
                        {
                            EnvironmentId = environmentKey,
                            Reference = new() { ApplicationRecordId = changed.ApplicationRecordId.ToString(), RevisionNumber = changed.RevisionNumber.Value },
                            Precondition = PlanningPrecondition.ExpectedAbsence,
                            Acquisitions = new() { Workloads = new() { Mode = Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate } }
                        });
                        Assert.Equal(PlanningStatus.PlanInputUnavailable, refusal.Status);
                        Assert.Null(refusal.Plan);
                        Assert.Equal(existingDeployment, refusal.HasReason);
                        if (existingDeployment) Assert.Equal(PlanningReason.ImmutableSelectorMismatch, refusal.Reason);
                        Assert.Empty(network.Writes);
                    }
                    network.ShowUnmanagedDeployment(false);
                }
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
        if (!legacyService || completeLegacy) await using (var second = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]))
        {
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(second);
            using var channel = GrpcChannel.ForAddress(second.Urls.Single());
            var reply = await OperatorTestCredentials.Client(channel).SubmitGenerationAsync(request);
            Assert.Equal("stopped", reply.Outcome);
            Assert.Equal(completeLegacy && configured ? 3 : 2, network.Writes.Count);
            Assert.All(network.Writes.Values, count => Assert.Equal(1, count));
        }
        var audit = new SupersededGenerationReads { MeasureRows = true, MeasureInitialGeneration = true };
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"],
            registrations => registrations.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(audit)));
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var recovery = GrpcChannel.ForAddress(restarted.Urls.Single());
        var resumed = OperatorTestCredentials.Client(recovery);
        var submitted = await resumed.SubmitGenerationAsync(request);
        Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Reason + "/" + network.Writes.Values.Sum());
        Assert.Equal(initialEffects, network.Writes.Count);
        Assert.All(network.Writes.Values, count => Assert.Equal(1, count));
        await using var verify = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Guid? publication = null;
        RuntimeIdentityBindingRow? binding = null;
        RuntimeAccountReceipt? runtime = null;
        if (configured)
        {
            var permission = await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
            publication = permission.RevisionId;
            binding = await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync();
            runtime = RuntimeIdentityCodec.Receipt((await verify.OwnedObjects.AsNoTracking().SingleAsync(row => row.Role == RuntimeIdentityCodec.Role)).Payload);
            if (completeLegacy)
            {
                Assert.Null((await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                await Deliver(recovery, 1);
            }        }
        var wait = await resumed.WaitGenerationAsync(new() { DeploymentId = request.DeploymentId, Generation = request.Generation, RequestId = "named-network-ready" });
        Assert.True(wait.CurrentApplied, wait.Outcome + "/" + wait.CompletionReason);
        Assert.Equal("submitted", (await resumed.SubmitGenerationAsync(request)).Outcome);
        Assert.Equal(initialEffects, network.Writes.Count);
        if (configured)
        {
            if (completeLegacy)
            {
                RuntimeTrust? trust = null;
                try { trust = await restarted.Services.GetRequiredService<IRuntimeIdentityStore>().ReadAsync(binding!.Id, default); }
                catch (Exception error) when (error is InvalidDataException or ArgumentException or JsonException or NullReferenceException)
                {
                    var leaf = new System.Diagnostics.StackTrace(error, true).GetFrames()
                        .FirstOrDefault(frame => frame.GetMethod()?.DeclaringType?.Namespace == "Haby.Persistence.PostgreSql");
                    Assert.Fail("Runtime trust metadata refused: " + error.GetType().Name + "/" + leaf?.GetMethod()?.DeclaringType?.Name + "/" + leaf?.GetFileLineNumber());
                }
                Assert.NotNull(trust);
                Assert.Contains(restarted.Services.GetServices<IRuntimeAuthenticator>(), authenticator => authenticator.Validate(trust!));
            }
            await Deliver(recovery, completeLegacy ? 2 : 1);
        }
        if (legacyService || correctUndispatched)
        {
            Assert.Equal("installed-api-uid", network.DeploymentUid);
            Assert.Equal("primary-original", legacyService ? network.LegacyServiceUid : network.PrimaryUid);
            Assert.Equal("10.43.1.5", legacyService ? network.LegacyServiceAddress : network.PrimaryAddress);
            if (completeLegacy) network.AssertLegacyDependencies(configured);
            var originalNamedNetwork = legacyService ? null : network.NamedNetworkSnapshot();
            var measureOrdinary = !correctUndispatched && !configured && !driftBeforeImage;
            async Task<T> Measure<T>(SupersededGenerationReads probe, string phase, Func<Task<T>> call, bool measured = true)
            {
                if (!measured) return await call();
                probe.MinimumGeneration = 1;
                probe.Phase = phase;
                try { return await call(); }
                finally { probe.MinimumGeneration = 0; }
            }
            var priorPublication = publication;
            var priorTemplate = JsonNode.Parse(network.DeploymentTemplate!)!;
            await using var catalog = InternalServices(scenario.Connection, scenario.Time);
            manifest!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:v2";
            if (addPeer)
            {
                var workloads = manifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!;
                var peer = workloads["main"]!.DeepClone();
                var peerProperties = peer["properties"]!.AsObject();
                peerProperties.Remove("ports");
                peerProperties["overrides"] = JsonNode.Parse("""{"ingress":{"enabled":false}}"""u8);
                peerProperties["nameOverride"] = "installed-peer";
                workloads["peer"] = peer;
                network.AddPeer();
                if (adoptExisting)
                {
                    var existing = peer.DeepClone();
                    existing["properties"]!["nameOverride"] = "installed-takeover";
                    existing["properties"]!["containerName"] = "app";
                    workloads["takeover"] = existing;
                    network.SeedTakeover();
                }
            }
            var legacyRevision = await ImportUpdate(catalog, manifest, "legacy-service-image");
            var proposal = new CreatePlanRequest
            {
                EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = legacyRevision.ApplicationRecordId.ToString(), RevisionNumber = legacyRevision.RevisionNumber.Value },
                Precondition = PlanningPrecondition.ExpectedGeneration,
                ExpectedGeneration = request.Generation
            };
            if (adoptExisting)
            {
                var refused = await resumed.CreatePlanAsync(proposal);
                Assert.Null(refused.Plan);
                proposal.Acquisitions = new() { Workloads = new() { Mode = Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate } };
            }
            var plan = await Measure(audit, "Plan", () => resumed.CreatePlanAsync(proposal).ResponseAsync, measureOrdinary);
            Assert.Equal(PlanningStatus.Planned, plan.Status);
            var committed = await Measure(audit, "Commit", () => resumed.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId }).ResponseAsync, measureOrdinary);
            Assert.Equal(CommitStatus.Committed, committed.Status);
            var target = new GenerationRequest { DeploymentId = request.DeploymentId, Generation = committed.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await Measure(audit, "Execute", () => resumed.ExecuteGenerationAsync(target).ResponseAsync, measureOrdinary)).Status);
            if (addPeer)
            {
                Assert.Equal(plan.Plan.WorkloadDescription, committed.DesiredGeneration.WorkloadDescription);
                var items = plan.Plan.WorkloadDescription.Items;
                Assert.Equal(adoptExisting ? new[] { WorkloadReleaseAction.Update, WorkloadReleaseAction.Create, WorkloadReleaseAction.Create } :
                    new[] { WorkloadReleaseAction.Update, WorkloadReleaseAction.Create }, items.Select(item => item.Release.Action));
                if (adoptExisting)
                {
                    var adopt = Assert.Single(items.Single(item => item.WorkloadId == "takeover").Release.Targets);
                    Assert.Equal(WorkloadReleaseAction.Adopt, adopt.Action);
                    Assert.Equal(("Deployment", "test", "installed-takeover", "takeover-original"), (adopt.Kind, adopt.Scope, adopt.Name, adopt.Identity));
                    Assert.Equal(WorkloadReleaseAction.Create, Assert.Single(items.Single(item => item.WorkloadId == "peer").Release.Targets).Action);
                    var before = network.Writes.Values.Sum();
                    Assert.Equal("adoption-manager-handoff-required", (await resumed.SubmitGenerationAsync(target)).Reason);
                    Assert.Equal(before, network.Writes.Values.Sum());
                    await using var stopped = await catalog.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                    Assert.False(await stopped.ActionIntents.AnyAsync(row => row.Generation == target.Generation));
                    Assert.False(await stopped.DurableOperationAttempts.AnyAsync(row => row.Generation == target.Generation));
                    target.AdoptionManagerHandoff = true;
                }
                var fresh = await resumed.SubmitGenerationAsync(target);
                if (adoptExisting) kubernetes.AssertTokenReviewed(0);
                Assert.True(fresh.Outcome == "submitted", fresh.Outcome + "/" + fresh.Stage + "/" + fresh.Reason +
                    "/" + string.Join(",", fresh.Progress.Members.Select(member => member.Workload)));
                network.RetireOldImageRecipients();
                var observe = new GenerationWaitRequest
                {
                    DeploymentId = target.DeploymentId,
                    Generation = target.Generation,
                    RequestId = "release-legacy"
                };
                var ready = await resumed.WaitGenerationAsync(observe);
                await using (var confirmed = await catalog.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                {
                    var peerId = (await confirmed.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.Workload == "peer")).Id;
                    var owned = await confirmed.OwnedObjects.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == peerId && row.Role == "deployment");
                    Assert.Equal(target.Generation, owned.Generation);
                    Assert.Equal(network.PeerUid, DeploymentIntents.DecodeReceipt(owned.Payload).Uid);
                    if (adoptExisting)
                    {
                        var takeover = await confirmed.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.Workload == "takeover");
                        Assert.NotEqual(peerId, takeover.Id);
                        var acquired = await confirmed.OwnedObjects.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == takeover.Id && row.Role == "deployment");
                        Assert.Equal(target.Generation, acquired.Generation);
                        Assert.Equal("takeover-original", DeploymentIntents.DecodeReceipt(acquired.Payload).Uid);
                        network.AssertTakeover();
                    }
                }
                Assert.True(ready.CurrentReady && ready.CurrentApplied, ready.Outcome + "/" + ready.CompletionReason + "/" +
                    string.Join(",", ready.Members.Select(item => item.Outcome + "-" + item.Code)));
                var writes = network.Writes.Values.Sum();
                Assert.Equal("primary-original", network.LegacyServiceUid);
                Assert.Equal("installed-peer-uid", network.PeerUid);
                await using var reloaded = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
                    "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(reloaded);
                using var replayChannel = GrpcChannel.ForAddress(reloaded.Urls.Single());
                var replayClient = OperatorTestCredentials.Client(replayChannel);
                var saved = await replayClient.SubmitGenerationAsync(target);
                Assert.True(saved.Outcome == "submitted", saved.Outcome + "/" + saved.Reason);
                Assert.Equal(fresh.Progress.SubmittedId, saved.Progress.SubmittedId);
                var replay = await replayClient.WaitGenerationAsync(observe);
                Assert.True(replay.Replayed && replay.OriginalRequestApplied && replay.OriginalRequestReady);
                Assert.Equal(ready.RetirementId, replay.RetirementId);
                Assert.Equal(writes, network.Writes.Values.Sum());
                Assert.Equal("primary-original", network.LegacyServiceUid);
                return;
            }
            var correctedImage = "registry.example/app:v2";
            if (correctUndispatched)
            {
                var primary = await verify.AppliedMemberFacts.AsNoTracking().SingleAsync(row =>
                    row.Generation == request.Generation && row.Role == AppliedMemberFacts.PrimaryRole);
                var original = await verify.ActionIntents.AsNoTracking().SingleAsync(row =>
                    row.Generation == primary.FactGeneration && row.OperationId == primary.OperationId);
                Assert.Equal(InternalDeploymentAction.AdoptedDeploy, original.ActionContract);
                Assert.Equal(request.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.False(await verify.ActionIntents.AsNoTracking().AnyAsync(row => row.Generation == target.Generation));
                Assert.False(await verify.DurableOperationAttempts.AsNoTracking().AnyAsync(row => row.Generation == target.Generation));
                Assert.Equal(initialEffects, network.Writes.Values.Sum());
                correctedImage = returnToApplied ? priorTemplate["spec"]!["containers"]![0]!["image"]!.GetValue<string>() : "registry.example/app:v3";
                network.ExpectedUpdatedImage = correctedImage;
                manifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = correctedImage;
                var correctedRevision = await ImportUpdate(catalog, manifest, "1.0.3");
                var version = new PlanRevisionVersion { ApplicationId = manifest["manifest"]!["metadata"]!["id"]!.GetValue<string>(), ApplicationVersion = "1.0.3" };
                var oldTarget = target.Clone();
                var oldCheckpoint = await verify.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row => row.Generation == target.Generation && row.Stage == ResourcesReadyCheckpoint.Stage);
                await using (var probe = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                await using (var transaction = await probe.Database.BeginTransactionAsync())
                {
                    var owner = await probe.ApplicationDeployments.AsNoTracking().SingleAsync();
                    await DurableAggregateCompletion.LockAsync(probe, owner.Id, default);
                    var active = await probe.DeploymentExecutions.AsNoTracking().SingleAsync(row => row.Generation == target.Generation);
                    Assert.Null(active.ReleasedAt);
                    var source = await probe.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == owner.Id && row.Generation == target.Generation);
                    _ = await InternalGenerationAuthority.RequireStageAsync(probe, source, default);
                    await InternalGenerationAuthority.RequireCurrentStageRightsAsync(probe, source, default, DurableOperationGraphCodec.Decode(source.GraphJson));
                    var exact = await DurableAggregateCompletion.ReadStoredCheckpointAsync(probe, source, default);
                    Assert.NotNull(exact);
                    Assert.Equal(oldCheckpoint.Id, exact.Value.Row.Id);
                    Assert.Equal(oldCheckpoint.EvidenceFingerprint, exact.Value.Row.EvidenceFingerprint);
                    var handoff = await UnusedWorkloadReplacement.CaptureHandoffAsync(probe, source, default);
                    Assert.Equal(active.Id, handoff.Execution);
                    Assert.Null(handoff.ReleasedAt);
                    Assert.Null(handoff.Submitted);
                    Assert.False(await probe.ActionIntents.AnyAsync(row => row.DeploymentId == owner.Id && row.Generation == target.Generation));
                    Assert.False(await probe.DurableOperationAttempts.AnyAsync(row => row.DeploymentId == owner.Id && row.Generation == target.Generation));
                    await transaction.RollbackAsync();
                }
                if (confirmedBeforeSupersede)
                {
                    network.ExpectedUpdatedImage = "registry.example/app:v2";
                    Assert.Equal("submitted", (await resumed.SubmitGenerationAsync(oldTarget)).Outcome);
                    Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
                    Assert.Equal(request.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                    var action = await verify.ActionIntents.AsNoTracking().SingleAsync(row => row.Generation == oldTarget.Generation);
                    Assert.Equal(InternalDeploymentAction.Update, action.ActionContract);
                    var terminal = await verify.DurableOperations.AsNoTracking().SingleAsync(row => row.Generation == oldTarget.Generation && row.OperationId == action.OperationId);
                    Assert.Equal("Succeeded", terminal.State);
                    Assert.NotNull(terminal.CurrentAttemptId);
                    Assert.Single(await verify.OperationOutputs.AsNoTracking().Where(row => row.Generation == oldTarget.Generation && row.OperationId == action.OperationId).ToArrayAsync());
                    network.ExpectedUpdatedImage = correctedImage;
                }
                var ordinaryWithoutConsent = await resumed.CreatePlanAsync(new()
                {
                    EnvironmentId = environmentKey, Version = version,
                    Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = target.Generation
                });
                Assert.NotEqual(PlanningStatus.Planned, ordinaryWithoutConsent.Status);
                var supersedingPlan = await Measure(audit, "Plan", () => resumed.CreatePlanAsync(new()
                {
                    EnvironmentId = environmentKey, Version = version, Supersede = true
                }).ResponseAsync);
                Assert.Equal(PlanningStatus.Planned, supersedingPlan.Status);
                Assert.Equal(correctedRevision.ApplicationRecordId.ToString(), supersedingPlan.Plan.Reference.ApplicationRecordId);
                Assert.Equal(correctedRevision.RevisionNumber.Value, supersedingPlan.Plan.Reference.RevisionNumber);
                Assert.Equal(target.Generation, supersedingPlan.Plan.ExpectedGeneration);
                Assert.Equal(PlanningStatus.Current, (await Measure(audit, "Check", () => resumed.CheckPlanAsync(new() { PlanId = supersedingPlan.Plan.PlanId }).ResponseAsync)).Status);
                Assert.Equal(initialEffects + (confirmedBeforeSupersede ? 1 : 0), network.Writes.Values.Sum());
                if (confirmedBeforeSupersede)
                {
                    var saved = await verify.DurablePlans.AsNoTracking().SingleAsync(row => row.Id == Guid.Parse(supersedingPlan.Plan.PlanId));
                    var graph = DurableOperationGraphCodec.Decode(saved.GraphJson);

                    var confirmedMember = Assert.Single(graph.WorkloadUpdate!.Document.Members);
                    var action = await verify.ActionIntents.AsNoTracking().SingleAsync(row => row.Generation == oldTarget.Generation);
                    Assert.Equal(action.OperationId, confirmedMember.Operation);
                    Assert.Equal(oldTarget.Generation, confirmedMember.OriginGeneration);
                    Assert.NotNull(confirmedMember.ConfirmedExisting);
                    Assert.NotNull(graph.WorkloadUpdate.Document.SupersededIncomplete?.Handoff?.Submitted);
                    var obsoleteSubmittedGraph = JsonNode.Parse(saved.GraphJson)!;
                    obsoleteSubmittedGraph["WorkloadUpdate"]!["SupersededSubmitted"] = new JsonObject();
                    Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(obsoleteSubmittedGraph.ToJsonString()));
                    var confirmedCommit = await Measure(audit, "Commit", () => resumed.CommitPlanAsync(new() { PlanId = supersedingPlan.Plan.PlanId }).ResponseAsync);
                    Assert.Equal(CommitStatus.Committed, confirmedCommit.Status);
                    target.Generation = confirmedCommit.Commit.Generation;
                    Assert.Equal(oldTarget.Generation + 1, target.Generation);
                    Assert.Equal(confirmedCommit.Commit, (await resumed.CommitPlanAsync(new() { PlanId = confirmedCommit.Commit.PlanId })).Commit);
                    var confirmedSource = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == target.Generation);
                    Assert.True(await UnusedWorkloadReplacement.IsAcceptedAsync(verify, confirmedSource, saved, default));
                    var confirmedOriginalGraph = confirmedSource.GraphJson;
                    var confirmedTransition = graph.WorkloadUpdate.Document;
                    Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(confirmedTransition with
                    {
                        Members = [confirmedMember with { ConfirmedExisting = null }]
                    }));
                    Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(confirmedTransition with
                    {
                        Members = [confirmedMember with { ConfirmedExisting = confirmedMember.ConfirmedExisting! with { ReceiptHash = new string('a', 64) } }]
                    }));
                    confirmedSource.GraphJson = DurableOperationGraphCodec.Encode(graph.WithWorkloadUpdate(new(confirmedTransition with
                    {
                        Members = [confirmedMember with { Attempt = Guid.CreateVersion7() }]
                    })));
                    Assert.False(await UnusedWorkloadReplacement.IsAcceptedAsync(verify, confirmedSource, saved, default));
                    confirmedSource.GraphJson = confirmedOriginalGraph;
                    var progress = (await resumed.GetGenerationAsync(oldTarget)).Progress;
                    Assert.Equal(target.Generation, progress.SupersededByGeneration);
                    Assert.Equal(oldCheckpoint.Id.ToString(), progress.ResourcesReady.CheckpointId);
                    Assert.DoesNotContain((await resumed.ExecuteGenerationAsync(oldTarget)).Status, new[] { GenerationExecutionStatus.ResourcesReady, GenerationExecutionStatus.Succeeded });
                    Assert.False((await resumed.WaitGenerationAsync(new() { DeploymentId = oldTarget.DeploymentId, Generation = oldTarget.Generation, RequestId = "superseded-confirmed-wait" })).CurrentApplied);
                    Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
                    Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await Measure(audit, "Execute", () => resumed.ExecuteGenerationAsync(target).ResponseAsync)).Status);
                    var confirmedSubmit = await Measure(audit, "Submit", () => resumed.SubmitGenerationAsync(target).ResponseAsync);
                    Assert.True(confirmedSubmit.Outcome == "submitted", confirmedSubmit.Outcome + "/" + confirmedSubmit.Reason);
                    Assert.Equal(initialEffects + 2, network.Writes.Values.Sum());
                    var pending = await Measure(audit, "WaitPending", () => resumed.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "confirmed-update-pending" }).ResponseAsync);
                    Assert.False(pending.CurrentApplied);
                    Assert.Equal("old-recipients-present", pending.CompletionReason);
                    network.RetireMostRecentImageRecipients();
                    var oldestPending = await resumed.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "confirmed-oldest-pending" });
                    Assert.False(oldestPending.CurrentApplied);
                    Assert.Equal("old-recipients-present", oldestPending.CompletionReason);
                    network.RetireOldImageRecipients();
                    var applied = await Measure(audit, "Wait", () => resumed.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "confirmed-update-applied" }).ResponseAsync);
                    Assert.True(applied.CurrentApplied, applied.Outcome + "/" + applied.CompletionReason);
                    Assert.Equal("installed-api-uid", network.DeploymentUid);
                    Assert.Equal("primary-original", network.LegacyServiceUid);
                    Assert.Equal("10.43.1.5", network.LegacyServiceAddress);
                    priorTemplate["spec"]!["containers"]![0]!["image"] = correctedImage;
                    Assert.True(JsonNode.DeepEquals(priorTemplate, JsonNode.Parse(network.DeploymentTemplate!)));
                    Assert.Equal("submitted", (await resumed.SubmitGenerationAsync(target)).Outcome);
                    Assert.Equal(initialEffects + 2, network.Writes.Values.Sum());
                    Console.WriteLine($"Confirmed supersession audit: {audit.Totals}; outside={audit.Outside}; shape indications={audit.Count}.");
                    Console.WriteLine($"Confirmed supersession rows: {audit.RowSummary}.");
                    return;
                }
                if (progressBeforeSupersede)
                {
                    network.ExpectedUpdatedImage = "registry.example/app:v2";
                    var originalSubmission = await resumed.SubmitGenerationAsync(oldTarget);
                    Assert.Equal("submitted", originalSubmission.Outcome);
                    Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
                    Assert.Equal(CommitStatus.PlanStale, (await resumed.CommitPlanAsync(new() { PlanId = supersedingPlan.Plan.PlanId })).Status);
                    var currentOwner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
                    Assert.Equal(oldTarget.Generation, currentOwner.DesiredGeneration);
                    Assert.Equal(request.Generation, currentOwner.AppliedGeneration);
                    Assert.False(await verify.DeploymentGenerations.AnyAsync(row => row.Generation > oldTarget.Generation));
                    Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
                    return;
                }
                var peerAudit = new SupersededGenerationReads { MeasureRows = true, MeasureInitialGeneration = true };
                await using var peer = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"],
                    registrations => registrations.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(peerAudit)));
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(peer);
                using var peerChannel = GrpcChannel.ForAddress(peer.Urls.Single());
                var peerClient = OperatorTestCredentials.Client(peerChannel);
                var competing = await peerClient.CreatePlanAsync(new() { EnvironmentId = environmentKey, Version = version, Supersede = true });
                Assert.Equal(PlanningStatus.Planned, competing.Status);
                Assert.NotEqual(supersedingPlan.Plan.PlanId, competing.Plan.PlanId);
                if (returnToApplied && configured)
                {
                    foreach (var forgeOrigin in new[] { false, true })
                    {
                        var fault = new ForgeIncompleteSupersessionMember(forgeRetainedPublication: true, forgePublicationOrigin: forgeOrigin);
                        await using var faulty = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"],
                            registrations => registrations.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(fault)));
                        await OperatorTestCredentials.StartWithIssuedOperatorAsync(faulty);
                        var committer = (PostgreSqlDurableDesiredStateCommitter)faulty.Services.GetRequiredService<IDurableDesiredStateCommitter>();
                        var rejected = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () => await committer.CommitDirectPlanAsync(
                            DeploymentPlanId.Parse(supersedingPlan.Plan.PlanId), "operator", default, faulty.Services.GetServices<IInternalActionHandler>().ToArray()));
                        Assert.Equal("P0001", rejected.SqlState);
                        Assert.Equal("Incomplete supersession prior Applied handoff evidence differs", rejected.MessageText);
                        Assert.True(fault.Triggered);
                        Assert.Equal(oldTarget.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
                        Assert.False(await verify.DeploymentGenerations.AnyAsync(row => row.Generation > oldTarget.Generation));
                        Assert.Null((await verify.DeploymentExecutions.AsNoTracking().SingleAsync(row => row.Generation == oldTarget.Generation)).ReleasedAt);
                        Assert.Equal(initialEffects, network.Writes.Values.Sum());
                    }
                }
                CommitReply[] outcomes;
                if (returnToApplied && !configured && legacyService)
                {
                    network.SetDeploymentUid("retained-observation-foreign-uid");
                    try
                    {
                        Assert.Equal(PlanningStatus.PlanStale, (await resumed.CheckPlanAsync(new() { PlanId = supersedingPlan.Plan.PlanId })).Status);
                        Assert.Equal(CommitStatus.PlanStale, (await resumed.CommitPlanAsync(new() { PlanId = supersedingPlan.Plan.PlanId })).Status);
                        Assert.Equal(oldTarget.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
                        Assert.Equal(initialEffects, network.Writes.Values.Sum());
                    }
                    finally { network.SetDeploymentUid("installed-api-uid"); }
                    var pause = network.PauseNextDeploymentRead();
                    var pendingCommit = Measure(audit, "Commit", () => resumed.CommitPlanAsync(new() { PlanId = supersedingPlan.Plan.PlanId }).ResponseAsync);
                    CommitReply winner;
                    try
                    {
                        await pause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                        winner = await Measure(peerAudit, "Commit", () => peerClient.CommitPlanAsync(new() { PlanId = competing.Plan.PlanId }).ResponseAsync);
                        Assert.Equal(CommitStatus.Committed, winner.Status);
                    }
                    finally
                    {
                        pause.Release.TrySetResult();
                        await pendingCommit;
                    }
                    outcomes = [await pendingCommit, winner];
                    Assert.Equal(CommitStatus.PlanStale, outcomes[0].Status);
                }
                else
                {
                    outcomes = await Task.WhenAll(Measure(audit, "Commit", () => resumed.CommitPlanAsync(new() { PlanId = supersedingPlan.Plan.PlanId }).ResponseAsync),
                        Measure(peerAudit, "Commit", () => peerClient.CommitPlanAsync(new() { PlanId = competing.Plan.PlanId }).ResponseAsync));
                }
                var supersedingCommit = Assert.Single(outcomes, outcome => outcome.Status == CommitStatus.Committed);
                Assert.Equal(CommitStatus.PlanStale, Assert.Single(outcomes, outcome => outcome != supersedingCommit).Status);
                Assert.Equal(oldTarget.DeploymentId, supersedingCommit.Commit.DeploymentId);
                target.Generation = supersedingCommit.Commit.Generation;
                Assert.Equal(oldTarget.Generation + 1, target.Generation);
                Assert.Equal(supersedingCommit.Commit, (await peerClient.CommitPlanAsync(new() { PlanId = supersedingCommit.Commit.PlanId })).Commit);
                var oldExecute = await resumed.ExecuteGenerationAsync(oldTarget);
                Assert.DoesNotContain(oldExecute.Status, new[] { GenerationExecutionStatus.ResourcesReady, GenerationExecutionStatus.Succeeded });
                Assert.NotEqual("submitted", (await resumed.SubmitGenerationAsync(oldTarget)).Outcome);
                var oldAudit = await verify.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row => row.Id == oldCheckpoint.Id);
                Assert.Equal(oldCheckpoint.EvidenceFingerprint, oldAudit.EvidenceFingerprint);
                Assert.Equal(oldCheckpoint.EvidenceJson, oldAudit.EvidenceJson);
                var correctedSource = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == target.Generation);
                var correctedGraph = DurableOperationGraphCodec.Decode(correctedSource.GraphJson);

                var transition = correctedGraph.WorkloadUpdate!.Document;
                Assert.Equal(oldTarget.Generation, transition.ReplacedDesiredGeneration);
                Assert.NotNull(transition.SupersededIncomplete?.Handoff);
                var obsoleteReadyGraph = JsonNode.Parse(correctedSource.GraphJson)!;
                obsoleteReadyGraph["WorkloadUpdate"]!["SupersededReady"] = new JsonObject();
                Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(obsoleteReadyGraph.ToJsonString()));
                var member = Assert.Single(transition.Members);
                Assert.NotNull(member.ConfirmedExisting);
                Assert.Equal(primary.FactGeneration, member.OriginGeneration ?? transition.BaselineGeneration);
                Assert.Equal(primary.OperationId, member.Operation);
                Assert.Equal(primary.AttemptId, member.Attempt);
                var released = await verify.DeploymentExecutions.AsNoTracking().SingleAsync(row => row.Generation == oldTarget.Generation);
                Assert.Equal(correctedSource.AcceptedAt, released.ReleasedAt);
                var savedPlan = await verify.DurablePlans.AsNoTracking().SingleAsync(row => row.Id == correctedSource.PlanId);
                Assert.True(await UnusedWorkloadReplacement.IsAcceptedAsync(verify, correctedSource, savedPlan, default));
                var originalGraph = correctedSource.GraphJson;
                correctedSource.GraphJson = DurableOperationGraphCodec.Encode(correctedGraph.WithWorkloadUpdate(new(transition with
                {
                    SupersededIncomplete = transition.SupersededIncomplete! with { Checkpoint = Guid.CreateVersion7() }
                })));
                Assert.False(await UnusedWorkloadReplacement.IsAcceptedAsync(verify, correctedSource, savedPlan, default));
                correctedSource.GraphJson = originalGraph;
                var oldProgress = (await peerClient.GetGenerationAsync(oldTarget)).Progress;
                Assert.Equal(target.Generation, oldProgress.SupersededByGeneration);
                Assert.Equal(oldCheckpoint.Id.ToString(), oldProgress.ResourcesReady.CheckpointId);
                Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await Measure(peerAudit, "Execute", () => peerClient.ExecuteGenerationAsync(target).ResponseAsync)).Status);
                var winnerAudit = supersedingCommit.Commit.PlanId == supersedingPlan.Plan.PlanId ? audit : peerAudit;
                var loserAudit = ReferenceEquals(winnerAudit, audit) ? peerAudit : audit;
                Console.WriteLine($"Ready supersession primary admission: Plan={audit.CommandsFor("Plan")}, Check={audit.CommandsFor("Check")}, Commit={winnerAudit.CommandsFor("Commit")}, StaleCommit={loserAudit.CommandsFor("Commit")}, Execute={peerAudit.CommandsFor("Execute")}; outside={audit.Outside + peerAudit.Outside}.");
                Console.WriteLine($"Ready supersession peer rows: {peerAudit.RowSummary}; historical shape indications={peerAudit.Count}.");
                Assert.Equal(initialEffects, network.Writes.Values.Sum());
                if (configured && !returnToApplied)
                {
                    Assert.False(member.RetainsDeployment);
                    Assert.True(member.RetainsDelivery);
                }
                if (returnToApplied)
                {
                    Assert.True(member.RetainsDeployment);
                    if (!configured)
                    {
                        var port = legacyService ? 0 : network.PrimaryPort;
                        if (legacyService) network.SetDeploymentImage("registry.example/app:retained-drift");
                        else network.ChangePrimaryPort(port + 1);
                        try
                        {
                            Assert.NotEqual("submitted", (await resumed.SubmitGenerationAsync(target)).Outcome);
                            Assert.False(await verify.ActionIntents.AsNoTracking().AnyAsync(row => row.Generation == target.Generation));
                            Assert.Equal(request.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                            Assert.Equal(initialEffects, network.Writes.Values.Sum());
                        }
                        finally
                        {
                            if (legacyService) network.SetDeploymentImage(correctedImage);
                            else network.ChangePrimaryPort(port);
                        }
                    }
                    Assert.Equal("submitted", (await Measure(audit, "Submit", () => resumed.SubmitGenerationAsync(target).ResponseAsync)).Outcome);
                    Assert.Equal(initialEffects, network.Writes.Values.Sum());
                    if (!configured)
                    {
                        var port = legacyService ? 0 : network.PrimaryPort;
                        if (legacyService) network.SetDeploymentImage("registry.example/app:retained-drift");
                        else network.ChangePrimaryPort(port + 1);
                        try
                        {
                            var drifted = await resumed.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "legacy-retained-drift" });
                            Assert.False(drifted.CurrentApplied);
                            Assert.Equal(request.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                            Assert.Equal(initialEffects, network.Writes.Values.Sum());
                        }
                        finally
                        {
                            if (legacyService) network.SetDeploymentImage(correctedImage);
                            else network.ChangePrimaryPort(port);
                        }
                    }
                    var applied = await Measure(audit, "Wait", () => resumed.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "legacy-return-to-applied" }).ResponseAsync);
                    Assert.True(applied.CurrentApplied, applied.Outcome + "/" + applied.CompletionReason);
                    Console.WriteLine($"Ready retained primary: Submit={audit.CommandsFor("Submit")}, Wait={audit.CommandsFor("Wait")}; outside={audit.Outside + peerAudit.Outside}.");
                    Console.WriteLine($"Ready retained rows: {audit.RowSummary}.");
                    Assert.Equal(initialEffects, network.Writes.Values.Sum());
                    Assert.Equal("installed-api-uid", network.DeploymentUid);
                    Assert.Equal("primary-original", legacyService ? network.LegacyServiceUid : network.PrimaryUid);
                    Assert.Equal("10.43.1.5", legacyService ? network.LegacyServiceAddress : network.PrimaryAddress);
                    if (!legacyService) Assert.Equal(originalNamedNetwork, network.NamedNetworkSnapshot());
                    Assert.True(JsonNode.DeepEquals(priorTemplate, JsonNode.Parse(network.DeploymentTemplate!)));
                    Assert.False(await verify.ActionIntents.AsNoTracking().AnyAsync(row => row.Generation == target.Generation));
                    Assert.Equal("submitted", (await peerClient.SubmitGenerationAsync(target)).Outcome);
                    var replay = await peerClient.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "legacy-return-to-applied" });
                    Assert.True(replay.Replayed);
                    Assert.True(replay.OriginalRequestReady);
                    Assert.True(replay.OriginalRequestApplied);
                    Assert.False(replay.CurrentReady);
                    Assert.False(replay.CurrentApplied);
                    Assert.Equal(applied.SubmittedId, replay.SubmittedId);
                    Assert.Equal(applied.SavedReadyId, replay.SavedReadyId);
                    Assert.Equal(applied.RetirementId, replay.RetirementId);
                    Assert.Equal(applied.AppliedGeneration, replay.AppliedGeneration);
                    Assert.Equal(initialEffects, network.Writes.Values.Sum());
                    if (configured)
                    {
                        Assert.Equal(binding!.Id, (await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync()).Id);
                        var permission = await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
                        Assert.Equal("Published", permission.Status);
                        Assert.Equal(publication, permission.RevisionId);
                        Assert.Single(await verify.ConfigurationDocuments.AsNoTracking().ToArrayAsync());
                        Assert.Single(await verify.WorkloadConfigurationRecipients.AsNoTracking().ToArrayAsync());
                        Assert.Single(await verify.RuntimePublicationReceipts.AsNoTracking().ToArrayAsync());
                        await Deliver(recovery, 3);
                        var originalPublication = InternalRuntimePublication.ReadReceipt(await verify.RuntimePublicationReceipts.AsNoTracking().SingleAsync());
                        // Reuse the completed retained installation for a distinct current-owner
                        // revocation race. Neither next accepted Resource stage has Workload effects.
                        manifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:v4";
                        var nextRevision = await ImportUpdate(catalog, manifest, "1.0.4");
                        var next = await resumed.CreatePlanAsync(new()
                        {
                            EnvironmentId = environmentKey,
                            Reference = new() { ApplicationRecordId = nextRevision.ApplicationRecordId.ToString(), RevisionNumber = nextRevision.RevisionNumber.Value },
                            Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = target.Generation
                        });
                        Assert.Equal(PlanningStatus.Planned, next.Status);
                        var nextCommit = await resumed.CommitPlanAsync(new() { PlanId = next.Plan.PlanId });
                        Assert.Equal(CommitStatus.Committed, nextCommit.Status);
                        var pendingTarget = new GenerationRequest { DeploymentId = target.DeploymentId, Generation = nextCommit.Commit.Generation };
                        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await resumed.ExecuteGenerationAsync(pendingTarget)).Status);
                        manifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = correctedImage;
                        var proposedRevision = await ImportUpdate(catalog, manifest, "1.0.5");
                        var proposed = await resumed.CreatePlanAsync(new()
                        {
                            EnvironmentId = environmentKey,
                            Reference = new() { ApplicationRecordId = proposedRevision.ApplicationRecordId.ToString(), RevisionNumber = proposedRevision.RevisionNumber.Value },
                            Supersede = true
                        });
                        Assert.Equal(PlanningStatus.Planned, proposed.Status);
                        var revokePause = network.PauseNextDeploymentRead();
                        var checking = peerClient.CheckPlanAsync(new() { PlanId = proposed.Plan.PlanId }).ResponseAsync;
                        try
                        {
                            await revokePause.Entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                            var revoked = await restarted.Services.GetRequiredService<InternalRuntimePublication>().ApplyAsync(originalPublication.Request with
                            {
                                Key = "revoke-retained-no-effect-document", Operation = RuntimePublicationOperation.RevokePermission,
                                ExpectedToken = permission.ConcurrencyToken, Origin = null
                            }, default);
                            Assert.Equal("Revoked", revoked.CurrentPermission!.Status);
                        }
                        finally
                        {
                            revokePause.Release.TrySetResult();
                            await checking;
                        }
                        Assert.Equal(PlanningStatus.PlanStale, (await checking).Status);
                        Assert.Equal(CommitStatus.PlanStale, (await resumed.CommitPlanAsync(new() { PlanId = proposed.Plan.PlanId })).Status);
                        var currentOwner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
                        Assert.Equal(pendingTarget.Generation, currentOwner.DesiredGeneration);
                        Assert.Equal(target.Generation, currentOwner.AppliedGeneration);
                        Assert.False(await verify.DeploymentGenerations.AnyAsync(row => row.Generation > pendingTarget.Generation));
                        Assert.Equal(initialEffects, network.Writes.Values.Sum());
                        await Deliver(recovery, 3, denied: true);
                    }
                    if (!legacyService)
                    {
                        // The same installed named network now exercises a genuine image
                        // update from a previously retained Applied member, without re-adoption.
                        manifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:v2";
                        var secondDesired = await ImportUpdate(catalog, manifest, "1.0.4");
                        var secondPlan = await resumed.CreatePlanAsync(new()
                        {
                            EnvironmentId = environmentKey,
                            Reference = new() { ApplicationRecordId = secondDesired.ApplicationRecordId.ToString(), RevisionNumber = secondDesired.RevisionNumber.Value },
                            Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = target.Generation
                        });
                        Assert.Equal(PlanningStatus.Planned, secondPlan.Status);
                        var secondCommit = await resumed.CommitPlanAsync(new() { PlanId = secondPlan.Plan.PlanId });
                        Assert.Equal(CommitStatus.Committed, secondCommit.Status);
                        var secondPending = new GenerationRequest { DeploymentId = target.DeploymentId, Generation = secondCommit.Commit.Generation };
                        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await resumed.ExecuteGenerationAsync(secondPending)).Status);
                        Assert.Equal(initialEffects, network.Writes.Values.Sum());
                        const string changedImage = "registry.example/app:v3";
                        manifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = changedImage;
                        var finalRevision = await ImportUpdate(catalog, manifest, "1.0.5");
                        var changedAudit = new SupersededGenerationReads { MeasureRows = true, MeasureInitialGeneration = true };
                        await using var changedHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"],
                            registrations => registrations.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(changedAudit)));
                        await OperatorTestCredentials.StartWithIssuedOperatorAsync(changedHost);
                        using var changedChannel = GrpcChannel.ForAddress(changedHost.Urls.Single());
                        var changedClient = OperatorTestCredentials.Client(changedChannel);
                        var finalPlan = await Measure(changedAudit, "Plan", () => changedClient.CreatePlanAsync(new()
                        {
                            EnvironmentId = environmentKey,
                            Reference = new() { ApplicationRecordId = finalRevision.ApplicationRecordId.ToString(), RevisionNumber = finalRevision.RevisionNumber.Value },
                            Supersede = true
                        }).ResponseAsync);
                        Assert.Equal(PlanningStatus.Planned, finalPlan.Status);
                        Assert.Equal(PlanningStatus.Current, (await Measure(changedAudit, "Check", () => changedClient.CheckPlanAsync(new() { PlanId = finalPlan.Plan.PlanId }).ResponseAsync)).Status);
                        var finalCommit = await Measure(changedAudit, "Commit", () => changedClient.CommitPlanAsync(new() { PlanId = finalPlan.Plan.PlanId }).ResponseAsync);
                        Assert.Equal(CommitStatus.Committed, finalCommit.Status);
                        var finalTarget = new GenerationRequest { DeploymentId = target.DeploymentId, Generation = finalCommit.Commit.Generation };
                        var finalSource = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == finalTarget.Generation);
                        var finalGraph = DurableOperationGraphCodec.Decode(finalSource.GraphJson);
                        Assert.NotNull(finalGraph.IncompleteSupersession?.Handoff);
                        Assert.False(Assert.Single(finalGraph.WorkloadUpdate!.Document.Members).RetainsDeployment);
                        Assert.NotEqual("submitted", (await resumed.SubmitGenerationAsync(secondPending)).Outcome);
                        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await Measure(changedAudit, "Execute", () => changedClient.ExecuteGenerationAsync(finalTarget).ResponseAsync)).Status);
                        network.ExpectedUpdatedImage = changedImage;
                        var finalSubmission = await Measure(changedAudit, "Submit", () => changedClient.SubmitGenerationAsync(finalTarget).ResponseAsync);
                        Assert.True(finalSubmission.Outcome == "submitted", finalSubmission.Reason);
                        Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
                        var finalPending = await Measure(changedAudit, "WaitPending", () => changedClient.WaitGenerationAsync(new() { DeploymentId = finalTarget.DeploymentId,
                            Generation = finalTarget.Generation, RequestId = "named-changed-old-pods" }).ResponseAsync);
                        Assert.False(finalPending.CurrentApplied);
                        Assert.Equal("old-recipients-present", finalPending.CompletionReason);
                        network.RetireOldImageRecipients();
                        var originalPort = network.PrimaryPort;
                        network.ChangePrimaryPort(originalPort + 1);
                        try
                        {
                            var drifted = await resumed.WaitGenerationAsync(new() { DeploymentId = finalTarget.DeploymentId,
                                Generation = finalTarget.Generation, RequestId = "named-changed-service-drift" });
                            Assert.False(drifted.CurrentApplied);
                            Assert.Equal(target.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                            Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
                        }
                        finally { network.ChangePrimaryPort(originalPort); }
                        var finalWait = new GenerationWaitRequest { DeploymentId = finalTarget.DeploymentId, Generation = finalTarget.Generation, RequestId = "named-changed-applied" };
                        var finalApplied = await Measure(changedAudit, "Wait", () => changedClient.WaitGenerationAsync(finalWait).ResponseAsync);
                        Assert.True(finalApplied.CurrentApplied, finalApplied.CompletionReason);
                        Assert.Equal("installed-api-uid", network.DeploymentUid);
                        Assert.Equal(originalNamedNetwork, network.NamedNetworkSnapshot());
                        priorTemplate["spec"]!["containers"]![0]!["image"] = changedImage;
                        Assert.True(JsonNode.DeepEquals(priorTemplate, JsonNode.Parse(network.DeploymentTemplate!)));
                        Assert.Equal("submitted", (await peerClient.SubmitGenerationAsync(finalTarget)).Outcome);
                        var finalReplay = await peerClient.WaitGenerationAsync(finalWait);
                        Assert.True(finalReplay.Replayed && finalReplay.OriginalRequestApplied);
                        Assert.Equal(finalApplied.RetirementId, finalReplay.RetirementId);
                        Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
                        Console.WriteLine($"Named unchanged network handoff audit: {changedAudit.Totals}; outside={changedAudit.Outside}; shape indications={changedAudit.Count}.");
                        Console.WriteLine($"Named unchanged network handoff rows: {changedAudit.RowSummary}.");
                    }
                    return;
                }
            }
            if (driftBeforeImage)
            {
                network.ChangeLegacyPort(5007);
                var refused = await resumed.SubmitGenerationAsync(target);
                Assert.Equal("stopped", refused.Outcome);
                Assert.Equal(initialEffects, network.Writes.Values.Sum());
                Assert.Equal(request.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.Equal("installed-api-uid", network.DeploymentUid);
                Assert.Equal("primary-original", network.LegacyServiceUid);
                Assert.Equal("10.43.1.5", network.LegacyServiceAddress);
                return;
            }
            var imageSubmitted = await Measure(audit, "Submit", () => resumed.SubmitGenerationAsync(target).ResponseAsync, measureOrdinary || correctUndispatched);
            Assert.True(imageSubmitted.Outcome == "submitted", imageSubmitted.Outcome + "/" + imageSubmitted.Reason);
            Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
            var retiring = await Measure(audit, "WaitPending", () => resumed.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "legacy-image-retirement" }).ResponseAsync, measureOrdinary || correctUndispatched);
            Assert.False(retiring.CurrentApplied);
            Assert.Equal("old-recipients-present", retiring.CompletionReason);
            if (configured)
            {
                Assert.Equal(request.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                await Deliver(recovery, 3, token: "fixture-retained-old-token", pod: "pod-old");
                await Deliver(recovery, 4, token: "fixture-retained-new-token", pod: "pod-new");
            }
            network.RetireOldImageRecipients();
            var legacyApplied = await Measure(audit, "Wait", () => resumed.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "legacy-image-applied" }).ResponseAsync, measureOrdinary || correctUndispatched);
            if (measureOrdinary || correctUndispatched)
            {
                Console.WriteLine($"Legacy image command audit superseding={correctUndispatched}: {audit.Totals}; outside={audit.Outside}; historical shape indications={audit.Count}.");
                Console.WriteLine($"Legacy image row audit superseding={correctUndispatched}: {audit.RowSummary}.");
            }
            Assert.True(legacyApplied.CurrentApplied, legacyApplied.Outcome + "/" + legacyApplied.CompletionReason);
            if (completeLegacy) network.AssertLegacyDependencies(configured);
            if (configured)
            {
                var currentBinding = await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync();
                Assert.Equal(binding!.Id, currentBinding.Id);
                var permission = await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
                Assert.Equal("Published", permission.Status);
                Assert.Equal(priorPublication, permission.RevisionId);
                Assert.Single(await verify.ConfigurationDocuments.AsNoTracking().ToArrayAsync());
                Assert.Single(await verify.WorkloadConfigurationRecipients.AsNoTracking().ToArrayAsync());
                Assert.Single(await verify.RuntimePublicationReceipts.AsNoTracking().ToArrayAsync());
                await Deliver(recovery, 5, token: "fixture-retained-new-token", pod: "pod-new");
                Assert.Equal("submitted", (await resumed.SubmitGenerationAsync(target)).Outcome);
                Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());

                var original = InternalRuntimePublication.ReadReceipt(await verify.RuntimePublicationReceipts.AsNoTracking().SingleAsync());
                var revoked = await restarted.Services.GetRequiredService<InternalRuntimePublication>().ApplyAsync(original.Request with
                {
                    Key = "revoke-retained-image-document",
                    Operation = RuntimePublicationOperation.RevokePermission,
                    ExpectedToken = permission.ConcurrencyToken,
                    Origin = null
                }, default);
                Assert.Equal("Revoked", revoked.CurrentPermission!.Status);
                await Deliver(recovery, 5, denied: true, token: "fixture-retained-new-token", pod: "pod-new");
            }
            Assert.Equal("installed-api-uid", network.DeploymentUid);
            Assert.Equal("primary-original", network.LegacyServiceUid);
            Assert.Equal("10.43.1.5", network.LegacyServiceAddress);
            priorTemplate["spec"]!["containers"]![0]!["image"] = correctedImage;
            Assert.True(JsonNode.DeepEquals(priorTemplate, JsonNode.Parse(network.DeploymentTemplate!)));
            if (!configured)
            {
                Assert.Equal("submitted", (await resumed.SubmitGenerationAsync(target)).Outcome);
                Assert.Equal(initialEffects + 1, network.Writes.Values.Sum());
            }
            return;
        }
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
        if (!update)
        {
            await VerifyRecoveredEvidenceAsync(verify);
            return;
        }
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
            audit.Phase = "Submit";
            audit.MinimumGeneration = 1;
            Assert.Equal("stopped", (await resumed.SubmitGenerationAsync(generation)).Outcome);
            audit.MinimumGeneration = 0;
            Console.WriteLine($"Membership Submit: {audit.Totals}; {audit.RowSummary}; outside={audit.Outside}.");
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
            if (driftBeforeImage)
            {
                network.ChangePrimaryPort(82);
                var driftedDependency = await imageClient.SubmitGenerationAsync(imageGeneration);
                Assert.Equal("stopped", driftedDependency.Outcome);
                Assert.Equal(initialEffects + 2, network.Writes.Values.Sum());
                Assert.Equal(generation.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.Equal("installed-api-uid", network.DeploymentUid);
                return; // A dispatched marker needs ordinary observation/recovery; do not retry an uncertain effect.
            }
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
            var history = new SupersededGenerationReads();
            await using var exact = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>()
                .UseNpgsql(scenario.Connection).AddInterceptors(history).Options);
            await using var snapshot = await exact.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            var source = await exact.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
                row.DeploymentId == Guid.Parse(imageGeneration.DeploymentId) && row.Generation == imageGeneration.Generation);
            var roster = await AppliedMemberFacts.ReadRosterAsync(exact, source, default);
            var owned = await exact.OwnedObjects.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId).ToArrayAsync();
            var original = owned.Select(row => new WorkloadUpdateObject(row.ManagedWorkloadId, row.Role, row.Contract, row.Format,
                row.Payload, row.Generation, row.OperationId)).ToArray();
            history.MeasureResourceGroupProof = true;
            WorkloadUpdateObject[] companions;
            try { companions = await PostgreSqlDurableDeploymentPlanner.CurrentCompanionObjectsAsync(exact, source, roster, original, default); }
            finally { history.MeasureResourceGroupProof = false; }
            var companionFacts = roster.Facts.Where(fact => fact.Role.StartsWith("adopted-", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(companionFacts);
            Assert.Equal(companionFacts.Length, companions.Count(item => item.Role.StartsWith("adopted-", StringComparison.Ordinal)));
            Assert.All(companionFacts, fact => Assert.Contains(companions, item => item.ManagedIdentity == fact.ManagedWorkloadId &&
                item.Role == fact.Role && item.OriginGeneration == fact.FactGeneration && item.OriginOperation == fact.OperationId && item.Retired == fact.Retired));
            Console.WriteLine($"Current companion duplicate roster queries={history.GroupProofQueries("applied_member_facts")}.");
            Assert.Equal(0, history.GroupProofQueries("applied_member_facts"));
            var prior = await exact.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
                row.DeploymentId == source.DeploymentId && row.Generation == source.Generation - 1);
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                PostgreSqlDurableDeploymentPlanner.CurrentCompanionObjectsAsync(exact, prior, roster, original, default));
            await snapshot.RollbackAsync();

            var expectedGeneration = imageGeneration.Generation;
            var writes = initialEffects + 3;
            async Task<PlanningReply> LabelPlan(string version)
            {
                var revision = await ImportUpdate(catalog, manifest, version);
                var priorCount = audit.CommandsFor("Plan");
                audit.Phase = "Plan";
                audit.MinimumGeneration = 1;
                var reply = await resumed.CreatePlanAsync(new()
                {
                    EnvironmentId = environmentKey,
                    Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                    Precondition = PlanningPrecondition.ExpectedGeneration,
                    ExpectedGeneration = expectedGeneration
                });
                audit.MinimumGeneration = 0;
                Console.WriteLine($"Label Plan {version}: commands={audit.CommandsFor("Plan") - priorCount}, outside={audit.Outside}.");
                return reply;
            }
            properties["selector"] = new JsonObject { ["team"] = "different" };
            var mismatch = await LabelPlan("selector-mismatch");
            Assert.Equal(PlanningStatus.UnsupportedShape, mismatch.Status);
            Assert.Equal(PlanningReason.ImmutableSelectorMismatch, mismatch.Reason);
            Assert.Null(mismatch.Plan);
            properties.AsObject().Remove("selector");
            properties["labels"] = new JsonObject { ["team"] = "taken" };
            network.ForeignTeam = true;
            var overlap = await LabelPlan("selector-conflict");
            Assert.Equal(PlanningStatus.PlanInputUnavailable, overlap.Status);
            Assert.False(overlap.HasReason);
            network.ForeignTeam = false;
            foreach (var team in new string?[] { "red", "blue", null, "taken" })
            {
                if (team is null) properties.AsObject().Remove("labels");
                else properties["labels"] = new JsonObject { ["team"] = team };
                var version = "labels-" + (team ?? "removed");
                var labelPlan = await LabelPlan(version);
                Assert.Equal(PlanningStatus.Planned, labelPlan.Status);
                Assert.False(labelPlan.HasReason);
                Assert.Empty(labelPlan.Plan.WorkloadCompanions);
                var labelCommit = await resumed.CommitPlanAsync(new() { PlanId = labelPlan.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, labelCommit.Status);
                expectedGeneration = labelCommit.Commit.Generation;
                var edit = new GenerationRequest { DeploymentId = generation.DeploymentId, Generation = expectedGeneration };
                Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await resumed.ExecuteGenerationAsync(edit)).Status);
                Assert.Equal(writes, network.Writes.Values.Sum());
                network.LabelEdit = true;
                network.ForeignTeam = team == "taken";
                var beforeSubmit = audit.CommandsFor("Submit");
                audit.Phase = "Submit";
                audit.MinimumGeneration = 1;
                var submittedLabel = await resumed.SubmitGenerationAsync(edit);
                audit.MinimumGeneration = 0;
                Console.WriteLine($"Label Submit {version}: commands={audit.CommandsFor("Submit") - beforeSubmit}, outside={audit.Outside}.");
                if (team == "taken")
                {
                    Assert.Equal("stopped", submittedLabel.Outcome);
                    Assert.Equal(writes, network.Writes.Values.Sum());
                    Assert.Null(network.Team);
                    Assert.Equal(expectedGeneration - 1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                    Console.WriteLine($"Cumulative membership and label observations: {audit.RowSummary}.");
                    break;
                }
                Assert.True(submittedLabel.Outcome == "submitted", submittedLabel.Outcome + "/" + submittedLabel.Reason);
                Assert.Equal(++writes, network.Writes.Values.Sum());
                Assert.Equal(team, network.Team);
                Assert.Equal(team, (string?)JsonNode.Parse(network.DeploymentTemplate!)!["metadata"]!["labels"]!["team"]);
                Assert.Equal("installed-api-uid", network.DeploymentUid);
                Assert.Equal("primary-original", network.PrimaryUid);
                network.RetireOldImageRecipients();
                var ready = await resumed.WaitGenerationAsync(new() { DeploymentId = edit.DeploymentId, Generation = expectedGeneration, RequestId = version });
                Assert.True(ready.CurrentApplied, ready.Outcome + "/" + ready.CompletionReason);
                Assert.Equal("submitted", (await resumed.SubmitGenerationAsync(edit)).Outcome);
                Assert.Equal(writes, network.Writes.Values.Sum());
            }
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
        audit.Phase = "Submit";
        audit.MinimumGeneration = 1;
        var firstUpdate = await resumed.SubmitGenerationAsync(successor);
        audit.MinimumGeneration = 0;
        Console.WriteLine($"Service transition Submit: {audit.Totals}; {audit.RowSummary}; outside={audit.Outside}.");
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
            // A saved CREATE cannot excuse the missing sibling while its retirement
            // is still uncertain. Re-observe the completed member without re-sending.
            var created = await current.ActionIntents.AsNoTracking().SingleAsync(item => item.Generation == membershipRequest.Generation &&
                item.ActionMember == "service:metrics");
            var createdKey = new DurableOperationKey(ApplicationDeploymentId.Parse(created.DeploymentId.ToString()),
                DeploymentGeneration.Create(created.Generation), OperationId.Create(created.OperationId));
            var replay = await updateHost.Services.GetRequiredService<InternalDurableActions>().ExecuteCoreAsync(createdKey, true, default);
            Assert.Equal(InternalActionOutcome.Refused, replay.Outcome);
            Assert.Equal("managed-object-conflict", replay.Code);
            Assert.Equal(initialEffects + 4, network.Writes.Values.Sum());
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
            // The old action no longer has dispatch authority after publication.
            // Exact public Submit replay below must still return its saved result.
            var expired = await Assert.ThrowsAsync<InvalidDataException>(async () =>
                await finalHost.Services.GetRequiredService<InternalDurableActions>().ExecuteCoreAsync(createdKey, true, default));
            Assert.Equal("Update baseline authority mismatch.", expired.Message);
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

            network.AddExtraService();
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

        async Task Deliver(GrpcChannel channel, int expectedReviews, bool denied = false,
            string token = WorkloadPlanAbsenceFixture.ProjectedToken, string pod = "fixture-worker-pod")
        {
            Assert.NotNull(runtime); Assert.NotNull(binding); Assert.NotNull(publication);
            kubernetes.ExpectTokenReview(binding.Audience, runtime.Intent.Namespace, runtime.Intent.Name, runtime.Uid, token, pod);
            var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
            var target = new DeliverRuntimeConfigurationRequest { BindingId = binding.Id.ToString("D"), RevisionId = publication.Value.ToString("D") };
            var headers = new Metadata { { "authorization", "Bearer " + token } };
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
            [Core + "/installed-api-extra"] = null,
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
        internal void UseLegacyService(bool complete)
        {
            objects.Clear();
            objects.Add(Apps + "/installed-api", null);
            objects.Add(Core + "/installed-api", JsonNode.Parse("""
                {"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api","namespace":"test","uid":"primary-original","resourceVersion":"1"},
                 "spec":{"clusterIP":"10.43.1.5","clusterIPs":["10.43.1.5"],"selector":{"app":"installed"},"ports":[{"name":"http","port":5005,"targetPort":"http","protocol":"TCP"}]}}
                """u8)!.AsObject());
            if (!complete) return;
            objects.Add(Core + "/installed-api-headless", JsonNode.Parse("""
                {"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api-headless","namespace":"test","uid":"headless-original","resourceVersion":"1"},
                 "spec":{"clusterIP":"None","clusterIPs":["None"],"selector":{"app":"installed"},"ports":[{"name":"http","port":5005,"targetPort":"http","protocol":"TCP"}]}}
                """u8)!.AsObject());
            objects.Add(Ingresses + "/installed-api", JsonNode.Parse("""
                {"apiVersion":"networking.k8s.io/v1","kind":"Ingress","metadata":{"name":"installed-api","namespace":"test","uid":"legacy-ingress-original","resourceVersion":"1"},
                 "spec":{"ingressClassName":"private","rules":[{"host":"orders.example.test","http":{"paths":[{"path":"/","pathType":"Prefix","backend":{"service":{"name":"installed-api","port":{"name":"http"}}}}]}}]}}
                """u8)!.AsObject());
            if (configured) objects.Add(Accounts + "/installed-api-runtime", null);
        }
        internal void AssertLegacyDependencies(bool withAccount)
        {
            var headless = objects[Core + "/installed-api-headless"]!;
            Assert.Equal("headless-original", (string?)headless["metadata"]!["uid"]);
            Assert.Equal("None", (string?)headless["spec"]!["clusterIP"]);
            var ingress = objects[Ingresses + "/installed-api"]!;
            Assert.Equal("legacy-ingress-original", (string?)ingress["metadata"]!["uid"]);
            Assert.Equal("installed-api", (string?)ingress["spec"]!["rules"]![0]!["http"]!["paths"]![0]!["backend"]!["service"]!["name"]);
            if (withAccount)
                Assert.Equal("installed-api-runtime-uid", (string?)objects[Accounts + "/installed-api-runtime"]!["metadata"]!["uid"]);
        }
        internal void ChangeLegacyPort(int port) => objects[Core + "/installed-api"]!["spec"]!["ports"]![0]!["port"] = port;
        internal string? LegacyServiceUid => (string?)objects[Core + "/installed-api"]?["metadata"]?["uid"];
        internal string? LegacyServiceAddress => (string?)objects[Core + "/installed-api"]?["spec"]?["clusterIP"];
        private JsonNode? previousImageTemplate;
        private JsonNode? olderImageTemplate;
        internal int ExpectedImageUpdates { get; init; } = 1;
        private bool keepOldImageRecipients;
        internal void ShowUnmanagedDeployment(bool present) => objects[Apps + "/installed-api"] = !present ? null : JsonNode.Parse("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"installed-api","namespace":"test","uid":"unmanaged","resourceVersion":"1"},
             "spec":{"replicas":0,"selector":{"matchLabels":{"app":"installed"}},
              "template":{"metadata":{"labels":{"app":"installed"}},"spec":{"containers":[{"name":"app","image":"registry.example/app:v1"}]}}}}
            """u8)!.AsObject();
        internal bool ForeignTeam { get; set; }
        internal bool LabelEdit { get; set; }
        internal string? Team => (string?)objects[Apps + "/installed-api"]!["metadata"]!["labels"]!["team"];
        private const string Takeover = Apps + "/installed-takeover";
        internal void SeedTakeover() => objects.Add(Takeover, JsonNode.Parse("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"installed-takeover","namespace":"test","uid":"takeover-original","resourceVersion":"47","generation":1},
             "spec":{"replicas":1,"selector":{"matchLabels":{"app":"takeover"}},
              "template":{"metadata":{"labels":{"app":"takeover"}},"spec":{"containers":[{"name":"app","image":"registry.example/app:v2"}]}}},
             "status":{"observedGeneration":1,"replicas":1,"updatedReplicas":1,"readyReplicas":1,"availableReplicas":1,"conditions":[{"type":"Available","status":"True"}]}}
            """u8)!.AsObject());
        internal void AssertTakeover()
        {
            Assert.Equal(1, Writes[Takeover]);
            Assert.Equal("takeover-original", (string?)objects[Takeover]!["metadata"]!["uid"]);
            Assert.Equal("takeover", (string?)objects[Takeover]!["spec"]!["selector"]!["matchLabels"]!["app"]);
        }
        internal void AddPeer() => objects.Add(Apps + "/installed-peer", null);
        internal string? PeerUid => (string?)objects[Apps + "/installed-peer"]?["metadata"]?["uid"];
        internal string? DeploymentUid => (string?)objects[Apps + "/installed-api"]?["metadata"]?["uid"];
        internal void SetDeploymentUid(string uid) => objects[Apps + "/installed-api"]!["metadata"]!["uid"] = uid;
        internal void SetDeploymentImage(string image) => objects[Apps + "/installed-api"]!["spec"]!["template"]!["spec"]!["containers"]![0]!["image"] = image;
        internal sealed record ReadPause(TaskCompletionSource Entered, TaskCompletionSource Release);
        private ReadPause? deploymentReadPause;
        internal ReadPause PauseNextDeploymentRead()
        {
            var pause = new ReadPause(new(TaskCreationOptions.RunContinuationsAsynchronously), new(TaskCreationOptions.RunContinuationsAsynchronously));
            Assert.Null(Interlocked.CompareExchange(ref deploymentReadPause, pause, null));
            return pause;
        }
        private bool keepMostRecentImageRecipients = true;
        internal void RetireMostRecentImageRecipients() => keepMostRecentImageRecipients = false;
        internal void RetireOldImageRecipients() => keepOldImageRecipients = false;
        internal int AttemptedPatches { get; private set; }
        internal string ExpectedUpdatedImage { get; set; } = "registry.example/app:v2";
        internal Dictionary<string, int> Writes { get; } = new(StringComparer.Ordinal);
        internal string? PrimaryAddress => (string?)objects[Core + "/installed-api-primary"]?["spec"]?["clusterIP"];
        internal void ChangePrimaryPort(int number) => objects[Core + "/installed-api-primary"]!["spec"]!["ports"]![0]!["port"] = number;
        internal string? ExtraUid => (string?)objects[Core + "/installed-api-extra"]?["metadata"]?["uid"];
        internal void AddExtraService() => objects[Core + "/installed-api-extra"] = JsonNode.Parse("""{"apiVersion":"v1","kind":"Service","metadata":{"name":"installed-api-extra","namespace":"test","uid":"extra-original","resourceVersion":"1"},"spec":{"clusterIP":"None","clusterIPs":["None"],"selector":{"app":"installed"},"ports":[{"name":"http","port":5005,"targetPort":"http"}]}}"""u8)!.AsObject();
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
        internal string[] NamedNetworkSnapshot() => objects.Where(item => item.Key.StartsWith(Core + "/", StringComparison.Ordinal) ||
            item.Key.StartsWith(Ingresses + "/", StringComparison.Ordinal)).OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => item.Key + "=" + item.Value?.ToJsonString()).ToArray();
        private JsonObject ReplicaSet(string version, JsonNode template) => new()
        {
            ["metadata"] = new JsonObject
            {
                ["name"] = "rs-" + version,
                ["namespace"] = "test",
                ["uid"] = "rs-" + version + "-uid",
                ["ownerReferences"] = new JsonArray(new JsonObject { ["apiVersion"] = "apps/v1", ["kind"] = "Deployment", ["name"] = "installed-api", ["uid"] = DeploymentUid, ["controller"] = true })
            },
            ["spec"] = new JsonObject
            {
                ["template"] = template.DeepClone(),
                ["selector"] = objects[Apps + "/installed-api"]!["spec"]!["selector"]!.DeepClone()
            }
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
                foreach (var id in new[] { "peer", "takeover" })
                {
                    var name = "installed-" + id;
                    if (!objects.TryGetValue(Apps + "/" + name, out var peer) || peer is null) continue;
                    if (path == Apps) items.Add(peer.DeepClone());
                    var peerTemplate = peer["spec"]!["template"]!;
                    if (path.EndsWith("replicasets", StringComparison.Ordinal))
                    {
                        var peerSet = ReplicaSet(id, peerTemplate);
                        peerSet["spec"]!["selector"] = peer["spec"]!["selector"]!.DeepClone();
                        var reference = peerSet["metadata"]!["ownerReferences"]![0]!;
                        reference["name"] = name;
                        reference["uid"] = (string?)peer["metadata"]!["uid"];
                        items.Add(peerSet);
                    }
                    if (path.EndsWith("/pods", StringComparison.Ordinal)) items.Add(Pod(id, peerTemplate, false));
                }
                if (previousImageTemplate is not null && path is "/apis/apps/v1/namespaces/test/replicasets" or "/api/v1/namespaces/test/pods")
                {
                    var currentTemplate = objects[Apps + "/installed-api"]!["spec"]!["template"]!;
                    if (path.EndsWith("replicasets", StringComparison.Ordinal))
                    {
                        if (olderImageTemplate is not null) items.Add(ReplicaSet("oldest", olderImageTemplate));
                        items.Add(ReplicaSet("old", previousImageTemplate));
                        items.Add(ReplicaSet("new", currentTemplate));
                    }
                    else
                    {
                        if (keepOldImageRecipients)
                        {
                            if (olderImageTemplate is not null) items.Add(Pod("oldest", olderImageTemplate, true));
                            if (keepMostRecentImageRecipients) items.Add(Pod("old", previousImageTemplate, true));
                        }
                        items.Add(Pod("new", currentTemplate, false));
                    }
                }
                await context.Response.WriteAsync(new JsonObject { ["metadata"] = new JsonObject { ["resourceVersion"] = "5" }, ["items"] = items }.ToJsonString());
                return true;
            }
            if (HttpMethods.IsGet(context.Request.Method) && objects.TryGetValue(path, out var current))
            {
                if (path == Apps + "/installed-api" && Interlocked.Exchange(ref deploymentReadPause, null) is { } pause)
                {
                    pause.Entered.TrySetResult();
                    await pause.Release.Task.WaitAsync(context.RequestAborted);
                }
                context.Response.StatusCode = current is null ? 404 : 200;
                await context.Response.WriteAsync(current?.ToJsonString() ?? """{"apiVersion":"v1","kind":"Status","status":"Failure","reason":"NotFound","code":404}""");
                return true;
            }
            if (HttpMethods.IsGet(context.Request.Method) && path is Ingresses or Core)
            {
                var items = new JsonArray(objects.Where(item => item.Key.StartsWith(path + "/", StringComparison.Ordinal) && item.Value is not null).Select(item => item.Value!.DeepClone()).ToArray());
                if (path == Core && ForeignTeam)
                    items.Add(JsonNode.Parse("""{"metadata":{"namespace":"test","name":"foreign","uid":"foreign-uid"},"spec":{"selector":{"team":"taken"}}}"""u8));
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
            if (HttpMethods.IsPatch(context.Request.Method) && path == Takeover && objects[path] is { } currentTakeover)
            {
                using var input = new StreamReader(context.Request.Body);
                var patch = JsonNode.Parse(await input.ReadToEndAsync())!.AsArray();
                Assert.Equal(new[] { "/metadata/uid", "/metadata/resourceVersion", "/spec/template/spec/containers/0/name" },
                    patch.Take(3).Select(item => (string?)item!["path"]));
                Assert.All(patch.Take(3), item => Assert.Equal("test", (string?)item!["op"]));
                Assert.Equal(new[] { "takeover-original", "47", "app" }, patch.Take(3).Select(item => (string?)item!["value"]));
                foreach (var item in patch.Skip(3))
                {
                    Assert.Equal("add", (string?)item!["op"]);
                    var field = (string)item!["path"]!;
                    if (field is "/metadata/labels" or "/metadata/annotations")
                        currentTakeover["metadata"]![field.Split('/')[2]] = item["value"]!.DeepClone();
                    else
                    {
                        Assert.StartsWith("/spec/template/metadata/labels/", field);
                        currentTakeover["spec"]!["template"]!["metadata"]!["labels"]![field.Split('/')[5].Replace("~1", "/", StringComparison.Ordinal)] = item["value"]!.DeepClone();
                    }
                }
                currentTakeover["metadata"]!["resourceVersion"] = "48";
                currentTakeover["metadata"]!["generation"] = 2;
                currentTakeover["status"]!["observedGeneration"] = 2;
                Assert.True(Writes.TryAdd(path, 1));
                await context.Response.WriteAsync(currentTakeover.ToJsonString());
                return true;
            }
            if (HttpMethods.IsPatch(context.Request.Method) && path == Apps + "/installed-api" && objects[path] is { } deployment)
            {
                using var input = new StreamReader(context.Request.Body);
                var patch = JsonNode.Parse(await input.ReadToEndAsync())!.AsArray();
                var container = deployment["spec"]!["template"]!["spec"]!["containers"]![0]!;
                var originalPorts = container["ports"]!.DeepClone();
                Assert.Equal(LabelEdit ? 7 : 6, patch.Count);
                var paths = patch.Select(op => op!["path"]!.GetValue<string>()).ToArray();
                Assert.Distinct(paths);
                Assert.DoesNotContain(paths, path => path.StartsWith("/spec/template/spec/containers/0/ports", StringComparison.Ordinal));
                Assert.All(patch.Take(3), op => Assert.Equal("test", (string?)op!["op"]));
                Assert.Equal("/metadata/uid", (string?)patch[0]!["path"]);
                Assert.Equal((string?)deployment["metadata"]!["uid"], (string?)patch[0]!["value"]);
                Assert.Equal("/metadata/resourceVersion", (string?)patch[1]!["path"]);
                Assert.Equal((string?)deployment["metadata"]!["resourceVersion"], (string?)patch[1]!["value"]);
                Assert.Equal("/spec/template/spec/containers/0/name", (string?)patch[2]!["path"]);
                if (previousImageTemplate is not null) olderImageTemplate = previousImageTemplate;
                previousImageTemplate = deployment["spec"]!["template"]!.DeepClone();
                keepOldImageRecipients = true;
                Assert.True(JsonNode.DeepEquals(container["name"], patch[2]!["value"]));
                if (!LabelEdit)
                {
                    Assert.Equal("add", (string?)patch[3]!["op"]);
                    Assert.Equal("/spec/template/spec/containers/0/image", (string?)patch[3]!["path"]);
                    Assert.Equal(ExpectedUpdatedImage, (string?)patch[3]!["value"]);
                    container["image"] = patch[3]!["value"]!.DeepClone();
                }
                foreach (var operation in patch.Skip(LabelEdit ? 3 : 4))
                {
                    var pathParts = ((string)operation!["path"]!).Split('/');
                    if (LabelEdit && pathParts[^1] == "team")
                    {
                        Assert.Contains((string?)operation["path"], new[] { "/metadata/labels/team", "/spec/template/metadata/labels/team" });
                        var labels = (pathParts[1] == "spec" ? deployment["spec"]!["template"]! : deployment)["metadata"]!["labels"]!.AsObject();
                        if ((string?)operation["op"] == "remove") Assert.True(labels.Remove("team"));
                        else
                        {
                            Assert.Equal(labels.ContainsKey("team") ? "replace" : "add", (string?)operation["op"]);
                            labels["team"] = operation["value"]!.DeepClone();
                        }
                        continue;
                    }
                    Assert.Equal("add", (string?)operation["op"]);
                    Assert.Equal(4, pathParts.Length);
                    Assert.Equal("metadata", pathParts[1]);
                    Assert.Equal("annotations", pathParts[2]);
                    var annotation = pathParts[3].Replace("~1", "/", StringComparison.Ordinal);
                    Assert.Contains(annotation, new[] { DeploymentIntents.OperationKey, DeploymentIntents.GenerationKey });
                    deployment["metadata"]!["annotations"]![annotation] = operation["value"]!.DeepClone();
                }
                Assert.True(JsonNode.DeepEquals(originalPorts, container["ports"]));
                Assert.InRange(Writes[path], 1, LabelEdit ? 4 : ExpectedImageUpdates);
                Writes[path]++;
                deployment["metadata"]!["resourceVersion"] = Writes[path].ToString(System.Globalization.CultureInfo.InvariantCulture);
                deployment["metadata"]!["generation"] = Writes[path];
                deployment["status"]!["observedGeneration"] = Writes[path];
                await context.Response.WriteAsync(deployment.ToJsonString());
                return true;
            }
            if (HttpMethods.IsPatch(context.Request.Method) && path is (Ingresses + "/installed-api-existing" or Ingresses + "/installed-api") && objects[path] is { } adoptedIngress)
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
