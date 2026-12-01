using Haby.Kubernetes;
using k8s;
using k8s.Models;
using System.Text.Json.Nodes;

internal static class ConfiguredCorrectivePodSnapshot
{
    internal const int Limit = 16;
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CleanupReserve = TimeSpan.FromSeconds(40);

    internal enum Replacement { Unknown, Absent, Unscheduled, Waiting, ImagePull, RunningUnready, Ready, Exited, Terminating }

    internal readonly record struct Result(Replacement State, bool Old, bool Terminating)
    {
        internal string Record => !Enum.IsDefined(State) || State == Replacement.Unknown || (State == Replacement.Terminating && !Terminating) ? "Unknown unknown unknown" :
            $"{State} {(Old ? "true" : "false")} {(Terminating ? "true" : "false")}";
    }

    internal static async Task<Result> CaptureAsync(Kubernetes admin, DeploymentReceipt previous, string image, ConfiguredLifecycle lifetime)
    {
        try
        {
            var functional = lifetime.Functional;
            if (functional.Token.IsCancellationRequested || functional.Remaining <= ReadBudget ||
                lifetime.Remaining <= CleanupReserve + ReadBudget) return default;

            using var cap = new CancellationTokenSource(ReadBudget, lifetime.Clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(functional.Token, cap.Token);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            var selector = $"{DeploymentIntents.OwnerKey}={previous.Owner:N},{DeploymentIntents.ManagedKey}={previous.ManagedWorkload:N}";
            var sets = await admin.AppsV1.ListNamespacedReplicaSetAsync(previous.Namespace, labelSelector: selector, limit: Limit, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            var pods = await admin.CoreV1.ListNamespacedPodAsync(previous.Namespace, labelSelector: selector, limit: Limit, cancellationToken: token);
            token.ThrowIfCancellationRequested();
            return Classify(previous, image, sets, pods);
        }
        catch (Exception)
        {
            // Diagnostics must not replace the original corrective failure.
            return default;
        }
    }

    internal static Result Classify(DeploymentReceipt previous, string image, V1ReplicaSetList sets, V1PodList pods)
    {
        if (image == previous.Projection.Image || sets.Items is null || pods.Items is null ||
            !Complete(sets.Metadata, sets.Items.Count) || !Complete(pods.Metadata, pods.Items.Count)) return default;

        var byUid = new Dictionary<string, V1ReplicaSet>(StringComparer.Ordinal);
        var setNames = new HashSet<string>(StringComparer.Ordinal);
        var podNames = new HashSet<string>(StringComparer.Ordinal);
        var podUids = new HashSet<string>(StringComparer.Ordinal);
        V1ReplicaSet? current = null;
        foreach (var set in sets.Items)
        {
            var owner = Controller(set.Metadata, "Deployment");
            var template = set.Spec?.Template;
            if (!Owned(set.Metadata, previous) || owner?.Name != previous.Name || owner.Uid != previous.Uid ||
                !Managed(template?.Metadata?.Labels, previous) ||
                !byUid.TryAdd(set.Metadata.Uid, set) || !setNames.Add(set.Metadata.Name)) return default;

            var container = ManagedContainer(template?.Spec?.Containers, previous.Projection.Container);
            if (container is null) return default;
            if (container.Image == image)
            {
                if (current is not null || !MatchesCorrectedContainer(container, previous.Projection)) return default;
                current = set;
            }
            else if (container.Image != previous.Projection.Image) return default;
        }

        V1Pod? replacement = null;
        var old = false;
        var terminating = false;
        foreach (var pod in pods.Items)
        {
            var owner = Controller(pod.Metadata, "ReplicaSet");
            if (!Owned(pod.Metadata, previous) || owner is null || !byUid.TryGetValue(owner.Uid, out var set) ||
                owner.Name != set.Metadata.Name || !podNames.Add(pod.Metadata.Name) || !podUids.Add(pod.Metadata.Uid)) return default;
            var container = ManagedContainer(pod.Spec?.Containers, previous.Projection.Container);
            terminating |= pod.Metadata.DeletionTimestamp is not null;
            if (!ReferenceEquals(set, current))
            {
                if (container?.Image != previous.Projection.Image) return default;
                old = true;
                continue;
            }

            if (replacement is not null || container?.Image != image || !MatchesCorrectedContainer(container, previous.Projection)) return default;
            replacement = pod;
        }

        var state = replacement is null ? Replacement.Absent : State(replacement, previous.Projection.Container);
        return state == Replacement.Unknown ? default : new(state, old, terminating);
    }

    private static Replacement State(V1Pod pod, string container)
    {
        if (pod.Metadata.DeletionTimestamp is not null) return Replacement.Terminating;
        if (string.IsNullOrEmpty(pod.Spec.NodeName)) return Replacement.Unscheduled;
        var matches = pod.Status?.ContainerStatuses?.Where(x => x.Name == container).ToArray() ?? [];
        if (matches.Length != 1 || matches[0].State is not { } state) return Replacement.Unknown;
        if ((state.Waiting is not null ? 1 : 0) + (state.Running is not null ? 1 : 0) + (state.Terminated is not null ? 1 : 0) != 1)
            return Replacement.Unknown;
        if (state.Waiting is not null)
            return state.Waiting.Reason is "ErrImagePull" or "ImagePullBackOff" ? Replacement.ImagePull : Replacement.Waiting;
        if (state.Terminated is not null) return Replacement.Exited;
        var ready = pod.Status?.Conditions?.Where(x => x.Type == "Ready").ToArray() ?? [];
        if (ready.Length > 1 || (ready.Length == 1 && ready[0].Status is not ("True" or "False" or "Unknown"))) return Replacement.Unknown;
        return matches[0].Ready && ready is [{ Status: "True" }] ? Replacement.Ready : Replacement.RunningUnready;
    }

    private static bool MatchesCorrectedContainer(V1Container container, DeploymentProjection previous)
    {
        try
        {
            // Corrective planning permits only an image delta in these managed fields.
            var value = JsonNode.Parse(KubernetesJson.Serialize(container))!;
            if ((container.Ports?.Count ?? 0) != previous.Ports.Count ||
                (container.StartupProbe is null) != (previous.Probes.Startup is null) ||
                (container.LivenessProbe is null) != (previous.Probes.Liveness is null) ||
                (container.ReadinessProbe is null) != (previous.Probes.Readiness is null)) return false;
            DeploymentPortsAndProbes.Matches(value, previous);
            DeploymentResources.Matches(value, previous.Resources);
            return true;
        }
        catch (Exception) { return false; }
    }

    private static V1Container? ManagedContainer(IList<V1Container>? containers, string name) =>
        containers?.Where(x => x.Name == name).Take(2).ToArray() is [var container] ? container : null;

    private static bool Complete(V1ListMeta? meta, int count) => count <= Limit && meta is not null &&
        !string.IsNullOrEmpty(meta.ResourceVersion) && string.IsNullOrEmpty(meta.ContinueProperty) && meta.RemainingItemCount is null or 0;

    private static bool Owned(V1ObjectMeta? meta, DeploymentReceipt receipt) => meta is not null &&
        meta.NamespaceProperty == receipt.Namespace && !string.IsNullOrEmpty(meta.Name) && !string.IsNullOrEmpty(meta.Uid) &&
        Managed(meta.Labels, receipt);

    private static bool Managed(IDictionary<string, string>? labels, DeploymentReceipt receipt) => labels is not null &&
        labels.TryGetValue(DeploymentIntents.OwnerKey, out var owner) && owner == receipt.Owner.ToString("N") &&
        labels.TryGetValue(DeploymentIntents.ManagedKey, out var managed) && managed == receipt.ManagedWorkload.ToString("N");

    private static V1OwnerReference? Controller(V1ObjectMeta? meta, string kind)
    {
        if (meta?.OwnerReferences is not { Count: > 0 and <= 16 } references) return null;
        return references.Where(x => x.Controller == true).Take(2).ToArray() is
            [{ ApiVersion: "apps/v1", Name.Length: > 0, Uid.Length: > 0 } owner] && owner.Kind == kind ? owner : null;
    }
}
