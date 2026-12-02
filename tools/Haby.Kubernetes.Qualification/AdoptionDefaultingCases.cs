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
    internal static async Task Run(Kubernetes client, string scope, CancellationToken token)
    {
        const string name = "adoption-preview";
        var target = Target(scope);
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
    }

    private static EffectiveWorkload Target(string scope)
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
        var resolved = new ExactProviderResolutionSet(declaration, environment, [new(subject, environment, alias, provider, configuration, implementation)]);
        var placement = KubernetesContract.DecodePlacement(Encoding.UTF8.GetBytes(new JsonObject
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
        return KubernetesWorkloadPlanner.Resolve(declaration, ApplicationVersion.Create("1"), resolved,
            new([new(environment, alias, provider, configuration, implementation, placement)], [new(new(environment, alias), placement.Reference)])).Single();
    }
}
