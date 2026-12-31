using Haby.Application;
using k8s;
using k8s.Models;

namespace Haby.Kubernetes;

internal sealed record SelectionService(string Name, string Uid, string? ResourceVersion, IReadOnlyDictionary<string, string> Selector,
    AdoptionOwnership? Ownership = null, bool PendingAdopt = false);

/// <summary>Prove both selection directions against a bounded namespace inventory.</summary>
internal static class NamedServiceExclusivity
{
    internal const int MaximumObjects = 512;
    internal const int MaximumResponseBytes = 4 * 1024 * 1024;

    private sealed class Snapshot(IDictionary<string, string> labels, IReadOnlyList<IReadOnlyDictionary<string, string>> selectors)
        : IWorkloadSelectionSnapshot
    {
        internal IDictionary<string, string> Labels { get; } = labels;
        internal IReadOnlyList<IReadOnlyDictionary<string, string>> Selectors { get; } = selectors;

        public void RequireDisjoint(IWorkloadSelectionSnapshot peer)
        {
            if (peer is not Snapshot other || Selectors.Any(selector => Matches(other.Labels, selector))) Refuse();
        }
    }

    internal static async Task<IWorkloadSelectionSnapshot> RequireTargetAsync(k8s.Kubernetes client, KubernetesAdoptionProof proof, V1Deployment? deployment,
        IReadOnlyList<SelectionService> services, AdoptionOwnership? ownership, CancellationToken token, IReadinessReadAdmission? admission = null)
    {
        var effective = proof.Replacement is null && deployment?.Spec.Template.Metadata.Labels is { } existing
            ? existing.ToDictionary(StringComparer.Ordinal) : new Dictionary<string, string>(StringComparer.Ordinal);
        var selectors = new List<IReadOnlyDictionary<string, string>>();
        if ((proof.Selection?.Selector ?? proof.SelectorLabels) is { } primary)
        {
            selectors.Add(primary);
            foreach (var (key, value) in primary) Add(key, value);
        }
        if (proof.Selection is { } selection)
            foreach (var (key, value) in selection.Labels) Add(key, value);
        if (ownership is not null)
        {
            Add(DeploymentIntents.OwnerKey, ownership.Owner.ToString("N"));
            Add(DeploymentIntents.ManagedKey, ownership.Managed.ToString("N"));
            if (selectors.Count == 0) selectors.Add(InternalAdoptionTakeoverAction.Selector(proof, ownership));
        }
        if (proof.Service?.ReplacementSelector is { } ordinary) selectors.Add(ordinary);
        if (proof.Headless?.ReplacementSelector is { } headless) selectors.Add(headless);
        foreach (var service in proof.NamedServices ?? [])
            if (service.ExclusiveSelector is { } distinct) selectors.Add(distinct);
        if (proof.Selection is not null || proof.SelectorLabels is not null)
            await RequireAsync(client, proof.Namespace, proof.Objects.Single(item => item.Role == "deployment").Name, deployment,
                selectors, token, admission, services, effective, proof.Replacement is not null ? proof : null);
        return new Snapshot(effective, selectors);

        void Add(string key, string value)
        {
            if (effective.TryGetValue(key, out var current) && current != value) Refuse();
            effective[key] = value;
        }
    }

    internal static Task RequireAsync(k8s.Kubernetes client, V1Deployment deployment,
        IReadOnlyList<IReadOnlyDictionary<string, string>> selectors, CancellationToken token, IReadinessReadAdmission? admission = null,
        IReadOnlyList<SelectionService>? services = null, IDictionary<string, string>? effective = null) =>
        RequireAsync(client, deployment.Metadata.NamespaceProperty, deployment.Metadata.Name, deployment, selectors, token, admission, services ?? [], effective);

    internal static Task RequireVacantAsync(k8s.Kubernetes client, string scope, string name,
        IReadOnlyList<IReadOnlyDictionary<string, string>> selectors, CancellationToken token, IReadinessReadAdmission? admission = null,
        IReadOnlyList<SelectionService>? services = null, IDictionary<string, string>? effective = null) =>
        RequireAsync(client, scope, name, null, selectors, token, admission, services ?? [], effective);

    internal static Task RequireRetiredAsync(k8s.Kubernetes client, string scope, string name, string deploymentUid,
        string? account, IReadOnlyDictionary<string, string> selector, IDictionary<string, string> labels,
        CancellationToken token, IReadinessReadAdmission? admission = null)
    {
        if (string.IsNullOrWhiteSpace(deploymentUid) || account is not null && account != name + "-runtime" ||
            !labels.TryGetValue(DeploymentIntents.ManagedKey, out var managed) || string.IsNullOrWhiteSpace(managed)) Refuse();
        return RequireAsync(client, scope, name, null, [selector], token, admission, [], labels,
            removedUid: deploymentUid, removedAccount: account);
    }

