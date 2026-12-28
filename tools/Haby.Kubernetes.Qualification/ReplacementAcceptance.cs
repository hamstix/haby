using System.Text.Json;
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

// Disposable configured single-node fixture. Each acceptance mode runs in a separate process.
internal sealed partial class ReplacementAcceptance(Kubernetes admin, string directory, string image,
    ConfiguredLifecycle lifetime, PostgreSqlFixture postgres, RuntimeConfiguration delivery, string certificate, int port)
{
    private const string Name = "orders";
    private const string Container = "configured-consumer";
    private const string Site = "server { listen 8080; location /health { return 200 'legacy-ready'; } }";
    private readonly CancellationToken token = lifetime.Functional.Token;
    private string phase = "Setup";
    private string path = "Fresh";
    private int deletes;
    private int creates;

    internal async Task RunAsync(Func<ISecretStore, EnvironmentRecordId, Task<KubernetesProviderConfiguration>> configuration,
        Func<ISecretStore, EnvironmentRecordId, ProviderAliasBinding, KubernetesProviderConfiguration, CancellationToken,
            ValueTask<ProviderPreflightResult>> probe, string runtime)
    {
        try
        {
            foreach (var replace in new[] { false, true })
            {
                path = replace ? "Replacement" : "Fresh";
                phase = "Setup";
                var scope = "haby459-" + Guid.NewGuid().ToString("N");
                var owned = await admin.CoreV1.CreateNamespaceAsync(new() { Metadata = new() { Name = scope } }, cancellationToken: token);
                Require(owned.Metadata.Uid is { Length: > 0 });
                var storage = new Storage(scope, owned.Metadata.Uid);
                try
                {
                    await ArrangeAsync(storage);
                    var baseline = replace ? await BaselineAsync(storage) : null;
                    phase = "Plan";
                    KubernetesProviderConfiguration provider = null!;
                    var scenario = await new DurableDeploymentPlanningTests(postgres).InternalScenarioAsync(
                        async (store, environment) => provider = await configuration(store, environment), scope,
                        actualKubernetesProbe: probe, initialOnly: true, configureManifest: envelope => Configure(envelope, image),
                        runtimeConfigurationJson: runtime, acceptGeneration: (composition, _, revision) =>
                            CommitAsync(composition, revision, replace));
                    phase = "Execute";
                    if (replace)
                    {
                        await ExecuteAsync(storage, scenario, provider, true, true);
                        Require(deletes == 1 && creates == 1);
                        phase = "Recover";
                        await UntilAsync(async () => await Absent(() => admin.AppsV1.ReadNamespacedDeploymentAsync(Name, scope, cancellationToken: token)), token);
                    }
                    await ExecuteAsync(storage, scenario, provider, replace, false);
                    await VerifyAsync(storage, baseline);
                    Console.WriteLine(replace ? "Q459 replacement startup settings mounts and both routes verified" :
                        "Q459 fresh startup settings mounts and both routes verified");
                    if (replace) Console.WriteLine("Q459 Deployment changed Services and storage retained");
                }
                finally
                {
                    var previous = phase;
                    phase = "Cleanup";
                    await CleanupAsync(storage);
                    phase = previous;
                }
            }
            Console.WriteLine("Q459 namespaces claims and volumes absent");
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
            Console.WriteLine($"Q459 failure {path} {phase} {category}");
            throw;
        }
    }

    internal static void VerifyShape()
    {
        const string scope = "replacement";
        var (workload, _, _) = AdoptionDefaultingCases.Target(scope, new JsonObject { ["image"] = new JsonObject() },
            configure: envelope => Configure(envelope, "registry.example/consumer:v1"));
        var deployment = LegacyDeployment();
        var service = LegacyService(false);
        var headless = LegacyService(true);
        foreach (var item in new[] { deployment.Metadata, service.Metadata, headless.Metadata })
        {
            item.NamespaceProperty = scope;
            item.Uid = Guid.NewGuid().ToString();
            item.ResourceVersion = "1";
        }
        service.Spec.ClusterIP = "10.0.0.1";
        foreach (var replace in new[] { false, true })
        {
            var roster = workload.Objects.Select(item => KubernetesAdoptionPlanning.Role(workload, item))
                .Select(role => new AdoptionObjectIntent(role, !replace || role == "service-account" ? AdoptionObjectAction.Create :
                    role == "deployment" ? AdoptionObjectAction.Replace : AdoptionObjectAction.Adopt)).ToArray();
            var member = new WorkloadAdoptionMember("api", "main", Guid.Parse(workload.Provider.Instance.ToString()),
                workload.Provider.Configuration.Value, scope, roster);
            var proof = KubernetesAdoptionPlanning.Project(workload, member, replace ? deployment : null, replace ? service : null,
                null, false, replace ? headless : null);
            Require(proof.Objects.Length == 4 && workload.Declaration.Documents.Length == 2);
        }
        (workload, _, _) = AdoptionDefaultingCases.Target(scope, new JsonObject { ["image"] = new JsonObject() },
            configure: envelope => ConfigureSettings(envelope, "registry.example/consumer:v1"));
        deployment = SettingsDeployment();
        deployment.Metadata.NamespaceProperty = scope;
        deployment.Metadata.Uid = Guid.NewGuid().ToString();
        deployment.Metadata.ResourceVersion = "1";
        var settings = workload.Objects.Select(item => KubernetesAdoptionPlanning.Role(workload, item))
            .Select(role => new AdoptionObjectIntent(role, role == "service-account" ? AdoptionObjectAction.Create : AdoptionObjectAction.Adopt)).ToArray();
        var adopted = new WorkloadAdoptionMember("api", "main", Guid.Parse(workload.Provider.Instance.ToString()),
            workload.Provider.Configuration.Value, scope, settings);
        Require(KubernetesAdoptionPlanning.Project(workload, adopted, deployment, service, null, false, headless).Objects.Length == 4);
    }

    private static void Configure(JsonNode envelope, string image)
    {
        DurableDeploymentPlanningTests.ConfiguredDocuments(envelope, secondDocument: true);
        var component = envelope["manifest"]!["spec"]!["components"]!["api"]!;
        component["documents"]!["other"] = component["documents"]!["z-last"]!.DeepClone();
        component["documents"]!.AsObject().Remove("z-last");
        var properties = component["workloads"]!["main"]!["properties"]!;
        properties["configuration"]!["documents"]![1] = "other";
        properties["nameOverride"] = Name;
        properties["image"]!["reference"] = image;
        properties["containerName"] = Container;
        properties["selector"] = JsonNode.Parse("""{"app":"orders"}"""u8);
        properties["env"] = JsonNode.Parse("""{"QUALIFICATION":{"value":"orders"}}"""u8);
        properties["volumes"] = JsonNode.Parse("""
            {"data":{"persistentVolumeClaim":{"name":"data"}},"site":{"configMap":{"name":"site"}}}
            """u8);
        properties["mounts"] = JsonNode.Parse("""
            [{"volume":"site","mountPath":"/etc/nginx/conf.d/default.conf","subPath":"site.conf","readOnly":true},
             {"volume":"data","mountPath":"/data"}]
            """u8);
        properties["overrides"] = JsonNode.Parse("""
            {"minReadySeconds":1,"service":{"enabled":true},"headlessService":{"enabled":true},
             "resources":{"requests":{"cpu":"100m","memory":"128Mi"},"limits":{"cpu":"1","memory":"512Mi"}}}
            """u8);
        DurableDeploymentPlanningTests.ApplyPortsAndProbes(properties);
    }

    private async Task<DurablePlanCommit> CommitAsync(ServiceProvider composition, ManifestRevisionRef revision, bool replace, bool adopt = false)
    {
        var factory = composition.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using var catalog = await factory.CreateDbContextAsync(token);
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + catalog.Database.GetConnectionString(),
            "--Haby:Port=0", "--Haby:Tls:Enabled=false"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = Grpc.Net.Client.GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var request = new CreatePlanRequest
        {
            EnvironmentId = "initial",
            Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
            Precondition = PlanningPrecondition.ExpectedAbsence,
            Acquisitions = new()
            {
                Workloads = new()
                {
                    Mode = replace || adopt ? Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate :
                Haby.Operator.Contracts.WorkloadAcquisitionMode.Create
                }
            }
        };
        if (replace) request.Acquisitions.Workloads.ReplaceDeployments.Add(new ReplacementCandidate { Component = "api", Workload = "main" });
        var planned = await client.CreatePlanAsync(request, cancellationToken: token);
        Require(planned.Status == PlanningStatus.Planned && planned.Plan.HasReplacementApproval == replace);
        phase = "Commit";
        var commit = new PlanRequest { PlanId = planned.Plan.PlanId };
        if (replace)
        {
            var check = await client.CheckPlanAsync(commit, cancellationToken: token);
            Require(check.Status == PlanningStatus.Current && check.Plan.ReplacementApproval == planned.Plan.ReplacementApproval);
            commit.ReplacementApproval = check.Plan.ReplacementApproval;
        }
        var result = await client.CommitPlanAsync(commit, cancellationToken: token);
        Require(result.Status == CommitStatus.Committed && result.Commit.PlanId == commit.PlanId);
        await host.StopAsync(token);
        if (replace) Console.WriteLine("Q459 replacement committed exact scoped approval");
        return new(DeploymentPlanId.Parse(result.Commit.PlanId), ApplicationDeploymentId.Parse(result.Commit.DeploymentId),
            DeploymentGeneration.Create(result.Commit.Generation), DateTimeOffset.Parse(result.Commit.CommittedAtUtc), result.Commit.TechnicalActorId);
    }

    private async Task ExecuteAsync(Storage storage, DurableDeploymentPlanningTests.InternalScenario scenario,
        KubernetesProviderConfiguration provider, bool replace, bool interrupt)
    {
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
            "--Haby:ListenAddress=0.0.0.0", "--Haby:Port=" + port, "--Haby:Tls:CertificatePath=" + certificate], services =>
        {
            foreach (var registration in services.Where(s => s.ServiceType == typeof(IInternalActionHandler)).ToArray())
            {
                if (registration.ImplementationType == typeof(InternalReplacementDelete))
                {
                    services.Remove(registration);
                    services.AddSingleton<IInternalActionHandler>(p => new InternalReplacementDelete(p.GetRequiredService<ISecretStore>(),
                        ct => KubernetesClientFactory.CreateAccess(scenario.Environment, provider, p.GetRequiredService<ISecretStore>(), ct,
                            handlers: [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes),
                                new Counter(this, storage.Scope, interrupt)])));
                }
                else if (registration.ImplementationFactory is { } factory)
                {
                    services.Remove(registration);
                    services.AddSingleton<IInternalActionHandler>(p =>
                    {
                        var original = (IInternalActionHandler)factory(p);
                        if (original is not InternalDeploymentAction { AdoptionEffectRole: "target" }) return original;
                        var secrets = p.GetRequiredService<ISecretStore>();
                        return new InternalDeploymentAction(secrets, c => new(c.Binding, ct => KubernetesClientFactory.CreateRuntime(
                            c, secrets, [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes),
                                new Counter(this, storage.Scope, false)], ct)), adoption: true);
                    });
                }
            }
        });
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = RuntimeBootstrapChannel.Create(delivery);
        var client = OperatorTestCredentials.Client(channel, OperatorTestCredentials.Credential(host.Urls.Single()));
        var request = new GenerationRequest { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = 1 };
        if (interrupt || !replace) Require(await ConfiguredDeploymentCases.HasAdmittedResourcesAsync(client, request, token));
        phase = interrupt ? "Delete" : replace ? "Resume" : "Submit";
        var submit = await client.SubmitGenerationAsync(request, cancellationToken: token);
        var contexts = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        if (interrupt)
        {
            Require(submit.Outcome == "stopped" && submit.RequiresInspection && submit.Reason == "replacement-vacancy-unconfirmed");
            await RequireJournalAsync(contexts, request, replace, interrupt);
            await host.StopAsync(token);
            return;
        }
        Require(submit.Outcome == "submitted");
        phase = "Replay";
        var replay = await client.SubmitGenerationAsync(request, cancellationToken: token);
        Require(replay.Outcome == "submitted" && replay.Progress.SubmittedId == submit.Progress.SubmittedId);
        await RequireJournalAsync(contexts, request, replace, interrupt);
        Require(deletes == (replace ? 1 : 0) && creates == (replace ? 2 : 1));
        if (replace) Console.WriteLine("Q459 interrupted after deletion and resumed without duplicate writes");
        phase = "Startup";
        // Let the controller finish before spending the bounded operator observation calls.
        // This read does not replace the required authenticated Wait and Applied checks.
        await UntilAsync(async () =>
        {
            var current = await admin.AppsV1.ReadNamespacedDeploymentAsync(Name, storage.Scope, cancellationToken: token);
            return current.Status is { AvailableReplicas: 1, UpdatedReplicas: 1 } status &&
                status.ObservedGeneration == current.Metadata.Generation;
        }, token);
        phase = "Wait";
        var result = await client.WaitGenerationAsync(new GenerationWaitRequest
        {
            DeploymentId = request.DeploymentId,
            Generation = 1,
            RequestId = "replacement-ready"
        }, cancellationToken: token);
        Require(result.CurrentReady && result.CurrentApplied && result.AppliedGeneration == 1 && result.RetirementCompleted);
        phase = "Delivery";
        var pod = await ActivePodAsync(storage.Scope);
        await VerifyPodDeliveryAsync(storage.Scope, pod, channel, token);
        storage.DeliveredPod = pod.Metadata.Uid;
        await host.StopAsync(token);
    }

    private async Task VerifyPodDeliveryAsync(string scope, V1Pod pod, Grpc.Net.Client.GrpcChannel channel, CancellationToken token)
    {
        var container = pod.Spec.Containers.Single();
        Require(container.Image == image);
        using (var stream = await admin.CoreV1.ReadNamespacedPodLogAsync(pod.Metadata.Name, scope,
            container: Container, cancellationToken: token))
            Require(await ConfiguredFreshDelivery.ReadMarkerAsync(stream, token));
        var bootstrap = RuntimeBootstrapCodec.Decode(container.Env.Single(item => item.Name == RuntimeBootstrap.Variable).Value);
        Require(bootstrap.Documents.Count == 2);
        var audience = pod.Spec.Volumes.Where(x => x.Projected is not null).SelectMany(x => x.Projected.Sources)
            .Select(x => x.ServiceAccountToken).Single(x => x?.Path == "token").Audience;
        var bound = await admin.CoreV1.CreateNamespacedServiceAccountTokenAsync(new Authenticationv1TokenRequest
        {
            Spec = new()
            {
                Audiences = [audience],
                ExpirationSeconds = 600,
                BoundObjectRef = new() { ApiVersion = "v1", Kind = "Pod", Name = pod.Metadata.Name, Uid = pod.Metadata.Uid }
            }
        }, pod.Spec.ServiceAccountName, scope, cancellationToken: token);
        var consumer = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
        foreach (var document in new[] { "settings", "other" })
        {
            var delivered = await consumer.DeliverRuntimeAsync(new()
            {
                BindingId = bootstrap.BindingId,
                RevisionId = bootstrap.Documents[document]
            }, new Metadata { { "authorization", "Bearer " + bound.Status.Token } }, cancellationToken: token);
            using var json = JsonDocument.Parse(delivered.Json.Memory);
            Require(delivered.RevisionId == bootstrap.Documents[document] && json.RootElement.ValueKind == JsonValueKind.Object);
            Require(document == "settings" ? json.RootElement.EnumerateObject().Count() == 1 &&
                json.RootElement.GetProperty("Mode"u8).GetString() == "frozen" :
                !json.RootElement.EnumerateObject().Any());
        }
    }

    private async Task RequireJournalAsync(IDbContextFactory<ManifestCatalogDbContext> contexts, GenerationRequest request,
        bool replace, bool interrupt)
    {
        phase = "Journal";
        const string delete = "haby.kubernetes.adopt-replacement-delete/v1";
        var id = Guid.Parse(request.DeploymentId);
        await using var db = await contexts.CreateDbContextAsync(token);
        var actions = await db.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == id &&
            row.Generation == request.Generation && (row.ActionContract == delete ||
            row.ActionContract == InternalDeploymentAction.AdoptedDeploy || row.ActionContract == InternalDeploymentAction.Create))
            .Select(row => new { row.ActionContract, row.OperationId, row.Component, row.LocalId }).ToArrayAsync(token);
        Require(actions.Length == (replace && !interrupt ? 2 : 1) &&
            actions.Count(row => row.ActionContract == delete) == (replace ? 1 : 0) &&
            actions.Count(row => row.ActionContract == InternalDeploymentAction.AdoptedDeploy) == (interrupt ? 0 : 1));
        foreach (var action in actions)
        {
            Require(action is { Component: "api", LocalId: "main" });
            var operation = await db.DurableOperations.AsNoTracking().SingleAsync(row => row.DeploymentId == id &&
                row.Generation == request.Generation && row.OperationId == action.OperationId, token);
            var attempt = await db.DurableOperationAttempts.AsNoTracking().SingleAsync(row => row.DeploymentId == id &&
                row.Generation == request.Generation && row.OperationId == action.OperationId, token);
            Require(operation.AttemptNumber == 1 && operation.CurrentAttemptId == attempt.AttemptId &&
                attempt.AttemptNumber == 1 && attempt.DispatchedAt is not null && attempt.FinishedAt is not null &&
                operation.State == (interrupt ? nameof(DurableOperationState.NeedsAttention) : nameof(DurableOperationState.Succeeded)) &&
                attempt.Outcome == (action.ActionContract == delete ? nameof(DurableAttemptOutcome.Uncertain) : nameof(DurableAttemptOutcome.Succeeded)));
        }
    }

    private sealed class Counter(ReplacementAcceptance run, string scope, bool interrupt) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var path = "/apis/apps/v1/namespaces/" + scope + "/deployments";
            var remove = request.Method == HttpMethod.Delete && request.RequestUri?.AbsolutePath == path + "/" + Name;
            if (remove) Interlocked.Increment(ref run.deletes);
            if (request.Method == HttpMethod.Post && request.RequestUri?.AbsolutePath == path) Interlocked.Increment(ref run.creates);
            var result = await base.SendAsync(request, token);
            if (interrupt && remove && result.IsSuccessStatusCode)
            {
                result.Dispose();
                throw new HttpRequestException("Qualification lost DELETE acknowledgement.");
            }
            return result;
        }
    }

    private static void Require(bool condition)
    {
        if (!condition) throw new InvalidDataException("Replacement acceptance evidence differs.");
    }
}
