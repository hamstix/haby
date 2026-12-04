using System.Security.Cryptography;
using System.Text;
using k8s;
using Haby.Configuration.Contracts;
using k8s.Models;
using static ConfiguredCorrectivePodSnapshot;

internal static class MigrationPodSnapshot
{
    private static readonly TimeSpan ReadBudget = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CatalogDisposalReserve = TimeSpan.FromSeconds(20);
    internal const int PreviousLogLimit = 4096;
    private const string ExitOne = "WaitingCrashLoopExitOne";
    private const string Container = "configured-consumer";

    internal static async Task<string> CaptureAsync(ConfiguredLifecycle lifetime, V1Deployment baseline, string image, bool previousInitial,
        Func<CancellationToken, Task<V1ReplicaSetList>> readSets, Func<CancellationToken, Task<V1PodList>> readPods,
        Func<V1Pod, CancellationToken, Task<Stream>>? readPreviousLog = null,
        Func<V1Pod, CancellationToken, Task<V1Pod>>? confirmPod = null)
    {
        if (lifetime.Token.IsCancellationRequested || lifetime.Remaining < CatalogDisposalReserve + ReadBudget)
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
            var state = Classify(baseline, image, previousInitial, sets, pods, out var candidate);
            if (state != ExitOne || previousInitial || candidate is null || readPreviousLog is null || confirmPod is null)
                return state;

            return await CorrelateMarkerAsync(candidate, readPreviousLog, confirmPod, token);
        }
        catch (Exception)
        {
            // Diagnostics must not replace the original migration failure.
            return nameof(Replacement.Unknown);
        }
    }

    internal static string Classify(V1Deployment baseline, string image, bool previousInitial, V1ReplicaSetList sets, V1PodList pods)
        => Classify(baseline, image, previousInitial, sets, pods, out _);

    private static string Classify(V1Deployment baseline, string image, bool previousInitial, V1ReplicaSetList sets,
        V1PodList pods, out V1Pod? candidate)
    {
        candidate = null;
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
            ("Error", 1, 0) => ExitOne,
            ("Error", >= 2 and <= 255, 0) => "WaitingCrashLoopExitOther",
            _ => unknown
        };
    }

    private static async Task<string> CorrelateMarkerAsync(V1Pod candidate,
        Func<V1Pod, CancellationToken, Task<Stream>> readPreviousLog,
        Func<V1Pod, CancellationToken, Task<V1Pod>> confirmPod, CancellationToken token)
    {
        try
        {
            token.ThrowIfCancellationRequested();
            var before = CrashIdentity(candidate);
            if (before is null) return ExitOne;

            string? marker;
            using (var stream = await readPreviousLog(candidate, token))
                marker = await ReadMarkerAsync(stream, token);
            token.ThrowIfCancellationRequested();
            if (marker is null) return ExitOne;

            var current = await confirmPod(candidate, token);
            token.ThrowIfCancellationRequested();
            return before == CrashIdentity(current) ? ExitOne + " Marker " + marker : ExitOne;
        }
        catch (Exception)
        {
            // A supplemental read cannot erase the verified prior termination class.
            return ExitOne;
        }
    }

    private sealed record CrashStamp(string Namespace, string Name, string Uid, string App, string Template,
        string OwnerName, string OwnerUid, string Spec, int Restarts, string PreviousId, DateTime? Started, DateTime? Finished);

    private static CrashStamp? CrashIdentity(V1Pod pod)
    {
        if (pod.Metadata is not { DeletionTimestamp: null, NamespaceProperty.Length: > 0, Name.Length: > 0, Uid.Length: > 0,
                Labels: { } labels } metadata ||
            !labels.TryGetValue("app", out var app) || string.IsNullOrEmpty(app) ||
            !labels.TryGetValue("pod-template-hash", out var template) || string.IsNullOrEmpty(template) ||
            Controller(metadata, "ReplicaSet") is not { } owner ||
            State(pod, Container) != Replacement.Waiting)
            return null;

        var consumer = pod.Status.ContainerStatuses.Single(status => status.Name == Container);
        if (consumer.State.Waiting.Reason != "CrashLoopBackOff" || PriorTermination(consumer) != ExitOne) return null;

        var prior = consumer.LastState.Terminated;
        return new(metadata.NamespaceProperty, metadata.Name, metadata.Uid, app, template, owner.Name, owner.Uid,
            KubernetesJson.Serialize(pod.Spec), consumer.RestartCount, prior.ContainerID, prior.StartedAt, prior.FinishedAt);
    }

    private static async Task<string?> ReadMarkerAsync(Stream stream, CancellationToken token)
    {
        var bytes = new byte[PreviousLogLimit];
        try
        {
            var count = await stream.ReadAtLeastAsync(bytes.AsMemory(), bytes.Length, false, token);
            // Reject a server-capped response, partial lines and any additional lines.
            if (count < 2 || count >= PreviousLogLimit || bytes[count - 1] != '\n') return null;
            var length = bytes[count - 2] == '\r' ? count - 2 : count - 1;
            return Encoding.ASCII.GetString(bytes, 0, length) switch
            {
                "primary-started" => "PrimaryStarted",
                "runtime-startup-refused:invalid-bootstrap" => "InvalidBootstrap",
                "runtime-startup-refused:credential-unavailable" => "CredentialUnavailable",
                "runtime-startup-refused:invalid-credential" => "InvalidCredential",
                "runtime-startup-refused:invalid-response" => "InvalidResponse",
                "runtime-startup-refused:output-limit" => "OutputLimit",
                "runtime-startup-refused:identity-refused" => "IdentityRefused",
                "runtime-startup-refused:access-denied" => "AccessDenied",
                "runtime-startup-refused:configuration-unavailable" => "ConfigurationUnavailable",
                "runtime-startup-refused:transport-failure" => "TransportFailure",
                "runtime-startup-refused:caller-cancelled" => "CallerCancelled",
                "runtime-startup-refused:startup-deadline-exceeded" => "StartupDeadlineExceeded",
                "runtime-startup-refused:unknown" => "RefusedUnknown",
                "runtime-startup-refused:unknown;stage=args" => "RefusedArgs",
                "runtime-startup-refused:unknown;stage=endpoint-policy" => "RefusedEndpointPolicy",
                "runtime-startup-refused:unknown;stage=channel" => "RefusedChannel",
                "runtime-startup-refused:unknown;stage=client" => "RefusedClient",
                "runtime-startup-refused:unknown;stage=fetch" => "RefusedFetch",
                "runtime-startup-refused:unknown;stage=primary" => "RefusedPrimary",
                _ => null
            };
        }
        finally { CryptographicOperations.ZeroMemory(bytes); }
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
