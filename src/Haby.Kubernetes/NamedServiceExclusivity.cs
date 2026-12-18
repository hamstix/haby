using Haby.Application;
using k8s;
using k8s.Models;

namespace Haby.Kubernetes;

/// <summary>Bounded namespace evidence for a Service whose selector differs from its Deployment.</summary>
internal static class NamedServiceExclusivity
{
    internal const int MaximumObjects = 512;
    internal const int MaximumResponseBytes = 4 * 1024 * 1024;

    internal static Task RequireAsync(k8s.Kubernetes client, V1Deployment deployment,
        IReadOnlyList<IReadOnlyDictionary<string, string>> selectors, CancellationToken token, IReadinessReadAdmission? admission = null) =>
        RequireAsync(client, deployment.Metadata.NamespaceProperty, deployment.Metadata.Name, deployment, selectors, token, admission);

    internal static Task RequireVacantAsync(k8s.Kubernetes client, string scope, string name,
        IReadOnlyList<IReadOnlyDictionary<string, string>> selectors, CancellationToken token, IReadinessReadAdmission? admission = null) =>
        RequireAsync(client, scope, name, null, selectors, token, admission);

    private static async Task RequireAsync(k8s.Kubernetes client, string scope, string name, V1Deployment? deployment,
        IReadOnlyList<IReadOnlyDictionary<string, string>> selectors, CancellationToken token, IReadinessReadAdmission? admission)
    {
        if (selectors.Count == 0) return;
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(scope) || selectors.Any(selector => selector.Count == 0)) Refuse();
        var uid = deployment?.Metadata.Uid;
        if (deployment is not null)
        {
            var labels = deployment.Spec.Template.Metadata.Labels;
            if (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(deployment.Metadata.ResourceVersion) || labels is null ||
                selectors.Any(selector => !Matches(labels, selector))) Refuse();
        }

        var deployments = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AppsV1.ListNamespacedDeploymentAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var sets = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AppsV1.ListNamespacedReplicaSetAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var pods = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.CoreV1.ListNamespacedPodAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var stateful = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AppsV1.ListNamespacedStatefulSetAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var daemons = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AppsV1.ListNamespacedDaemonSetAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var jobs = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.BatchV1.ListNamespacedJobAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var cron = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.BatchV1.ListNamespacedCronJobAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var replication = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.CoreV1.ListNamespacedReplicationControllerAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        Complete(deployments.Metadata, deployments.Items); Complete(sets.Metadata, sets.Items); Complete(pods.Metadata, pods.Items);
        Complete(stateful.Metadata, stateful.Items); Complete(daemons.Metadata, daemons.Items); Complete(jobs.Metadata, jobs.Items);
        Complete(cron.Metadata, cron.Items); Complete(replication.Metadata, replication.Items);
        var target = deployments.Items.SingleOrDefault(item => item.Metadata.Name == name);
        if (deployment is null ? target is not null : target is null || target.Metadata.Uid != uid ||
            target.Metadata.Generation != deployment.Metadata.Generation || target.Metadata.ResourceVersion != deployment.Metadata.ResourceVersion) Refuse();
        if (deployments.Items.Any(item => item.Metadata.Uid != uid && Selected(item.Spec?.Template?.Metadata?.Labels)) ||
            stateful.Items.Any(item => Selected(item.Spec?.Template?.Metadata?.Labels)) ||
            daemons.Items.Any(item => Selected(item.Spec?.Template?.Metadata?.Labels)) ||
            jobs.Items.Any(item => Selected(item.Spec?.Template?.Metadata?.Labels)) ||
            cron.Items.Any(item => Selected(item.Spec?.JobTemplate?.Spec?.Template?.Metadata?.Labels)) ||
            replication.Items.Any(item => Selected(item.Spec?.Template?.Metadata?.Labels))) Refuse();
        var owned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var set in sets.Items)
        {
            var parent = Parent(set.Metadata);
            var targetOwner = deployment is not null && parent is { ApiVersion: "apps/v1", Kind: "Deployment" } && parent.Uid == uid && parent.Name == name;
            if (targetOwner) owned.Add(set.Metadata.Uid, set.Metadata.Name);
            else if (Selected(set.Spec?.Template?.Metadata?.Labels)) Refuse();
        }
        // An unlabeled Pod cannot satisfy a nonempty equality selector.
        foreach (var pod in pods.Items.Where(item => item.Metadata.Labels is { } labels && Selected(labels)))
        {
            var parent = Parent(pod.Metadata);
            if (parent is not { ApiVersion: "apps/v1", Kind: "ReplicaSet" } || !owned.TryGetValue(parent.Uid, out var set) || set != parent.Name) Refuse();
        }
        try
        {
            var current = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: ct), admission, token);
            if (deployment is null || current.Metadata.Uid != uid || current.Metadata.ResourceVersion != deployment.Metadata.ResourceVersion) Refuse();
        }
        catch (k8s.Autorest.HttpOperationException error) when (deployment is null && error.Response?.StatusCode == System.Net.HttpStatusCode.NotFound) { }

        bool Selected(IDictionary<string, string>? candidate)
        {
            if (candidate is null) Refuse();
            return selectors.Any(selector => Matches(candidate!, selector));
        }
        void Complete<T>(V1ListMeta metadata, IList<T> items) where T : IMetadata<V1ObjectMeta>
        {
            if (metadata is null || string.IsNullOrEmpty(metadata.ResourceVersion) || !string.IsNullOrEmpty(metadata.ContinueProperty) ||
                metadata.RemainingItemCount is not (null or 0) || items is null || items.Count > MaximumObjects ||
                items.Any(item => item.Metadata is not { } m || m.NamespaceProperty != scope || string.IsNullOrEmpty(m.Uid) || string.IsNullOrEmpty(m.Name)) ||
                items.Select(item => item.Metadata.Uid).Distinct(StringComparer.Ordinal).Count() != items.Count) Refuse();
        }
    }

    private static bool Matches(IDictionary<string, string> labels, IReadOnlyDictionary<string, string> selector) =>
        selector.Count > 0 && selector.All(pair => labels.TryGetValue(pair.Key, out var value) && pair.Value == value);

    private static V1OwnerReference? Parent(V1ObjectMeta metadata)
    {
        var parents = metadata.OwnerReferences?.Where(owner => owner.Controller == true).ToArray() ?? [];
        if (parents.Length > 1 || parents.Any(owner => string.IsNullOrEmpty(owner.Uid) || string.IsNullOrEmpty(owner.Name))) Refuse();
        return parents.SingleOrDefault();
    }

    [System.Diagnostics.CodeAnalysis.DoesNotReturn]
    private static void Refuse() => throw new InvalidDataException("Service selector exclusivity unavailable.");
}
