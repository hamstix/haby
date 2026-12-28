using System.Text.Json.Nodes;
using Grpc.Core;
using Haby.Application;
using Haby.Configuration.Client;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql.IntegrationTests;
using k8s;
using k8s.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

internal sealed partial class ReplacementAcceptance
{
    private int patchRequests;
    private bool dropped;

    private static void ConfigureSettings(JsonNode envelope, string reference)
    {
        Configure(envelope, reference);
        var properties = envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!;
        properties["volumes"]!.AsObject().Remove("data");
        properties["mounts"]!.AsArray().RemoveAt(1);
    }

    private static V1Deployment SettingsDeployment()
    {
        var deployment = LegacyDeployment();
        deployment.Spec.Selector.MatchLabels.Remove("tier");
        deployment.Spec.Template.Metadata.Labels.Remove("tier");
        deployment.Spec.Template.Spec.Volumes.RemoveAt(0);
        deployment.Spec.Template.Spec.Containers.Single().VolumeMounts.RemoveAt(0);
        return deployment;
    }

    internal async Task RunSettingsAsync(Func<ISecretStore, EnvironmentRecordId, Task<KubernetesProviderConfiguration>> configuration,
        Func<ISecretStore, EnvironmentRecordId, ProviderAliasBinding, KubernetesProviderConfiguration, CancellationToken,
            ValueTask<ProviderPreflightResult>> probe, string runtime)
    {
        var scope = "haby422-" + Guid.NewGuid().ToString("N");
        try
        {
            var owned = await admin.CoreV1.CreateNamespaceAsync(new() { Metadata = new() { Name = scope } }, cancellationToken: token);
            Require(owned.Metadata.Uid is { Length: > 0 });
            try
            {
                phase = "Baseline";
                await admin.CoreV1.CreateNamespacedConfigMapAsync(new()
                {
                    Metadata = new() { Name = "site" },
                    Data = new Dictionary<string, string> { ["site.conf"] = Site }
                }, scope, cancellationToken: token);
                var prior = await admin.AppsV1.CreateNamespacedDeploymentAsync(SettingsDeployment(), scope, cancellationToken: token);
                var services = new List<V1Service>();
                foreach (var headless in new[] { false, true })
                    services.Add(await admin.CoreV1.CreateNamespacedServiceAsync(LegacyService(headless), scope, cancellationToken: token));
                await ReadyAsync(scope, prior.Metadata.Uid, 1);
                phase = "Adopt";
                JsonNode envelope = null!;
                var scenario = await new DurableDeploymentPlanningTests(postgres).InternalScenarioAsync(configuration, scope,
                    actualKubernetesProbe: probe, initialOnly: true, configureManifest: value =>
                    {
                        ConfigureSettings(value, image);
                        envelope = value.DeepClone();
                    }, runtimeConfigurationJson: runtime, acceptGeneration: (composition, _, revision) =>
                        CommitAsync(composition, revision, replace: false, adopt: true));
                await ExerciseSettingsAsync(scope, scenario, prior.Metadata.Uid, services, envelope);
            }
            finally
            {
                var previous = phase;
                phase = "Cleanup";
                using var cleanup = lifetime.Start(ConfiguredLifecycle.Kind.NamespaceCleanup);
                await admin.CoreV1.DeleteNamespaceAsync(scope, new() { Preconditions = new() { Uid = owned.Metadata.Uid } },
                    cancellationToken: cleanup.Token);
                await UntilAsync(() => Absent(() => admin.CoreV1.ReadNamespaceAsync(scope, cancellationToken: cleanup.Token)), cleanup.Token);
                cleanup.Complete();
                phase = previous;
            }
        }
        catch (Exception error)
        {
            var category = error switch
            {
                OperationCanceledException => "Cancelled",
                RpcException => "Rpc",
                k8s.Autorest.HttpOperationException => "Api",
                HttpRequestException => "Transport",
                InvalidDataException => "Proof",
                _ => "Other"
            };
            Console.WriteLine($"Q422 failure {phase} {category}");
            throw;
        }
    }

