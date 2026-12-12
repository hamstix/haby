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

    private async Task VerifyCorrectiveRpcAsync(bool replicasOnly, bool minReadyOnly = false, bool rolloutOnly = false,
        bool documentOnly = false, bool selectionOnly = false, bool addSelection = false)
    {
        JsonNode? envelope = null;
        var scenario = await InternalScenarioAsync(combinedInitial: true, configureManifest: e =>
        {
            ConfiguredDocuments(e, secondDocument: selectionOnly || addSelection);
            if (addSelection)
                e["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!
                    ["configuration"]!["documents"]!.AsArray().RemoveAt(1);
            envelope = e.DeepClone();
        }, acceptGeneration: async (setup, environment, reference) =>
        {
            DurableChangeSetCommit? accepted = null;
            await HostFailureDiagnostics.RunAsync(async defer =>
            {
                var factory = setup.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                string connection, key;
                await using (var read = await factory.CreateDbContextAsync())
                {
                    connection = read.Database.GetConnectionString()!;
                    key = (await read.Environments.AsNoTracking().SingleAsync(x => x.Id == Guid.Parse(environment.ToString()))).EnvironmentId;
                }
                var firstHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
                defer(firstHost.DisposeAsync);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(firstHost);
                var firstChannel = GrpcChannel.ForAddress(firstHost.Urls.Single());
                defer(() => { firstChannel.Dispose(); return ValueTask.CompletedTask; });
                var firstClient = OperatorTestCredentials.Client(firstChannel);
                var change = (await firstClient.CreateChangeSetAsync(new() { EnvironmentId = key,
                    Reference = new() { ApplicationRecordId = reference.ApplicationRecordId.ToString(), RevisionNumber = reference.RevisionNumber.Value },
                    Precondition = PlanningPrecondition.ExpectedAbsence })).ChangeSet;
                var plan = await firstClient.CreatePlanAsync(new() { ChangeSetId = change.ChangeSetId });
                Assert.Equal(PlanningStatus.Planned, plan.Status);
                var committed = await firstClient.CommitDesiredStateAsync(new() { ChangeSetId = change.ChangeSetId, PlanId = plan.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, committed.Status);
                accepted = new(DeploymentChangeSetId.Parse(committed.Commit.ChangeSetId), DeploymentPlanId.Parse(committed.Commit.PlanId),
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
        else properties["image"]!["reference"] = "registry.example/app:rpc-corrected";
        var revision = await ImportUpdate(services, envelope, "rpc-correction");
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        string environmentKey;
        await using (var read = await contexts.CreateDbContextAsync())
            environmentKey = (await read.Environments.AsNoTracking().SingleAsync()).EnvironmentId;
        await HostFailureDiagnostics.RunAsync(async defer =>
        {
            void Compose(IServiceCollection collection)
            {
                if (documentOnly || selectionOnly || addSelection)
                {
                    collection.RemoveAll<IRuntimeAuthenticator>();
                    collection.AddSingleton<IRuntimeAuthenticator, RuntimeRpcIdentity>();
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
            var request = new CreateCorrectiveChangeSetRequest { EnvironmentId = environmentKey,
                Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                DeploymentId = scenario.Commit.DeploymentId.ToString(), ExpectedIncompleteDesiredGeneration = scenario.Commit.Generation.Value,
                RequestId = Guid.CreateVersion7().ToString() };
            foreach (var forbidden in new[] { new Metadata(), new Metadata { { "authorization", "Bearer " + ConfigurationDeliveryCredential.Create(Guid.CreateVersion7()) } } })
                Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(async () => await raw.CreateCorrectiveChangeSetAsync(request, forbidden))).StatusCode);
            var client = OperatorTestCredentials.Client(channel);
            var change = (await client.CreateCorrectiveChangeSetAsync(request)).ChangeSet;
            Assert.NotNull(change);
            var plan = await client.CreatePlanAsync(new() { ChangeSetId = change.ChangeSetId });
            Assert.Equal(PlanningStatus.Planned, plan.Status);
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
            foreach (var review in new[] { member, Assert.Single(checkedPlan.Plan.Correction.Members) })
            {
                Assert.Equal(documentOnly, review.DocumentDelta is not null);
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
                Assert.Equal(rolloutOnly, review.HasPreviousRolloutSeconds);
                Assert.Equal(rolloutOnly, review.HasTargetRolloutSeconds);
                if (rolloutOnly)
                {
                    Assert.Equal(600, review.PreviousRolloutSeconds);
                    Assert.Equal(599, review.TargetRolloutSeconds);
                    Assert.Equal(review.PreviousImage, review.TargetImage);
                }
            }
            var commit = await client.CommitDesiredStateAsync(new() { ChangeSetId = change.ChangeSetId, PlanId = plan.Plan.PlanId });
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
                var committed = new DurableChangeSetCommit(DeploymentChangeSetId.Parse(commit.Commit.ChangeSetId),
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
                Assert.Equal(expected, json.RootElement.GetProperty("Mode"u8).GetString());
            }
            DeliverRuntimeConfigurationRequest? removedDocument = null, addedDocument = null;
            if (documentOnly || selectionOnly || addSelection)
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
                await AssertDelivery(previousDocument, "frozen");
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
            if (documentOnly || selectionOnly || addSelection)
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
            Assert.Equal(originalResource, DurableOperationGraphCodec.Decode(source.GraphJson).Correction!.Document.ResourceProof);
            Assert.Equal(commit.Commit.TechnicalActorId, source.ActorId);
            if (replicasOnly || minReadyOnly || rolloutOnly || documentOnly || selectionOnly || addSelection)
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
                    var saved = Assert.Single(DurableOperationGraphCodec.Decode(source.GraphJson).Correction!.Document.Members).Image.Selection;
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
                if (documentOnly)
                {
                    Assert.Equal(member.ConfirmedImage, receipt.Projection.Image);
                    var saved = Assert.Single(DurableOperationGraphCodec.Decode(source.GraphJson).Correction!.Document.Members).Image.Document;
                    Assert.NotNull(saved);
                    Assert.Equal(member.DocumentDelta.TargetFingerprint, saved.TargetFingerprint);
                }
            }
        }, () => HostFailurePhase.Catalog, () => null);
    }
}
