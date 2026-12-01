using System.Text;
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

    internal static async Task<bool> ReadMarkerAsync(Stream stream, CancellationToken token)
    {
        using var reader = new StreamReader(stream, new UTF8Encoding(false, true));
        var characters = new char[4097];
        var length = await reader.ReadBlockAsync(characters.AsMemory(), token);
        if (length > 4096) throw new InvalidDataException("Consumer marker output bound exceeded.");
        return new string(characters, 0, length).Split('\n').Any(line => line.TrimEnd('\r') == "primary-started");
    }
}
