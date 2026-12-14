using System.Text.Json.Nodes;
using Haby.Kubernetes;
using k8s;
using k8s.Models;

internal sealed record MigrationBaseline(V1Deployment Deployment, V1Service Service, V1Ingress Ingress)
{
    internal const string OldImage = "docker.io/library/nginx@sha256:a8b39bd9cf0f83869a2162827a0caf6137ddf759d50a171451b335cecc87d236";
    private const string Name = "migration-consumer";
    private const string Legacy = "migration-legacy-source";

    internal static async Task<MigrationBaseline> CreateAsync(Kubernetes api, string scope, CancellationToken token)
    {
        await api.CoreV1.CreateNamespacedConfigMapAsync(new()
        {
            Metadata = new() { Name = Legacy },
            Data = new Dictionary<string, string>(StringComparer.Ordinal)
            {
                ["site.conf"] = "server { listen 8080; location /health { return 200 'legacy-ready'; } }"
            }
        }, scope, cancellationToken: token);
        var created = await api.AppsV1.CreateNamespacedDeploymentAsync(DeploymentTarget(), scope, cancellationToken: token);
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

    internal static V1Deployment DeploymentTarget()
    {
        var deployment = JsonNode.Parse("""
            {"apiVersion":"apps/v1","kind":"Deployment","metadata":{"name":"migration-consumer"},"spec":{
              "replicas":1,"minReadySeconds":1,"selector":{"matchLabels":{"app":"migration-consumer"}},
              "template":{"metadata":{"labels":{"app":"migration-consumer"}},"spec":{
                "containers":[{"name":"configured-consumer","image":"fixture","imagePullPolicy":"IfNotPresent","ports":[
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
        return KubernetesJson.Deserialize<V1Deployment>(deployment.ToJsonString());
    }

    internal async Task WaitUntilReadyAsync(Kubernetes api, string scope, CancellationToken token)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(token);
        wait.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            while (!IsReady(await api.AppsV1.ReadNamespacedDeploymentAsync(Name, scope, cancellationToken: wait.Token)))
                await Task.Delay(100, wait.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            throw new TimeoutException("Old-image Deployment did not become ready.");
        }
    }

    internal bool IsReady(V1Deployment current)
    {
        RequireSameOldDeployment(current);
        return current.Status is { } status && status.ObservedGeneration == current.Metadata.Generation &&
            status.UpdatedReplicas == 1 && status.ReadyReplicas == 1 && status.AvailableReplicas == 1;
    }

    private void RequireSameOldDeployment(V1Deployment current)
    {
        if (Deployment.Metadata.Uid is not { Length: > 0 } || Deployment.Metadata.Generation is not > 0 ||
            current.Metadata.Uid != Deployment.Metadata.Uid || current.Metadata.Generation != Deployment.Metadata.Generation ||
            current.Metadata.Name != Name || current.Metadata.NamespaceProperty != Deployment.Metadata.NamespaceProperty ||
            current.Metadata.DeletionTimestamp is not null || current.Spec.Replicas != 1 ||
            current.Spec.Template.Spec.Containers.Single().Image != OldImage ||
            current.Metadata.Labels?.ContainsKey(DeploymentIntents.OwnerKey) == true)
            throw new InvalidDataException("Old-image Deployment changed before adoption.");
    }

    internal async Task RequireUntouchedAsync(Kubernetes api, string scope, CancellationToken token)
    {
        var current = await api.AppsV1.ReadNamespacedDeploymentAsync(Name, scope, cancellationToken: token);
        var service = await api.CoreV1.ReadNamespacedServiceAsync(Name, scope, cancellationToken: token);
        var ingress = await api.NetworkingV1.ReadNamespacedIngressAsync(Name, scope, cancellationToken: token);
        var accounts = await api.CoreV1.ListNamespacedServiceAccountAsync(scope, cancellationToken: token);
        var services = await api.CoreV1.ListNamespacedServiceAsync(scope, cancellationToken: token);
        if (!IsReady(current) || service.Metadata.Uid != Service.Metadata.Uid || service.Metadata.Labels?.ContainsKey(DeploymentIntents.OwnerKey) == true ||
            ingress.Metadata.Uid != Ingress.Metadata.Uid || ingress.Metadata.Labels?.ContainsKey(DeploymentIntents.OwnerKey) == true ||
            accounts.Items.Any(a => a.Metadata.Name == Name + "-runtime") || services.Items.Any(s => s.Metadata.Name == Name + "-headless"))
            throw new InvalidDataException("Staged adoption changed Kubernetes before advance.");
    }

    internal async Task RequireRetainedAsync(Kubernetes api, string scope, V1Deployment current, string expectedImage, CancellationToken token)
    {
        var service = await api.CoreV1.ReadNamespacedServiceAsync(Name, scope, cancellationToken: token);
        var ingress = await api.NetworkingV1.ReadNamespacedIngressAsync(Name, scope, cancellationToken: token);
        var account = await api.CoreV1.ReadNamespacedServiceAccountAsync(Name + "-runtime", scope, cancellationToken: token);
        var headless = await api.CoreV1.ReadNamespacedServiceAsync(Name + "-headless", scope, cancellationToken: token);
        var source = await api.CoreV1.ReadNamespacedConfigMapAsync(Legacy, scope, cancellationToken: token);
        if (current.Metadata.Uid != Deployment.Metadata.Uid || current.Metadata.Generation != Deployment.Metadata.Generation + 1 ||
            current.Spec.Template.Spec.Containers.Single().Image != expectedImage || expectedImage == OldImage || service.Metadata.Uid != Service.Metadata.Uid ||
            service.Spec.ClusterIP != Service.Spec.ClusterIP || ingress.Metadata.Uid != Ingress.Metadata.Uid ||
            account.Metadata.Uid is not { Length: > 0 } || current.Spec.Template.Spec.ServiceAccountName != Name + "-runtime" ||
            headless.Spec.ClusterIP != "None" ||
            !source.Data.ContainsKey("site.conf") || !current.Spec.Template.Spec.Volumes.Any(x => x.ConfigMap?.Name == Legacy))
            throw new InvalidDataException("Migration identity, rollout or unselected configuration source differs.");
    }
}
