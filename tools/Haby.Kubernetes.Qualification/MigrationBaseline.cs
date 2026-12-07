using System.Text.Json.Nodes;
using Haby.Configuration.Contracts;
using Haby.Kubernetes;
using Haby.Operator.Contracts;
using k8s;
using k8s.Models;

internal sealed record MigrationBaseline(V1Deployment Deployment, V1Service Service, V1Ingress Ingress)
{
    internal const string OldImage = "docker.io/library/nginx@sha256:a8b39bd9cf0f83869a2162827a0caf6137ddf759d50a171451b335cecc87d236";
    private const string Name = "migration-consumer";
    private const string Legacy = "migration-legacy-source";
    private string? previousAccountUid;

    internal static async Task<MigrationBaseline> CreateAsync(Kubernetes api, string scope, AdoptionSource source, CancellationToken token)
    {
        await api.CoreV1.CreateNamespacedConfigMapAsync(new()
        {
            Metadata = new() { Name = Legacy },
            Data = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["site.conf"] = "server { listen 8080; location /health { return 200 'legacy-ready'; } }"
            }
        }, scope, cancellationToken: token);
        var deployment = JsonNode.Parse("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"migration-consumer"},"spec":{
              "replicas":1,"minReadySeconds":1,"selector":{"matchLabels":{"app":"migration-consumer"}},
              "template":{"metadata":{"labels":{"app":"migration-consumer"}},"spec":{
                "containers":[{"name":"configured-consumer","image":"fixture","ports":[
                  {"name":"web","containerPort":8080},{"name":"dns","containerPort":5353,"protocol":"UDP"}],
                  "resources":{"requests":{"cpu":"100m","memory":"128Mi"},"limits":{"cpu":"1","memory":"512Mi"}},
                  "startupProbe":{"httpGet":{"port":"web","path":"/health"}},
                  "livenessProbe":{"tcpSocket":{"port":"web"}},
                  "readinessProbe":{"httpGet":{"port":"web","path":"/health"},"periodSeconds":1,"failureThreshold":1},
                  "volumeMounts":[{"name":"legacy-source","mountPath":"/etc/nginx/conf.d","readOnly":true}]}],
                "volumes":[{"name":"legacy-source","configMap":{"name":"migration-legacy-source","items":[{"key":"site.conf","path":"default.conf"}]}}]
              }}
            }}
            """u8)!;
        deployment["spec"]!["template"]!["spec"]!["containers"]![0]!["image"] = OldImage;
        if (source == AdoptionSource.HabyDelivery) deployment["spec"]!["replicas"] = 0;
        var created = await api.AppsV1.CreateNamespacedDeploymentAsync(KubernetesJson.Deserialize<V1Deployment>(deployment.ToJsonString()),
            scope, cancellationToken: token);
        var service = await api.CoreV1.CreateNamespacedServiceAsync(KubernetesJson.Deserialize<V1Service>("""
            {"apiVersion":"v1","kind":"Service","metadata":{"name":"migration-consumer"},"spec":{
              "selector":{"app":"migration-consumer"},"ports":[{"name":"web","port":8080,"targetPort":"web"},
                {"name":"dns","port":5353,"targetPort":"dns","protocol":"UDP"}]}}
            """), scope, cancellationToken: token);
        var ingress = await api.NetworkingV1.CreateNamespacedIngressAsync(KubernetesJson.Deserialize<V1Ingress>("""
            {"apiVersion":"networking.k8s.io/v1","kind":"Ingress","metadata":{"name":"migration-consumer"},
             "spec":{"ingressClassName":"fixture","rules":[{"host":"migration.example.test","http":{"paths":[
                {"path":"/","pathType":"Prefix","backend":{"service":{"name":"migration-consumer","port":{"number":8080}}}}
             ]}}]}}
            """), scope, cancellationToken: token);
        return new(created, service, ingress);
    }

    internal async Task RequireUntouchedAsync(Kubernetes api, string scope, CancellationToken token)
    {
        var current = await api.AppsV1.ReadNamespacedDeploymentAsync(Name, scope, cancellationToken: token);
        var service = await api.CoreV1.ReadNamespacedServiceAsync(Name, scope, cancellationToken: token);
        var ingress = await api.NetworkingV1.ReadNamespacedIngressAsync(Name, scope, cancellationToken: token);
        var accounts = await api.CoreV1.ListNamespacedServiceAccountAsync(scope, cancellationToken: token);
        var services = await api.CoreV1.ListNamespacedServiceAsync(scope, cancellationToken: token);
        if (current.Metadata.Uid != Deployment.Metadata.Uid || current.Metadata.Generation != Deployment.Metadata.Generation ||
            current.Metadata.Labels?.ContainsKey(DeploymentIntents.OwnerKey) == true ||
            service.Metadata.Uid != Service.Metadata.Uid || service.Metadata.Labels?.ContainsKey(DeploymentIntents.OwnerKey) == true ||
            ingress.Metadata.Uid != Ingress.Metadata.Uid || ingress.Metadata.Labels?.ContainsKey(DeploymentIntents.OwnerKey) == true ||
            accounts.Items.Any(a => a.Metadata.Name == Name + "-runtime") || services.Items.Any(s => s.Metadata.Name == Name + "-headless"))
            throw new InvalidDataException("Staged adoption changed Kubernetes before advance.");
    }

    internal async Task RequirePreviousAsync(Kubernetes api, string scope, CancellationToken token)
    {
        var current = await api.AppsV1.ReadNamespacedDeploymentAsync(Name, scope, cancellationToken: token);
        await RequireRetainedAsync(api, scope, current, token);
        previousAccountUid = (await api.CoreV1.ReadNamespacedServiceAccountAsync(Name + "-runtime", scope, cancellationToken: token)).Metadata.Uid;
        var legacy = current.Spec.Template.Spec.Containers.Single();
        if (current.Metadata.Generation <= Deployment.Metadata.Generation || current.Spec.Template.Spec.ServiceAccountName != Name + "-runtime" ||
            legacy.Image != OldImage || legacy.Env?.Any(x => x.Name == RuntimeBootstrap.Variable) == true ||
            current.Spec.Template.Spec.Volumes.Any(x => x.Name == "haby-runtime-token"))
            throw new InvalidDataException("Previous-source rollout changed source or did not select the new account.");
    }

    internal async Task RequireRetainedAsync(Kubernetes api, string scope, V1Deployment current, CancellationToken token)
    {
        var service = await api.CoreV1.ReadNamespacedServiceAsync(Name, scope, cancellationToken: token);
        var ingress = await api.NetworkingV1.ReadNamespacedIngressAsync(Name, scope, cancellationToken: token);
        var account = await api.CoreV1.ReadNamespacedServiceAccountAsync(Name + "-runtime", scope, cancellationToken: token);
        var headless = await api.CoreV1.ReadNamespacedServiceAsync(Name + "-headless", scope, cancellationToken: token);
        var source = await api.CoreV1.ReadNamespacedConfigMapAsync(Legacy, scope, cancellationToken: token);
        if (current.Metadata.Uid != Deployment.Metadata.Uid || service.Metadata.Uid != Service.Metadata.Uid ||
            service.Spec.ClusterIP != Service.Spec.ClusterIP || ingress.Metadata.Uid != Ingress.Metadata.Uid ||
            account.Metadata.Uid is not { Length: > 0 } || previousAccountUid is not null && account.Metadata.Uid != previousAccountUid ||
            headless.Spec.ClusterIP != "None" ||
            !source.Data.ContainsKey("site.conf") || !current.Spec.Template.Spec.Volumes.Any(x => x.ConfigMap?.Name == Legacy))
            throw new InvalidDataException("Migration identity or previous source changed.");
    }
}