    private static async Task RequireAsync(k8s.Kubernetes client, string scope, string name, V1Deployment? deployment,
        IReadOnlyList<IReadOnlyDictionary<string, string>> selectors, CancellationToken token, IReadinessReadAdmission? admission,
        IReadOnlyList<SelectionService> services, IDictionary<string, string>? effective, KubernetesAdoptionProof? replacement = null,
        string? removedUid = null, string? removedAccount = null)
    {
        if (selectors.Count == 0 && effective is null) return;
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(scope) || selectors.Any(selector => selector.Count == 0)) Refuse();
        var retired = deployment is null ? replacement : null;
        var uid = deployment?.Metadata.Uid;
        if (deployment is not null && (string.IsNullOrEmpty(uid) || string.IsNullOrEmpty(deployment.Metadata.ResourceVersion))) Refuse();
        var labels = effective ?? deployment?.Spec.Template.Metadata.Labels ?? selectors.First().ToDictionary(StringComparer.Ordinal);
        if (labels.Count == 0 || selectors.Any(selector => !Matches(labels, selector))) Refuse();

        var deployments = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AppsV1.ListNamespacedDeploymentAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var sets = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AppsV1.ListNamespacedReplicaSetAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var pods = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.CoreV1.ListNamespacedPodAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var stateful = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AppsV1.ListNamespacedStatefulSetAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var daemons = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AppsV1.ListNamespacedDaemonSetAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var jobs = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.BatchV1.ListNamespacedJobAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var cron = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.BatchV1.ListNamespacedCronJobAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var replication = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.CoreV1.ListNamespacedReplicationControllerAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        var network = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.CoreV1.ListNamespacedServiceAsync(scope, limit: MaximumObjects, cancellationToken: ct), admission, token);
        Complete(network.Metadata, network.Items);
        foreach (var expected in services)
        {
            var service = network.Items.SingleOrDefault(item => item.Metadata.Name == expected.Name);
            if (service is null || service.Metadata.Uid != expected.Uid || service.Metadata.DeletionTimestamp is not null ||
                expected.Ownership is { } owner && !KubernetesAdoptionOwnership.Confirmed(service.Metadata, scope, expected.Name, expected.Uid, owner) ||
                expected.ResourceVersion is not null && service.Metadata.ResourceVersion != expected.ResourceVersion ||
                service.Spec?.Selector is not { } actual || actual.Count != expected.Selector.Count || !Matches(actual, expected.Selector))
                Refuse();
            if (expected.PendingAdopt)
                _ = KubernetesAdoptionPlanning.Identity(service.Metadata, scope, expected.Name, "service", "", "Service");
        }
        foreach (var service in network.Items)
            if (service.Spec is null || service.Spec.Selector is { Count: > 0 } selected &&
                selected.All(pair => labels.TryGetValue(pair.Key, out var value) && pair.Value == value) &&
                !services.Any(expected => expected.Uid == service.Metadata.Uid && expected.Name == service.Metadata.Name)) Refuse();

        Complete(deployments.Metadata, deployments.Items); Complete(sets.Metadata, sets.Items); Complete(pods.Metadata, pods.Items);
        Complete(stateful.Metadata, stateful.Items); Complete(daemons.Metadata, daemons.Items); Complete(jobs.Metadata, jobs.Items);
        Complete(cron.Metadata, cron.Items); Complete(replication.Metadata, replication.Items);
        var target = deployments.Items.SingleOrDefault(item => item.Metadata.Name == name);
        if (deployment is null ? target is not null : target is null || target.Metadata.Uid != uid ||
            target.Metadata.Generation != deployment.Metadata.Generation || target.Metadata.ResourceVersion != deployment.Metadata.ResourceVersion) Refuse();
        if (deployments.Items.Any(item => item.Metadata.Uid != uid && Overlaps(item.Spec?.Template, item.Spec?.Selector)) ||
            stateful.Items.Any(item => Overlaps(item.Spec?.Template, item.Spec?.Selector)) ||
            daemons.Items.Any(item => Overlaps(item.Spec?.Template, item.Spec?.Selector)) ||
            jobs.Items.Any(item => Overlaps(item.Spec?.Template, item.Spec?.Selector)) ||
            cron.Items.Any(item => Selected(item.Spec?.JobTemplate?.Spec?.Template?.Metadata?.Labels) ||
                item.Spec?.JobTemplate?.Spec?.Selector is { } selector && Claims(selector, labels)) ||
            replication.Items.Any(item => Overlaps(item.Spec?.Template, new V1LabelSelector { MatchLabels = item.Spec?.Selector }))) Refuse();
        // A disjoint selector does not prove that a Pod or a scaled-down
        // controller is independent of the runtime account being retired.
        if (removedAccount is not null &&
            (pods.Items.Any(x => UsesAccount(x.Spec)) ||
             deployments.Items.Any(x => UsesAccount(x.Spec?.Template?.Spec)) ||
             sets.Items.Any(x => UsesAccount(x.Spec?.Template?.Spec)) ||
             stateful.Items.Any(x => UsesAccount(x.Spec?.Template?.Spec)) ||
             daemons.Items.Any(x => UsesAccount(x.Spec?.Template?.Spec)) ||
             jobs.Items.Any(x => UsesAccount(x.Spec?.Template?.Spec)) ||
             cron.Items.Any(x => UsesAccount(x.Spec?.JobTemplate?.Spec?.Template?.Spec)) ||
             replication.Items.Any(x => UsesAccount(x.Spec?.Template?.Spec)))) Refuse();
        bool UsesAccount(V1PodSpec? spec) => spec is null || spec.ServiceAccountName == removedAccount ||
            spec.ServiceAccount is { } alias && (alias == removedAccount || spec.ServiceAccountName is { } name && name != alias);

        var retiredUid = removedUid ?? retired?.Objects.Single(item => item.Role == "deployment").Uid;
        if (retired is not null && string.IsNullOrEmpty(retiredUid)) Refuse();
        var owned = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var set in sets.Items)
        {
            var parent = Parent(set.Metadata);
            if (retiredUid is not null && set.Metadata.OwnerReferences?.Any(owner => owner.Uid == retiredUid) == true) Refuse();
            var targetOwner = deployment is not null && parent is { ApiVersion: "apps/v1", Kind: "Deployment" } && parent.Uid == uid && parent.Name == name;
            if (targetOwner) owned.Add(set.Metadata.Uid, set.Metadata.Name);
            else if (set.Metadata.Labels is { } objectLabels && Selected(objectLabels) || Overlaps(set.Spec?.Template, set.Spec?.Selector)) Refuse();
        }
        foreach (var pod in pods.Items)
        {
            var selected = pod.Metadata.Labels is { } podLabels && Selected(podLabels);
            if (!selected && replacement is null) continue;
            var parent = Parent(pod.Metadata);
            var own = parent is { ApiVersion: "apps/v1", Kind: "ReplicaSet" } && owned.TryGetValue(parent.Uid, out var set) && set == parent.Name;
            if (selected && !own) Refuse();
            if (own && replacement is not null)
                DeploymentPodInputs.RequireObservedPod(deployment!.Spec.Template.Spec, pod.Spec);
        }
        try
        {
            var current = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: ct), admission, token);
            if (deployment is null || current.Metadata.Uid != uid || current.Metadata.ResourceVersion != deployment.Metadata.ResourceVersion) Refuse();
        }
        catch (k8s.Autorest.HttpOperationException error) when (deployment is null && error.Response?.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            if (removedUid is not null && !RemovalVacancy.Missing(error, new(scope, "Deployment", name, removedUid))) Refuse();
        }

        bool Overlaps(V1PodTemplateSpec? template, V1LabelSelector? selector) =>
            Selected(template?.Metadata?.Labels) || Claims(selector, labels);

        bool Selected(IDictionary<string, string>? candidate)
        {
            if (candidate is null) Refuse();
            // A surviving managed label can block retirement even if an old
            // recipient's application labels changed. It never grants ownership.
            return removedUid is not null && candidate!.TryGetValue(DeploymentIntents.ManagedKey, out var managed) &&
                managed == labels[DeploymentIntents.ManagedKey] ||
                selectors.Any(selector => Matches(candidate!, selector)) ||
                retired?.Replacement is { } previous && Matches(candidate!, previous.OldSelector);
        }
        void Complete<T>(V1ListMeta metadata, IList<T> items) where T : IMetadata<V1ObjectMeta>
        {
            if (metadata is null || string.IsNullOrEmpty(metadata.ResourceVersion) || !string.IsNullOrEmpty(metadata.ContinueProperty) ||
                metadata.RemainingItemCount is not (null or 0) || items is null || items.Count > MaximumObjects ||
                items.Any(item => item is null || item.Metadata is not { } m || m.NamespaceProperty != scope || string.IsNullOrEmpty(m.Uid) || string.IsNullOrEmpty(m.Name)) ||
                items.Select(item => item.Metadata.Name).Distinct(StringComparer.Ordinal).Count() != items.Count ||
                items.Select(item => item.Metadata.Uid).Distinct(StringComparer.Ordinal).Count() != items.Count) Refuse();
        }
    }

    private static bool Claims(V1LabelSelector? selector, IDictionary<string, string> labels)
    {
        if (selector is null || (selector.MatchLabels?.Count ?? 0) + (selector.MatchExpressions?.Count ?? 0) is 0 or > 64) Refuse();
        var matches = selector.MatchLabels?.All(pair => labels.TryGetValue(pair.Key, out var value) && value == pair.Value) ?? true;
        foreach (var term in selector.MatchExpressions ?? [])
        {
            if (term is null || string.IsNullOrEmpty(term.Key)) Refuse();
            var present = labels.TryGetValue(term.Key, out var value);
            // A Plan has no managed identity yet, but both ownership keys will be present.
            var guaranteed = present || term.Key is DeploymentIntents.OwnerKey or DeploymentIntents.ManagedKey;
            matches &= term.OperatorProperty switch
            {
                "In" when term.Values is { Count: > 0 and <= 64 } => present && term.Values.Contains(value!),
                "NotIn" when term.Values is { Count: > 0 and <= 64 } => !present || !term.Values.Contains(value!),
                "Exists" when term.Values is null or { Count: 0 } => guaranteed,
                "DoesNotExist" when term.Values is null or { Count: 0 } => !guaranteed,
                _ => throw new InvalidDataException("Controller selector unavailable.")
            };
        }
        return matches;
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
