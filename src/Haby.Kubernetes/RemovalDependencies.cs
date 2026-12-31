using Haby.Application;
using k8s;
using k8s.Models;

namespace Haby.Kubernetes;

// One read of one subject. The caller supplies only the terminal predecessors from
// the authenticated generation journal, never a filtered declaration.
internal sealed class RemovalDependencies(string namespaceUid, IReadOnlyDictionary<string, WorkloadObjectTarget> predecessors)
{
    private readonly Dictionary<string, (WorkloadObjectTarget Target, string Version)> live = new(StringComparer.Ordinal);
    private readonly HashSet<string> absent = new(StringComparer.Ordinal);
    private HashSet<string>? roster;
    private k8s.Kubernetes? verifiedClient;
    private bool complete;
    private int sent;

    internal void RequireSubset(k8s.Kubernetes client, IEnumerable<string> roles)
    {
        if (roster is not null) throw Invalid();
        verifiedClient = client;
        roster = roles.ToHashSet(StringComparer.Ordinal);
        if (!roster.IsSupersetOf(predecessors.Keys)) throw Invalid();
    }

    internal async Task<bool> IsAbsentAsync(k8s.Kubernetes client, string role, WorkloadObjectTarget expected, CancellationToken token)
    {
        if (!ReferenceEquals(client, verifiedClient) || complete || roster?.Contains(role) != true) throw Invalid();
        if (!predecessors.TryGetValue(role, out var saved)) return false;
        if (saved != expected || !await RemovalVacancy.ObservedAsync(client, expected, namespaceUid, token) ||
            !absent.Add(role)) throw Invalid();
        return true;
    }

    internal void Present(string role, string kind, V1ObjectMeta metadata)
    {
        if (complete || roster?.Contains(role) != true || predecessors.ContainsKey(role) || string.IsNullOrWhiteSpace(metadata.ResourceVersion) ||
            !live.TryAdd(role, (new(metadata.NamespaceProperty, kind, metadata.Name, metadata.Uid), metadata.ResourceVersion)))
            throw Invalid();
    }

    internal void Complete()
    {
        if (complete || roster is null || !absent.SetEquals(predecessors.Keys) || !roster.SetEquals(live.Keys.Concat(absent))) throw Invalid();
        complete = true;
    }

    internal string Version(string role, WorkloadObjectTarget expected) =>
        complete && live.TryGetValue(role, out var item) && item.Target == expected ? item.Version : throw Invalid();

    // The caller has just rechecked the approved Deployment, namespace and delete permission.
    internal async Task DeleteNetworkAsync(k8s.Kubernetes client, string role, WorkloadObjectTarget target,
        Action dispatching, CancellationToken token)
    {
        var version = Version(role, target);
        if (!ReferenceEquals(client, verifiedClient) || target.Kind is not ("Service" or "Ingress") || Interlocked.Exchange(ref sent, 1) != 0) throw Invalid();
        var options = new V1DeleteOptions
        {
            Preconditions = new() { Uid = target.Identity, ResourceVersion = version }
        };
        token.ThrowIfCancellationRequested();
        dispatching();
        if (target.Kind == "Service")
            await client.CoreV1.DeleteNamespacedServiceAsync(target.Name, target.Scope, body: options, cancellationToken: token);
        else
            await client.NetworkingV1.DeleteNamespacedIngressAsync(target.Name, target.Scope, body: options, cancellationToken: token);
    }

    private static InvalidDataException Invalid() => new("Release dependency no longer matches the ordered journal.");
}
