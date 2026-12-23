using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Kubernetes.Contracts;
using Haby.Manifest;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Haby.PostgreSql.IntegrationTests;
using k8s;
using k8s.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Wire = Haby.Operator.Contracts;
using UpdateStage = ConfiguredDeploymentUpdateDiagnostics.Stage;
using UpdateState = ConfiguredDeploymentUpdateDiagnostics.State;

internal static class ConfiguredDeploymentUpdateCases
{
    private sealed class LostUpdateResponse : IOException;

    internal static Wire.GenerationWaitRequest ImageWait(Wire.GenerationRequest request) =>
        new()
        {
            DeploymentId = request.DeploymentId, Generation = request.Generation, RequestId = "configured-retain-image"
        };

    internal static async Task WaitImageAsync(Wire.GenerationRequest request, Wire.WorkloadSubmissionProgress submitted,
        TimeProvider observationClock, Func<Wire.GenerationWaitRequest, CancellationToken, Task<Wire.GenerationReadinessReply>> observe,
        Func<CancellationToken, Task<Wire.CommitReply>> inspect, Action<string> stage, CancellationToken token)
    {
        static bool ValidId(string id) => Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty;
        if (submitted.DeploymentId != request.DeploymentId || submitted.Generation != request.Generation ||
            submitted.DesiredGeneration != request.Generation || !submitted.HasAppliedGeneration ||
            submitted.AppliedGeneration != request.Generation - 1 || submitted.Submission != "submitted" ||
            !ValidId(submitted.SubmittedId) || !ValidId(submitted.ResourcesReadyId) ||
            submitted.Completed != 1 || submitted.Total != 1 || submitted.RetainedWorkloads != 0 ||
            submitted.Members is not [{ Component: "api", Workload: "main", Submission: "confirmed",
                Documents: "notApplicable", Identity: "notApplicable", Publication: "notApplicable",
                RuntimeAuthority: "notApplicable", OperationId.Length: > 0 }])
            throw new InvalidOperationException("Image submission checkpoint differs.");

        var limits = new RolloutOptions();
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(limits.RequestMilliseconds);
        var ct = budget.Token;
        var wait = ImageWait(request);
        Wire.GenerationReadinessReply? previous = null;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            stage("Q243 configured update-image-wait failed");
            var ready = await observe(wait, ct);
            ct.ThrowIfCancellationRequested();
            stage("Q243 configured update-image-shape failed");
            if (ready is not { Outcome: "observed", Stop: "Complete", Replayed: false, Total: 1, RetainedWorkloads: 0,
                    CurrentReady: true, OriginalRequestReady: true, HasAppliedGeneration: true } ||
                ready.RequestId != wait.RequestId || ready.SubmittedId != submitted.SubmittedId || !ValidId(ready.SavedReadyId) ||
                ready.Members is not [{ Subject: "Workload/api/main", Budget: "Active", Outcome: "Ready", Code: "ready", Temporary: false } member] ||
                !ValidId(member.AttemptId) || !DateTimeOffset.TryParseExact(member.DeadlineUtc, "O", CultureInfo.InvariantCulture,
                    DateTimeStyles.None, out var deadline) || deadline.Offset != TimeSpan.Zero || deadline <= observationClock.GetUtcNow() ||
                previous is not null && (previous.SavedReadyId != ready.SavedReadyId || !previous.Members.Equals(ready.Members)))
                throw new InvalidOperationException("Image readiness evidence differs.");
            if (PostgreSqlPairImportTests.HasExactMigrationCompletion(ready, submitted.SubmittedId, request.Generation) &&
                ready.OriginalRequestApplied && ready.CompletionReason == "applied" && ValidId(ready.RetirementId))
            {
                stage("Q243 configured update-image-replay failed");
                var replay = await observe(wait, ct);
                ct.ThrowIfCancellationRequested();
                var expected = ready.Clone();
                expected.Replayed = true;
                expected.CurrentReady = expected.CurrentApplied = false;
                if (!replay.Equals(expected)) throw new InvalidOperationException("Image-only Wait replay differs.");
                return;
            }
            if (ready.CompletionReason != "old-recipients-present" || ready.CurrentApplied || ready.OriginalRequestApplied ||
                ready.RetirementCompleted || ready.HasRetirementId || ready.AppliedGeneration != submitted.AppliedGeneration)
                throw new InvalidOperationException("Image-only retention did not reach Applied.");

            // This sealed Ready request cannot advance again. Reinspect before the next observation.
            stage("Q243 configured update-image-pending failed");
            await Task.Delay(limits.PollMilliseconds, ct);
            stage("Q243 configured update-image-checkpoint failed");
            var saved = await inspect(ct);
            ct.ThrowIfCancellationRequested();
            if (deadline <= observationClock.GetUtcNow() || !PostgreSqlPairImportTests.MatchesPublicWaitCheckpoint(saved, request, submitted) ||
                !saved.WorkloadSubmission.Equals(submitted) ||
                saved.Progress is not null && !PostgreSqlPairImportTests.MatchesSuccessorWaitProgress(saved, request, submitted))
                throw new InvalidOperationException("Image-only pending checkpoint changed.");
            previous = ready;
            wait = ImageWait(request);
            wait.RequestId = Guid.NewGuid().ToString("D");
        }
    }

    internal static async Task Run(Kubernetes admin, ServiceProvider services, DurablePlanCommit baseline, JsonNode envelope,
        string image, IInternalActionHandler identity, IInternalActionHandler create, InternalWorkloadConfiguration configuration,
        ConcurrentQueue<Guid> requests, CancellationToken token, ConfiguredLifecycle lifetime,
        Func<string, string, string[], Task<JsonDocument>> cli, Haby.Operator.Contracts.ManifestOperator.ManifestOperatorClient client,
        TimeProvider observationClock, bool focusedUpdate = false)
    {
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var secrets = services.GetRequiredService<ISecretStore>();
        var deploymentId = Guid.Parse(baseline.DeploymentId.ToString());
        DeploymentReceipt previous;
        DeploymentIntent baselineIntent;
        Guid binding;
        int originalReceipts;
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var action = await db.ActionIntents.AsNoTracking().SingleAsync(x => x.DeploymentId == deploymentId && x.Generation == baseline.Generation.Value && x.ActionContract == InternalDeploymentAction.Create, token);
            previous = DeploymentIntents.DecodeReceipt((await db.OperationOutputs.AsNoTracking().SingleAsync(x => x.DeploymentId == deploymentId && x.Generation == baseline.Generation.Value && x.OperationId == action.OperationId, token)).Payload);
            binding = (await db.RuntimeIdentityBindings.AsNoTracking().SingleAsync(x => x.ManagedWorkloadId == action.ManagedIdentity, token)).Id;
            originalReceipts = await db.RuntimePublicationReceipts.CountAsync(x => x.BindingId == binding, token);
        }
        var originalDocuments = RuntimeBootstrapCodec.Decode(previous.Projection.Runtime!.Bootstrap).Documents;
        if (!originalDocuments.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(["settings", "other"]))
            throw new InvalidOperationException("Original delivery selection differs.");
        var oldDocuments = originalDocuments.Values.Select(Guid.Parse).ToArray();
        Console.WriteLine("Q243 configured update-target-envelope start");
        var targetImage = ConfiguredDeploymentUpdateTarget.PrepareEnvelope(envelope, image);
        Console.WriteLine("Q243 configured update-target-envelope completed");
        var catalog = new ManifestContractCatalog([PostgreSqlDatabaseContract.Definition], [KubernetesContract.Definition], [], []);
        Console.WriteLine("Q243 configured update-import start");
        var imported = await new ImportApplicationManifest(services.GetRequiredService<IManifestImportStore>(), catalog,
            services.GetRequiredService<TimeProvider>()).ExecuteAsync(Encoding.UTF8.GetBytes(envelope.ToJsonString()), "qualification");
        if (imported is not ImportApplicationManifestResult.Succeeded succeeded)
        {
            Console.WriteLine("Q243 configured update-import failed");
            throw new InvalidOperationException("Update manifest refused.");
        }
        var revision = succeeded.ManifestRevisionRef;
        Console.WriteLine("Q243 configured update-import completed");
        Console.WriteLine("Q243 configured update-image-baseline start");
        var baselinePods = await admin.CoreV1.ListNamespacedPodAsync(previous.Namespace,
            labelSelector: DeploymentIntents.ManagedKey + "=" + previous.ManagedWorkload.ToString("N"), cancellationToken: token);
        _ = baselinePods.Items.Single(x => x.Metadata.DeletionTimestamp is null && x.Spec.Containers.Any(c => c.Name == previous.Projection.Container && c.Image == image));
        string? failure = null;
        try
        {
            var baselineImageId = baselinePods.Items.Where(x => x.Spec.Containers.Any(c => c.Name == previous.Projection.Container && c.Image == image))
                .SelectMany(x => x.Status.ContainerStatuses ?? [])
                .Where(x => x.Name == previous.Projection.Container && x.State?.Running is not null && !string.IsNullOrEmpty(x.ImageID))
                .Select(x => x.ImageID.Split('@')[^1]).Distinct(StringComparer.Ordinal).Single();
            Console.WriteLine("Q243 configured update-image-baseline completed");
            Console.WriteLine("Q243 configured update-plan start");
            string environment;
            await using (var db = await contexts.CreateDbContextAsync(token))
            {
                var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == deploymentId, token);
                environment = (await db.Environments.AsNoTracking().SingleAsync(x => x.Id == owner.EnvironmentRecordId, token)).EnvironmentId;
            }

            async Task<string> PlanAsync()
            {
                using var planned = await cli(environment, "planned", ["plan", "create", revision.ApplicationRecordId.ToString(),
                    revision.RevisionNumber.Value.ToString(CultureInfo.InvariantCulture), "--expected-generation",
                    baseline.Generation.Value.ToString(CultureInfo.InvariantCulture)]);
                var plan = planned.RootElement.GetProperty("data"u8).GetProperty("plan"u8);
                var planId = plan.GetProperty("planId"u8).GetString()!;
                using var checkedPlan = await cli(environment, "current", ["plan", "check", planId]);
                if (plan.GetProperty("expectedGeneration"u8).GetInt64() != baseline.Generation.Value ||
                    plan.TryGetProperty("correction"u8, out _) ||
                    checkedPlan.RootElement.GetProperty("data"u8).GetProperty("plan"u8).GetProperty("planId"u8).GetString() != planId)
                    throw new InvalidOperationException("Public ordinary update plan differs.");
                return planId;
            }

            async Task<DurablePlanCommit> CommitAsync(string planId)
            {
                using var committed = await cli(environment, "committed", ["plan", "commit", planId]);
                var receipt = committed.RootElement.GetProperty("data"u8).GetProperty("commit"u8);
                var commit = new DurablePlanCommit(
                    DeploymentPlanId.Parse(receipt.GetProperty("planId"u8).GetString()!),
                    ApplicationDeploymentId.Parse(receipt.GetProperty("deploymentId"u8).GetString()!),
                    DeploymentGeneration.Create(receipt.GetProperty("generation"u8).GetInt64()),
                    receipt.GetProperty("committedAtUtc"u8).GetDateTimeOffset(),
                    receipt.GetProperty("technicalActorId"u8).GetString()!);
                if (commit.DeploymentId != baseline.DeploymentId || commit.Generation.Value != baseline.Generation.Value + 1 ||
                    commit.PlanId.ToString() != planId)
                    throw new InvalidOperationException("Public ordinary update accepted a different generation.");
                return commit;
            }

            var imagePlan = await PlanAsync();
            Console.WriteLine("Q243 configured update-plan completed");
            Check(true, "U01-public-image-update-plan-and-current-check");
            failure = "Q243 configured update-image-commit failed";
            baseline = await CommitAsync(imagePlan);
            failure = "Q243 configured update-image-execute failed";
            var request = new Haby.Operator.Contracts.GenerationRequest { DeploymentId = baseline.DeploymentId.ToString(), Generation = baseline.Generation.Value };
            requests.Clear();
            if (!await ConfiguredDeploymentCases.HasAdmittedResourcesAsync(client, request, token))
                throw new InvalidOperationException("Image-only execution refused.");
            failure = "Q243 configured update-image-submit failed";
            var submission = await client.SubmitGenerationAsync(request, cancellationToken: token);
            if (submission is not { Outcome: "submitted", RequiresInspection: false, Progress: { } submitted })
                throw new InvalidOperationException("Image-only submission refused.");
            failure = "Q243 configured update-image-wait failed";
            await WaitImageAsync(request, submitted, observationClock,
                (wait, ct) => client.WaitGenerationAsync(wait, cancellationToken: ct).ResponseAsync,
                ct => client.GetGenerationAsync(request, cancellationToken: ct).ResponseAsync, value => failure = value, token);
            failure = "Q243 configured update-image-retention failed";
            await using (var read = await contexts.CreateDbContextAsync(token))
            {
                var action = await read.ActionIntents.AsNoTracking().SingleAsync(x => x.DeploymentId == deploymentId &&
                    x.Generation == request.Generation && x.ActionContract == InternalDeploymentAction.Update, token);
                baselineIntent = DeploymentIntents.Decode(action.Payload);
                var retained = DeploymentIntents.DecodeReceipt((await read.OperationOutputs.AsNoTracking().SingleAsync(x =>
                    x.DeploymentId == deploymentId && x.Generation == request.Generation && x.OperationId == action.OperationId, token)).Payload);
                if (retained.Uid != previous.Uid || retained.ManagedWorkload != previous.ManagedWorkload ||
                    retained.Projection.Image != targetImage || previous.Projection.Image == targetImage ||
                    retained.Projection.Runtime != previous.Projection.Runtime ||
                    await read.RuntimePublicationReceipts.CountAsync(x => x.BindingId == binding, token) != originalReceipts ||
                    await read.RuntimeConfigurationPermissions.CountAsync(x => x.BindingId == binding, token) != oldDocuments.Length ||
                    await read.WorkloadConfigurationRecipients.AnyAsync(x => x.DeploymentId == deploymentId && x.Generation == request.Generation, token))
                    throw new InvalidOperationException("Image transition changed delivery or physical identity.");
                previous = retained;
            }
            foreach (var id in oldDocuments)
                if (await RuntimePublicationAuthorization.AuthorizeAsync(contexts, binding, id, token) is null)
                    throw new InvalidOperationException("Retained delivery no longer authorizes.");
            async Task<V1Pod> RequireDeliveryAsync(DeploymentIntent expected, Guid[] documents)
            {
                using var startup = CancellationTokenSource.CreateLinkedTokenSource(token);
                startup.CancelAfter(TimeSpan.FromSeconds(35));
                var runtime = expected.Target.Runtime!;
                while (true)
                {
                    var pods = await admin.CoreV1.ListNamespacedPodAsync(expected.Namespace,
                        labelSelector: DeploymentIntents.ManagedKey + "=" + expected.ManagedWorkload.ToString("N"), cancellationToken: startup.Token);
                    foreach (var pod in pods.Items.Where(x => ConfiguredFreshDelivery.IsExact(x, expected.Namespace,
                        runtime.ServiceAccount, expected.Target.Container, targetImage, runtime.Bootstrap) &&
                        x.Status.ContainerStatuses?.Any(c => c.Name == expected.Target.Container && c.State?.Running is not null) == true))
                    {
                        var status = pod.Status.ContainerStatuses.Single(x => x.Name == expected.Target.Container);
                        if (string.IsNullOrEmpty(status.ImageID) || status.ImageID.Split('@')[^1] != baselineImageId)
                            throw new InvalidOperationException("Updated runtime image identity differs from the pinned baseline.");
                        if (!documents.All(requests.Contains)) continue;
                        using var stream = await admin.CoreV1.ReadNamespacedPodLogAsync(pod.Metadata.Name, expected.Namespace,
                            container: expected.Target.Container, cancellationToken: startup.Token);
                        if (await ConfiguredFreshDelivery.ReadMarkerAsync(stream, startup.Token)) return pod;
                    }
                    await Task.Delay(100, startup.Token);
                }
            }

            var active = await RequireDeliveryAsync(baselineIntent, oldDocuments);

            // Change both selected documents without changing the accepted image or revision.
            failure = "Q243 configured update-profile failed";
            await ConfiguredCorrectiveCases.AssignProfileAsync(client, environment, envelope, revision, "update-runtime-profile", 1, new JsonObject
            {
                ["first"] = new JsonObject { ["documentRef"] = "settings", ["path"] = "/UpdateLiteral", ["value"] = "changed" },
                ["second"] = new JsonObject { ["documentRef"] = "other", ["path"] = "/UpdateLiteral", ["value"] = "changed" }
            }, null, token);
            failure = "Q243 configured update-plan failed";
            var replacement = await PlanAsync();
            failure = "Q243 configured update-replacement-commit failed";
            var accepted = await CommitAsync(replacement);
            failure = "Q243 configured update-retirement-hold failed";
            var currentPod = await admin.CoreV1.ReadNamespacedPodAsync(active.Metadata.Name, previous.Namespace, cancellationToken: token);
            if (currentPod.Metadata.Uid != active.Metadata.Uid || !ConfiguredFreshDelivery.IsExact(currentPod, previous.Namespace,
                previous.Projection.Runtime!.ServiceAccount, previous.Projection.Container, targetImage, previous.Projection.Runtime.Bootstrap))
                throw new InvalidOperationException("Retained recipient changed before replacement.");
            var held = await ConfiguredUpdateRetirement.HoldAsync(admin, previous, new V1PodList { Items = [currentPod] }, token);
            failure = "Q243 configured update-foreign-pause failed";

            // Prevent the injected fixture template from producing an intermediate rollout.
            var beforeForeign = await admin.AppsV1.ReadNamespacedDeploymentAsync(previous.Name, previous.Namespace, cancellationToken: token);
            var foreignPatch = ConfiguredForeignRolloutFixture.Pause(beforeForeign, baselineIntent, previous, image);
            await admin.AppsV1.PatchNamespacedDeploymentAsync(new(foreignPatch.ToJsonString(), V1Patch.PatchType.JsonPatch), previous.Name, previous.Namespace, cancellationToken: token);
            failure = "Q243 configured update-preparation failed";
            var wire = new PatchEvidence();
            DeploymentKernel? recipientKernel = null;
            var diagnostics = new ConfiguredRetirementDiagnostics.Output();
            var update = new InternalDeploymentAction(secrets, connection => recipientKernel = new DeploymentKernel(connection.Binding,
                ct => KubernetesClientFactory.CreateFixture(connection, secrets, [new CapturePatch(wire)], ct)), update: true, recipientDiagnostic: diagnostics.Recipient);
            var recordedUpdate = new ConfiguredDeploymentUpdateHandler(update,
                (phase, result) => Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Delegated(phase, result, wire.Writes)));
            var loseResponse = true;
            InternalDurableActions Actions() => new(contexts, [identity, create, recordedUpdate], services.GetServices<IProviderConfigurationCodec>(),
                services.GetServices<IExternalOperationOutputContract>(), services.GetRequiredService<DurableActionAdmission>(),
                services.GetRequiredService<DurableOperationSerialization>(), services.GetRequiredService<TimeProvider>(), point =>
                { if (point == InternalActionFault.AfterExternalResult && loseResponse) { loseResponse = false; throw new LostUpdateResponse(); } }, configuration, value => diagnostics.Completion(value.Stage.ToString(), value.Predicate.ToString()));
            var actions = Actions();
            Check((await configuration.PrepareAsync(accepted, "qualification", token)).Prepared.Count == 2, "U02-new-exact-documents-prepared");
            failure = null;
            var reused = await new InternalRuntimeIdentityPreparation(contexts, configuration, actions, identity.Contract.Action).PrepareAsync(accepted, token);
            Check(reused.Count == 1 && reused[0].Binding == binding && reused[0].Result.Outcome == InternalActionOutcome.Confirmed,
                "U03-stable-account-original-proof-new-generation-use");
            var published = await new InternalRuntimePublicationPreparation(new(contexts, configuration, actions, services.GetRequiredService<TimeProvider>()))
                .PrepareAsync(accepted, "qualification", token);
            Check(published.Completed.Count == 2 && published.Reason is null && wire.Writes == 0, "U04-new-rights-before-patch-old-rights-retained");
            var subject = new ProviderInput.Workload(ManifestLocalId.Create("api"), ManifestLocalId.Create("main"));
            var key = await actions.AcceptAsync(accepted, subject, update.Contract.Action, "configured-update", token);
            var intent = DeploymentIntents.Decode((await actions.HistoryAsync(key, token))!.Intent.Payload);
            var target = RuntimeBootstrapCodec.Decode(intent.Target.Runtime!.Bootstrap);
            Check(target.BindingId == binding.ToString("D") && target.Documents.Count == 2 && !target.Documents.Values.Select(Guid.Parse).Intersect(oldDocuments).Any(),
                "U05-target-bootstrap-new-exact-revisions-stable-binding");
            requests.Clear();
            InternalActionResult result;
            V1Deployment current;
            DeploymentReceipt response;
            var stage = UpdateStage.Execute;
            void Begin(UpdateStage next)
            {
                stage = next;
                Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Progress(stage, UpdateState.Start));
            }
            void Complete() => Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Progress(stage, UpdateState.Completed));
            void Require(UpdateStage condition, Func<bool> predicate)
            {
                Begin(condition);
                var satisfied = predicate();
                Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Progress(stage, satisfied ? UpdateState.Passed : UpdateState.Failed));
                if (!satisfied) throw new InvalidOperationException("Configured update diagnostic condition failed.");
            }
            try
            {
                Begin(UpdateStage.Execute);
                try
                {
                    var returned = await actions.ExecuteAsync(key, token);
                    Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Progress(stage, UpdateState.Returned));
                    Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Result(stage, returned, wire.Writes));
                    Require(UpdateStage.ExpectedLoss, () => false);
                }
                catch (LostUpdateResponse)
                {
                    Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Progress(UpdateStage.ExpectedLoss, UpdateState.Observed));
                    Complete();
                }
                Begin(UpdateStage.Recover);
                result = await Actions().RecoverByObservationAsync(key, token);
                Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Result(stage, result, wire.Writes));
                Complete();
                if (result.Outcome == InternalActionOutcome.NotConfirmed)
                    await DiagnoseUnconfirmed(admin, Actions(), accepted, subject, intent, wire, token);
                Require(UpdateStage.ReceiptPresence, () => result.Receipt is not null);
                Begin(UpdateStage.ReceiptDecode);
                response = DeploymentIntents.DecodeReceipt(result.Receipt!);
                Complete();
                Begin(UpdateStage.Readback);
                current = await admin.AppsV1.ReadNamespacedDeploymentAsync(previous.Name, previous.Namespace, cancellationToken: token);
                Complete();
                Begin(UpdateStage.Projection);
                var projection = DeploymentObjects.Read(current);
                Complete();
                Begin(UpdateStage.ObservationReceipt);
                _ = DeploymentObjects.Receipt(projection, intent, ConfirmationSource.Observation);
                Complete();
                Require(UpdateStage.ApiResponsePresence, () => wire.Response is not null);
                Begin(UpdateStage.ApiResponseReceipt);
                var apiResponse = DeploymentObjects.Receipt(wire.Response!, intent, ConfirmationSource.Response);
                Complete();
                Require(UpdateStage.U06Outcome, () => result.Outcome == InternalActionOutcome.Confirmed);
                Require(UpdateStage.U06Source, () => response.Source == ConfirmationSource.Observation);
                Require(UpdateStage.U06PatchCount, () => wire.Writes == 1);
                Require(UpdateStage.U06SavedUid, () => current.Metadata.Uid == previous.Uid);
                Require(UpdateStage.U06TargetImage, () => current.Spec.Template.Spec.Containers.Single(x => x.Name == intent.Target.Container).Image == targetImage);
                Require(UpdateStage.U06PatchPresence, () => wire.Patch is not null);
                Require(UpdateStage.U06ResourceVersion, () => wire.Patch!.Any(x => x!["path"]!.GetValue<string>() == "/metadata/resourceVersion"));
                Require(UpdateStage.U06PatchUid, () => wire.Patch!.Any(x => x!["path"]!.GetValue<string>() == "/metadata/uid"));
                Require(UpdateStage.U06ResponseUid, () => apiResponse.Uid == response.Uid);
                Require(UpdateStage.U06ResponseGeneration, () => apiResponse.KubernetesGeneration == response.KubernetesGeneration);
                Console.WriteLine("PASS configured-U06-conditional-configured-patch-response-readback-lost-response-recovery");
            }
            catch
            {
                Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Failure(stage, wire.Writes));
                throw;
            }
            var resumePatch = ConfiguredForeignRolloutFixture.Resume(current, intent, response, image);
            var resumed = await admin.AppsV1.PatchNamespacedDeploymentAsync(new(resumePatch.ToJsonString(), V1Patch.PatchType.JsonPatch),
                previous.Name, previous.Namespace, cancellationToken: token);
            ConfiguredForeignRolloutFixture.RequireTarget(resumed, intent, response, image, paused: false);
            Check(true, "U07-sidecar-foreign-metadata-and-api-defaulting-preserved");
            await RequireDeliveryAsync(intent, target.Documents.Values.Select(Guid.Parse).ToArray());
            await using var verify = await contexts.CreateDbContextAsync(token);
            var state = await verify.ManagedObjectStates.AsNoTracking().SingleAsync(x => x.DeploymentId == deploymentId, token);
            Check(state.Payload == result.Receipt && state.Generation == accepted.Generation.Value && state.OriginGeneration == baseline.Generation.Value &&
                (await verify.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == deploymentId, token)).AppliedGeneration == baseline.Generation.Value &&
                await verify.RuntimeConfigurationPermissions.CountAsync(x => x.BindingId == binding && x.Status == "Published", token) == 4 &&
                await verify.RuntimeConfigurationPermissions.CountAsync(x => x.BindingId == binding && oldDocuments.Contains(x.RevisionId) && x.Status == "Published", token) == oldDocuments.Length &&
                (await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync(x => x.Id == binding, token)).Status == "Prepared",
                "U08-runtime-new-revision-delivery-old-permissions-and-Applied-boundary");
            await verify.DisposeAsync();
            await ConfiguredUpdateRetirement.CompleteAsync(admin, contexts, Actions, accepted, previous, target, intent, held, requests,
                (ct, diagnostic) => (recipientKernel ?? throw new InvalidOperationException("Confirmed recipient kernel unavailable."))
                    .RecipientsAsync(intent, DeploymentIntents.DecodeReceipt(result.Receipt!), new(), ct, diagnostic),
                sample => update.ValidateRecipients(DeploymentIntents.Encode(intent), result.Receipt!, sample), token, lifetime, focusedUpdate ? diagnostics : null);
            using var applied = await cli(environment, "found", ["deployment", "generation", "get", accepted.DeploymentId.ToString(),
                accepted.Generation.Value.ToString(CultureInfo.InvariantCulture)]);
            RequireAppliedGeneration(applied, accepted.DeploymentId.ToString(), accepted.Generation.Value);
        }
        catch (Exception error)
        {
            lifetime.Functional.Fail();
            if (failure is not null) Console.WriteLine(failure);
            Console.WriteLine(ConfiguredRetirementDiagnostics.Failure("Primary", error));
            throw;
        }
    }

    private static async Task DiagnoseUnconfirmed(Kubernetes admin, InternalDurableActions actions, DurablePlanCommit accepted,
        ProviderInput.Workload subject, DeploymentIntent intent, PatchEvidence wire, CancellationToken token)
    {
        // Supplemental read-only diagnostics never replace the recovery result or its failure.
        Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Wire(wire.Status, wire.Writes));
        void Inspect(ConfiguredDeploymentUpdateDiagnostics.Predicate predicate, Action check) =>
            Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Inspect(predicate, check));
        Inspect(ConfiguredDeploymentUpdateDiagnostics.Predicate.Intent, () => DeploymentIntents.Validate(intent));
        try
        {
            var retained = await actions.ObserveRetainedIdentityAsync(accepted, subject, token);
            if (retained is null) Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Proof(ConfiguredDeploymentUpdateDiagnostics.Predicate.RuntimeAccount, false, null));
            else Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Result(UpdateStage.ProofRuntimeAccount, retained.Result, wire.Writes));
        }
        catch { Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Proof(ConfiguredDeploymentUpdateDiagnostics.Predicate.RuntimeAccount, false, null)); }
        if (wire.Response is not null)
            Inspect(ConfiguredDeploymentUpdateDiagnostics.Predicate.ResponseReceipt, () => DeploymentObjects.Receipt(wire.Response, intent, ConfirmationSource.Response));
        JsonObject current;
        try
        {
            // Exactly one additional Deployment GET, without writes or recovery retries.
            current = DeploymentObjects.Read(await admin.AppsV1.ReadNamespacedDeploymentAsync(intent.Name, intent.Namespace, cancellationToken: token));
            Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Proof(ConfiguredDeploymentUpdateDiagnostics.Predicate.Readback, true, null));
        }
        catch (WorkloadContractException error) { Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Proof(ConfiguredDeploymentUpdateDiagnostics.Predicate.Readback, false, error)); return; }
        catch { Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Proof(ConfiguredDeploymentUpdateDiagnostics.Predicate.Readback, false, null)); return; }
        Inspect(ConfiguredDeploymentUpdateDiagnostics.Predicate.Ownership, () => DeploymentObjects.Ownership(current, intent));
        Inspect(ConfiguredDeploymentUpdateDiagnostics.Predicate.Uid, () => DeploymentIntents.Need(intent.ExpectedUid is null ||
            DeploymentObjects.String(current, "metadata", "uid") == intent.ExpectedUid, "uid-conflict"));
        Inspect(ConfiguredDeploymentUpdateDiagnostics.Predicate.Baseline, () => DeploymentObjects.Matches(current, intent.LastConfirmed!));
        Inspect(ConfiguredDeploymentUpdateDiagnostics.Predicate.Target, () => DeploymentObjects.Matches(current, intent.Target));
        Inspect(ConfiguredDeploymentUpdateDiagnostics.Predicate.Marker, () => DeploymentIntents.Need(DeploymentObjects.HasMarkers(current, intent), "operation-marker"));
        Inspect(ConfiguredDeploymentUpdateDiagnostics.Predicate.Receipt, () => DeploymentObjects.Receipt(current, intent, ConfirmationSource.Observation));
        if (wire.Status == 422 && wire.Patch is not null)
        {
            var bootstrapTest = wire.Patch.SingleOrDefault(x => x?["op"]?.GetValue<string>() == "test" &&
                x["path"]?.GetValue<string>() is { } path && ConfiguredDeploymentPatchStatus.TestPathCategory(path) == "BootstrapValueTest");
            if (bootstrapTest is not null)
            {
                // Two diagnostic requests in this same contour. Server dry-run only:
                // empty control and the EXACT generated test, no mutation operations.
                // Neither request goes through/retries the UPDATE kernel client.
                async Task Probe(ConfiguredDeploymentPatchStatus.ProbeCase probe, JsonArray operations)
                {
                    int? status = null;
                    try
                    {
                        using var response = await admin.AppsV1.PatchNamespacedDeploymentWithHttpMessagesAsync(
                            new V1Patch(DeploymentPatchTransport.Serialize(operations), V1Patch.PatchType.JsonPatch), intent.Name, intent.Namespace,
                            dryRun: "All", cancellationToken: token);
                        status = (int)response.Response.StatusCode;
                    }
                    catch (k8s.Autorest.HttpOperationException error) { status = (int?)error.Response?.StatusCode; }
                    catch { }
                    Console.WriteLine(ConfiguredDeploymentPatchStatus.Probe(probe, status));
                }
                await Probe(ConfiguredDeploymentPatchStatus.ProbeCase.Control, []);
                await Probe(ConfiguredDeploymentPatchStatus.ProbeCase.BootstrapValueTest, [bootstrapTest.DeepClone()]);
            }
        }
    }

    internal static void Check(bool condition, string id)
    {
        if (!condition) throw new InvalidOperationException("Configured update case failed: " + id);
        Console.WriteLine("PASS configured-" + id);
    }
    private sealed class PatchEvidence
    {
        // Only Deployment PATCH requests sent through this UPDATE kernel client.
        // This counter does not observe other clients or all network traffic.
        internal int Writes;
        internal JsonArray? Patch;
        internal JsonObject? Response;
        internal int? Status;
    }
    private sealed class CapturePatch(PatchEvidence evidence) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var update = request.Method == HttpMethod.Patch && request.RequestUri!.AbsolutePath.Contains("/deployments/", StringComparison.Ordinal);
            if (update) { evidence.Writes++; evidence.Status = null; evidence.Patch = JsonNode.Parse(await request.Content!.ReadAsStringAsync(token))!.AsArray(); }
            HttpResponseMessage response;
            try { response = await base.SendAsync(request, token); }
            catch
            {
                if (update) Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Wire(null, evidence.Writes));
                throw;
            }
            if (update)
            {
                evidence.Status = (int)response.StatusCode;
                Console.WriteLine(ConfiguredDeploymentUpdateDiagnostics.Wire(evidence.Status, evidence.Writes));
                if (response.StatusCode == HttpStatusCode.UnprocessableEntity)
                {
                    try
                    {
                        // Buffer without changing the content consumed by the SDK. Never
                        // retain/publish raw Status text or arbitrary message/field values.
                        await response.Content.LoadIntoBufferAsync(131072, token);
                        foreach (var record in ConfiguredDeploymentPatchStatus.Classify(response,
                            await response.Content.ReadAsStringAsync(token), evidence.Patch!)) Console.WriteLine(record);
                    }
                    catch { Console.WriteLine("Q243 configured update rejection Shape unknown"); }
                }
            }
            if (update && response.StatusCode == HttpStatusCode.OK)
                evidence.Response = JsonNode.Parse(await response.Content.ReadAsStringAsync(token))!.AsObject();
            return response;
        }
    }
    internal static void RequireAppliedGeneration(JsonDocument applied, string deploymentId, long generation)
    {
        var data = applied.RootElement.GetProperty("data"u8);
        var desired = data.GetProperty("desiredGeneration"u8);
        var stage = data.GetProperty("workloadStage"u8);
        if (!desired.TryGetProperty("deploymentId"u8, out var actualDeployment) || actualDeployment.GetString() != deploymentId ||
            !desired.TryGetProperty("generation"u8, out var actualGeneration) || actualGeneration.GetInt64() != generation ||
            !stage.TryGetProperty("appliedGeneration"u8, out var appliedGeneration) || appliedGeneration.GetInt64() != generation)
            throw new InvalidOperationException("Operator CLI did not observe the exact Applied update.");
    }
}
