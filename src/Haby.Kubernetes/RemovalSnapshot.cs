using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Haby.Application;

namespace Haby.Kubernetes;

// The active Deployment supplies the preimage for later checks after DELETE.
// An adopted selector may otherwise be available only as a hash.
internal sealed record RemovalSnapshot(string NamespaceUid, string DeploymentUid, Guid Managed,
    ImmutableSortedDictionary<string, string> Selector, ImmutableSortedDictionary<string, string> Labels)
{
    internal const string Format = "haby.kubernetes.removal-observation/v1";

    internal static DurableActionPayload Capture(JsonObject current, string namespaceUid, DeploymentIntent intent,
        DeploymentReceipt receipt, WorkloadMaintenanceBaseline? maintenance)
    {
        if (current["metadata"]?["ownerReferences"] is not (null or JsonArray { Count: 0 }) ||
            current["metadata"]?["finalizers"] is not (null or JsonArray { Count: 0 }) ||
            maintenance is not null && (!maintenance.Valid || maintenance.Uid != receipt.Uid)) throw Invalid();
        var observed = DeploymentMaintenance.Capture(current, intent, receipt);
        if (observed.Replicas != (maintenance?.EffectiveReplicas ?? receipt.Projection.Replicas)) throw Invalid();
        var snapshot = new RemovalSnapshot(namespaceUid, receipt.Uid, receipt.ManagedWorkload,
            Map(current["spec"]?["selector"]?["matchLabels"]), Map(current["spec"]?["template"]?["metadata"]?["labels"]));
        snapshot.Require(intent, receipt);
        return snapshot.Encode();

        static ImmutableSortedDictionary<string, string> Map(JsonNode? node) =>
            node is JsonObject map ? map.ToImmutableSortedDictionary(x => x.Key,
                x => x.Value?.GetValue<string>() ?? throw Invalid(), StringComparer.Ordinal) : throw Invalid();
    }

    internal static RemovalSnapshot Decode(DurableActionPayload payload, DeploymentIntent intent, DeploymentReceipt receipt)
    {
        var snapshot = Read(payload, intent.ManagedWorkload, receipt.Uid);
        snapshot.Require(intent, receipt);
        return snapshot;
    }

    internal static RemovalSnapshot Read(DurableActionPayload payload, Guid managedIdentity, string uid)
    {
        if (payload is not { Format: Format, Json.Length: > 0 and <= 32768 } ||
            JsonSerializer.Deserialize(payload.Json, RemovalMetadata.Default.RemovalSnapshot) is not
            { Selector: not null, Labels: not null } read) throw Invalid();
        var normalized = read with
        {
            Selector = read.Selector.WithComparers(StringComparer.Ordinal),
            Labels = read.Labels.WithComparers(StringComparer.Ordinal)
        };
        normalized.RequireIdentity(managedIdentity, uid);
        if (normalized.Encode() != payload) throw Invalid();
        return normalized;
    }

    private void RequireIdentity(Guid managedIdentity, string uid)
    {
        if (NamespaceUid is not { Length: > 0 and <= 128 } || NamespaceUid.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
            Managed == Guid.Empty || Managed != managedIdentity || DeploymentUid != uid ||
            Labels.Count == 0 || Selector.Count is 0 or > 64 ||
            Labels.Any(item => item.Key.Length is 0 or > 317 || item.Value is not { Length: <= 63 }) ||
            !Labels.TryGetValue(DeploymentIntents.OwnerKey, out var owner) || !Guid.TryParseExact(owner, "N", out var id) || id == Guid.Empty ||
            !Labels.TryGetValue(DeploymentIntents.ManagedKey, out var managed) || managed != Managed.ToString("N") ||
            Selector.Any(item => !Labels.TryGetValue(item.Key, out var value) || value != item.Value)) throw Invalid();
    }

    private void Require(DeploymentIntent intent, DeploymentReceipt receipt)
    {
        RequireIdentity(intent.ManagedWorkload, receipt.Uid);
        if (Managed != receipt.ManagedWorkload || Labels[DeploymentIntents.OwnerKey] != intent.Owner.ToString("N") ||
            intent.Target.Selection is { } selection && selection.Labels.Any(pair =>
                !Labels.TryGetValue(pair.Key, out var label) || label != pair.Value)) throw Invalid();
        if (intent.Target.AdoptedSelector is { } hash)
        {
            if (KubernetesAdoptionPlanning.SelectorHash(Selector) != hash) throw Invalid();
        }
        else if (intent.Target.Selection?.Selector is { } declared)
        {
            if (declared.Count != Selector.Count || declared.Any(item =>
                !Selector.TryGetValue(item.Key, out var value) || value != item.Value)) throw Invalid();
        }
        else if (Selector.Count != 2 || !Selector.ContainsKey(DeploymentIntents.OwnerKey) ||
            !Selector.ContainsKey(DeploymentIntents.ManagedKey)) throw Invalid();
    }

    private DurableActionPayload Encode()
    {
        var json = JsonSerializer.Serialize(this, RemovalMetadata.Default.RemovalSnapshot);
        if (Encoding.UTF8.GetByteCount(json) > 32768) throw Invalid();
        return new(Format, json);
    }

    private static InvalidDataException Invalid() => new("Retiring Deployment evidence differs.");
}

[JsonSerializable(typeof(RemovalSnapshot))]
internal partial class RemovalMetadata : JsonSerializerContext;
