using System.Collections.Concurrent;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Configuration.Contracts;
using Haby.Application;
using Haby.Kubernetes;
using Haby.Persistence.PostgreSql;
using Haby.Operator.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class OperatorHostIntegrationTests
{
    private static async Task ReferenceWorkloadPreparation(ManifestOperator.ManifestOperatorClient client, string connection,
        DurableCommitSummary baseline, PublicReferenceFailureDiagnostics diagnostic)
    {
        // Real stock Kubernetes transport against an explicitly synthetic HTTP backend.
        // No internal constructor, registry replacement or additional Kubernetes hook is used.
        using var issuedCertificate = Certificate();
        var pfx = issuedCertificate.Export(X509ContentType.Pkcs12);
        using var certificate = X509CertificateLoader.LoadPkcs12(pfx, null, X509KeyStorageFlags.DefaultKeySet);
        CryptographicOperations.ZeroMemory(pfx);
        await diagnostic.RunAsync(async cleanup =>
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listener => listener.UseHttps(certificate)));
            var backend = builder.Build();
            cleanup(() => backend.DisposeAsync());
            cleanup(async () => await backend.StopAsync());
            var accounts = new ConcurrentDictionary<string, string>();
            var externalWrites = 0;
            var calls = new ConcurrentQueue<string>();
            backend.Run(async context =>
            {
                context.Response.ContentType = "application/json";
                var path = context.Request.Path.Value!;
                calls.Enqueue(context.Request.Method + " " + path);
                string? reply = null;
                if (path.EndsWith("/selfsubjectreviews", StringComparison.Ordinal))
                    reply = """{"apiVersion":"authentication.k8s.io/v1","kind":"SelfSubjectReview","status":{"userInfo":{"username":"sample-operator","groups":["system:authenticated"]}}}""";
                else if (path.EndsWith("/selfsubjectaccessreviews", StringComparison.Ordinal))
                    reply = """{"apiVersion":"authorization.k8s.io/v1","kind":"SelfSubjectAccessReview","status":{"allowed":true}}""";
                else if (path == "/api/v1/namespaces/test")
                    reply = """{"apiVersion":"v1","kind":"Namespace","metadata":{"name":"test","uid":"namespace-test"},"status":{"phase":"Active"}}""";
                else if (path.StartsWith("/api/v1/namespaces/test/serviceaccounts", StringComparison.Ordinal))
                {
                    if (context.Request.Method == "POST")
                    {
                        var account = (await JsonNode.ParseAsync(context.Request.Body))!;
                        account["metadata"]!["uid"] = Guid.NewGuid().ToString();
                        account["metadata"]!["resourceVersion"] = "1";
                        reply = account.ToJsonString();
                        accounts["/api/v1/namespaces/test/serviceaccounts/" + account["metadata"]!["name"]!.GetValue<string>()] = reply;
                        Interlocked.Increment(ref externalWrites);
                    }
                    else if (!accounts.TryGetValue(path, out reply))
                    { context.Response.StatusCode = 404; reply = """{"kind":"Status","apiVersion":"v1","status":"Failure","reason":"NotFound","code":404}"""; }
                }
                // Refuse the Deployment phase: this case qualifies preparation, never rollout.
                if (reply is null) { context.Response.StatusCode = 403; reply = """{"kind":"Status","apiVersion":"v1","status":"Failure","reason":"Forbidden","code":403}"""; }
                await context.Response.WriteAsync(reply);
            });
            await backend.StartAsync();
            Assert.Equal(SecretStatus.Created, (await client.CreateSecretAsync(new()
            {
                Environment = "pilot",
                Name = "runtime-admin",
                RequestId = Guid.NewGuid().ToString(),
                Material = ByteString.CopyFromUtf8("sample-kubernetes-test-token")
            })).Status);
            diagnostic.At(PublicReferenceCheckpoint.ProviderPreflight);
            var declaration = JsonNode.Parse("""
                {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"runtime","environment":"pilot"},"spec":{
                "revision":1,"providerKind":"kubernetes/v1","configurationContract":"haby.kubernetes.connection/v1","implementationId":"haby.kubernetes/v1",
                "properties":{"endpoint":"https://127.0.0.1/","tls":{"mode":"insecure"}},"secretRefs":{"bearer-token":{"secretName":"runtime-admin","version":1}}}}
                """u8)!;
            declaration["spec"]!["properties"]!["endpoint"] = backend.Urls.Single();
            Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(declaration.ToJsonString()) })).Status);
            var aliasResult = await client.SetProviderAliasAsync(new()
            { Environment = "pilot", Alias = "kubernetes.primary", ExpectedAbsent = true, Target = new() { Name = "runtime", Revision = 1 } });
            Assert.True(aliasResult.Status == ProviderAccessStatus.Changed,
                "Synthetic Kubernetes alias: " + aliasResult.Status + "/" + aliasResult.Preflight + "/" + aliasResult.ConnectionDiagnostic + "; calls=" + string.Join(';', calls));
            var placement = """
                {"apiVersion":"haby.dev/v1alpha1","kind":"KubernetesPlacement","metadata":{"name":"standard","revision":1},"spec":{
                "namespace":"test","runtimeConfiguration":{"endpoint":"https://configuration.example.invalid/","tls":{"mode":"system"}}}}
                """;
            Assert.Equal(PlacementStatus.Created, (await client.ImportPlacementAsync(new() { Environment = "pilot", ProviderAlias = "kubernetes.primary", Payload = ByteString.CopyFromUtf8(placement) })).Status);
            Assert.Equal(PlacementSelectionStatus.Created, (await client.ApplyPlacementSelectionAsync(new()
            {
                Environment = "pilot",
                ProviderAlias = "kubernetes.primary",
                PlacementName = "standard",
                Revision = 1,
                Target = new() { Kind = "environment" },
                ExpectedAbsence = true
            })).Status);
            var envelope = ReferenceEnvelope("reference-consumer");
            envelope["applicationVersion"] = "2";
            foreach (var component in envelope["manifest"]!["spec"]!["components"]!.AsObject())
                component.Value!["workloads"] = JsonNode.Parse("""
                    {"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{"image":{"reference":"registry.example/app:v1"},"configuration":{"documents":["settings"]}}}}
                    """u8);
            var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
            var request = ReferenceChange(imported.Created.Revision.Reference);
            request.Precondition = PlanningPrecondition.ExpectedGeneration;
            request.ExpectedGeneration = baseline.Generation;
            var before = await ReferenceSnapshot(connection);
            var changed = request.Clone(); changed.Acquisitions.References[0].Input.Json = "{\"Identity\":\"another-service\"}";
            Assert.Equal(PlanningStatus.UnsupportedShape, (await client.CreatePlanAsync(changed)).Status);
            Assert.Equal(before, await ReferenceSnapshot(connection));
            var initial = request.Clone(); initial.Precondition = PlanningPrecondition.ExpectedAbsence; initial.ClearExpectedGeneration();
            Assert.Equal(PlanningStatus.PlanStale, (await client.CreatePlanAsync(initial)).Status);
            var fresh = envelope.DeepClone();
            fresh["manifest"]!["metadata"]!["id"] = "initial-reference-workload";
            var freshRevision = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(fresh.ToJsonString()) });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, freshRevision.OutcomeCase);
            Assert.Equal(PlanningStatus.PlanInputUnavailable, (await client.CreatePlanAsync(ReferenceChange(freshRevision.Created.Revision.Reference))).Status);
            foreach (var fault in new[] { "removal", "provider" })
            {
                var refusedEnvelope = envelope.DeepClone();
                refusedEnvelope["applicationVersion"] = fault == "removal" ? "3" : "4";
                if (fault == "removal")
                {
                    refusedEnvelope["manifest"]!["spec"]!["resources"]!.AsObject().Remove("right");
                    refusedEnvelope["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["service"]!["target"]!["resourceRef"] = "left";
                }
                else refusedEnvelope["manifest"]!["spec"]!["resources"]!["left"]!["providerRef"] = "kubernetes.primary";
                var refusedRevision = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(refusedEnvelope.ToJsonString()) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, refusedRevision.OutcomeCase);
                var refusal = ReferenceChange(refusedRevision.Created.Revision.Reference);
                if (fault == "removal") refusal.Acquisitions.References.RemoveAt(1);
                refusal.Precondition = PlanningPrecondition.ExpectedGeneration;
                refusal.ExpectedGeneration = baseline.Generation;
                Assert.Equal(fault == "provider" ? PlanningStatus.ReferenceNotSupported : PlanningStatus.UnsupportedShape,
                    (await client.CreatePlanAsync(refusal)).Status);
            }
            Assert.Equal(before, await ReferenceSnapshot(connection));
            diagnostic.At(PublicReferenceCheckpoint.PlanCommit);
            var planned = await client.CreatePlanAsync(request);
            Assert.Equal(PlanningStatus.Planned, planned.Status);
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = planned.Plan.PlanId })).Status);
            var committed = await client.CommitPlanAsync(new() { PlanId = planned.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, committed.Status);
            long attempts, outputs;
            await using (var read = ReferenceReadContext(connection))
            { attempts = await read.DurableOperationAttempts.CountAsync(x => x.OperationId == "left-reference" || x.OperationId == "right-reference"); outputs = await read.OperationOutputs.CountAsync(x => x.Contract == "sample.access/v1"); }
            var exact = new GenerationRequest { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation };
            var beforeExecution = await client.SubmitGenerationAsync(exact);
            Assert.Equal("execution-not-admitted", beforeExecution.Reason);
            var wrongGeneration = exact.Clone();
            wrongGeneration.Generation++;
            var refusedExecution = await client.ExecuteGenerationAsync(wrongGeneration);
            Assert.Equal(GenerationExecutionStatus.NotFound, refusedExecution.Status);
            Assert.False(refusedExecution.HasExecutionId);
            Assert.Equal(0, externalWrites);
            var admitted = await client.ExecuteGenerationAsync(exact);
            Assert.True(admitted.HasExecutionId);
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, admitted.Status);
            Assert.Equal(exact.DeploymentId, admitted.Progress.DeploymentId);
            Assert.Equal(exact.Generation, admitted.Progress.Generation);
            Assert.Equal(baseline.Generation, admitted.Progress.AppliedGeneration);
            Assert.Equal(0, externalWrites);
            var submissions = 0;
            var replies = await ReferencePreparationContinuation.RunAsync(exact, committed.Commit, imported.Created.Revision.Reference, baseline.Generation,
                input =>
                {
                    diagnostic.At(submissions++ == 0 ? PublicReferenceCheckpoint.Submit : PublicReferenceCheckpoint.PreparationContinuation);
                    return client.SubmitGenerationAsync(input).ResponseAsync;
                }, async input =>
                {
                    diagnostic.At(PublicReferenceCheckpoint.PreparationInspection);
                    diagnostic.Predicate(ReferencePreparationPredicate.InspectionWriteBound, actualCount: externalWrites, expectedCount: 2, flag: externalWrites is >= 0 and <= 2);
                    Assert.InRange(externalWrites, 0, 2);
                    diagnostic.Predicate(ReferencePreparationPredicate.InspectionRpc);
                    var inspected = await client.GetGenerationAsync(input);
                    diagnostic.Predicate(ReferencePreparationPredicate.InspectionReplyReceived, flag: true);
                    return inspected;
                }, (reply, attempt) =>
                {
                    diagnostic.At(attempt == 1 ? PublicReferenceCheckpoint.PreparationFirstResult : PublicReferenceCheckpoint.PreparationContinuationResult);
                    diagnostic.Observe(reply, externalWrites);
                }, diagnostic, input => ReferencePreparationCatalog.ReadAsync(connection, input, committed.Commit, imported.Created.Revision.Reference, diagnostic));
            // First is an independent snapshot; its safe observation is never overwritten by a continuation.
            var firstSubmission = replies.First;
            var prepared = replies.Final;
            Assert.NotSame(firstSubmission, prepared);
            diagnostic.At(PublicReferenceCheckpoint.PreparationResult);
            Assert.True(prepared.Stage == "Deployment", "Preparation: " + prepared.Outcome + "/" + prepared.Stage + "/" + prepared.Reason + "; writes=" + externalWrites + "; calls=" + string.Join(';', calls));
            // Preparation must be complete. The deliberately unsupported Deployment backend may
            // refuse immediately or close through the stock bounded request budget; neither proves rollout.
            Assert.Contains(prepared.Outcome, new[] { "stopped", "cancelled" });
            Assert.Equal(2, externalWrites); // Only synthetic ServiceAccount preparation, no Deployment write.
            Assert.All(prepared.Progress.Members, x => Assert.Equal("prepared", x.Documents));
            diagnostic.At(PublicReferenceCheckpoint.PreparationPostconditions);
            await using (var verify = ReferenceReadContext(connection))
            {
                Assert.Equal(attempts, await verify.DurableOperationAttempts.CountAsync(x => x.OperationId == "left-reference" || x.OperationId == "right-reference"));
                Assert.Equal(outputs, await verify.OperationOutputs.CountAsync(x => x.Contract == "sample.access/v1"));
                Assert.Equal(4, await verify.ResourceManagement.CountAsync());
                Assert.Equal(2, await verify.SecretPayloads.CountAsync());
                Assert.Empty(await verify.GeneratedCredentialSlots.AsNoTracking().ToArrayAsync());
                Assert.Equal(6, await verify.ConfigurationSharedUses.CountAsync());
                Assert.Equal(2, await verify.WorkloadConfigurationRecipients.CountAsync());
                Assert.Equal(2, await verify.RuntimeIdentityBindings.CountAsync(x => x.Status == "Prepared"));
                Assert.Equal(2, await verify.RuntimeConfigurationPermissions.CountAsync(x => x.Status == "Published"));
            }
        });
    }
}

