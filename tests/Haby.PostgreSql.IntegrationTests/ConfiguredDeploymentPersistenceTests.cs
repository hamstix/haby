using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Persistence.PostgreSql;
using k8s;
using k8s.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    private class ConfiguredSubmissionFixture : IInternalActionHandler, IInternalReadinessHandler, IInternalRecipientObserver,
        IInternalWorkloadUpdatePlanner, IInternalWorkloadCorrectionPlanner, IInternalRemovalPlanner
    {
        private readonly InternalDeploymentAction adapter = new(null!);
        public void ValidateRemovalObservation(ConfirmedWorkloadFact fact, DurableActionPayload observation) =>
            adapter.ValidateRemovalObservation(fact, observation);
        public Task<DurableActionPayload> ObserveRemovalAsync(InternalActionContext context, WorkloadMaintenanceBaseline? maintenance,
            WorkloadObjectTarget[] targets, WorkloadUpdateObject[] active, CancellationToken token) =>
            throw new InvalidOperationException("The catalog fixture does not perform live removal reads.");
        internal int Writes, Reads;
        internal bool LoseResponse;
        internal bool Pending;
        internal bool ProgressDeadlineExceeded;
        internal bool DistinctOwnedUids;
        internal int ReadinessReads;
        internal bool OldRecipients { get; set; }
        internal int RecipientReads;
        internal Func<CancellationToken, Task>? BeforeRead;
        internal Func<CancellationToken, Task>? BeforeObserve;
        public int ObservationSeconds(string intent, string receipt) => adapter.ObservationSeconds(intent, receipt);
        public bool ValidateObservation(string intent, string receipt, RolloutObservation observation) => adapter.ValidateObservation(intent, receipt, observation);
        public async ValueTask<RolloutObservation> ReadinessAsync(InternalActionContext context, string payload, string receipt, CancellationToken token)
        {
            Interlocked.Increment(ref ReadinessReads);
            if (BeforeRead is not null) await BeforeRead(token);
            var intent = DeploymentIntents.Decode(payload); var saved = DeploymentIntents.DecodeReceipt(receipt);
            var obj = DeploymentObjects.Read(DeploymentObjects.Create(intent));
            obj["metadata"]!["uid"] = saved.Uid; obj["metadata"]!["resourceVersion"] = "current"; obj["metadata"]!["generation"] = saved.KubernetesGeneration;
            var count = Pending ? 0 : intent.Target.Replicas;
            obj["status"] = new System.Text.Json.Nodes.JsonObject { ["observedGeneration"] = saved.KubernetesGeneration,
                ["replicas"] = count, ["updatedReplicas"] = count, ["readyReplicas"] = count, ["availableReplicas"] = count };
            if (ProgressDeadlineExceeded)
                obj["status"]!["conditions"] = new System.Text.Json.Nodes.JsonArray(new System.Text.Json.Nodes.JsonObject
                { ["type"] = "Progressing", ["status"] = "False", ["reason"] = "ProgressDeadlineExceeded" });
            return DeploymentReadiness.Evaluate(obj, intent, saved);
        }
        public InternalActionContract Contract => adapter.Contract;
        public bool ObservationRecovery => true;
        public bool RequiresRuntimePublication => true;
        public WorkloadObjectTarget DescribeOwnedObject(OwnedObjectOrigin origin, string intent, string receipt) =>
            adapter.DescribeOwnedObject(origin, intent, receipt);
        public InternalManagedTarget? ManagedTarget(InternalActionContext context) => adapter.ManagedTarget(context);
        public IReadOnlyList<ManifestLocalId> PreparationDocuments(InternalActionContext context) => adapter.PreparationDocuments(context);
        public string Prepare(InternalActionContext context) => adapter.Prepare(context);
        public bool Validate(InternalActionContext context, string payload) => adapter.Validate(context, payload);
        public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation) => adapter.ValidateReceipt(context, payload, receipt, observation);
        public InternalObjectConfirmation? ObjectConfirmation(InternalActionContext context, string payload, string receipt) => adapter.ObjectConfirmation(context, payload, receipt);
        public DurableActionPayload CaptureUpdate(InternalActionContext previous, DurablePlanningInputs target, string version, string intent, string receipt) =>
            adapter.CaptureUpdate(previous, target, version, intent, receipt);
        public CorrectivePhysicalUpdate CapturePhysicalCorrection(InternalActionContext current, DurablePlanningInputs target,
            string targetVersion, CorrectivePhysicalWorkloadFact physical, CorrectiveDocumentDelta? document = null,
            CorrectiveSelectionDelta? selection = null) => adapter.CapturePhysicalCorrection(current, target, targetVersion, physical, document, selection);
        public CorrectiveConfirmedObject CaptureConfirmedObject(InternalActionContext previous, string intent, string receipt) => adapter.CaptureConfirmedObject(previous, intent, receipt);
        internal Action<DurablePlanningInputs, DurablePlanningInputs>? ObserveCorrectionCapture { get; set; }
        public CorrectiveImageDelta CaptureCorrection(DurablePlanningInputs previous, string previousVersion, DurablePlanningInputs target, string version, ProviderInput.Workload subject, WorkloadAdoptionMember? retainedAdoption = null)
        {
            ObserveCorrectionCapture?.Invoke(previous, target);
            return adapter.CaptureCorrection(previous, previousVersion, target, version, subject, retainedAdoption);
        }
        public int MaximumObservationCalls => 5;
        public ValueTask<RecipientObservation> ObserveRecipientsAsync(InternalActionContext context, string intent, string receipt, RecipientObservationOptions options, CancellationToken token)
        {
            token.ThrowIfCancellationRequested(); RecipientReads++;
            var accepted = DeploymentIntents.Decode(intent); var confirmed = DeploymentIntents.DecodeReceipt(receipt);
            var body = DeploymentObjects.Read(DeploymentObjects.Create(accepted));
            var target = KubernetesJson.Deserialize<V1PodTemplateSpec>(body["spec"]!["template"]!.ToJsonString());
            var sets = new V1ReplicaSetList { Metadata = new() { ResourceVersion = "create-sets" }, Items = [] };
            var pods = new V1PodList { Metadata = new() { ResourceVersion = "create-pods" }, Items = [] };
            void Add(string name, V1PodTemplateSpec template)
            {
                sets.Items.Add(new() { Metadata = new() { Name = name, Uid = name, NamespaceProperty = accepted.Namespace,
                    OwnerReferences = [new() { ApiVersion = "apps/v1", Kind = "Deployment", Name = confirmed.Name, Uid = confirmed.Uid, Controller = true }] },
                    Spec = new() { Template = template } });
                pods.Items.Add(new() { Metadata = new() { Name = name + "-pod", Uid = name + "-pod", NamespaceProperty = accepted.Namespace,
                    OwnerReferences = [new() { ApiVersion = "apps/v1", Kind = "ReplicaSet", Name = name, Uid = name, Controller = true }] }, Spec = template.Spec });
            }
            Add("create-target", target);
            if (OldRecipients)
            {
                var old = KubernetesJson.Deserialize<V1PodTemplateSpec>(KubernetesJson.Serialize(target));
                old.Spec.Containers.Single(x => x.Name == accepted.Target.Container).Image = "registry.example/app:old-recipient";
                Add("create-old", old);
            }
            return ValueTask.FromResult(DeploymentRecipients.Evaluate(accepted, confirmed, sets, pods, options));
        }
        public bool ValidateRecipients(string intent, string receipt, RecipientObservation observation) => adapter.ValidateRecipients(intent, receipt, observation);
        private InternalActionResult Confirm(string payload, bool observation)
        {
            var i = DeploymentIntents.Decode(payload);
            return new(InternalActionOutcome.Confirmed, "fixture-confirmed", DeploymentIntents.Encode(new DeploymentReceipt(4,
                i.Binding, i.Namespace, i.Name, i.Owner, i.ManagedWorkload, i.TargetGeneration, i.Operation, DistinctOwnedUids ? "deployment-" + i.ManagedWorkload.ToString("N") : "deployment-uid", 1, i.Target,
                observation ? ConfirmationSource.Observation : ConfirmationSource.Response)));
        }
        public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token)
        { token.ThrowIfCancellationRequested(); Writes++; return ValueTask.FromResult(LoseResponse ? new(InternalActionOutcome.Uncertain, "fixture-response-lost") : Confirm(payload, false)); }
        public async ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (BeforeObserve is { } before) await before(token);
            Reads++;
            return Confirm(payload, true);
        }
    }
    private static InternalDurableActions ConfiguredActions(ServiceProvider services, ConfiguredSubmissionFixture deployment, IdentityFixture identity,
        Action<InternalActionFault>? fault = null) => new(services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), [deployment, identity],
            services.GetServices<IProviderConfigurationCodec>(), services.GetServices<IExternalOperationOutputContract>(), services.GetRequiredService<DurableActionAdmission>(),
            services.GetRequiredService<DurableOperationSerialization>(), services.GetRequiredService<TimeProvider>(), fault, ConfigurationPreparation(services).Preparation);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Configured_submission_consumes_exact_preparation_and_restores_same_intent_inventory_without_Applied(bool initial)
    {
        var scenario = await InternalScenarioAsync(initialOnly: initial, configureManifest: e =>
        {
            ConfiguredDocuments(e, secondDocument: true);
            if (!initial) PortsAndProbes(e);
            if (!initial) e["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["overrides"] =
                System.Text.Json.Nodes.JsonNode.Parse("""{"resources":{"requests":{"memory":"64Mi"},"limits":{"memory":"256Mi"}}}"""u8);
        }, resourcesJson: """{"requests":{"cpu":"250m","memory":"128Mi"},"limits":{"cpu":"1","memory":"512Mi"}}""", configurePlacement: ApplyPortsAndProbes);
        var identity = new IdentityFixture(); var deployment = new ConfiguredSubmissionFixture(); DurableOperationKey key; string payload;
        Guid binding;
        await using (var services = InternalServices(scenario.Connection, scenario.Time))
        {
            Assert.Equal(2, (await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default)).Prepared.Count);
            binding = (await IdentityPreparation(services, identity).PrepareAsync(scenario.Commit, default)).Single().Binding!.Value;
            var published = await new InternalRuntimePublicationPreparation(Publications(services, identity)).PrepareAsync(scenario.Commit, "tester", default);
            Assert.Null(published.Reason); Assert.Equal(2, published.Completed.Count);
            var actions = ConfiguredActions(services, deployment, identity);
            key = await actions.AcceptAsync(scenario.Commit, RuntimeSubject, deployment.Contract.Action, "configured", default);
            payload = (await actions.HistoryAsync(key, default))!.Intent.Payload;
            var projection = DeploymentIntents.Decode(payload).Target;
            ExactPortsAndProbes(projection);
            Assert.Equal(initial ? "250m" : null, projection.Resources!.Requests!.Cpu);
            Assert.Equal(initial ? "128Mi" : "64Mi", projection.Resources.Requests.Memory);
            var runtime = projection.Runtime!;
            var bootstrap = Haby.Configuration.Contracts.RuntimeBootstrapCodec.Decode(runtime.Bootstrap);
            Assert.Equal(binding.ToString("D"), bootstrap.BindingId);
            Assert.Equal(new[] { "settings", "z-last" }, bootstrap.Documents.Keys);
            Assert.Equal(InternalActionOutcome.Confirmed, (await actions.ExecuteAsync(key, default)).Outcome);
            var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            var codec = new Haby.Kubernetes.Contracts.KubernetesPlacementCodec();
            var later = codec.Decode("""{"apiVersion":"haby.dev/v1alpha1","kind":"KubernetesPlacement","metadata":{"name":"later","revision":1},"spec":{"namespace":"test","runtimeConfiguration":{"endpoint":"https://changed.example/","tls":{"mode":"system"}}}}"""u8.ToArray());
            var alias = ProviderAlias.Create("kubernetes.primary");
            var reference = new PlacementRevisionKey(scenario.Environment, alias, later.Name, later.Revision);
            await new PostgreSqlPlacementRevisionStore(contexts, new PlacementCodecs([codec])).CompareAndCreateAsync(reference, later, new("tester", DateTimeOffset.UtcNow), default);
            var selections = new PostgreSqlPlacementSelectionStore(contexts, new PlacementCodecs([codec])); var target = PlacementSelectionTarget.Create("environment", "", "", "");
            var old = (await selections.FindAsync(scenario.Environment, alias, target, default))!;
            await selections.ApplyAsync(target, reference, new PlacementSelectionPrecondition.ExpectedToken(old.Token), new("tester", DateTimeOffset.UtcNow, null), default);
        }
        var restored = await RestoreRuntimeCatalog(scenario.Connection);
        await using var restarted = InternalServices(restored, scenario.Time);
        var replay = ConfiguredActions(restarted, deployment, identity);
        Assert.Equal(key, await replay.AcceptAsync(scenario.Commit, RuntimeSubject, deployment.Contract.Action, "configured", default));
        Assert.Equal(payload, (await replay.HistoryAsync(key, default))!.Intent.Payload);
        var confirmed = DeploymentIntents.DecodeReceipt((await replay.HistoryAsync(key, default))!.Output!.Payload);
        Assert.Equal(DeploymentIntents.Decode(payload).Target.Resources, confirmed.Projection.Resources);
        ExactPortsAndProbes(confirmed.Projection);
        Assert.Equal(InternalActionOutcome.Confirmed, (await replay.ExecuteAsync(key, default)).Outcome);
        Assert.Equal(1, deployment.Writes); Assert.Equal(1, deployment.Reads); Assert.Equal(1, identity.Writes);
        await using var verify = await restarted.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(binding, (await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync()).Id);
        Assert.Equal(new[] { "deployment", "runtime-identity" }, await verify.OwnedObjects.AsNoTracking().OrderBy(x => x.Role).Select(x => x.Role).ToArrayAsync());
        Assert.Equal(2, await verify.RuntimePublicationReceipts.CountAsync());
        Assert.Equal(initial ? null : (long?)1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
    }

    [Fact]
    public Task Required_authority_after_result_fixture_reaches_original_assertions_without_reentrant_gate() =>
        Required_authority_blocks_new_submission_but_cannot_erase_an_already_dispatched_receipt("after-result");

    [Theory]
    [InlineData("missing")]
    [InlineData("before-intent")]
    [InlineData("before-intent-first")]
    [InlineData("before-intent-binding")]
    [InlineData("before-marker")]
    [InlineData("before-marker-binding")]
    [InlineData("after-marker")]
    [InlineData("after-result")]
    public async Task Required_authority_blocks_new_submission_but_cannot_erase_an_already_dispatched_receipt(string boundary)
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e, secondDocument: true));
        var identity = new IdentityFixture(); var deployment = new ConfiguredSubmissionFixture();
        await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, identity).PrepareAsync(scenario.Commit, default);
        var publication = Publications(services, identity);
        var requests = await publication.PreparationRequestsAsync(scenario.Commit, "tester", default);
        if (boundary != "missing") await new InternalRuntimePublicationPreparation(publication).PrepareAsync(scenario.Commit, "tester", default);
        var requiredIndex = boundary.EndsWith("-first", StringComparison.Ordinal) ? 0 : 1;
        var bindingRevoke = boundary.EndsWith("-binding", StringComparison.Ordinal);
        using var caseDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        async Task<T> RunFixtureAsync<T>(Func<CancellationToken, ValueTask<T>> operation, TimeSpan bound)
        {
            using var operationDeadline = CancellationTokenSource.CreateLinkedTokenSource(caseDeadline.Token);
            var pending = operation(operationDeadline.Token).AsTask();
            try { return await pending.WaitAsync(bound); }
            catch (TimeoutException)
            {
                operationDeadline.Cancel();
                caseDeadline.Cancel();
                try { await pending.WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (TimeoutException) { throw new TimeoutException("Fixture operation did not drain after cancellation; cleanup is unconfirmed."); }
                catch { /* The canceled operation has drained; retain the primary timeout. */ }
                throw;
            }
        }
        async Task RevokeRequired(bool ownsDeploymentGate = false)
        {
            var current = (await publication.ReadAsync(requests[requiredIndex].Key, caseDeadline.Token))!;
            var request = bindingRevoke
                ? requests[requiredIndex] with { Key = "binding-revoke", Operation = RuntimePublicationOperation.RevokeBinding,
                    Revision = null, ExpectedToken = current.CurrentBinding.Token, Origin = null }
                : Revoke(requests[requiredIndex], current.CurrentPermission!.Token);
            // Fault hooks execute inside the existing deployment gate. Only that fixture
            // seam calls the owner-held core; ordinary calls retain public serialization.
            if (ownsDeploymentGate) await publication.ApplyCoreAsync(request, caseDeadline.Token);
            else await publication.ApplyAsync(request, caseDeadline.Token);
        }
        if (boundary == "after-result")
        {
            var gate = services.GetRequiredService<DurableOperationSerialization>();
            var entered = false;
            await RunFixtureAsync(outerToken => gate.RunDeploymentAsync(scenario.Commit.DeploymentId, async () =>
            {
                using var canceledWaiter = CancellationTokenSource.CreateLinkedTokenSource(outerToken);
                var oldFixture = gate.RunDeploymentAsync(scenario.Commit.DeploymentId,
                    () => { entered = true; return ValueTask.FromResult(true); }, canceledWaiter.Token).AsTask();
                Assert.False(oldFixture.IsCompleted);
                Assert.False(entered);
                canceledWaiter.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => oldFixture).WaitAsync(TimeSpan.FromSeconds(5));
                Assert.False(entered);
                return true;
            }, outerToken), TimeSpan.FromSeconds(10));
        }
        if (boundary.StartsWith("before-intent", StringComparison.Ordinal)) await RevokeRequired();
        var actions = ConfiguredActions(services, deployment, identity, point =>
        {
            if (point == (boundary == "after-marker" ? InternalActionFault.AfterMarkerCommit : InternalActionFault.AfterExternalResult) &&
                boundary is "after-marker" or "after-result") RevokeRequired(ownsDeploymentGate: true).GetAwaiter().GetResult();
        });
        if (boundary == "missing" || boundary.StartsWith("before-intent", StringComparison.Ordinal))
            await Assert.ThrowsAsync<InvalidDataException>(async () => await actions.AcceptAsync(scenario.Commit, RuntimeSubject, deployment.Contract.Action, "configured", default));
        else
        {
            var key = await actions.AcceptAsync(scenario.Commit, RuntimeSubject, deployment.Contract.Action, "configured", default);
            if (boundary.StartsWith("before-marker", StringComparison.Ordinal))
            {
                await RevokeRequired();
                await Assert.ThrowsAsync<InvalidDataException>(async () => await actions.ExecuteAsync(key, default));
                Assert.Empty((await actions.HistoryAsync(key, default))!.Attempts);
            }
            else
            {
                Assert.Equal(InternalActionOutcome.Confirmed, (await RunFixtureAsync(token => actions.ExecuteAsync(key, token), TimeSpan.FromSeconds(35))).Outcome);
                Assert.Equal(InternalActionOutcome.Confirmed, (await RunFixtureAsync(token => ConfiguredActions(services, deployment, identity).ExecuteAsync(key, token), TimeSpan.FromSeconds(35))).Outcome);
                Assert.Equal(1, deployment.Writes);
            }
        }
        if (boundary == "missing" || boundary.StartsWith("before-", StringComparison.Ordinal)) Assert.Equal(0, deployment.Writes);
        if (boundary != "missing")
        {
            Assert.Null(await publication.AuthorizeMetadataAsync(requests[requiredIndex].Binding, requests[requiredIndex].Revision!.Value, default));
            var replay = await publication.ApplyAsync(requests[requiredIndex], default);
            Assert.Equal("Revoked", bindingRevoke ? replay.CurrentBinding.Status : replay.CurrentPermission!.Status);
        }
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Null((await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
    }

    [Fact]
    public async Task Configured_submission_consumes_original_ApplicationLogin_evidence_without_serializing_material()
    {
        using var baseline = new RuntimeAuthenticationLoginScenario(fixture);
        var scenario = await baseline.PrepareMixedAsync();
        await using var services = ApplicationLoginScenario.Services(scenario.Connection, full: true, access: true, internalActions: true);
        await ConfigurationPreparation(services, rendering: Haby.PostgreSql.PostgreSqlConnectionRendering.CreateCatalog(),
            formatters: Haby.PostgreSql.PostgreSqlConnectionRendering.FormatterCatalog()).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        var identity = new IdentityFixture();
        await IdentityPreparation(services, identity).PrepareAsync(scenario.Commit, default);
        await new InternalRuntimePublicationPreparation(Publications(services, identity)).PrepareAsync(scenario.Commit, "tester", default);
        var deployment = new ConfiguredSubmissionFixture(); var actions = ConfiguredActions(services, deployment, identity);
        var key = await actions.AcceptAsync(scenario.Commit, RuntimeSubject, deployment.Contract.Action, "configured", default);
        Assert.Equal(InternalActionOutcome.Confirmed, (await actions.ExecuteAsync(key, default)).Outcome);
        var history = (await actions.HistoryAsync(key, default))!;
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var version = await verify.GeneratedCredentialSlots.Select(x => x.VersionId).SingleAsync();
        var material = await verify.SecretPayloads.AsNoTracking().Where(x => x.SecretVersionId == version).Select(x => x.Bytes).SingleAsync();
        try
        {
            var forbidden = System.Text.Encoding.UTF8.GetString(material);
            var source = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.Generation == scenario.Commit.Generation.Value);
            foreach (var payload in new[] { history.Intent.Payload, history.Output!.Payload, source.ProviderInputsJson, source.ConfigurationJson, source.GraphJson,
                DeploymentObjects.Read(DeploymentObjects.Create(DeploymentIntents.Decode(history.Intent.Payload))).ToJsonString() })
                Assert.DoesNotContain(forbidden, payload, StringComparison.Ordinal);
            Assert.Equal(1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(material); }
    }

    [Fact]
    public async Task Configured_lost_response_restarts_observation_only_even_after_permission_revoke()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e, secondDocument: true));
        var identity = new IdentityFixture(); var deployment = new ConfiguredSubmissionFixture { LoseResponse = true }; DurableOperationKey key;
        await using (var services = InternalServices(scenario.Connection, scenario.Time))
        {
            await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
            await IdentityPreparation(services, identity).PrepareAsync(scenario.Commit, default);
            var publication = Publications(services, identity);
            var batch = await new InternalRuntimePublicationPreparation(publication).PrepareAsync(scenario.Commit, "tester", default);
            var actions = ConfiguredActions(services, deployment, identity);
            key = await actions.AcceptAsync(scenario.Commit, RuntimeSubject, deployment.Contract.Action, "configured", default);
            Assert.Equal(InternalActionOutcome.Uncertain, (await actions.ExecuteAsync(key, default)).Outcome);
            var first = batch.Completed[0];
            await publication.ApplyAsync(Revoke(first.Receipt.Request, first.CurrentPermission!.Token), default);
        }
        await using var restarted = InternalServices(scenario.Connection, scenario.Time);
        var recovered = ConfiguredActions(restarted, deployment, identity);
        Assert.Equal(InternalActionOutcome.Confirmed, (await recovered.RecoverByObservationAsync(key, default)).Outcome);
        var history = (await recovered.HistoryAsync(key, default))!;
        Assert.Equal(1, deployment.Writes); Assert.Equal(1, deployment.Reads);
        Assert.Equal(nameof(DurableAttemptOutcome.Uncertain), Assert.Single(history.Attempts).Outcome);
        Assert.True(Assert.Single(history.Observations).Confirmed);
    }
}
