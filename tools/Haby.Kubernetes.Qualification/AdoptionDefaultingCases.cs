using System.Text;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Kubernetes.Contracts;
using Haby.Manifest;
using k8s;
using k8s.Models;

internal static class AdoptionDefaultingCases
{
    internal static async Task Run(Kubernetes client, Uri endpoint, string directory, string scope, CancellationToken token)
    {
        const string name = "adoption-preview";
        var (target, inputs, placement) = Target(scope);
        var intent = new WorkloadAdoptionMember("api", "main", Guid.Parse(target.Provider.Instance.ToString()), 1, scope,
            [new("deployment", AdoptionObjectAction.Adopt), new("service", AdoptionObjectAction.Adopt),
             new("ingress", AdoptionObjectAction.Adopt), new("service-account", AdoptionObjectAction.Create),
             new("headless", AdoptionObjectAction.Create)]);
        // Arrange in the existing run-owned namespace. No Pods are needed to
        // exercise server-side defaulting, allocation and immutable identities.
        var deployment = KubernetesJson.Deserialize<V1Deployment>("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"adoption-preview"},
             "spec":{"replicas":0,"selector":{"matchLabels":{"app":"adoption-preview"}},
             "template":{"metadata":{"labels":{"app":"adoption-preview"}},
             "spec":{"containers":[{"name":"app","image":"registry.k8s.io/pause:3.10","ports":[{"name":"web","containerPort":8080}]}]}}}}
            """);
        var service = KubernetesJson.Deserialize<V1Service>("""
            {"apiVersion":"v1","kind":"Service","metadata":{"name":"adoption-preview"},
             "spec":{"selector":{"app":"adoption-preview"},"ports":[{"name":"web","port":8080}]}}
            """);
        var ingress = KubernetesJson.Deserialize<V1Ingress>("""
            {"apiVersion":"networking.k8s.io/v1","kind":"Ingress","metadata":{"name":"adoption-preview"},
             "spec":{"ingressClassName":"fixture","rules":[{"host":"adoption.example.test","http":{"paths":[
             {"path":"/","pathType":"Prefix","backend":{"service":{"name":"adoption-preview","port":{"number":8080}}}}
             ]}}]}}
            """);
        var originalDeployment = await client.AppsV1.CreateNamespacedDeploymentAsync(deployment, scope, cancellationToken: token);
        var originalService = await client.CoreV1.CreateNamespacedServiceAsync(service, scope, cancellationToken: token);
        var originalIngress = await client.NetworkingV1.CreateNamespacedIngressAsync(ingress, scope, cancellationToken: token);
        var observed = await KubernetesAdoptionPlanning.ObserveAsync(client, target, AdoptionConfigurationSource.PreviousSource, intent, token);
        var replay = await KubernetesAdoptionPlanning.ObserveAsync(client, target, AdoptionConfigurationSource.PreviousSource, intent, token);
        var proof = System.Text.Json.JsonSerializer.Deserialize(observed.Json, AdoptionProofJson.Default.KubernetesAdoptionProof);
        if (proof is null || replay != observed ||
            proof.Objects.Single(x => x.Role == "deployment").Uid != originalDeployment.Metadata.Uid ||
            proof.Objects.Single(x => x.Role == "service").Uid != originalService.Metadata.Uid ||
            proof.Objects.Single(x => x.Role == "ingress").Uid != originalIngress.Metadata.Uid ||
            proof.Service.Addresses.Single() != originalService.Spec.ClusterIP || proof.Baseline.Strategy != "RollingUpdate" ||
            proof.Baseline.MaxSurge != "25%" || proof.Routes.Single().Port != "web" || !proof.PodTemplateRollout ||
            (await client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: token)).Metadata.Generation != originalDeployment.Metadata.Generation)
            throw new InvalidDataException("Adoption defaulting or read-only replay assertion failed.");
        Console.WriteLine("PASS adoption real API defaulting, exact identities and read-only replay");

        var adoptedInputs = inputs with { Acquisitions = new([], new(AdoptionConfigurationSource.PreviousSource, [intent])) };
        var configuration = new KubernetesProviderConfigurationCodec().Encode(new(endpoint, null,
            new(SecretId.New(), SecretVersionId.New()), null, null));
        var deploymentId = ApplicationDeploymentId.New();
        var managed = Guid.NewGuid();
        var installation = Guid.NewGuid();
        var generation = DeploymentGeneration.Create(1);
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        InternalActionContext Context(string role) => new(new(deploymentId, generation, OperationId.Create("fixture-" + role)),
            adoptedInputs, target.Input, target.Provider, configuration, "1", Guid.NewGuid(), managed, placement, installation,
            Adoption: observed, AdoptionReceipts: receipts);
        KernelClient Connect(params DelegatingHandler[] handlers) => new(ClientFactory.Create(endpoint, directory, handlers: handlers));
        ValueTask<KernelClient> Fresh(CancellationToken _) => ValueTask.FromResult(Connect());

        // External metadata churn after preview is safe and remains untouched.
        await client.CoreV1.PatchNamespacedServiceAsync(new V1Patch("""{"metadata":{"annotations":{"external":"preserve"}}}""", V1Patch.PatchType.MergePatch),
            name, scope, cancellationToken: token);
        foreach (var role in new[] { "deployment", "service", "ingress" })
        {
            var context = Context(role);
            var handler = new InternalAdoptionTakeoverAction(null!, role, Fresh);
            var action = handler.Prepare(context);
            InternalActionResult result;
            if (role == "service")
            {
                using var loss = new DeploymentKernelAcceptedLoss(patch: true);
                var uncertain = await new InternalAdoptionTakeoverAction(null!, role, _ => ValueTask.FromResult(Connect(loss))).ExecuteAsync(context, action, token);
                if (uncertain.Outcome != InternalActionOutcome.Uncertain || loss.Dispatches != 1 || loss.AcceptedUid != originalService.Metadata.Uid)
                    throw new InvalidDataException("Adoption did not preserve the accepted Service lost-response boundary.");
                result = await handler.ObserveAsync(context, action, token);
            }
            else result = await handler.ExecuteAsync(context, action, token);
            if (result.Outcome != InternalActionOutcome.Confirmed || result.Receipt is null ||
                !handler.ValidateReceipt(context, action, result.Receipt, role == "service"))
                throw new InvalidDataException("Adoption takeover confirmation failed.");
            receipts.Add(role, result.Receipt);
        }
        var taken = await client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: token);
        if (!JsonNode.DeepEquals(JsonNode.Parse(KubernetesJson.Serialize(taken.Spec.Template)),
                JsonNode.Parse(KubernetesJson.Serialize(originalDeployment.Spec.Template))))
            throw new InvalidDataException("Adoption ownership markers changed the Pod template.");

        await Execute("service-account", new InternalRuntimeIdentityAction(null!, (_, ct) => Fresh(ct), adoptionAccountOnly: true));
        await Execute("headless", new InternalAdoptionHeadlessAction(null!, Fresh));
        var adapter = new InternalDeploymentAction(null!, connection => new(connection.Binding, Fresh), adoption: true);
        await Execute("target", adapter);
        var final = await client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: token);
        var ordinary = await client.CoreV1.ReadNamespacedServiceAsync(name, scope, cancellationToken: token);
        var headless = await client.CoreV1.ReadNamespacedServiceAsync(name + "-headless", scope, cancellationToken: token);
        var stableIngress = await client.NetworkingV1.ReadNamespacedIngressAsync(name, scope, cancellationToken: token);
        if (final.Metadata.Uid != originalDeployment.Metadata.Uid || ordinary.Metadata.Uid != originalService.Metadata.Uid ||
            ordinary.Spec.ClusterIP != originalService.Spec.ClusterIP || stableIngress.Metadata.Uid != originalIngress.Metadata.Uid ||
            ordinary.Metadata.Annotations["external"] != "preserve" || headless.Spec.ClusterIP != "None" ||
            final.Spec.Template.Spec.ServiceAccountName != name + "-runtime" ||
            final.Spec.Template.Spec.Containers.Single().Image != originalDeployment.Spec.Template.Spec.Containers.Single().Image ||
            final.Spec.Template.Spec.Containers.Single().Env?.Any(v => v.Name == Haby.Configuration.Contracts.RuntimeBootstrap.Variable) == true)
            throw new InvalidDataException("Adoption changed immutable identity, external metadata, or previous source.");
        Console.WriteLine("PASS adoption metadata-only takeover, lost response observation, dependencies and same-UID target");

        async Task Execute(string role, IInternalActionHandler handler)
        {
            var context = Context(role);
            var action = handler.Prepare(context);
            var result = await handler.ExecuteAsync(context, action, token);
            if (result.Outcome != InternalActionOutcome.Confirmed || result.Receipt is null ||
                !handler.ValidateReceipt(context, action, result.Receipt, false))
                throw new InvalidDataException("Adoption dependency or target confirmation failed: " + role + "/" + result.Code);
            receipts.Add(role, result.Receipt);
        }
    }

    private static (EffectiveWorkload Workload, DurablePlanningInputs Inputs, PlacementDeclaration Placement) Target(string scope)
    {
        var candidate = ManifestCandidatePipeline.Prepare("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"fixture"},
             "spec":{"components":{"api":{"workloads":{"main":{"providerRef":"kubernetes.primary","type":"kubernetes.workload/v1alpha1","properties":{
               "nameOverride":"adoption-preview","image":{"reference":"registry.k8s.io/pause:3.10"},"ports":{"web":{"containerPort":8080}},
               "routes":[{"hostLabel":"adoption","path":"/","pathType":"Prefix","port":"web"}]
             }}}}}}}}
            """u8.ToArray(), new([], [KubernetesContract.Definition], [], []));
        var declaration = (candidate as ManifestCandidateResult.Valid)?.Candidate.Declaration ?? throw new InvalidDataException("Adoption fixture declaration invalid.");
        var environment = EnvironmentRecordId.New();
        var provider = ProviderInstanceId.New();
        var configuration = ProviderConfigurationRevisionNumber.Create(1);
        var alias = ProviderAlias.Create("kubernetes.primary");
        var implementation = ProviderImplementationId.Create(KubernetesProviderConfigurationCodec.Implementation);
        var subject = new ProviderInput.Workload(ManifestLocalId.Create("api"), ManifestLocalId.Create("main"));

