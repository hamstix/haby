using Google.Protobuf;
using System.Text.Json.Nodes;
using Grpc.Core;
using Haby.Configuration.Contracts;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public Task Authenticated_corrective_RPC_plans_commits_submits_and_Applies_failed_initial_generation() =>
        VerifyCorrectiveRpcAsync(replicasOnly: false);

    [Fact]
    public Task Authenticated_corrective_RPC_reviews_and_Applies_replica_only_change_to_the_same_UID() =>
        VerifyCorrectiveRpcAsync(replicasOnly: true);

    [Fact]
    public Task Authenticated_corrective_RPC_reviews_and_Applies_min_ready_seconds_only_change_to_the_same_UID() =>
        VerifyCorrectiveRpcAsync(replicasOnly: false, minReadyOnly: true);

    [Fact]
    public Task Authenticated_corrective_RPC_reviews_and_Applies_rollout_seconds_only_change_to_the_same_UID() =>
        VerifyCorrectiveRpcAsync(replicasOnly: false, rolloutOnly: true);

    [Fact]
    public Task Authenticated_corrective_RPC_delivers_selected_document_literal_and_retires_the_old_permission() =>
        VerifyCorrectiveRpcAsync(replicasOnly: false, documentOnly: true);

    [Fact]
    public Task Authenticated_corrective_RPC_removes_one_selected_document_and_retires_its_old_permission() =>
        VerifyCorrectiveRpcAsync(replicasOnly: false, selectionOnly: true);

    [Fact]
    public Task Authenticated_corrective_RPC_adds_one_selected_document_and_retires_the_prior_permission() =>
        VerifyCorrectiveRpcAsync(replicasOnly: false, addSelection: true);

    [Fact]
    public Task Authenticated_corrective_RPC_plans_exact_component_Profile_scalar_revision_change() =>
        VerifyCorrectiveRpcAsync(replicasOnly: false, profileOnly: true);

    [Fact]
    public Task Authenticated_corrective_Profile_plan_is_stale_after_competing_component_assignment_CAS() =>
        VerifyCorrectiveRpcAsync(replicasOnly: false, profileOnly: true, profileStale: true);

    private async Task VerifyCorrectiveRpcAsync(bool replicasOnly, bool minReadyOnly = false, bool rolloutOnly = false,
        bool documentOnly = false, bool selectionOnly = false, bool addSelection = false, bool profileOnly = false, bool profileStale = false)
    {
        JsonNode? envelope = null;
        ManifestRevisionRef? originalManifest = null;
        string? profileToken = null;
        await using var kubernetes = new WorkloadPlanAbsenceFixture();
        await kubernetes.StartAsync();

        async Task<ProfileAssignmentState> SelectProfile(ManifestOperator.ManifestOperatorClient client, string environment,
            int version, string? expectedToken)
        {
            const string profileId = "corrective-profile";
            var profile = JsonNode.Parse("""
                {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfile",
                 "metadata":{"id":"corrective-profile","revision":1},
                 "spec":{"staticContributions":{"value":{"documentRef":"settings","path":"/ProfileValue","value":"original"}}}}
                """u8)!;
            profile["metadata"]!["revision"] = version;
            if (version == 2) profile["spec"]!["staticContributions"]!["value"]!["value"] = "corrected";
            Assert.Equal(ProfileStatus.Created, (await client.ImportProfileAsync(new()
            {
                Payload = ByteString.CopyFromUtf8(profile.ToJsonString())
            })).Status);
            var app = envelope!["manifest"]!["metadata"]!["id"]!.GetValue<string>();
            var assignment = new JsonObject
            {
                ["apiVersion"] = "haby.dev/v1alpha1", ["kind"] = "ConfigurationProfileAssignment",
                ["spec"] = new JsonObject
                {
                    ["target"] = new JsonObject { ["kind"] = "component", ["applicationId"] = app, ["componentRef"] = "api" },
                    ["decisions"] = new JsonArray(new JsonObject
                    {
                        ["kind"] = "use", ["profileRef"] = new JsonObject { ["profileId"] = profileId, ["revision"] = version }
                    })
                }
            };
            var apply = new ApplyProfileAssignmentRequest { Environment = environment,
                ApplicationVersion = envelope["applicationVersion"]!.GetValue<string>(), Payload = ByteString.CopyFromUtf8(assignment.ToJsonString()) };
            if (expectedToken is null) apply.ExpectedAbsence = true;
            else apply.ExpectedConcurrencyToken = expectedToken;
            var reply = await client.ApplyProfileAssignmentAsync(apply);
            Assert.Equal(expectedToken is null ? ProfileAssignmentStatus.Created : ProfileAssignmentStatus.Updated, reply.Status);
            var decision = Assert.Single(reply.Assignment.Decisions);
            Assert.Equal(profileId, decision.ProfileId);
            Assert.Equal(version, decision.UseRevision);
            Assert.NotEqual(expectedToken, reply.Assignment.ConcurrencyToken);
            return reply.Assignment;
        }

        var scenario = await InternalScenarioAsync(combinedInitial: true,
            suppliedConfiguration: kubernetes.ConfigureAsync,
            actualKubernetesProbe: kubernetes.CheckFixtureBindingAsync, configureManifest: e =>
        {
            ConfiguredDocuments(e, secondDocument: selectionOnly || addSelection);
            if (addSelection)
                e["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!
                    ["configuration"]!["documents"]!.AsArray().RemoveAt(1);
            envelope = e.DeepClone();
        }, acceptGeneration: async (setup, environment, reference) =>
        {
            DurablePlanCommit? accepted = null;
            await HostFailureDiagnostics.RunAsync(async defer =>
            {
                var factory = setup.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                string connection, key;
                await using (var read = await factory.CreateDbContextAsync())
                {
                    connection = read.Database.GetConnectionString()!;
                    key = (await read.Environments.AsNoTracking().SingleAsync(x => x.Id == Guid.Parse(environment.ToString()))).EnvironmentId;
                    var application = Guid.Parse(reference.ApplicationRecordId.ToString());
                    var name = await read.Applications.AsNoTracking().Where(x => x.Id == application).Select(x => x.ApplicationId).SingleAsync();
                    kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{name}-api-main");
                    kubernetes.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/{name}-api-main-runtime");
                }
                var firstHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
                defer(firstHost.DisposeAsync);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(firstHost);
                var firstChannel = GrpcChannel.ForAddress(firstHost.Urls.Single());
                defer(() => { firstChannel.Dispose(); return ValueTask.CompletedTask; });
                var firstClient = OperatorTestCredentials.Client(firstChannel);
                if (profileOnly)
                {
                    originalManifest = reference;
                    profileToken = (await SelectProfile(firstClient, key, 1, null)).ConcurrencyToken;
                }
                var plan = await firstClient.CreatePlanAsync(new() { EnvironmentId = key,
                    Reference = new() { ApplicationRecordId = reference.ApplicationRecordId.ToString(), RevisionNumber = reference.RevisionNumber.Value },
                    Precondition = PlanningPrecondition.ExpectedAbsence });
                Assert.Equal(PlanningStatus.Planned, plan.Status);
                var committed = await firstClient.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, committed.Status);
                accepted = new(DeploymentPlanId.Parse(committed.Commit.PlanId),
                    ApplicationDeploymentId.Parse(committed.Commit.DeploymentId), DeploymentGeneration.Create(committed.Commit.Generation),
                    DateTimeOffset.Parse(committed.Commit.CommittedAtUtc), committed.Commit.TechnicalActorId);
            }, () => HostFailurePhase.Catalog, () => null);
            return accepted!;
        });
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        var resources = await services.GetRequiredService<DurableGenerationRunner>().RunAsync(scenario.Commit.DeploymentId, scenario.Commit.Generation, default);
        Assert.NotNull(resources.Progress!.ResourcesReady); Assert.Null(resources.Progress.AppliedGeneration);
        var deployment = new ConfiguredSubmissionFixture { Pending = true, ProgressDeadlineExceeded = true };
        var identity = new IdentityFixture(); var update = new UpdateSubmissionFixture();
        var initial = await PrepareRollout(services, scenario, deployment, identity);
        await SubmitRollout(initial, scenario, deployment);
        var failed = await initial.ObserveRolloutAsync(scenario.Commit, "rpc-failed-initial", OneRound, default);
        Assert.False(failed.Ready); Assert.Equal("progress-deadline", Assert.Single(failed.Members).Observation.Code);
        var properties = envelope!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
        if (replicasOnly) properties["overrides"] = new JsonObject { ["replicas"] = 2 };
        else if (minReadyOnly) properties["overrides"] = new JsonObject { ["minReadySeconds"] = 1 };
        else if (rolloutOnly) properties["overrides"] = new JsonObject { ["rolloutSeconds"] = 599 };
        else if (selectionOnly) properties["configuration"]!["documents"]!.AsArray().RemoveAt(1);
        else if (addSelection) properties["configuration"]!["documents"]!.AsArray().Add("z-last");
        else if (documentOnly) envelope["manifest"]!["spec"]!["components"]!["api"]!["documents"]!["settings"]!["template"]!["Mode"] = "corrected";
        else if (!profileOnly) properties["image"]!["reference"] = "registry.example/app:rpc-corrected";
        var revision = profileOnly ? originalManifest! : await ImportUpdate(services, envelope, "rpc-correction");
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        string environmentKey;
        await using (var read = await contexts.CreateDbContextAsync())
            environmentKey = (await read.Environments.AsNoTracking().SingleAsync()).EnvironmentId;
        await HostFailureDiagnostics.RunAsync(async defer =>
        {
            void Compose(IServiceCollection collection)
            {
                if (documentOnly || selectionOnly || addSelection || profileOnly)
                {
                    collection.RemoveAll<IRuntimeAuthenticator>();
                    collection.AddSingleton<IRuntimeAuthenticator, RuntimeRpcIdentity>();
                }
                if (profileOnly)
                {
                    collection.RemoveAll<IInternalActionHandler>();
                    collection.AddSingleton<IInternalActionHandler>(deployment);
                    collection.AddSingleton<IInternalActionHandler>(identity);
                    collection.AddSingleton<IInternalActionHandler>(update);
                    collection.AddSingleton<IInternalActionHandler>(p => new InternalDeploymentAction(p.GetRequiredService<ISecretStore>(), adoption: true));
                }

                collection.AddSingleton<InternalDurableActions>(p => new(
                    p.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), [deployment, identity, update],
                    p.GetServices<IProviderConfigurationCodec>(), p.GetServices<IExternalOperationOutputContract>(), p.GetRequiredService<DurableActionAdmission>(),
                    p.GetRequiredService<DurableOperationSerialization>(), p.GetRequiredService<TimeProvider>(),
                    configurationPreparation: p.GetRequiredService<InternalWorkloadConfiguration>()));
            }
            var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
            defer(host.DisposeAsync);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            var channel = GrpcChannel.ForAddress(host.Urls.Single());
            defer(() => { channel.Dispose(); return ValueTask.CompletedTask; });
            var raw = new ManifestOperator.ManifestOperatorClient(channel);
            var request = new CreatePlanRequest { EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                Supersede = true };
            foreach (var forbidden in new[] { new Metadata(), new Metadata { { "authorization", "Bearer " + ConfigurationDeliveryCredential.Create(Guid.CreateVersion7()) } } })
                Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(async () => await raw.CreatePlanAsync(request, forbidden))).StatusCode);
            var client = OperatorTestCredentials.Client(channel);
            var conflicting = request.Clone();
            conflicting.Precondition = PlanningPrecondition.ExpectedGeneration;
            conflicting.ExpectedGeneration = scenario.Commit.Generation.Value;
            Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(conflicting)).Status);
            var legacyId = System.Text.Encoding.UTF8.GetBytes(scenario.Commit.DeploymentId.ToString());
            Assert.Equal(36, legacyId.Length);
            var mixed = CreatePlanRequest.Parser.ParseFrom([.. request.ToByteArray(), 0x32, 0x24, .. legacyId]);
            Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(mixed)).Status);
            conflicting.Supersede = false;
            var legacy = CreatePlanRequest.Parser.ParseFrom([.. conflicting.ToByteArray(), 0x32, 0x24, .. legacyId]);
            Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(legacy)).Status);
            (DurablePlanningInputs Before, DurablePlanningInputs After)? compared = null;
            string? targetProfileToken = null;
            if (profileOnly)
            {
                Assert.False(string.IsNullOrEmpty(profileToken));
                targetProfileToken = (await SelectProfile(client, environmentKey, 2, profileToken)).ConcurrencyToken;
                var ordinary = request.Clone();
                ordinary.Supersede = false;
                ordinary.ExpectedGeneration = scenario.Commit.Generation.Value;
                ordinary.Precondition = PlanningPrecondition.ExpectedGeneration;
                Assert.Equal(PlanningStatus.PlanInputUnavailable, (await client.CreatePlanAsync(ordinary)).Status);
                deployment.ObserveCorrectionCapture = (before, after) => compared = (before, after);
            }

            var plan = await client.CreatePlanAsync(request);
            if (profileOnly)
            {
                Assert.True(compared.HasValue, $"Corrective Plan returned {plan.Status} before exact adapter comparison.");
                var capture = compared.Value;
                Assert.Equal(revision, capture.Before.Revision);
                Assert.Equal(revision, capture.After.Revision);
                Assert.Equal(1, Assert.Single(capture.Before.Configuration!.Profiles).Reference.Revision);
                Assert.Equal(2, Assert.Single(capture.After.Configuration!.Profiles).Reference.Revision);
                await using var profileProof = await contexts.CreateDbContextAsync();
                var owner = Assert.Single(await profileProof.ApplicationDeployments.AsNoTracking().ToArrayAsync());
                Assert.Equal(scenario.Commit.Generation.Value, owner.DesiredGeneration);
                Assert.Null(owner.AppliedGeneration);
                Assert.Equal(1, deployment.Writes);
                Assert.Equal(0, update.Writes);
            }
            Assert.Equal(PlanningStatus.Planned, plan.Status);
            Assert.NotNull(plan.Plan.Correction);
            var member = Assert.Single(plan.Plan.Correction.Members);
            Assert.Equal(replicasOnly, member.HasPreviousReplicas && member.HasTargetReplicas);
            if (replicasOnly)
            {
                Assert.Equal(1, member.PreviousReplicas);
                Assert.Equal(2, member.TargetReplicas);
                Assert.Equal(member.PreviousImage, member.TargetImage);
            }
            Assert.Equal(minReadyOnly, member.HasPreviousMinReadySeconds);
            Assert.Equal(minReadyOnly, member.HasTargetMinReadySeconds);
            if (minReadyOnly)
            {
                Assert.Equal(0, member.PreviousMinReadySeconds);
                Assert.Equal(1, member.TargetMinReadySeconds);
                Assert.Equal(member.PreviousImage, member.TargetImage);
            }
            var checkedPlan = await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId });
            Assert.Equal(PlanningStatus.Current, checkedPlan.Status);
            Assert.Equal(plan.Plan.Correction, checkedPlan.Plan.Correction);
            foreach (var review in new[] { member, Assert.Single(checkedPlan.Plan.Correction.Members) })
            {
                Assert.Equal(documentOnly || profileOnly, review.DocumentDelta is not null);
                Assert.Equal(selectionOnly, review.SelectionRemoval is not null);
                if (selectionOnly)
                {
                    Assert.Equal(review.PreviousImage, review.TargetImage);
                    Assert.NotNull(review.SelectionRemoval);
                    Assert.Equal("z-last", review.SelectionRemoval.RemovedDocumentId);
                    Assert.Equal(new[] { "settings", "z-last" }, review.SelectionRemoval.Before);
                    Assert.Equal(new[] { "settings" }, review.SelectionRemoval.After);
                    Assert.Equal(new[] { "settings" }, review.Documents);
                }
                Assert.Equal(addSelection, review.SelectionAddition is not null);
                if (addSelection)
                {
                    Assert.Equal(review.PreviousImage, review.TargetImage);
                    Assert.NotNull(review.SelectionAddition);
                    Assert.Equal("z-last", review.SelectionAddition.AddedDocumentId);
                    Assert.Equal(new[] { "settings" }, review.SelectionAddition.Before);
                    Assert.Equal(new[] { "settings", "z-last" }, review.SelectionAddition.After);
                    Assert.Equal(new[] { "settings", "z-last" }, review.Documents);
                }
                if (documentOnly)
                {
                    Assert.Equal(review.PreviousImage, review.TargetImage);
                    Assert.NotNull(review.DocumentDelta);
                    Assert.Equal("settings", review.DocumentDelta.DocumentId);
                    Assert.Equal(ResourcesReadyCheckpointCodec.Hash("Mode"), review.DocumentDelta.PropertyFingerprint);
                    Assert.Equal(ResourcesReadyCheckpointCodec.Hash("""{"Mode":"frozen"}"""), review.DocumentDelta.PreviousFingerprint);
                    Assert.Equal(ResourcesReadyCheckpointCodec.Hash("""{"Mode":"corrected"}"""), review.DocumentDelta.TargetFingerprint);
                }
                if (profileOnly)
                {
                    Assert.NotNull(review.DocumentDelta);
                    Assert.NotNull(review.DocumentDelta.Profile);
                    Assert.Equal(review.PreviousImage, review.TargetImage);
                    Assert.Equal("settings", review.DocumentDelta.DocumentId);
                    Assert.Equal(ResourcesReadyCheckpointCodec.Hash("ProfileValue"), review.DocumentDelta.PropertyFingerprint);
                    Assert.Equal(ResourcesReadyCheckpointCodec.Hash("""{"Mode":"frozen","ProfileValue":"original"}"""), review.DocumentDelta.PreviousFingerprint);
                    Assert.Equal(ResourcesReadyCheckpointCodec.Hash("""{"Mode":"frozen","ProfileValue":"corrected"}"""), review.DocumentDelta.TargetFingerprint);
                    Assert.Equal("corrective-profile", review.DocumentDelta.Profile.ProfileId);
                    Assert.Equal(1, review.DocumentDelta.Profile.PreviousRevision);
                    Assert.Equal(2, review.DocumentDelta.Profile.TargetRevision);
                }

                Assert.Equal(rolloutOnly, review.HasPreviousRolloutSeconds);
                Assert.Equal(rolloutOnly, review.HasTargetRolloutSeconds);
                if (rolloutOnly)
                {
                    Assert.Equal(600, review.PreviousRolloutSeconds);
                    Assert.Equal(599, review.TargetRolloutSeconds);
                    Assert.Equal(review.PreviousImage, review.TargetImage);
                }
            }
            if (profileStale)
            {
                Assert.False(string.IsNullOrEmpty(targetProfileToken));
                await SelectProfile(client, environmentKey, 3, targetProfileToken);
                Assert.Equal(PlanningStatus.PlanStale, (await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId })).Status);
                var refused = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
                Assert.Equal(CommitStatus.PlanStale, refused.Status);
                Assert.Equal(CommitPlanStaleReason.FrozenInputsChanged, refused.StaleReason);
                await using var catalog = await contexts.CreateDbContextAsync();
                Assert.Single(await catalog.DeploymentGenerations.AsNoTracking().ToArrayAsync());
                Assert.False(await catalog.DeploymentPlanCommits.AnyAsync(x => x.PlanId == Guid.Parse(plan.Plan.PlanId)));
                var owner = await catalog.ApplicationDeployments.AsNoTracking().SingleAsync();
                Assert.Equal(scenario.Commit.Generation.Value, owner.DesiredGeneration);
                Assert.Null(owner.AppliedGeneration);
                Assert.Equal(1, deployment.Writes);
                Assert.Equal(0, update.Writes);
                return;
            }

            var commit = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, commit.Status);
            var accepted = new GenerationRequest { DeploymentId = commit.Commit.DeploymentId, Generation = commit.Commit.Generation };
            Assert.Equal(scenario.Commit.Generation.Value + 1, accepted.Generation);
            await host.DisposeAsync();
            var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
            defer(restarted.DisposeAsync);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
            var resumedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
            defer(() => { resumedChannel.Dispose(); return ValueTask.CompletedTask; });
            var resumed = OperatorTestCredentials.Client(resumedChannel);
            var execution = await resumed.ExecuteGenerationAsync(accepted);
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, execution.Status);
            Assert.True(Guid.TryParse(execution.ExecutionId, out _));
            var runtime = new ConfigurationDelivery.ConfigurationDeliveryClient(resumedChannel);
            var headers = new Metadata { { "authorization", "Bearer runtime-test" } };
            DeliverRuntimeConfigurationRequest? unpublished = null;
            if (addSelection)
            {
                var committed = new DurablePlanCommit(
                    DeploymentPlanId.Parse(commit.Commit.PlanId), ApplicationDeploymentId.Parse(accepted.DeploymentId),
                    DeploymentGeneration.Create(accepted.Generation), DateTimeOffset.Parse(commit.Commit.CommittedAtUtc),
                    commit.Commit.TechnicalActorId);
                using var scope = new DeploymentExecutionScope(committed.DeploymentId, committed.Generation, Guid.Parse(execution.ExecutionId));
                var prepared = await restarted.Services.GetRequiredService<InternalWorkloadConfiguration>()
                    .PrepareAsync(committed, commit.Commit.TechnicalActorId, default);
                var revisionId = Assert.Single(prepared.Prepared, x => x.Document.Value == "z-last").Revision;
                await using var catalog = await contexts.CreateDbContextAsync();
                var binding = Assert.Single(await catalog.RuntimeIdentityBindings.AsNoTracking().ToArrayAsync());
                unpublished = new() { BindingId = binding.Id.ToString(), RevisionId = revisionId.ToString() };
                var denied = await Assert.ThrowsAsync<RpcException>(async () => await runtime.DeliverRuntimeAsync(unpublished, headers));
                Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
            }
            var submitted = await resumed.SubmitGenerationAsync(accepted);
            Assert.True(submitted.Outcome == "submitted",
                $"Corrective Submit returned {submitted.Outcome}, stage {submitted.Stage}, reason {submitted.Reason}.");
            if (replicasOnly)
            {
                var oldCount = await resumed.WaitGenerationAsync(new() { DeploymentId = accepted.DeploymentId, Generation = accepted.Generation,
                    RequestId = "rpc-corrected-old-replica-count", Settings = new() { MaximumRounds = 1 } });
                Assert.False(oldCount.CurrentReady);
                Assert.False(oldCount.CurrentApplied);
                update.ObservedReplicas = 2;
            }
            if (minReadyOnly)
            {
                update.ObservedAvailableReplicas = 0;
                var unavailable = await resumed.WaitGenerationAsync(new() { DeploymentId = accepted.DeploymentId,
                    Generation = accepted.Generation, RequestId = "rpc-corrected-unavailable", Settings = new() { MaximumRounds = 1 } });
                Assert.False(unavailable.CurrentReady);
                Assert.False(unavailable.CurrentApplied);
                update.ObservedAvailableReplicas = 1;
            }
            DeliverRuntimeConfigurationRequest? previousDocument = null, targetDocument = null;
            async Task AssertDelivery(DeliverRuntimeConfigurationRequest request, string expected)
            {
                var reply = await runtime.DeliverRuntimeAsync(request, headers);
                Assert.Equal(request.RevisionId, reply.RevisionId);
                using var json = System.Text.Json.JsonDocument.Parse(reply.Json.Memory);
                Assert.Equal(expected, json.RootElement.GetProperty(profileOnly ? "ProfileValue"u8 : "Mode"u8).GetString());
            }
            DeliverRuntimeConfigurationRequest? removedDocument = null, addedDocument = null;
            if (documentOnly || selectionOnly || addSelection || profileOnly)
            {
                await using var catalog = await contexts.CreateDbContextAsync();
                var permissions = await catalog.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync();
                Assert.Equal(selectionOnly || addSelection ? 3 : 2, permissions.Length);
                DeliverRuntimeConfigurationRequest Request(long generation, string document = "settings")
                {
                    var item = Assert.Single(permissions, x =>
                    {
                        var origin = RuntimePublicationCodec.Origin(x.OriginPayload);
                        return origin.Generation == generation && origin.Document == document;
                    });
                    Assert.Equal("Published", item.Status);
                    return new() { BindingId = item.BindingId.ToString(), RevisionId = item.RevisionId.ToString() };
                }
                if (addSelection)
                {
                    Assert.DoesNotContain(permissions, x =>
                    {
                        var origin = RuntimePublicationCodec.Origin(x.OriginPayload);
                        return origin.Generation == scenario.Commit.Generation.Value && origin.Document == "z-last";
                    });
                    addedDocument = Request(accepted.Generation, "z-last");
                    Assert.Equal(unpublished!.BindingId, addedDocument.BindingId);
                    Assert.Equal(unpublished.RevisionId, addedDocument.RevisionId);
                }
                previousDocument = Request(scenario.Commit.Generation.Value);
                targetDocument = Request(accepted.Generation);
                Assert.Equal(previousDocument.BindingId, targetDocument.BindingId);
                Assert.NotEqual(previousDocument.RevisionId, targetDocument.RevisionId);
                update.OldRecipients = true;
                var coexist = await resumed.WaitGenerationAsync(new() { DeploymentId = accepted.DeploymentId, Generation = accepted.Generation,
                    RequestId = "rpc-document-old-recipient", Settings = new() { MaximumRounds = 1 } });
                Assert.True(coexist.CurrentReady); Assert.False(coexist.CurrentApplied);
                Assert.Equal("old-recipients-present", coexist.CompletionReason);
                await AssertDelivery(previousDocument, profileOnly ? "original" : "frozen");
                await AssertDelivery(targetDocument, selectionOnly || addSelection ? "frozen" : "corrected");
                if (addSelection)
                {
                    var added = await runtime.DeliverRuntimeAsync(addedDocument, headers);
                    Assert.Equal(addedDocument!.RevisionId, added.RevisionId);
                    using var json = System.Text.Json.JsonDocument.Parse(added.Json.Memory);
                    Assert.Empty(json.RootElement.EnumerateObject());
                }
                if (selectionOnly)
                {
                    removedDocument = Request(scenario.Commit.Generation.Value, "z-last");
                    Assert.Equal(targetDocument.BindingId, removedDocument.BindingId);
                    var old = await runtime.DeliverRuntimeAsync(removedDocument, headers);
                    Assert.Equal(removedDocument.RevisionId, old.RevisionId);
                    using var json = System.Text.Json.JsonDocument.Parse(old.Json.Memory);
                    Assert.Equal(System.Text.Json.JsonValueKind.Object, json.RootElement.ValueKind);
                    Assert.Empty(json.RootElement.EnumerateObject());
                }
                update.OldRecipients = false;
            }
            var ready = await resumed.WaitGenerationAsync(new() { DeploymentId = accepted.DeploymentId, Generation = accepted.Generation,
                RequestId = "rpc-corrected-wait", Settings = new() { MaximumRounds = 1 } });
            Assert.Equal("observed", ready.Outcome); Assert.True(ready.CurrentReady); Assert.True(ready.CurrentApplied); Assert.True(ready.RetirementCompleted);
            if (documentOnly || selectionOnly || addSelection || profileOnly)
            {
                await AssertDelivery(targetDocument!, selectionOnly || addSelection ? "frozen" : "corrected");
                if (addSelection)
                {
                    var added = await runtime.DeliverRuntimeAsync(addedDocument, headers);
                    Assert.Equal(addedDocument!.RevisionId, added.RevisionId);
                    using var json = System.Text.Json.JsonDocument.Parse(added.Json.Memory);
                    Assert.Empty(json.RootElement.EnumerateObject());
                    var foreign = new Metadata { { "authorization", "Bearer foreign-runtime-test" } };
                    var refused = await Assert.ThrowsAsync<RpcException>(async () => await runtime.DeliverRuntimeAsync(addedDocument, foreign));
                    Assert.Equal(StatusCode.Unauthenticated, refused.StatusCode);
                }
                var retired = await Assert.ThrowsAsync<RpcException>(async () => await runtime.DeliverRuntimeAsync(previousDocument, headers));
                Assert.Equal(StatusCode.PermissionDenied, retired.StatusCode);
                if (selectionOnly)
                {
                    var removed = await Assert.ThrowsAsync<RpcException>(async () => await runtime.DeliverRuntimeAsync(removedDocument, headers));
                    Assert.Equal(StatusCode.PermissionDenied, removed.StatusCode);
                }
            }
            Assert.Equal(1, update.Writes); Assert.Equal(1, deployment.Writes);
            await using var verify = await contexts.CreateDbContextAsync();
            Assert.Equal(accepted.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.Single(await verify.ResourceManagement.AsNoTracking().ToArrayAsync());
            Assert.False(await verify.GenerationStageCheckpoints.AnyAsync(x => x.Generation == scenario.Commit.Generation.Value && x.Stage == InitialRetirementCompletion.Stage));
            var originalResource = ResourcesReadyCheckpointCodec.Encode(resources.Progress.ResourcesReady!);
            var source = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.Generation == accepted.Generation);
            var unified = DurableOperationGraphCodec.Decode(source.GraphJson);

            var transition = Assert.IsType<WorkloadUpdateInventory>(unified.WorkloadUpdate).Document;
            var originalCheckpoint = Assert.IsType<WorkloadIncompleteSupersession>(transition.SupersededIncomplete);
            Assert.Equal(resources.Progress.ResourcesReady!.Id, originalCheckpoint.Checkpoint);
            Assert.Equal(ResourcesReadyCheckpointCodec.Hash(originalResource), originalCheckpoint.CheckpointHash);
            Assert.Equal(unified.WorkloadUpdate!.Fingerprint, plan.Plan.Correction.InventoryFingerprint);
            Assert.Equal(originalCheckpoint.Checkpoint.ToString(), plan.Plan.Correction.ResourcesReadyCheckpointId);
            Assert.Equal(commit.Commit.TechnicalActorId, source.ActorId);
            if (replicasOnly || minReadyOnly || rolloutOnly || documentOnly || selectionOnly || addSelection || profileOnly)
            {
                var operations = await verify.OperationOutputs.AsNoTracking().Where(x => x.Generation == accepted.Generation &&
                    x.Contract == "haby.kubernetes.deployment-receipt/v4").ToArrayAsync();
                var receipt = DeploymentIntents.DecodeReceipt(Assert.Single(operations).Payload);
                Assert.Equal(member.ConfirmedObjectIdentity, receipt.Uid);
                Assert.Equal(replicasOnly ? 2 : 1, receipt.Projection.Replicas);
                if (minReadyOnly) Assert.Equal(1, receipt.Projection.MinReadySeconds);
                if (rolloutOnly) Assert.Equal(599, receipt.Projection.ProgressDeadlineSeconds);
                if (selectionOnly)
                {
                    Assert.Equal(member.ConfirmedImage, receipt.Projection.Image);
                    var bootstrap = RuntimeBootstrapCodec.Decode(receipt.Projection.Runtime!.Bootstrap);
                    Assert.Equal(targetDocument!.BindingId, bootstrap.BindingId);
                    var prepared = Assert.Single(bootstrap.Documents);
                    Assert.Equal("settings", prepared.Key);
                    Assert.Equal(targetDocument.RevisionId, prepared.Value);
                    var saved = Assert.Single(transition.Members).ConfirmedExisting!.DesiredDelta!.Selection;
                    Assert.NotNull(saved);
                    Assert.Equal(member.SelectionRemoval.RemovedDocumentId, saved.Removed);
                    Assert.Equal(member.SelectionRemoval.Before, saved.Before);
                    Assert.Equal(member.SelectionRemoval.After, saved.After);
                }
                if (addSelection)
                {
                    Assert.Equal(member.ConfirmedImage, receipt.Projection.Image);
                    var original = Assert.Single(await verify.OperationOutputs.AsNoTracking().Where(x =>
                        x.Generation == scenario.Commit.Generation.Value && x.Contract == "haby.kubernetes.deployment-receipt/v4").ToArrayAsync());
                    var old = RuntimeBootstrapCodec.Decode(DeploymentIntents.DecodeReceipt(original.Payload).Projection.Runtime!.Bootstrap);
                    var next = RuntimeBootstrapCodec.Decode(receipt.Projection.Runtime!.Bootstrap);
                    Assert.Equal(previousDocument!.BindingId, old.BindingId);
                    Assert.Equal(targetDocument!.BindingId, next.BindingId);
                    Assert.Equal(new[] { "settings" }, old.Documents.Keys);
                    Assert.Equal(previousDocument.RevisionId, old.Documents["settings"]);
                    Assert.Equal(new[] { "settings", "z-last" }, next.Documents.Keys);
                    Assert.Equal(targetDocument.RevisionId, next.Documents["settings"]);
                    Assert.Equal(addedDocument!.RevisionId, next.Documents["z-last"]);
                }
                if (documentOnly || profileOnly)
                {
                    Assert.Equal(member.ConfirmedImage, receipt.Projection.Image);
                    var saved = Assert.Single(transition.Members).ConfirmedExisting!.DesiredDelta!.Document;
                    Assert.NotNull(saved);
                    Assert.Equal(member.DocumentDelta.TargetFingerprint, saved.TargetFingerprint);
                    if (profileOnly)
                    {
                        Assert.NotNull(saved.Profile);
                        Assert.Equal((member.DocumentDelta.Profile.ProfileId, 1, 2),
                            (saved.Profile.ProfileId, saved.Profile.PreviousRevision, saved.Profile.TargetRevision));
                    }
                }
            }
        }, () => HostFailurePhase.Catalog, () => null);
        kubernetes.AssertReads(1);
    }
}
