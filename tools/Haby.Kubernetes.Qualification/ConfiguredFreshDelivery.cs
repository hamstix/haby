using System.Text;
using Haby.Configuration.Contracts;
using k8s.Models;

internal static class ConfiguredFreshDelivery
{
    internal static async Task<bool> IsDeliveredAsync(bool requested, string excludedUid,
        Func<CancellationToken, Task<V1Pod?>> find, Func<V1Pod, CancellationToken, Task<bool>> hasMarker,
        Func<V1Pod, CancellationToken, Task<V1Pod?>> confirm, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!requested) return false;
        var pod = await find(token);
        if (!IsFresh(pod, excludedUid) || !await hasMarker(pod!, token)) return false;
        var current = await confirm(pod!, token);
        token.ThrowIfCancellationRequested();
        return IsFresh(current, excludedUid) && current!.Metadata.Uid == pod!.Metadata.Uid;
    }

    private static bool IsFresh(V1Pod? pod, string excludedUid) =>
        pod?.Metadata is { DeletionTimestamp: null, Uid.Length: > 0 } metadata && metadata.Uid != excludedUid;

    internal static V1Pod? SingleCandidate(IEnumerable<V1Pod> pods, string? excludedUid, Func<V1Pod, bool> matches) =>
        pods.Where(pod => pod.Metadata?.Uid != excludedUid && matches(pod)).SingleOrDefault();

    internal static bool IsExact(V1Pod pod, string ns, string account, string container, string image, string bootstrap) =>
        pod.Metadata is { DeletionTimestamp: null, Uid.Length: > 0, Name.Length: > 0 } metadata &&
        metadata.NamespaceProperty == ns && pod.Spec.ServiceAccountName == account &&
        pod.Spec.Containers.Count(c => c.Name == container && c.Image == image &&
            c.Env?.SingleOrDefault(e => e.Name == RuntimeBootstrap.Variable)?.Value == bootstrap) == 1;

    internal static V1OwnerReference? Controller(V1ObjectMeta metadata, string kind) =>
        metadata.OwnerReferences?.SingleOrDefault(x => x.Controller == true) is
        { ApiVersion: "apps/v1", Name.Length: > 0, Uid.Length: > 0 } owner && owner.Kind == kind ? owner : null;

    internal static bool HasExactParent(V1ReplicaSet set, V1OwnerReference owner, string ns, string deploymentName, string deploymentUid) =>
        !string.IsNullOrEmpty(deploymentUid) && set.Metadata.DeletionTimestamp is null &&
        set.Metadata.Name == owner.Name && set.Metadata.NamespaceProperty == ns && set.Metadata.Uid == owner.Uid &&
        Controller(set.Metadata, "Deployment") is { } parent && parent.Uid == deploymentUid && parent.Name == deploymentName;

    internal static async Task<bool> ReadMarkerAsync(Stream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        var characters = new char[4097];
        var length = await reader.ReadBlockAsync(characters.AsMemory(), token);
        if (length > 4096) throw new InvalidDataException("Consumer marker output bound exceeded.");
        return new string(characters, 0, length).Split('\n').Any(line => line.TrimEnd('\r') == "primary-started");
    }
}