    private async Task ExerciseSettingsAsync(string scope, DurableDeploymentPlanningTests.InternalScenario scenario,
        string uid, List<V1Service> services, JsonNode envelope)
    {
        var request = new GenerationRequest { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = 1 };
        string? template = null, retainedPod = null, replicaSet = null;
        (Guid Id, Guid Revision, Guid Token)[] permissions = [];
        Guid? bindingToken = null;
        foreach (var resume in new[] { false, true })
        {
            await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
                "--Haby:ListenAddress=0.0.0.0", "--Haby:Port=" + port, "--Haby:Tls:CertificatePath=" + certificate], registrations =>
            {
                foreach (var registration in registrations.Where(s => s.ServiceType == typeof(IInternalActionHandler)).ToArray())
                {
                    if (registration.ImplementationFactory is not { } factory) continue;
                    registrations.Remove(registration);
                    registrations.AddSingleton<IInternalActionHandler>(p =>
                    {
                        var original = (IInternalActionHandler)factory(p);
                        if (original is not InternalDeploymentAction { UpdatesObject: true }) return original;
                        var secrets = p.GetRequiredService<ISecretStore>();
                        return new InternalDeploymentAction(secrets, c => new(c.Binding, ct => KubernetesClientFactory.CreateRuntime(
                            c, secrets, [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes),
                                new LosePatch(this, scope)], ct)), update: true);
                    });
                }
            });
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = RuntimeBootstrapChannel.Create(delivery);
            var client = OperatorTestCredentials.Client(channel, OperatorTestCredentials.Credential(host.Urls.Single()));
            var contexts = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            if (!resume)
            {
                Require(await ConfiguredDeploymentCases.HasAdmittedResourcesAsync(client, request, token));
                request.AdoptionManagerHandoff = true;
            }
            else phase = "Resume";
            var submit = await client.SubmitGenerationAsync(request, cancellationToken: token);
            Require(submit.Outcome == "submitted");
            if (resume)
            {
                var replay = await client.SubmitGenerationAsync(request, cancellationToken: token);
                Require(replay.Outcome == "submitted" && replay.Progress.SubmittedId == submit.Progress.SubmittedId);
                await using var journal = await contexts.CreateDbContextAsync(token);
                var id = Guid.Parse(request.DeploymentId);
                var action = await journal.ActionIntents.AsNoTracking().SingleAsync(row =>
                    row.DeploymentId == id && row.Generation == 2 && row.ActionContract == InternalDeploymentAction.Update, token);
                Require(action is { Component: "api", LocalId: "main" });
                var operation = await journal.DurableOperations.AsNoTracking().SingleAsync(row =>
                    row.DeploymentId == id && row.Generation == 2 && row.OperationId == action.OperationId, token);
                var attempt = await journal.DurableOperationAttempts.AsNoTracking().SingleAsync(row =>
                    row.DeploymentId == action.DeploymentId && row.Generation == 2 && row.OperationId == action.OperationId, token);
                Require(operation.AttemptNumber == 1 && operation.CurrentAttemptId == attempt.AttemptId &&
                    operation.State == nameof(DurableOperationState.Succeeded) &&
                    patchRequests == 1 && dropped && attempt.AttemptNumber == 1 && attempt.DispatchedAt is not null &&
                    attempt.FinishedAt is not null && attempt.Outcome == nameof(DurableAttemptOutcome.Uncertain));
                Console.WriteLine("Q422 lost PATCH reply recovered after restart with one write");
            }
            phase = "Wait";
            await ReadyAsync(scope, uid, (int)request.Generation);
            var ready = await client.WaitGenerationAsync(new()
            {
                DeploymentId = request.DeploymentId,
                Generation = request.Generation,
                RequestId = resume ? "settings-recovered" : "settings-adopted"
            }, cancellationToken: token);
            Require(PostgreSqlPairImportTests.HasExactMigrationCompletion(ready, submit.Progress.SubmittedId, request.Generation));
            phase = "Identity";
            var current = await admin.AppsV1.ReadNamespacedDeploymentAsync(Name, scope, cancellationToken: token);
            Require(current.Metadata.Uid == uid && current.Spec.Replicas == request.Generation);
            var exact = KubernetesJson.Serialize(current.Spec.Template);
            template ??= exact;
            Require(exact == template);
            foreach (var original in services)
            {
                var live = await admin.CoreV1.ReadNamespacedServiceAsync(original.Metadata.Name, scope, cancellationToken: token);
                Require(original.Metadata.Uid is { Length: > 0 } && live.Metadata.Uid == original.Metadata.Uid &&
                    live.Metadata.DeletionTimestamp is null && live.Spec.ClusterIP == original.Spec.ClusterIP &&
                    live.Spec.Selector.Count == 1 && live.Spec.Selector["app"] == Name &&
                    KubernetesJson.Serialize(live.Spec.Ports) == KubernetesJson.Serialize(original.Spec.Ports));
            }
            if (!resume) Console.WriteLine("Q422 adopted Deployment and Service verified");
            phase = "Delivery";
            using var reads = lifetime.Start(ConfiguredLifecycle.Kind.Delivery);
            var pods = (await admin.CoreV1.ListNamespacedPodAsync(scope, cancellationToken: reads.Token)).Items;
            Require(pods.Count == request.Generation && pods.Select(p => p.Metadata.Uid).Distinct().Count() == pods.Count);
            var source = current.Spec.Template.Spec;
            var bootstrap = source.Containers.Single().Env.Single(x => x.Name == RuntimeBootstrap.Variable).Value;
            foreach (var pod in pods)
            {
                Require(ConfiguredFreshDelivery.IsExact(pod, scope, source.ServiceAccountName, Container, image, bootstrap) &&
                    pod.Status.ContainerStatuses.Single().Ready);
                var parent = ConfiguredFreshDelivery.Controller(pod.Metadata, "ReplicaSet") ?? throw new InvalidDataException();
                var set = await admin.AppsV1.ReadNamespacedReplicaSetAsync(parent.Name, scope, cancellationToken: reads.Token);
                replicaSet ??= parent.Uid;
                Require(parent.Uid == replicaSet && ConfiguredFreshDelivery.HasExactParent(set, parent, scope, Name, uid));
                await VerifyPodDeliveryAsync(scope, pod, channel, reads.Token);
                var fresh = await admin.CoreV1.ReadNamespacedPodAsync(pod.Metadata.Name, scope, cancellationToken: reads.Token);
                Require(fresh.Metadata.Uid == pod.Metadata.Uid && fresh.Metadata.DeletionTimestamp is null &&
                    fresh.Status.ContainerStatuses.Single().Ready);
            }
            reads.Complete();
            await using (var db = await contexts.CreateDbContextAsync(token))
            {
                var identity = await db.RuntimeIdentityBindings.AsNoTracking().SingleAsync(token);
                var expected = RuntimeBootstrapCodec.Decode(bootstrap);
                bindingToken ??= identity.ConcurrencyToken;
                Require(identity.Status == "Prepared" && identity.Id.ToString("D") == expected.BindingId &&
                    bindingToken == identity.ConcurrencyToken);
                var grants = await db.RuntimeConfigurationPermissions.AsNoTracking().OrderBy(x => x.Id)
                    .Select(x => new { x.Id, x.BindingId, x.RevisionId, x.ConcurrencyToken, x.Status }).ToArrayAsync(token);
                Require(grants.Length == 2 && grants.All(row => row.Status == "Published" && row.BindingId == identity.Id) &&
                    grants.Select(row => row.RevisionId.ToString("D")).ToHashSet().SetEquals(expected.Documents.Values));
                var snapshot = grants.Select(row => (row.Id, row.RevisionId, row.ConcurrencyToken)).ToArray();
                if (!resume) permissions = snapshot;
                Require(snapshot.SequenceEqual(permissions));
            }
            if (resume)
            {
                Require(pods.Count(p => p.Metadata.Uid == retainedPod) == 1 && patchRequests == 1);
                Console.WriteLine("Q422 distinct retained and new Pods verified unchanged delivery");
                Console.WriteLine("Q422 Applied with unchanged Deployment template and Service");
            }
            else
            {
                retainedPod = pods.Single().Metadata.Uid;
                Console.WriteLine("Q422 original Pod delivery verified");
                request = await ChangeReplicasAsync(client, request.DeploymentId, envelope);
            }
            await host.StopAsync(token);
        }
    }

    private async Task<GenerationRequest> ChangeReplicasAsync(ManifestOperator.ManifestOperatorClient client, string deployment,
        JsonNode envelope)
    {
        phase = "Plan";
        envelope["applicationVersion"] = "settings-update";
        envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["overrides"]!["replicas"] = 2;
        var imported = await client.ImportAsync(new() { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(envelope.ToJsonString()) },
            cancellationToken: token);
        var plan = await client.CreatePlanAsync(new()
        {
            EnvironmentId = "initial",
            Reference = imported.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = 1
        }, cancellationToken: token);
        Require(plan.Status == PlanningStatus.Planned && plan.Plan.WorkloadDescription.Status == "available" &&
            plan.Plan.WorkloadDescription.Items.Single() is
            { DeploymentEffect: WorkloadDeploymentEffect.PatchInPlace, DeliveryEffect: WorkloadDeliveryEffect.Reuse });
        phase = "Commit";
        var commit = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId }, cancellationToken: token);
        Require(commit.Status == CommitStatus.Committed && commit.Commit.PlanId == plan.Plan.PlanId &&
            commit.Commit.DeploymentId == deployment && commit.Commit.Generation == 2 &&
            commit.DesiredGeneration.WorkloadDescription.Equals(plan.Plan.WorkloadDescription));
        Console.WriteLine("Q422 Plan and Commit verified in-place delivery reuse");
        phase = "Patch";
        var request = new GenerationRequest { DeploymentId = deployment, Generation = 2 };
        Require(await ConfiguredDeploymentCases.HasAdmittedResourcesAsync(client, request, token));
        var stopped = await client.SubmitGenerationAsync(request, cancellationToken: token);
        Require(stopped is { Outcome: "stopped", Reason: "dispatch-uncertain" } && patchRequests == 1 && dropped);
        return request;
    }

    private Task ReadyAsync(string scope, string uid, int replicas) => UntilAsync(async () =>
    {
        var current = await admin.AppsV1.ReadNamespacedDeploymentAsync(Name, scope, cancellationToken: token);
        Require(uid is { Length: > 0 } && current.Metadata.Uid == uid && current.Metadata.DeletionTimestamp is null);
        return current.Status is { } status && status.ObservedGeneration == current.Metadata.Generation &&
            status.UpdatedReplicas == replicas && status.ReadyReplicas == replicas && status.AvailableReplicas == replicas &&
            (await admin.CoreV1.ListNamespacedPodAsync(scope, cancellationToken: token)).Items.Count == replicas;
    }, token);

    private sealed class LosePatch(ReplacementAcceptance run, string scope) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var patch = request.Method == HttpMethod.Patch &&
                request.RequestUri?.AbsolutePath == "/apis/apps/v1/namespaces/" + scope + "/deployments/" + Name;
            if (patch) Require(Interlocked.Increment(ref run.patchRequests) == 1);
            var result = await base.SendAsync(request, token);
            if (patch && result.IsSuccessStatusCode)
            {
                result.Dispose();
                run.dropped = true;
                throw new HttpRequestException("Qualification lost PATCH acknowledgement.");
            }
            return result;
        }
    }
}
