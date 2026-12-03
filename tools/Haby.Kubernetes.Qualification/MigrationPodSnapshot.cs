using Haby.Configuration.Contracts;
using k8s.Models;
using static ConfiguredCorrectivePodSnapshot;

internal static class MigrationPodSnapshot
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CleanupReserve = TimeSpan.FromSeconds(40);
    private const string Container = "configured-consumer";

    internal static async Task<string> CaptureAsync(ConfiguredLifecycle lifetime, V1Deployment baseline, string image, bool previousInitial,
        Func<CancellationToken, Task<V1ReplicaSetList>> readSets, Func<CancellationToken, Task<V1PodList>> readPods)
    {
        if (lifetime.Token.IsCancellationRequested || lifetime.Remaining < CleanupReserve + ReadBudget)
            return nameof(Replacement.Unknown);

        try
        {
            using var cap = new CancellationTokenSource(ReadBudget, lifetime.Clock);
            using var linked = CancellationTokenSource.CreateLinkedTokenSource(lifetime.Token, cap.Token);
            var token = linked.Token;
            token.ThrowIfCancellationRequested();
            var sets = await readSets(token);
            token.ThrowIfCancellationRequested();
            var pods = await readPods(token);
            token.ThrowIfCancellationRequested();
            return Classify(baseline, image, previousInitial, sets, pods);
        }
        catch (Exception)
        {
            // Diagnostics must not replace the original migration failure.
            return nameof(Replacement.Unknown);
        }
    }

    internal static string Classify(V1Deployment baseline, string image, bool previousInitial, V1ReplicaSetList sets, V1PodList pods)
    {
        if (baseline.Metadata is not { Name.Length: > 0, Uid.Length: > 0, NamespaceProperty.Length: > 0 } deployment ||
            image.Length == 0 || sets.Items is null || pods.Items is null ||
            !Complete(sets.Metadata, sets.Items.Count) || !Complete(pods.Metadata, pods.Items.Count))
            return nameof(Replacement.Unknown);

        var byUid = new Dictionary<string, V1ReplicaSet>(StringComparer.Ordinal);
        var setNames = new HashSet<string>(StringComparer.Ordinal);
        V1ReplicaSet? target = null;
        string? bootstrap = null;
        foreach (var set in sets.Items)
        {
            if (!InScope(set.Metadata, deployment) || Controller(set.Metadata, "Deployment") is not { } owner ||
                owner.Name != deployment.Name || owner.Uid != deployment.Uid ||
                !byUid.TryAdd(set.Metadata.Uid, set) || !setNames.Add(set.Metadata.Name))
                return nameof(Replacement.Unknown);

            var container = TargetContainer(set.Spec?.Template?.Spec, deployment.Name, image);
            if (container is null) continue;
            var value = TargetBootstrap(container, previousInitial);
            if (value is null || target is not null || set.Metadata.DeletionTimestamp is not null)
                return nameof(Replacement.Unknown);
            target = set;
            bootstrap = value;
        }

        var podNames = new HashSet<string>(StringComparer.Ordinal);
        var podUids = new HashSet<string>(StringComparer.Ordinal);
        V1Pod? candidate = null;
        foreach (var pod in pods.Items)
        {
            if (!InScope(pod.Metadata, deployment) || Controller(pod.Metadata, "ReplicaSet") is not { } owner ||
                !byUid.TryGetValue(owner.Uid, out var set) || owner.Name != set.Metadata.Name ||
                !podNames.Add(pod.Metadata.Name) || !podUids.Add(pod.Metadata.Uid))
                return nameof(Replacement.Unknown);
            if (!ReferenceEquals(set, target)) continue;
            if (candidate is not null || TargetContainer(pod.Spec, deployment.Name, image) is not { } container ||
                TargetBootstrap(container, previousInitial) != bootstrap)
                return nameof(Replacement.Unknown);
            candidate = pod;
        }
        if (candidate is null) return nameof(Replacement.Absent);
        var state = State(candidate, Container);
        if (state != Replacement.Waiting) return state.ToString();

        // State already requires a scheduled Pod with exactly one matching, exclusively Waiting status.
        var consumer = candidate.Status.ContainerStatuses.Single(status => status.Name == Container);
        return consumer.State.Waiting.Reason switch
        {
            "ContainerCreating" => "WaitingCreating",
            "PodInitializing" => "WaitingInitializing",
            "CreateContainerConfigError" => "WaitingConfiguration",
            "CreateContainerError" or "RunContainerError" => "WaitingStartError",
            "CrashLoopBackOff" => PriorTermination(consumer),
            _ => nameof(Replacement.Waiting)
        };
    }

    private static string PriorTermination(V1ContainerStatus consumer)
    {
        const string unknown = "WaitingCrashLoop";
        if (consumer.RestartCount <= 0 ||
            consumer.LastState is not { Waiting: null, Running: null, Terminated: { } prior } ||
            prior is not { ContainerID.Length: > 0 and <= 1024, StartedAt: { } started, FinishedAt: { } finished } ||
            started == default || finished < started)
            return unknown;

        return (prior.Reason, prior.ExitCode, prior.Signal.GetValueOrDefault()) switch
        {
            ("OOMKilled", 137, 0 or 9) => "WaitingCrashLoopOom",
            ("Error", var exit, >= 1 and <= 64 and var signal) when exit == 128 + signal => "WaitingCrashLoopSignal",
            ("Completed", 0, 0) => "WaitingCrashLoopExitZero",
            ("Error", 1, 0) => "WaitingCrashLoopExitOne",
            ("Error", >= 2 and <= 255, 0) => "WaitingCrashLoopExitOther",
            _ => unknown
        };
    }

    private static bool InScope(V1ObjectMeta? metadata, V1ObjectMeta deployment) =>
        metadata is { Name.Length: > 0, Uid.Length: > 0, Labels: { } labels } &&
        metadata.NamespaceProperty == deployment.NamespaceProperty && labels.TryGetValue("app", out var app) && app == deployment.Name;

    private static V1Container? TargetContainer(V1PodSpec? spec, string deploymentName, string image) =>
        spec?.ServiceAccountName == deploymentName + "-runtime" && ManagedContainer(spec.Containers, Container) is { } container &&
        container.Image == image ? container : null;

    private static string? TargetBootstrap(V1Container container, bool previousInitial)
    {
        var bootstrap = container.Env?.Where(x => x.Name == RuntimeBootstrap.Variable).Take(2).ToArray() ?? [];
        if (previousInitial) return bootstrap.Length == 0 ? "" : null;
        return bootstrap is [{ ValueFrom: null, Value: { Length: > 0 and <= 65536 } value }] ? value : null;
    }
}
