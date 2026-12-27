using System.Collections.Immutable;
using static Haby.Kubernetes.Contracts.KubernetesContract;

namespace Haby.Kubernetes.Contracts;

/// <summary>User metadata and the immutable equality selector, independent of ownership.</summary>
public sealed class WorkloadSelection
{
    public ImmutableSortedDictionary<string, string> Labels { get; }
    public ImmutableSortedDictionary<string, string>? Selector { get; }

    public WorkloadSelection(ImmutableSortedDictionary<string, string> labels, ImmutableSortedDictionary<string, string>? selector)
    {
        Labels = Validate(labels);
        if (selector is null) return;
        Selector = Validate(selector);
        Require(Selector.All(pair => Labels.TryGetValue(pair.Key, out var value) && value == pair.Value), "selector.labels");
    }

    private static ImmutableSortedDictionary<string, string> Validate(ImmutableSortedDictionary<string, string> map)
    {
        Require(map is { Count: > 0 and <= 64 }, "labels.count");
        foreach (var (key, value) in map)
        {
            Require(key.Length <= 253 && key is not ("haby.dev/owner" or "haby.dev/managed-workload" or
                "haby.dev/write-operation" or "haby.dev/target-generation"), "labels.key");
            var parts = key.Split('/');
            if (parts.Length == 2) Dns(parts[0]);
            Require(parts.Length <= 2 && Valid(parts[^1]) && Valid(value), "labels.syntax");
        }
        return map.WithComparers(StringComparer.Ordinal);

        static bool Valid(string value) => value is { Length: > 0 and <= 63 } &&
            Match(value, "[A-Za-z0-9](?:[A-Za-z0-9._-]*[A-Za-z0-9])?");
    }
}