        var placementDeclaration = new KubernetesPlacementCodec().Decode(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["apiVersion"] = "haby.dev/v1alpha1",
            ["kind"] = "KubernetesPlacement",
            ["metadata"] = new JsonObject { ["name"] = "standard", ["revision"] = 1 },
            ["spec"] = new JsonObject
            {
                ["namespace"] = scope,
                ["service"] = new JsonObject { ["enabled"] = true },
                ["headlessService"] = new JsonObject { ["enabled"] = true },
                ["ingress"] = new JsonObject { ["enabled"] = true, ["domain"] = "example.test", ["className"] = "fixture" }
            }
        }.ToJsonString()));
        var placement = KubernetesPlacementCodec.ToTyped(placementDeclaration);
        var exact = new ExactProviderResolution(subject, environment, alias, provider, configuration, implementation,
            Placement: InternalPlacementInput.Encode(Guid.NewGuid(), placementDeclaration));
        var resolved = new ExactProviderResolutionSet(declaration, environment, [exact]);
        var workload = KubernetesWorkloadPlanner.Resolve(declaration, ApplicationVersion.Create("1"), resolved,
            new([new(environment, alias, provider, configuration, implementation, placement)], [new(new(environment, alias), placement.Reference)])).Single();
        var revision = ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1));
        var scopes = ConfigurationPlanningSnapshot.Targets(declaration).Select(t => new ConfigurationPlanningScope(t, null, new(t, [])));
        var snapshot = ConfigurationPlanningSnapshot.Prepare(revision, declaration, scopes, []).Snapshot
            ?? throw new InvalidDataException("Fixture configuration unavailable.");
        return (workload, new(environment, EnvironmentId.Create("test"), revision, resolved) { Configuration = snapshot }, placementDeclaration);
    }
}
