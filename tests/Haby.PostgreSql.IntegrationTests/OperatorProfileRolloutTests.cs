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
using Haby.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task Public_same_revision_Profile_rollout_preserves_the_unaffected_Workload()
    {
        await using var kubernetes = new WorkloadPlanAbsenceFixture();
        await kubernetes.StartAsync();
        var create = new ConfiguredSubmissionFixture { DistinctOwnedUids = true };
        var identity = new IdentityFixture();
        var update = new UpdateSubmissionFixture();
        var retirementProbe = new SupersededGenerationReads { MeasureRows = true };
        string? application = null;
        string? workerAssignment = null;
        JsonNode? installedManifest = null;
        var scenario = await InternalScenarioAsync(combinedInitial: true, twoComponents: true,
            suppliedConfiguration: kubernetes.ConfigureAsync, actualKubernetesProbe: kubernetes.CheckFixtureBindingAsync,
            configureManifest: envelope =>
            {
                application = envelope["manifest"]!["metadata"]!["id"]!.GetValue<string>();
                ConfiguredDocuments(envelope);
                var components = envelope["manifest"]!["spec"]!["components"]!;
                components["worker"]!["documents"] = components["api"]!["documents"]!.DeepClone();
                components["worker"]!["workloads"]!["main"]!["properties"]!["configuration"] =
                    components["api"]!["workloads"]!["main"]!["properties"]!["configuration"]!.DeepClone();
                installedManifest = envelope.DeepClone();
                foreach (var component in new[] { "api", "worker" })
                {
                    kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{application}-{component}-main");
                    kubernetes.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/{application}-{component}-main-runtime");
                }
            },
            acceptGeneration: async (services, environment, revision) =>
            {
                var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                await using var read = await factory.CreateDbContextAsync();
                var key = (await read.Environments.AsNoTracking().SingleAsync(row => row.Id == Guid.Parse(environment.ToString()))).EnvironmentId;
                await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + read.Database.GetConnectionString(),
                    "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var secrets = services.GetRequiredService<SecretAdministration>();
                using var firstSecret = new SecretMaterial("fixture-before"u8.ToArray());
                using var secondSecret = new SecretMaterial("fixture-after"u8.ToArray());
                Assert.Equal(SecretOutcome.Created, (await secrets.CreateAsync(key, "profile-secret-before", Guid.NewGuid(),
                    firstSecret, "tester", default, SecretPurpose.Configuration)).Outcome);
                Assert.Equal(SecretOutcome.Created, (await secrets.CreateAsync(key, "profile-secret-after", Guid.NewGuid(),
                    secondSecret, "tester", default, SecretPurpose.Configuration)).Outcome);
                await ImportProfileAsync(client, "logging", 1, "normal", "/Logging", new JsonObject
                { ["Level"] = "Information", ["TimeoutSeconds"] = 10 });
                await ImportProfileAsync(client, "logging", 2, "debug", "/Logging", new JsonObject
                { ["Level"] = "Debug", ["TimeoutSeconds"] = 20 });
                await ImportProfileAsync(client, "unrelated", 1, "stable", "/Annotation", JsonValue.Create("preserved")!);
                await ImportProfileAsync(client, "conflict", 1, "duplicate", "/Logging", new JsonObject { ["Level"] = "Conflict" });
                await Choose(client, key, new() { ["kind"] = "environment" }, "normal",
                    additionalProfile: ("unrelated", "stable"));
                workerAssignment = await Choose(client, key, new() { ["kind"] = "component", ["applicationId"] = application, ["componentRef"] = "worker" },
                    "normal", "internal-target");
                var firstPlan = await client.CreatePlanAsync(new()
                {
                    EnvironmentId = key,
                    Reference = Reference(revision),
                    Precondition = PlanningPrecondition.ExpectedAbsence
                });
                Assert.Equal(PlanningStatus.Planned, firstPlan.Status);
                var accepted = await client.CommitPlanAsync(new() { PlanId = firstPlan.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, accepted.Status);
                var request = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
                Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(request)).Status);
                var submitted = await client.SubmitGenerationAsync(request);
                Assert.Equal("submitted", submitted.Outcome);
                var ready = await client.WaitGenerationAsync(new()
                {
                    DeploymentId = request.DeploymentId,
                    Generation = request.Generation,
                    RequestId = "initial-profile-applied"
                });
                Assert.True(ready.CurrentApplied, ready.Outcome + "/" + ready.CompletionReason);
                Assert.Equal(2, create.Writes);
                return new(DeploymentPlanId.Parse(accepted.Commit.PlanId), ApplicationDeploymentId.Parse(request.DeploymentId),
                    DeploymentGeneration.Create(request.Generation), DateTimeOffset.Parse(accepted.Commit.CommittedAtUtc), accepted.Commit.TechnicalActorId);
            });

        await using var next = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(next);
        using var nextChannel = GrpcChannel.ForAddress(next.Urls.Single());
        var current = OperatorTestCredentials.Client(nextChannel);
        await using var catalog = await next.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var environmentKey = (await catalog.Environments.AsNoTracking().SingleAsync()).EnvironmentId;
        var priorGeneration = scenario.Commit.Generation.Value;
        var deployment = Guid.Parse(scenario.Commit.DeploymentId.ToString());
        var priorDocuments = await catalog.ConfigurationDocuments.AsNoTracking().Where(row => row.DeploymentId == deployment &&
            row.Generation == priorGeneration).ToDictionaryAsync(row => row.Component, row => row.Id);
        Assert.Equal(2, priorDocuments.Count);
        var priorApiPermission = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.RevisionId == priorDocuments["api"]);
        var priorWorkerPermission = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.RevisionId == priorDocuments["worker"]);
        Assert.Equal("Published", priorApiPermission.Status);
        Assert.Equal("Published", priorWorkerPermission.Status);
        await ExpectDeliveryAsync(nextChannel, "worker", priorDocuments["worker"], "Information");
        await ExpectDeliveryAsync(nextChannel, "api", priorDocuments["api"], "Information");
        await ImportProfileAsync(current, "logging", 3, "trace", "/Logging", new JsonObject
        { ["Level"] = "Trace", ["TimeoutSeconds"] = 30 });
        var unchangedImpact = await current.PreviewReconfigureAsync(new() { Environment = environmentKey, Profile = "logging" });
        Assert.Equal(ReconfigureImpactStatus.Found, unchangedImpact.Status);
        Assert.Equal(Haby.Operator.Contracts.ReconfigureImpactAction.Current, Assert.Single(unchangedImpact.Applications).Action);
        Assert.All(Assert.Single(unchangedImpact.Applications).Components, component =>
            Assert.Equal("normal", Assert.Single(component.CurrentProfiles, choice => choice.Winning && choice.ProfileId == "logging").Variant));
        var appScope = new JsonObject { ["kind"] = "application", ["applicationId"] = application };
        var debug = await Choose(current, environmentKey, appScope, "debug");
        var laterManifest = installedManifest!;
        laterManifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] =
            "registry.example/app:uninstalled";
        await using (var importer = InternalServices(scenario.Connection, scenario.Time))
        {
            var laterRevision = await ImportUpdate(importer, laterManifest, "uninstalled-rollout-test");
            Assert.NotEqual(scenario.Revision.RevisionNumber, laterRevision.RevisionNumber);
        }
        var impact = await current.PreviewReconfigureAsync(new() { Environment = environmentKey, Profile = "logging" });
        Assert.Equal(ReconfigureImpactStatus.Found, impact.Status);
        var applicationImpact = Assert.Single(impact.Applications);
        Assert.Equal(application, applicationImpact.ApplicationId);
        Assert.Equal(Haby.Operator.Contracts.ReconfigureImpactAction.Restart, applicationImpact.Action);
        var affected = Assert.Single(applicationImpact.Components, component => component.Component == "api");
        Assert.Equal(Haby.Operator.Contracts.ReconfigureImpactAction.Restart, affected.Action);
        Assert.Equal("main", Assert.Single(affected.Workloads));
        var unaffected = Assert.Single(applicationImpact.Components, component => component.Component == "worker");
        Assert.Equal(Haby.Operator.Contracts.ReconfigureImpactAction.Current, unaffected.Action);
        Assert.Empty(unaffected.Workloads);
        Assert.Empty(unaffected.Documents);
        Assert.Equal(0, update.Writes);
        var expectedSelection = new Haby.Operator.Contracts.ReconfigurePlanExpectation
        {
            DeploymentId = applicationImpact.DeploymentId,
            AppliedGeneration = applicationImpact.AppliedGeneration,
            Revision = applicationImpact.TargetRevision.Clone(),
            SelectionToken = applicationImpact.SelectionToken
        };
        Assert.Equal(64, expectedSelection.SelectionToken.Length);
        var installedRequest = new CreatePlanRequest { EnvironmentId = environmentKey, InstalledApplicationId = application!, ReconfigureExpectation = expectedSelection };
        var changedSelection = await Choose(current, environmentKey, appScope, "normal", expectedToken: debug);
        var beforeStale = await catalog.DurablePlans.CountAsync();
        Assert.Equal(PlanningStatus.PlanStale, (await current.CreatePlanAsync(installedRequest)).Status);
        Assert.Equal(beforeStale, await catalog.DurablePlans.CountAsync());
        Assert.Equal(0, update.Writes);
        debug = await Choose(current, environmentKey, appScope, "debug", expectedToken: changedSelection);
        // A new explicit selection is required even if the choices return to the same effective values.
        Assert.Equal(PlanningStatus.PlanStale, (await current.CreatePlanAsync(installedRequest)).Status);
        var selectedAgain = Assert.Single((await current.PreviewReconfigureAsync(new() { Environment = environmentKey, Applications = { application! } })).Applications);
        Assert.NotEqual(expectedSelection.SelectionToken, selectedAgain.SelectionToken);
        installedRequest.ReconfigureExpectation.SelectionToken = selectedAgain.SelectionToken;
        var proposed = await current.CreatePlanAsync(installedRequest);
        Assert.Equal(PlanningStatus.Planned, proposed.Status);
        Assert.Equal(Reference(scenario.Revision), proposed.Plan.Reference);
        Assert.Equal(priorGeneration, proposed.Plan.ExpectedGeneration);

        var committed = await current.CommitPlanAsync(new() { PlanId = proposed.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, committed.Status);
        Assert.Equal(scenario.Commit.DeploymentId.ToString(), committed.Commit.DeploymentId);
        Assert.Equal(priorGeneration + 1, committed.Commit.Generation);
        Assert.Equal(PlanningStatus.DeploymentPending, (await current.CreatePlanAsync(installedRequest)).Status);
        Assert.Equal(PlanningStatus.InvalidRequest, (await current.CreatePlanAsync(new()
        {
            EnvironmentId = environmentKey,
            InstalledApplicationId = application!,
            ExpectedGeneration = priorGeneration,
            Precondition = PlanningPrecondition.ExpectedGeneration
        })).Status);
        Assert.Equal(PlanningStatus.NoAppliedDeployment, (await current.CreatePlanAsync(new()
        { EnvironmentId = environmentKey, InstalledApplicationId = "uninstalled-application" })).Status);
        var successor = new GenerationRequest { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await current.ExecuteGenerationAsync(successor)).Status);
        var submittedUpdate = await current.SubmitGenerationAsync(successor);
        Assert.True(submittedUpdate.Outcome == "submitted", $"{submittedUpdate.Outcome}/{submittedUpdate.Stage}/{submittedUpdate.Reason}");
        Assert.Equal(1, submittedUpdate.Progress.RetainedWorkloads);
        Assert.Single(submittedUpdate.Progress.Members);
        Assert.Equal(1, update.Writes);
        Assert.Equal(2, create.Writes);
        var updatedDocument = await catalog.ConfigurationDocuments.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == deployment && row.Generation == successor.Generation);
        Assert.Equal("api", updatedDocument.Component);
        update.PendingReadiness = true;
        var notReady = await current.WaitGenerationAsync(new()
        {
            DeploymentId = successor.DeploymentId,
            Generation = successor.Generation,
            RequestId = "debug-profile-not-ready",
            Settings = new() { MaximumRounds = 1 }
        });
        Assert.False(notReady.CurrentReady);
        Assert.False(notReady.CurrentApplied);
        await ExpectDeliveryAsync(nextChannel, "api", priorDocuments["api"], "Information");
        update.PendingReadiness = false;
        retirementProbe.MinimumGeneration = 1;
        retirementProbe.MeasureInitialGeneration = true;
        retirementProbe.Phase = "Wait";
        retirementProbe.MeasureRetirement = true;
        var readyUpdate = await current.WaitGenerationAsync(new()
        {
            DeploymentId = successor.DeploymentId,
            Generation = successor.Generation,
            RequestId = "debug-profile-applied"
        });
        retirementProbe.MeasureRetirement = false;
        retirementProbe.MinimumGeneration = 0;
        Console.WriteLine($"Retirement permission transaction: {Assert.Single(retirementProbe.RetirementTransactionRows)}.");
        Assert.True(readyUpdate.CurrentApplied, readyUpdate.Outcome + "/" + readyUpdate.CompletionReason);
        Assert.True(readyUpdate.RetirementCompleted);
        await ExpectDeliveryAsync(nextChannel, "api", updatedDocument.Id, "Debug");
        await ExpectDeliveryAsync(nextChannel, "worker", priorDocuments["worker"], "Information");
        await ExpectDeliveryAsync(nextChannel, "api", priorDocuments["api"], null);
        await AssertRetiredMembershipAsync(successor.Generation, updatedDocument.Id);
        var api = await catalog.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment &&
            row.Component == "api" && row.Workload == "main");
        var apiOwned = await catalog.OwnedObjects.AsNoTracking().SingleAsync(row =>
            row.ManagedWorkloadId == api.Id && row.Role == "deployment");
        var apiCurrent = await catalog.ManagedObjectStates.AsNoTracking().SingleAsync(row =>
            row.ManagedWorkloadId == api.Id && row.Role == "deployment");
        var oldReceipt = DeploymentIntents.DecodeReceipt(apiOwned.Payload);
        var debugReceipt = DeploymentIntents.DecodeReceipt(apiCurrent.Payload);
        Assert.Equal(oldReceipt.Uid, debugReceipt.Uid);
        Assert.Equal(oldReceipt.Projection.Image, debugReceipt.Projection.Image);
        Assert.Equal(successor.Generation, apiCurrent.Generation);
        Assert.Equal(apiOwned.OperationId, apiCurrent.OriginOperation);
        Assert.Empty(await catalog.ActionIntents.AsNoTracking().Where(row =>
            row.DeploymentId == deployment && row.Generation == successor.Generation && row.Component == "worker").ToArrayAsync());

        var noChange = await current.CreatePlanAsync(Proposal(successor.Generation));
        Assert.Equal(PlanningStatus.Planned, noChange.Status);
        Assert.Equal(successor.Generation, (await current.CommitPlanAsync(new() { PlanId = noChange.Plan.PlanId })).Commit.Generation);
        Assert.Equal(1, update.Writes);

        var conflict = await Choose(current, environmentKey, appScope, "debug", expectedToken: debug,
            additionalProfile: ("conflict", "duplicate"));
        var refusedConfiguration = await current.CreatePlanAsync(Proposal(successor.Generation));
        Assert.Equal(PlanningStatus.ConfigurationRefused, refusedConfiguration.Status);
        Assert.Contains("render.projection.path-conflict", refusedConfiguration.ConfigurationErrorCodes);
        Assert.Null(refusedConfiguration.Plan);
        Assert.Equal(1, update.Writes);

        var inherit = await Choose(current, environmentKey, appScope, null, expectedToken: conflict);
        var inherited = await current.CreatePlanAsync(Proposal(successor.Generation));
        Assert.Equal(PlanningStatus.Planned, inherited.Status);
        var restored = await current.CommitPlanAsync(new() { PlanId = inherited.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, restored.Status);
        Assert.Equal(successor.Generation + 1, restored.Commit.Generation);
        var reversion = new GenerationRequest { DeploymentId = restored.Commit.DeploymentId, Generation = restored.Commit.Generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await current.ExecuteGenerationAsync(reversion)).Status);

        // Independent Host resumes the accepted generation without replanning.
        await using var resumed = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(resumed);
        using var resumedChannel = GrpcChannel.ForAddress(resumed.Urls.Single());
        var continuation = OperatorTestCredentials.Client(resumedChannel);
        await ExpectDeliveryAsync(resumedChannel, "api", priorDocuments["api"], null);
        var submittedRestore = await continuation.SubmitGenerationAsync(reversion);
        Assert.True(submittedRestore.Outcome == "submitted", $"{submittedRestore.Outcome}/{submittedRestore.Stage}/{submittedRestore.Reason}");
        Assert.Equal(2, update.Writes);
        update.OldRecipients = true;
        var pending = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = reversion.DeploymentId,
            Generation = reversion.Generation,
            RequestId = "normal-profile-pending",
            Settings = new() { MaximumRounds = 1 }
        });
        Assert.False(pending.CurrentApplied);
        Assert.Equal("old-recipients-present", pending.CompletionReason);
        await ExpectDeliveryAsync(resumedChannel, "api", updatedDocument.Id, "Debug");
        update.OldRecipients = false;
        var readyRestore = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = reversion.DeploymentId,
            Generation = reversion.Generation,
            RequestId = "normal-profile-applied"
        });
        Assert.True(readyRestore.CurrentApplied, readyRestore.Outcome + "/" + readyRestore.CompletionReason);
        var normal = await catalog.ConfigurationDocuments.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == deployment && row.Generation == reversion.Generation);
        Assert.Equal("api", normal.Component);
        await ExpectDeliveryAsync(resumedChannel, "api", normal.Id, "Information");
        await ExpectDeliveryAsync(resumedChannel, "worker", priorDocuments["worker"], "Information");
        await ExpectDeliveryAsync(resumedChannel, "api", updatedDocument.Id, null);
        kubernetes.AssertTokenReviewed(11);
        Assert.Equal(reversion.Generation, await catalog.ApplicationDeployments.AsNoTracking().Where(row => row.Id == deployment)
            .Select(row => row.AppliedGeneration).SingleAsync());
        Assert.Equal(2, update.Writes);
        Assert.Equal(2, create.Writes);

        // A new winning pin with equal document inputs records an ordinary generation
        // without preparing documents, dispatching Workloads or renewing recipients.
        var normalPin = await Choose(continuation, environmentKey, appScope, "normal", expectedToken: inherit);
        var refresh = await PlanAndExecuteAsync(reversion.Generation);
        var preSubmit = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = refresh.DeploymentId,
            Generation = refresh.Generation,
            RequestId = "pin-refresh-premature",
            Settings = new() { MaximumRounds = 1 }
        });
        Assert.False(preSubmit.CurrentApplied);
        var submitRefresh = await continuation.SubmitGenerationAsync(refresh);
        Assert.True(submitRefresh.Outcome == "submitted", $"{submitRefresh.Outcome}/{submitRefresh.Stage}/{submitRefresh.Reason}");
        var readyRefresh = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = refresh.DeploymentId,
            Generation = refresh.Generation,
            RequestId = "normal-pin-applied"
        });
        Assert.True(readyRefresh.CurrentApplied, readyRefresh.Outcome + "/" + readyRefresh.CompletionReason);
        Assert.Empty(readyRefresh.Members);
        Assert.Equal(2, readyRefresh.RetainedWorkloads);
        Assert.Equal(2, update.Writes);
        Assert.Empty(await catalog.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == deployment &&
            row.Generation == refresh.Generation).ToArrayAsync());
        Assert.Empty(await catalog.ConfigurationDocuments.AsNoTracking().Where(row => row.DeploymentId == deployment &&
            row.Generation == refresh.Generation).ToArrayAsync());

        var workerScope = new JsonObject { ["kind"] = "component", ["applicationId"] = application, ["componentRef"] = "worker" };
        var workerDebug = await Choose(continuation, environmentKey, workerScope, "debug", "internal-target", workerAssignment);
        var stale = await continuation.CreatePlanAsync(Proposal(refresh.Generation));
        Assert.Equal(PlanningStatus.Planned, stale.Status);
        await Choose(continuation, environmentKey, appScope, null, expectedToken: normalPin);
        var refused = await continuation.CommitPlanAsync(new() { PlanId = stale.Plan.PlanId });
        Assert.Equal(CommitStatus.PlanStale, refused.Status);
        Assert.Equal(CommitPlanStaleReason.FrozenInputsChanged, refused.StaleReason);
        Assert.Equal(2, update.Writes);

        // Only now does the always-retained worker change. Its prior action comes
        // from the original Applied generation, while api's latest permission stays current.
        var workerUpdate = await PlanAndExecuteAsync(refresh.Generation);
        var submitWorker = await continuation.SubmitGenerationAsync(workerUpdate);
        Assert.True(submitWorker.Outcome == "submitted", $"{submitWorker.Outcome}/{submitWorker.Stage}/{submitWorker.Reason}");
        var readyWorker = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = workerUpdate.DeploymentId,
            Generation = workerUpdate.Generation,
            RequestId = "worker-debug-applied"
        });
        Assert.True(readyWorker.CurrentApplied, readyWorker.Outcome + "/" + readyWorker.CompletionReason);
        Assert.Equal(3, update.Writes);
        var workerDocument = await catalog.ConfigurationDocuments.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == deployment && row.Generation == workerUpdate.Generation);
        Assert.Equal("worker", workerDocument.Component);
        await ExpectDeliveryAsync(resumedChannel, "worker", workerDocument.Id, "Debug");
        await ExpectDeliveryAsync(resumedChannel, "api", normal.Id, "Information");
        await ExpectDeliveryAsync(resumedChannel, "worker", priorDocuments["worker"], null);
        kubernetes.AssertTokenReviewed(14);

        // The same static contribution and image with a different exact secret
        // changes only the worker's effective document.
        await ImportProfileAsync(continuation, "logging", 4, "debug-secret", "/Logging", new JsonObject
        { ["Level"] = "Debug", ["TimeoutSeconds"] = 20 }, secretName: "profile-secret-after");
        await Choose(continuation, environmentKey, workerScope, "debug-secret", "internal-target", workerDebug);
        var secretUpdate = await PlanAndExecuteAsync(workerUpdate.Generation);
        var submittedSecret = await continuation.SubmitGenerationAsync(secretUpdate);
        Assert.True(submittedSecret.Outcome == "submitted", submittedSecret.Reason);
        Assert.Equal(1, submittedSecret.Progress.RetainedWorkloads);
        Assert.Equal(4, update.Writes);
        var readySecret = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = secretUpdate.DeploymentId,
            Generation = secretUpdate.Generation,
            RequestId = "worker-secret-applied"
        });
        Assert.True(readySecret.CurrentApplied, readySecret.CompletionReason);
        var secretDocument = await catalog.ConfigurationDocuments.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == deployment && row.Generation == secretUpdate.Generation);
        Assert.Equal("worker", secretDocument.Component);
        Assert.NotEqual(workerDocument.Id, secretDocument.Id);
        await ExpectDeliveryAsync(resumedChannel, "worker", secretDocument.Id, "Debug", "fixture-after");
        await ExpectDeliveryAsync(resumedChannel, "api", normal.Id, "Information");
        await ExpectDeliveryAsync(resumedChannel, "worker", workerDocument.Id, null);
        kubernetes.AssertTokenReviewed(17);
        Assert.Equal("submitted", (await continuation.SubmitGenerationAsync(secretUpdate)).Outcome);
        Assert.Equal(4, update.Writes);
        Assert.Equal(2, create.Writes);

        // Explicit revocation independently denies a still-current revision before any cleanup.
        var livePermission = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.RevisionId == secretDocument.Id);
        var liveOriginal = InternalRuntimePublication.ReadReceipt(await catalog.RuntimePublicationReceipts.AsNoTracking().SingleAsync(row => row.RequestKey == livePermission.LastRequest));
        Assert.Equal("Published", livePermission.Status);
        var explicitRevoke = await resumed.Services.GetRequiredService<InternalRuntimePublication>().ApplyAsync(liveOriginal.Request with
        {
            Key = "worker-current-explicit-revoke",
            Operation = RuntimePublicationOperation.RevokePermission,
            ExpectedToken = livePermission.ConcurrencyToken,
            Origin = null
        }, default);
        Assert.Equal(RuntimePublicationOutcome.Revoked, explicitRevoke.Receipt.Outcome);
        await ExpectDeliveryAsync(resumedChannel, "worker", secretDocument.Id, null);
        await ExpectDeliveryAsync(resumedChannel, "api", normal.Id, "Information");
        Assert.True(await catalog.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == deployment &&
            row.AppliedGeneration == secretUpdate.Generation && row.DesiredGeneration == secretUpdate.Generation));
        kubernetes.AssertTokenReviewed(19);

        async Task AssertRetiredMembershipAsync(long generation, Guid currentDocument)
        {
            var owner = await catalog.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == deployment);
            Assert.Equal(generation, owner.AppliedGeneration);
            Assert.Equal(generation, owner.DesiredGeneration);
            var accepted = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Generation == generation);
            var transition = DurableOperationGraphCodec.Decode(accepted.GraphJson).WorkloadUpdate!.Document;
            var obsolete = Assert.Single(transition.ObsoletePublications);
            Assert.Equal(priorApiPermission.Id, obsolete.Permission);
            Assert.Contains(transition.RetainedPublications, item => item.Permission == priorWorkerPermission.Id);
            Assert.True(await catalog.GenerationStageCheckpoints.AsNoTracking().AnyAsync(row => row.DeploymentId == deployment &&
                row.Generation == generation && row.Stage == UpdateRetirementCompletion.Started));
            _ = await InitialRetirementCompletion.RequireProofAsync(catalog, accepted, default);
            var originalRow = await catalog.RuntimePublicationReceipts.AsNoTracking().SingleAsync(row => row.RequestKey == priorApiPermission.LastRequest);
            var original = InternalRuntimePublication.ReadReceipt(originalRow);
            var retired = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.Id == priorApiPermission.Id);
            var revoke = InternalRuntimePublication.ReadReceipt(await catalog.RuntimePublicationReceipts.AsNoTracking().SingleAsync(row => row.RequestKey == retired.LastRequest));
            Assert.Equal(UpdateRetirementCompletion.Key(accepted, retired.Id), revoke.Request.Key);
            Assert.Equal(RuntimePublicationOperation.RevokePermission, revoke.Request.Operation);
            Assert.Equal(RuntimePublicationOutcome.Revoked, revoke.Outcome);
            Assert.Equal(priorApiPermission.ConcurrencyToken, revoke.Request.ExpectedToken);
            Assert.Equal(original.After, revoke.Before);
            Assert.Equal(InternalRuntimePublication.PermissionState(retired), revoke.After);
            Assert.Equal("Revoked", retired.Status);
            var currentPermission = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.RevisionId == currentDocument);
            Assert.True(await catalog.ConfigurationDocuments.AsNoTracking().AnyAsync(row => row.Id == priorApiPermission.RevisionId));
            Assert.True(await catalog.WorkloadConfigurationRecipients.AsNoTracking().AnyAsync(row => row.RevisionId == priorApiPermission.RevisionId));

            // A rollback-only fault restores just the original mutable grant state. The
            // actual Applied owner, immutable origin, receipt, document and recipient remain.
            await using var fault = await next.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.StartsWith("haby_plan_", fault.Database.GetDbConnection().Database, StringComparison.Ordinal);
            await using var transaction = await fault.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            try
            {
                await DurableAggregateCompletion.LockAsync(fault, deployment, default);
                Assert.True(await fault.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == deployment &&
                    row.AppliedGeneration == generation && row.DesiredGeneration == generation));
                Assert.Equal(1, await fault.RuntimeConfigurationPermissions.Where(row => row.Id == retired.Id && row.BindingId == retired.BindingId &&
                    row.RevisionId == retired.RevisionId && row.ConcurrencyToken == retired.ConcurrencyToken && row.LastRequest == retired.LastRequest && row.Status == "Revoked")
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, priorApiPermission.Status)
                        .SetProperty(row => row.ConcurrencyToken, priorApiPermission.ConcurrencyToken)
                        .SetProperty(row => row.ChangedBy, priorApiPermission.ChangedBy).SetProperty(row => row.ChangedAt, priorApiPermission.ChangedAt)
                        .SetProperty(row => row.LastRequest, priorApiPermission.LastRequest)));
                var published = await fault.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.Id == retired.Id);
                Assert.Equal(original.After, InternalRuntimePublication.PermissionState(published));
                Assert.Equal(priorApiPermission.OriginPayload, published.OriginPayload);
                Assert.Equal("Published", published.Status);
                Assert.Equal("Prepared", await fault.RuntimeIdentityBindings.AsNoTracking().Where(row => row.Id == published.BindingId).Select(row => row.Status).SingleAsync());
                Assert.Null(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(fault, published.BindingId, published.RevisionId, default));
                Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(fault, priorWorkerPermission.BindingId, priorWorkerPermission.RevisionId, default));
                Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(fault, currentPermission.BindingId, currentPermission.RevisionId, default));
            }
            finally { await transaction.RollbackAsync(); }
            var restored = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.Id == retired.Id);
            Assert.Equal(revoke.After, InternalRuntimePublication.PermissionState(restored));
            Assert.Equal(originalRow.Payload, await catalog.RuntimePublicationReceipts.AsNoTracking().Where(row => row.Id == originalRow.Id).Select(row => row.Payload).SingleAsync());
            _ = await InitialRetirementCompletion.RequireProofAsync(catalog, accepted, default);
        }

        async Task<GenerationRequest> PlanAndExecuteAsync(long baseline)
        {
            var plan = await continuation.CreatePlanAsync(Proposal(baseline));
            Assert.Equal(PlanningStatus.Planned, plan.Status);
            var commit = await continuation.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, commit.Status);
            Assert.Equal(baseline + 1, commit.Commit.Generation);
            var request = new GenerationRequest { DeploymentId = commit.Commit.DeploymentId, Generation = commit.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await continuation.ExecuteGenerationAsync(request)).Status);
            return request;
        }

        CreatePlanRequest Proposal(long generation) => new()
        {
            EnvironmentId = environmentKey,
            Reference = Reference(scenario.Revision),
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = generation
        };

        async Task ExpectDeliveryAsync(GrpcChannel deliveryChannel, string component, Guid document, string? expectedLevel, string expectedSecret = "fixture-before")
        {
            var workload = await catalog.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment &&
                row.Component == component && row.Workload == "main");
            var binding = await catalog.RuntimeIdentityBindings.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == workload.Id);
            var accountRow = await catalog.OwnedObjects.AsNoTracking().SingleAsync(row =>
                row.ManagedWorkloadId == workload.Id && row.Role == RuntimeIdentityCodec.Role);
            var account = RuntimeIdentityCodec.Receipt(accountRow.Payload);
            var pod = $"fixture-{component}-{document:N}";
            var token = pod + "-token";
            kubernetes.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid, token, pod);
            var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(deliveryChannel);
            var request = new DeliverRuntimeConfigurationRequest { BindingId = binding.Id.ToString("D"), RevisionId = document.ToString("D") };
            var headers = new Metadata { { "authorization", "Bearer " + token } };
            if (expectedLevel is null)
            {
                var denied = await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverRuntimeAsync(request, headers));
                Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
                return;
            }

            var response = await delivery.DeliverRuntimeAsync(request, headers);
            Assert.Equal(request.RevisionId, response.RevisionId);
            using var json = JsonDocument.Parse(response.Json.Memory);
            var logging = json.RootElement.GetProperty("Logging"u8);
            Assert.Equal(expectedLevel, logging.GetProperty("Level"u8).GetString());
            Assert.Equal(expectedLevel == "Debug" ? 20 : 10, logging.GetProperty("TimeoutSeconds"u8).GetInt32());
            Assert.Equal(expectedSecret, logging.GetProperty("Password"u8).GetString());
            Assert.Equal("preserved", json.RootElement.GetProperty("Annotation"u8).GetString());
        }

        void Compose(IServiceCollection services)
        {
            services.Remove(Assert.Single(services, registration => registration.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                registration.ImplementationType == typeof(DirectPlanExpiryService)));
            services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(retirementProbe));
            services.Remove(Assert.Single(services, registration =>
                registration.ServiceType == typeof(IProviderPreflightHandler) && registration.ImplementationType == typeof(KubernetesPreflightHandler)));
            services.AddInternalKubernetesFixturePreflight(provider => new InternalKubernetesFixturePreflight(
                provider.GetRequiredService<KubernetesProviderConfigurationCodec>(), provider.GetRequiredService<ISecretStore>(),
                kubernetes.CheckFixtureConfigurationAsync));
            services.AddSingleton<InternalDurableActions>(provider => new(
                provider.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(),
                [create, identity, update],
                provider.GetServices<IProviderConfigurationCodec>(), provider.GetServices<IExternalOperationOutputContract>(),
                provider.GetRequiredService<DurableActionAdmission>(), provider.GetRequiredService<DurableOperationSerialization>(),
                provider.GetRequiredService<TimeProvider>(), configurationPreparation: provider.GetRequiredService<InternalWorkloadConfiguration>(),
                reuseVerifiers: provider.GetServices<IDurableResourceReuseVerifier>()));
        }

        static RevisionReference Reference(ManifestRevisionRef revision) => new()
        {
            ApplicationRecordId = revision.ApplicationRecordId.ToString(),
            RevisionNumber = revision.RevisionNumber.Value
        };

        static async Task ImportProfileAsync(ManifestOperator.ManifestOperatorClient client, string profile, int revision,
            string variant, string path, JsonNode value, string secretName = "profile-secret-before")
        {
            var document = new JsonObject
            {
                ["apiVersion"] = "haby.dev/v1alpha1",
                ["kind"] = "ConfigurationProfile",
                ["metadata"] = new JsonObject { ["id"] = profile, ["revision"] = revision, ["variant"] = variant },
                ["spec"] = new JsonObject
                {
                    ["staticContributions"] = new JsonObject
                    {
                        ["settings"] = new JsonObject { ["documentRef"] = "settings", ["path"] = path, ["value"] = value }
                    }
                }
            };
            if (profile == "logging")
                document["spec"]!["staticContributions"]!["settings"]!["secretProjections"] = new JsonArray(new JsonObject
                {
                    ["path"] = "/Password", ["format"] = "string",
                    ["secretRef"] = new JsonObject { ["name"] = secretName, ["version"] = 1 }
                });
            Assert.Equal(ProfileStatus.Created, (await client.ImportProfileAsync(new()
            { Payload = ByteString.CopyFromUtf8(document.ToJsonString()) })).Status);
        }

        static async Task<string> Choose(ManifestOperator.ManifestOperatorClient client, string environment, JsonObject target,
            string? variant, string? version = null, string? expectedToken = null,
            (string Id, string Variant)? additionalProfile = null)
        {
            var decisions = new JsonArray();
            if (variant is not null) decisions.Add(Use("logging", variant));
            if (additionalProfile is { } another) decisions.Add(Use(another.Id, another.Variant));
            var payload = new JsonObject
            {
                ["apiVersion"] = "haby.dev/v1alpha1",
                ["kind"] = "ConfigurationProfileAssignment",
                ["spec"] = new JsonObject
                {
                    ["target"] = target.DeepClone(),
                    ["decisions"] = decisions
                }
            };
            var request = new ApplyProfileAssignmentRequest
            {
                Environment = environment,
                Payload = ByteString.CopyFromUtf8(payload.ToJsonString())
            };
            if (version is not null) request.ApplicationVersion = version;
            if (expectedToken is null) request.ExpectedAbsence = true;
            else request.ExpectedConcurrencyToken = expectedToken;
            var reply = await client.ApplyProfileAssignmentAsync(request);
            Assert.Equal(expectedToken is null ? ProfileAssignmentStatus.Created : ProfileAssignmentStatus.Updated, reply.Status);
            return reply.Assignment.ConcurrencyToken;

            static JsonObject Use(string profile, string variant) => new()
            {
                ["kind"] = "use",
                ["profileRef"] = new JsonObject { ["profileId"] = profile, ["variant"] = variant }
            };
        }
    }
}