public sealed partial class SharedReferenceDeliveryTests
{
    [Fact]
    public Task Public_managed_Workload_can_plan_removing_one_of_two_References() =>
        CheckReferenceChangesAsync(addComponents: false);

    [Fact]
    public Task Public_release_adds_components_with_Reference_retirement_and_reintroduction() =>
        CheckReferenceChangesAsync(addComponents: true);

    [Fact]
    public Task Public_release_changes_References_without_a_shared_Workload() =>
        CheckReferenceChangesAsync(addComponents: false, replace: true);

    [Fact]
    public Task Public_last_release_detaches_a_Reference_before_fresh_return() =>
        CheckReferenceChangesAsync(addComponents: false, replace: true, empty: true);

    [Fact]
    public Task Public_last_release_detaches_all_References_before_fresh_return() =>
        CheckReferenceChangesAsync(addComponents: false, replace: true, empty: true, detachAll: true);

    private async Task CheckReferenceChangesAsync(bool addComponents, bool replace = false, bool empty = false, bool detachAll = false)
    {
        var scenario = await Database();
        var baseline = await Confirm(scenario);

        await using var planning = new WorkloadPlanAbsenceFixture();
        await planning.StartAsync();
        planning.ExpectMissing("/apis/apps/v1/namespaces/test/deployments/reference-consumer-worker-main");
        planning.ExpectMissing("/api/v1/namespaces/test/serviceaccounts/reference-consumer-worker-main");
        await using (var setup = Services(scenario.Connection, scenario.Boundary))
            await PostgreSqlPairImportTests.ArrangeWorkloadProvider(setup, scenario.Environment, planning);

        var workload = DurableDeploymentPlanningTests.ImportedWorkloadHandlers(distinctOwnedUids: addComponents || replace, distinctAccounts: replace);
        var retirementReads = new DurableDeploymentPlanningTests.SupersededGenerationReads();
        var reacquisitionReads = new DurableDeploymentPlanningTests.SupersededGenerationReads();
        async Task<Microsoft.AspNetCore.Builder.WebApplication> StartHostAsync() => await DeliveryHost(scenario, null, configure: services =>
        {
            services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(retirementReads, reacquisitionReads));
            services.AddSingleton<InternalDurableActions>(provider => new(
                provider.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(),
                [workload.Create, workload.Identity, workload.Update],
                provider.GetServices<IProviderConfigurationCodec>(), provider.GetServices<IExternalOperationOutputContract>(),
                provider.GetRequiredService<DurableActionAdmission>(), provider.GetRequiredService<DurableOperationSerialization>(),
                provider.GetRequiredService<TimeProvider>(), configurationPreparation: provider.GetRequiredService<InternalWorkloadConfiguration>(),
                reuseVerifiers: provider.GetServices<IDurableResourceReuseVerifier>(),
                deletionRegistrations: provider.GetServices<IInternalDeletionHandler>()));
        });
        await using var host = await StartHostAsync();
        var database = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var unmanagedSelector = new ConfigurationDocumentRequest
        {
            Environment = "pilot",
            ApplicationId = "reference-consumer",
            ComponentId = "worker",
            DocumentId = "settings",
            Generation = baseline.Generation.Value
        };
        var materialized = await client.MaterializeConfigurationAsync(unmanagedSelector);
        Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, materialized.Status);
        var unmanaged = await client.CreateConfigurationAccessAsync(new() { Selector = unmanagedSelector });
        Assert.Equal(ConfigurationAccessStatus.Created, unmanaged.Status);
        var envelope = Declaration("reference-consumer");
        envelope["applicationVersion"] = "managed";
        var spec = envelope["manifest"]!["spec"]!;
        var worker = spec["components"]!["worker"]!;
        worker["workloads"] = JsonNode.Parse("""
            {"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{"image":{"reference":"registry.example/app:v1"},"configuration":{"documents":["settings"]}}}}
            """u8);
        var initial = await ProposeAsync(baseline.Generation.Value);
        Assert.Equal(PlanningStatus.Planned, initial.Status);
        var committed = await client.CommitPlanAsync(new() { PlanId = initial.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, committed.Status);
        var generation = new GenerationRequest { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(generation)).Status);
        var submitted = await client.SubmitGenerationAsync(generation);
        Assert.True(submitted.Outcome == "submitted", $"{submitted.Outcome}/{submitted.Stage}/{submitted.Reason}");
        var ready = await client.WaitGenerationAsync(new()
        {
            DeploymentId = generation.DeploymentId,
            Generation = generation.Generation,
            RequestId = "reference-removal-baseline",
            Settings = new() { MaximumRounds = 1 }
        });
        Assert.True(ready.CurrentApplied);
        Assert.True(ready.RetirementCompleted);
        Assert.Equal(generation.Generation, ready.AppliedGeneration);

        void AddComponent(string name)
        {
            if (!addComponents) return;
            planning.ExpectMissing("/apis/apps/v1/namespaces/test/deployments/reference-consumer-" + name + "-main");
            spec["components"]![name] = JsonNode.Parse("""
                {"workloads":{"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{"image":{"reference":"registry.example/peer:v1"}}}}}
                """u8);
        }

        AddComponent("consumer");
        envelope["applicationVersion"] = "remove-right";
        Assert.True(spec["resources"]!.AsObject().Remove("right"));
        worker["bindings"]!["service"]!["target"]!["resourceRef"] = "left";
        var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
        var originalAssociations = await AssociationsAsync();
        Assert.Equal(2, originalAssociations.Count);
        var oldTarget = await RuntimeTargetAsync(generation.Generation);
        await DeliverAsync(oldTarget);
        var deployed = worker["workloads"]!.DeepClone();
        var api = spec["components"]!["api"]!;
        if (replace)
        {
            Assert.True(worker.AsObject().Remove("workloads"));
            if (!empty)
            {
                api["workloads"] = deployed.DeepClone();
                planning.ExpectMissing("/apis/apps/v1/namespaces/test/deployments/reference-consumer-api-main");
                planning.ExpectMissing("/api/v1/namespaces/test/serviceaccounts/reference-consumer-api-main-runtime");
            }
            if (detachAll)
            {
                Assert.True(spec.AsObject().Remove("resources"));
                Assert.True(api.AsObject().Remove("bindings"));
                Assert.True(worker.AsObject().Remove("bindings"));
            }
            await StageAsync();
        }
        Assert.Equal(PlanningStatus.UnsupportedShape, (await ProposeAsync(generation.Generation)).Status);
        await client.RevokeConfigurationAccessAsync(new() { GrantId = unmanaged.Grant.GrantId });

        if (replace)
        {
            var retired = await TransitionAsync(generation.Generation, oldTarget, null);
            var prior = empty ? null : await RuntimeTargetAsync(retired, "api");
            if (prior is not null)
            {
                await DeliverAsync(prior);
                await StageAsync();
                Assert.True(api.AsObject().Remove("workloads"));
            }
            envelope["applicationVersion"] = "restore-right";
            var original = Declaration("reference-consumer")["manifest"]!["spec"]!;
            var returningInputs = ReferenceInput();
            if (detachAll)
            {
                spec["resources"] = original["resources"]!.DeepClone();
                api["bindings"] = original["components"]!["api"]!["bindings"]!.DeepClone();
                worker["bindings"] = original["components"]!["worker"]!["bindings"]!.DeepClone();
                var left = returningInputs.References.Single().Clone();
                left.Resource = "left";
                returningInputs.References.Insert(0, left);
            }
            else
            {
                spec["resources"]!["right"] = original["resources"]!["right"]!.DeepClone();
                worker["bindings"]!["service"]!["target"]!["resourceRef"] = "right";
            }
            worker["workloads"] = deployed;
            var returnedGeneration = await TransitionAsync(retired, prior, returningInputs);
            var fresh = await RuntimeTargetAsync(returnedGeneration);
            Assert.NotEqual(oldTarget.BindingId, fresh.BindingId);
            Assert.NotEqual(oldTarget.RevisionId, fresh.RevisionId);
            await DeliverAsync(fresh);
            Assert.Null(await RuntimePublicationAuthorization.AuthorizeAsync(database,
                Guid.Parse(oldTarget.BindingId), Guid.Parse(oldTarget.RevisionId), default));
            return;
        }

        async Task StageAsync()
        {
            await using var read = await database.CreateDbContextAsync();
            var account = RuntimeIdentityCodec.Receipt((await read.OwnedObjects.AsNoTracking().SingleAsync(row =>
                row.Role == RuntimeIdentityCodec.Role)).Payload);
            await DurableDeploymentPlanningTests.StageRemovalAsync(read, planning, account);
        }

        async Task<long> TransitionAsync(long expected, DeliverRuntimeConfigurationRequest? departing, DirectPlanAcquisitions? input)
        {
            var options = api["bindings"]?["service"]?["options"];
            var version = envelope["applicationVersion"]!.GetValue<string>();
            envelope["applicationVersion"] = version + "-drift";
            if (detachAll) api["displayName"] = "Changed";
            else options!["consumer"] = 1;
            var writes = workload.CreateWrites();
            Assert.Equal(PlanningStatus.UnsupportedShape, (await ProposeAsync(expected, input)).Status);
            Assert.Equal(writes, workload.CreateWrites());
            Assert.Equal(0, workload.UpdateWrites());
            planning.AssertWithdrawal();
            envelope["applicationVersion"] = version;
            if (detachAll) Assert.True(api.AsObject().Remove("displayName"));
            else options!["consumer"] = 0;
            var proposal = await ProposeAsync(expected, input);
            Assert.Equal(PlanningStatus.Planned, proposal.Status);
            var plan = proposal.Plan;
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = plan.PlanId })).Status);
            var creating = input is not null || !empty;
            Assert.Equal((creating ? 1 : 0) + (departing is null ? 0 : 1), plan.WorkloadDescription.Items.Count);
            Assert.Equal(creating ? 1 : 0, plan.WorkloadDescription.Items.Count(x => x.Release.Action == WorkloadReleaseAction.Create));
            Assert.Equal(departing is null ? 0 : 1, plan.WorkloadDescription.Items.Count(x => x.Release.Action == WorkloadReleaseAction.Delete));
            if (detachAll) Assert.Empty(plan.ReusedResources);
            else Assert.Equal("left", Assert.Single(plan.ReusedResources).ResourceId);
            if (input is null)
            {
                Assert.Equal(detachAll ? 2 : 1, plan.RetiringReferences.Count);
                foreach (var item in plan.RetiringReferences)
                    Assert.Equal(originalAssociations[item.ResourceId].ToString(), item.ManagementId);
                Assert.Contains(plan.RetiringReferences, item => item.ResourceId == "right");
                Assert.Empty(plan.Operations);
            }
            else
            {
                Assert.Empty(plan.RetiringReferences);
                Assert.Equal(input.References.Count, plan.Operations.Count);
            }
            var acceptedPlan = await client.CommitPlanAsync(new() { PlanId = plan.PlanId });
            Assert.Equal(CommitStatus.Committed, acceptedPlan.Status);
            Assert.Equal(plan.WorkloadDescription, acceptedPlan.DesiredGeneration.WorkloadDescription);
            Assert.Equal(acceptedPlan.Commit, (await client.CommitPlanAsync(new() { PlanId = plan.PlanId })).Commit);
            var request = new GenerationRequest { DeploymentId = generation.DeploymentId, Generation = expected + 1 };
            if (detachAll)
            {
                await using var catalog = await database.CreateDbContextAsync();
                await using var snapshot = await catalog.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
                var desired = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == request.Generation);
                var accepted = DurableOperationGraphCodec.Decode(desired.GraphJson);
                if (input is not null)
                {
                    var currentHeads = await catalog.CurrentResourceManagement.AsNoTracking().ToArrayAsync();
                    Assert.Equal(2, currentHeads.Length);
                    var owner = await catalog.ApplicationDeployments.AsNoTracking().SingleAsync();
                    var returning = accepted.WorkloadUpdate!.Document.ReferenceReintroductions!;
                    Assert.Equal(2, returning.Length);
                    foreach (var item in returning)
                    {
                        var head = Assert.Single(currentHeads, row => row.Resource == item.Resource);
                        Assert.NotEqual(item.Association, head.Id);
                        Assert.Equal(desired.Generation, head.SourceGeneration);
                        var closed = await catalog.ResourceManagement.AsNoTracking().SingleAsync(row => row.Id == item.Association);
                        Assert.Equal(owner.AppliedGeneration, closed.RetirementGeneration);
                        Assert.Equal(item, await ReferenceRetirementAuthority.CompletedRetirementAsync(catalog, closed, expected, default));
                        closed.RetirementCheckpointHash = null;
                        Assert.Null(await ReferenceRetirementAuthority.CompletedRetirementAsync(catalog, closed, expected, default));
                    }
                }
                Assert.True(await ResourceContinuity.ValidateAsync(catalog, desired.DeploymentId, accepted, default));
                var inventory = accepted.WorkloadUpdate!.Document;
                var originals = inventory.ReferenceRetirements ?? inventory.ReferenceReintroductions!;
                Assert.Equal(2, originals.Length);
                var substituted = originals.Select((item, index) => item with { Association = originals[1 - index].Association }).ToArray();
                var altered = input is null ? inventory with { ReferenceRetirements = substituted } :
                    inventory with { ReferenceReintroductions = substituted };
                var swapped = new DurableOperationGraph(accepted.Nodes, accepted.ReusedResources, accepted.Baseline)
                    { Acquisitions = accepted.Acquisitions, ObservationGroups = accepted.ObservationGroups }
                    .WithWorkloadUpdate(new WorkloadUpdateInventory(altered));
                Assert.False(await ResourceContinuity.ValidateAsync(catalog, desired.DeploymentId, swapped, default));
            }
            var reads = scenario.Boundary.Observations;
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(request)).Status);
            Assert.Equal(reads + (input?.References.Count ?? 0), scenario.Boundary.Observations);
            planning.AssertWithdrawal();
            planning.AcceptWithdrawal = departing is not null;
            var result = await client.SubmitGenerationAsync(request);
            Assert.True(result.Outcome == "submitted", $"{result.Outcome}/{result.Stage}/{result.Reason}");
            if (departing is not null) await DeliverAsync(departing);
            if (input is null)
                Assert.Equal(originalAssociations.OrderBy(item => item.Key), (await AssociationsAsync()).OrderBy(item => item.Key));
            await using var resumed = await StartHostAsync();
            using var next = GrpcChannel.ForAddress(resumed.Urls.Single());
            var operating = OperatorTestCredentials.Client(next);
            var wait = new GenerationWaitRequest
            {
                DeploymentId = request.DeploymentId, Generation = request.Generation,
                RequestId = input is null ? "detach" : "reattach", Settings = new() { MaximumRounds = 1 }
            };
            var observed = await operating.WaitGenerationAsync(wait);
            Assert.True(observed.CurrentApplied && observed.RetirementCompleted);
            var repeated = await operating.WaitGenerationAsync(wait);
            Assert.True(repeated.Replayed && repeated.OriginalRequestApplied && !repeated.CurrentApplied);
            Assert.Equal(observed.RetirementId, repeated.RetirementId);
            var current = await AssociationsAsync();
            if (detachAll)
            {
                if (input is null) Assert.Empty(current);
                else Assert.NotEqual(originalAssociations["left"], current["left"]);
            }
            else Assert.Equal(originalAssociations["left"], current["left"]);
            if (input is null) Assert.Equal(detachAll ? 0 : 1, current.Count);
            else Assert.NotEqual(originalAssociations["right"], current["right"]);
            if (departing is not null)
            {
                var name = input is null ? "worker" : "api";
                planning.NextWithdrawal("/apis/apps/v1/namespaces/test/deployments/reference-consumer-" + name + "-main",
                    "/api/v1/namespaces/test/serviceaccounts/reference-consumer-" + name + "-main-runtime");
                Assert.Null(await RuntimePublicationAuthorization.AuthorizeAsync(database,
                    Guid.Parse(departing.BindingId), Guid.Parse(departing.RevisionId), default));
            }
            Assert.Equal(writes + (creating ? 1 : 0), workload.CreateWrites());
            Assert.Equal(0, workload.UpdateWrites());
            Assert.Equal(reads + (input?.References.Count ?? 0), scenario.Boundary.Observations);
            return request.Generation;
        }

        var removal = await ProposeAsync(generation.Generation, audit: retirementReads, measuredDeployment: generation.DeploymentId);
        Assert.Equal(PlanningStatus.Planned, removal.Status);
        if (addComponents)
        {
            Assert.Equal(new[] { WorkloadReleaseAction.Create, WorkloadReleaseAction.Update },
                removal.Plan.WorkloadDescription.Items.Select(item => item.Release.Action));
            Assert.Equal(1, workload.CreateWrites());
            Assert.Equal(0, workload.UpdateWrites());
            Assert.Equal(originalAssociations["right"], (await AssociationsAsync())["right"]);
            await DeliverAsync(oldTarget);
        }
        var retirement = Assert.Single(removal.Plan.RetiringReferences);
        Assert.Equal("right", retirement.ResourceId);
        Assert.Equal(originalAssociations["right"].ToString(), retirement.ManagementId);
        Assert.Equal("left", Assert.Single(removal.Plan.ReusedResources).ResourceId);
        Assert.Empty(removal.Plan.Operations);
        var accepted = await client.CommitPlanAsync(new() { PlanId = removal.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, accepted.Status);
        if (addComponents) Assert.Equal(removal.Plan.WorkloadDescription, accepted.DesiredGeneration.WorkloadDescription);
        var target = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
        await DeliverAsync(oldTarget);
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
        var replacement = await client.SubmitGenerationAsync(target);
        Assert.True(replacement.Outcome == "submitted", $"{replacement.Outcome}/{replacement.Stage}/{replacement.Reason}");
        workload.SetProgressDeadlineExceeded(true);
        var failed = await WaitAsync("failed-rollout");
        Assert.False(failed.CurrentApplied);
        Assert.Equal(addComponents ? 2 : 1, failed.Members.Count);
        Assert.Equal("progress-deadline", Assert.Single(failed.Members, item => item.Subject == "Workload/worker/main").Code);
        await DeliverAsync(oldTarget);
        workload.SetProgressDeadlineExceeded(false);
        workload.SetOldRecipients(1);
        await host.StopAsync();
        (Guid, Guid, Guid, string, string, string, Guid, string?)[] beforeRestart;
        await using (var before = await database.CreateDbContextAsync())
            beforeRestart = await ClaimsAsync(before);
        Assert.Equal(2, beforeRestart.Length);
        await using var restarted = await StartHostAsync();
        await using (var after = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            Assert.Equal(beforeRestart, await ClaimsAsync(after));
        using var restartedChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
        client = OperatorTestCredentials.Client(restartedChannel);
        delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(restartedChannel);
        var observing = WaitAsync("old-recipient");
        await DeliverAsync(oldTarget);
        var oneReady = await observing;
        Assert.True(oneReady.CurrentReady);
        Assert.False(oneReady.RetirementCompleted);
        Assert.Equal(generation.Generation, oneReady.AppliedGeneration);
        await DeliverAsync(oldTarget);
        Assert.Equal(originalAssociations["right"], (await AssociationsAsync())["right"]);
        workload.SetOldRecipients(0);
        retirementReads.MinimumGeneration = generation.Generation;
        retirementReads.Phase = "Wait";
        GenerationReadinessReply finished;
        try { finished = await WaitAsync("retired"); }
        finally { retirementReads.MinimumGeneration = 0; }
        Assert.True(finished.CurrentApplied);
        Assert.True(finished.RetirementCompleted);
        Assert.Equal(target.Generation, finished.AppliedGeneration);
        var surviving = Assert.Single(await AssociationsAsync());
        Assert.Equal("left", surviving.Key);
        Assert.Equal(originalAssociations["left"], surviving.Value);
        if (addComponents)
        {
            var trust = await restarted.Services.GetRequiredService<IRuntimeIdentityStore>()
                .ReadAsync(Guid.Parse(oldTarget.BindingId), default);
            Assert.NotNull(trust);
            Assert.False(trust.Revoked);
            Assert.Equal(Guid.Parse(oldTarget.BindingId), trust.Binding);
        }
        Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(() => DeliverAsync(oldTarget))).StatusCode);
        var currentTarget = await RuntimeTargetAsync(target.Generation);
        Assert.Equal(oldTarget.BindingId, currentTarget.BindingId);
        Assert.NotEqual(oldTarget.RevisionId, currentTarget.RevisionId);
        await DeliverAsync(currentTarget);
        Assert.Equal(ConfigurationAccessStatus.NotFound, (await client.CreateConfigurationAccessAsync(new() { Selector = unmanagedSelector })).Status);
        var repeated = await WaitAsync("retired");
        Assert.True(repeated.Replayed);
        Assert.True(repeated.OriginalRequestApplied);
        Assert.False(repeated.CurrentApplied);
        Assert.Equal(finished.RetirementId, repeated.RetirementId);
        Assert.Equal(finished.AppliedGeneration, repeated.AppliedGeneration);
        Assert.Equal(finished.Members, repeated.Members);
        Assert.Single(await AssociationsAsync());
        Assert.Equal(1, workload.UpdateWrites());
        await using var verify = await database.CreateDbContextAsync();
        Assert.Equal(2, await verify.ResourceManagement.CountAsync());
        var closed = await verify.ResourceManagement.AsNoTracking().SingleAsync(row => row.Id == originalAssociations["right"]);
        var peer = await verify.ResourceManagement.AsNoTracking().SingleAsync(row => row.Id == originalAssociations["left"]);
        var checkpoint = await verify.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == closed.Deployment && row.Generation == target.Generation && row.Stage == InitialRetirementCompletion.Stage);
        Assert.Equal(target.Generation, closed.RetirementGeneration);
        Assert.Equal(checkpoint.Id, closed.RetirementCheckpoint);
        Assert.Equal(checkpoint.EvidenceFingerprint, closed.RetirementCheckpointHash);
        Assert.Null(peer.RetirementCheckpoint);
        var closure = Assert.IsType<WorkloadReferenceRetirement>(await ReferenceRetirementAuthority.CompletedRetirementAsync(verify, closed, target.Generation, default));
        Assert.Equal(closed.Id, closure.Association);
        Assert.Equal(closed.RetirementEvidenceFingerprint, closure.EvidenceFingerprint);
        var originalCheckpoint = closed.RetirementCheckpoint;
        closed.RetirementCheckpoint = null;
        Assert.Null(await ReferenceRetirementAuthority.CompletedRetirementAsync(verify, closed, target.Generation, default));
        closed.RetirementCheckpoint = Guid.NewGuid();
        Assert.Null(await ReferenceRetirementAuthority.CompletedRetirementAsync(verify, closed, target.Generation, default));
        closed.RetirementCheckpoint = originalCheckpoint;
        var peerEvidence = await ResourceContinuity.EvidenceAsync(verify, peer, default);
        Assert.NotNull(peerEvidence);
        // All malformed direct operations are confined to separate transactions in
        // this owned catalog. Even an unexpected acceptance is rolled back.
        await RejectAsync(async trial =>
        {
            await trial.Database.ExecuteSqlInterpolatedAsync($"""
                UPDATE resource_management SET retirement_generation = {target.Generation}, retirement_checkpoint_id = {checkpoint.Id},
                    retirement_checkpoint_hash = {checkpoint.EvidenceFingerprint}, retirement_evidence_fingerprint = {peerEvidence}
                WHERE id = {peer.Id}
                """);
            await trial.Database.ExecuteSqlInterpolatedAsync($"DELETE FROM resource_management_heads WHERE management_id = {peer.Id}");
            await trial.Database.ExecuteSqlRawAsync("SET CONSTRAINTS ALL IMMEDIATE");
        });
        await RejectAsync(trial => trial.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO resource_management_heads(environment_record_id, application_record_id, resource_local_id, management_id)
            VALUES ({closed.Environment}, {closed.Application}, {closed.Resource}, {closed.Id})
            """));
        await RejectAsync(trial => trial.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE resource_management SET admission_json = admission_json WHERE id = {peer.Id}"));
        await using (var afterFault = await database.CreateDbContextAsync())
        {
            Assert.Null((await afterFault.ResourceManagement.AsNoTracking().SingleAsync(row => row.Id == peer.Id)).RetirementCheckpoint);
            Assert.Equal(peer.Id, (await afterFault.ResourceManagementHeads.AsNoTracking().SingleAsync(row => row.Resource == "left")).Management);
        }

        AddComponent("observer");
        envelope["applicationVersion"] = "restore-right";
        spec["resources"]!["right"] = Declaration("reference-consumer")["manifest"]!["spec"]!["resources"]!["right"]!.DeepClone();
        worker["bindings"]!["service"]!["target"]!["resourceRef"] = "right";
        static DirectPlanAcquisitions ReferenceInput() => new()
        {
            References = { new PlanReference
            {
                Resource = "right",
                Input = new() { Format = "sample.reference-input/v1", Json = """{"Identity":"verified-service"}""" },
                SharingRequest = new() { Format = "sample.sharing/v1", Json = """{"Identity":"verified-service"}""" }
            } }
        };
        var acquisitions = ReferenceInput();
        var proposedAgain = await ProposeAsync(target.Generation, acquisitions, reacquisitionReads, target.DeploymentId);
        Assert.Equal(PlanningStatus.Planned, proposedAgain.Status);
        Assert.Empty(proposedAgain.Plan.RetiringReferences);
        Assert.Single(proposedAgain.Plan.Operations);
        var competing = await ProposeAsync(target.Generation, acquisitions);
        Assert.Equal(PlanningStatus.Planned, competing.Status);
        Assert.NotEqual(proposedAgain.Plan.PlanId, competing.Plan.PlanId);
        var observations = scenario.Boundary.Observations;
        var results = await Task.WhenAll(
            client.CommitPlanAsync(new() { PlanId = proposedAgain.Plan.PlanId }).ResponseAsync,
            client.CommitPlanAsync(new() { PlanId = competing.Plan.PlanId }).ResponseAsync);
        var added = Assert.Single(results, reply => reply.Status == CommitStatus.Committed);
        if (addComponents)
        {
            var acceptedPlan = proposedAgain.Plan.PlanId == added.Commit.PlanId ? proposedAgain.Plan : competing.Plan;
            Assert.Equal(acceptedPlan.WorkloadDescription, added.DesiredGeneration.WorkloadDescription);
            Assert.Equal(2, workload.CreateWrites());
        }
        Assert.Single(results, reply => reply.Status == CommitStatus.PlanStale);
        var replay = await client.CommitPlanAsync(new() { PlanId = added.Commit.PlanId });
        Assert.Equal(added.Commit, replay.Commit);
        target = new() { DeploymentId = added.Commit.DeploymentId, Generation = added.Commit.Generation };
        var executedAgain = await client.ExecuteGenerationAsync(target);
        Assert.True(executedAgain.Status == GenerationExecutionStatus.ResourcesReady,
            $"Execute {executedAgain.Status}, stop {executedAgain.StopOutcome}, progress " +
            $"{executedAgain.Progress?.Completed}/{executedAgain.Progress?.Total}, observations {scenario.Boundary.Observations - observations}.");
        Assert.Equal(observations + 1, scenario.Boundary.Observations);
        await restarted.StopAsync();
        await using var reloaded = await StartHostAsync();
        using var reloadedChannel = GrpcChannel.ForAddress(reloaded.Urls.Single());
        client = OperatorTestCredentials.Client(reloadedChannel);
        delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(reloadedChannel);
        var replayedExecution = await client.ExecuteGenerationAsync(target);
        Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, replayedExecution.Status);
        Assert.Equal(executedAgain.ExecutionId, replayedExecution.ExecutionId);
        Assert.Equal(executedAgain.Progress.ResourcesReady.CheckpointId, replayedExecution.Progress.ResourcesReady.CheckpointId);
        Assert.Equal(observations + 1, scenario.Boundary.Observations);
        var resubmitted = await client.SubmitGenerationAsync(target);
        Assert.True(resubmitted.Outcome == "submitted", $"{resubmitted.Outcome}/{resubmitted.Stage}/{resubmitted.Reason}");
        var restored = await WaitAsync("reintroduced");
        Assert.True(restored.CurrentApplied, restored.CompletionReason);
        Assert.True(restored.RetirementCompleted);
        var associations = await AssociationsAsync();
        Assert.Equal(originalAssociations["left"], associations["left"]);
        Assert.NotEqual(originalAssociations["right"], associations["right"]);
        var restoredTarget = await RuntimeTargetAsync(target.Generation);
        Assert.Equal(oldTarget.BindingId, restoredTarget.BindingId);
        Assert.NotEqual(oldTarget.RevisionId, restoredTarget.RevisionId);
        if (addComponents)
        {
            var trust = await reloaded.Services.GetRequiredService<IRuntimeIdentityStore>()
                .ReadAsync(Guid.Parse(restoredTarget.BindingId), default);
            Assert.NotNull(trust);
            Assert.False(trust.Revoked);
            Assert.Equal(Guid.Parse(oldTarget.BindingId), trust.Binding);
        }
        if (addComponents)
        {
            await using var catalog = await database.CreateDbContextAsync();
            var owner = await catalog.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == closed.Deployment);
            var active = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
                row.DeploymentId == owner.Id && row.Generation == target.Generation);
            var graph = DurableOperationGraphCodec.Decode(active.GraphJson);
            var update = graph.WorkloadUpdate!.Document;
            Assert.Equal(closure, Assert.Single(update.ReferenceReintroductions!));
            await using var stable = await catalog.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            Assert.True(await ResourceContinuity.ValidateReleasedReferenceReintroductionAsync(catalog, owner, graph, default));
            var displaced = graph.WithWorkloadUpdate(new(update with
            {
                ReferenceReintroductions = [closure with { Association = associations["right"] }]
            }));
            Assert.False(await ResourceContinuity.ValidateReleasedReferenceReintroductionAsync(catalog, owner, displaced, default));
            await stable.RollbackAsync();

            // Remove one head at a time under the existing deferred constraints and always roll back.
            foreach (var id in new[] { associations["right"], associations["left"] })
            {
                await using var arrange = await database.CreateDbContextAsync();
                await using var scope = await arrange.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
                Assert.Equal(1, await arrange.Database.ExecuteSqlInterpolatedAsync(
                    $"DELETE FROM resource_management_heads WHERE management_id = {id}"));
                var options = new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(arrange.Database.GetDbConnection()).Options;
                await using var read = new ManifestCatalogDbContext(options);
                await using var enrolled = await read.Database.UseTransactionAsync(scope.GetDbTransaction());
                Assert.False(await ResourceContinuity.ValidateReleasedReferenceReintroductionAsync(read, owner, graph, default));
                await scope.RollbackAsync();
            }
            Assert.Equal(associations.OrderBy(pair => pair.Key), (await AssociationsAsync()).OrderBy(pair => pair.Key));
        }
        if (addComponents)
        {
            var services = reloaded.Services;
            var id = Guid.Parse(restoredTarget.RevisionId);
            var metadata = await RuntimePublicationAuthorization.AuthorizeAsync(database, Guid.Parse(restoredTarget.BindingId), id, default);
            Assert.NotNull(metadata);
            var store = services.GetRequiredService<IRuntimeConfigurationStore>();
            var authority = await store.AuthorizeAsync(new(metadata.Binding, metadata.Environment, metadata.ManagedWorkload, metadata.Provider),
                Haby.Domain.ConfigurationDocumentRevisionId.Parse(restoredTarget.RevisionId), default);
            Assert.NotNull(authority);
            var artifact = await store.ReadAsync(authority, default);
            Assert.NotNull(artifact);
            var resolution = ConfigurationResolutionPlan.Build(artifact, services.GetRequiredService<ConfigurationRenderingCatalog>(),
                services.GetServices<IConfigurationResolutionBinding>(), default);
            var use = Assert.Single(resolution.SharedUses);
            await using var catalog = await database.CreateDbContextAsync();
            await using var stable = await catalog.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            var saved = await catalog.ConfigurationSharedUses.AsNoTracking().SingleAsync(row => row.Document == id);
            Assert.Equal(associations["right"], saved.Association);
            Assert.True(await services.GetRequiredService<PostgreSqlExternalOperationOutputs>()
                .ConfirmStoredSharedDeliveryAsync(catalog, artifact, use, saved, default));
            Assert.True(await services.GetRequiredService<IConfigurationApplicationAuthorization>()
                .AuthorizeAsync(artifact, resolution.SharedUses, default));
        }
        await DeliverAsync(restoredTarget);
        Assert.Equal(StatusCode.PermissionDenied, (await Assert.ThrowsAsync<RpcException>(() => DeliverAsync(oldTarget))).StatusCode);
        Assert.Equal(2, workload.UpdateWrites());
        if (addComponents) Assert.Equal(3, workload.CreateWrites());
        Assert.Equal(observations + 1, scenario.Boundary.Observations);
        await using var reintroduced = await database.CreateDbContextAsync();
        Assert.Equal(3, (await ClaimsAsync(reintroduced)).Length);
        Assert.True(retirementReads.CommandsFor("Plan") > 0 && retirementReads.CommandsFor("Wait") > 0 && reacquisitionReads.CommandsFor("Plan") > 0);
        Console.WriteLine($"Reference retirement Plan and final Wait audit: {retirementReads.Totals}; outside={retirementReads.Outside}; historical={retirementReads.Count}.");
        Console.WriteLine($"Reference reintroduction Plan audit: {reacquisitionReads.Totals}; outside={reacquisitionReads.Outside}; historical={reacquisitionReads.Count}.");
        Assert.True(retirementReads.Count == 0 && reacquisitionReads.Count == 0,
            $"Historical Reference retirement Plan and final Wait: {retirementReads.Summary}; reintroduction Plan: {reacquisitionReads.Summary}.");
        Assert.Equal(0, retirementReads.Outside + reacquisitionReads.Outside);

        async Task<GenerationReadinessReply> WaitAsync(string key) => await client.WaitGenerationAsync(new()
        {
            DeploymentId = target.DeploymentId,
            Generation = target.Generation,
            RequestId = "reference-retirement-" + key,
            Settings = new() { MaximumRounds = 1 }
        });

        async Task RejectAsync(Func<ManifestCatalogDbContext, Task> fault)
        {
            await using var trial = await database.CreateDbContextAsync();
            await using var transaction = await trial.Database.BeginTransactionAsync();
            try
            {
                var error = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => fault(trial));
                Assert.Equal("P0001", error.SqlState);
            }
            finally { await transaction.RollbackAsync(); }
        }
        static async Task<(Guid, Guid, Guid, string, string, string, Guid, string?)[]> ClaimsAsync(ManifestCatalogDbContext db) =>
            (await db.ResourceIdentityClaims.AsNoTracking().OrderBy(claim => claim.Resource).ToArrayAsync())
                .Select(claim => (claim.Provider, claim.Environment, claim.Application, claim.Resource, claim.Namespace,
                    claim.Value, claim.Association, claim.SharingJson)).ToArray();

        async Task<Dictionary<string, Guid>> AssociationsAsync()
        {
            await using var read = await database.CreateDbContextAsync();
            return await read.ResourceManagementHeads.AsNoTracking().ToDictionaryAsync(row => row.Resource, row => row.Management);
        }

        async Task<DeliverRuntimeConfigurationRequest> RuntimeTargetAsync(long ordinal, string component = "worker")
        {
            await using var read = await database.CreateDbContextAsync();
            return await (from document in read.ConfigurationDocuments.AsNoTracking()
                          join permission in read.RuntimeConfigurationPermissions.AsNoTracking() on document.Id equals permission.RevisionId
                          where document.Generation == ordinal && document.Component == component
                          select new DeliverRuntimeConfigurationRequest
                          { BindingId = permission.BindingId.ToString(), RevisionId = document.Id.ToString() }).SingleAsync();
        }

        async Task DeliverAsync(DeliverRuntimeConfigurationRequest request)
        {
            var headers = new Metadata { { "authorization", "Bearer " + Guid.Parse(request.BindingId).ToString("N") } };
            var delivered = await delivery.DeliverRuntimeAsync(request, headers);
            using var json = System.Text.Json.JsonDocument.Parse(delivered.Json.Memory);
            Assert.Equal("shared-application-test-material", json.RootElement.GetProperty("Access"u8).GetProperty("Password"u8).GetString());
        }

        async Task<PlanningReply> ProposeAsync(long expected, DirectPlanAcquisitions? acquisitions = null,
            DurableDeploymentPlanningTests.SupersededGenerationReads? audit = null, string? measuredDeployment = null)
        {
            var revision = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
            var imported = revision.OutcomeCase switch
            {
                ImportReply.OutcomeOneofCase.Created => revision.Created.Revision.Reference,
                ImportReply.OutcomeOneofCase.ExistingEquivalent => revision.ExistingEquivalent.Revision.Reference,
                _ => throw new InvalidOperationException("The selected fixture revision was not imported.")
            };
            if (audit is not null)
            {
                await using var catalog = await database.CreateDbContextAsync();
                var deployment = Guid.Parse(measuredDeployment!);
                var plans = await catalog.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation < expected)
                    .Select(row => row.PlanId).ToArrayAsync();
                var stages = await catalog.GenerationStageCheckpoints.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation < expected)
                    .Select(row => row.Id).ToArrayAsync();
                audit.SupersededIds = plans.Concat(stages).ToHashSet();
                audit.Phase = "Plan";
                audit.MinimumGeneration = expected;
            }
            try
            {
                return await client.CreatePlanAsync(new()
                {
                    EnvironmentId = "pilot",
                    Reference = imported,
                    Precondition = PlanningPrecondition.ExpectedGeneration,
                    ExpectedGeneration = expected,
                    Acquisitions = acquisitions
                });
            }
            finally { if (audit is not null) audit.MinimumGeneration = 0; }
        }
    }
}
