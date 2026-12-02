using System.Globalization;
using System.Text.Json.Nodes;
using k8s.Models;
using static Haby.Kubernetes.DeploymentIntents;

namespace Haby.Kubernetes;

internal sealed record AdoptionOwnership(Guid Owner, Guid Managed, long Generation, Guid Operation);

/// <summary>Ownership is on the object, outside the Deployment Pod template.</summary>
internal static class KubernetesAdoptionOwnership
{
    internal static JsonArray Takeover(V1ObjectMeta metadata, string scope, string name, string uid, AdoptionOwnership ownership)
    {
        if (!SameObject(metadata, scope, name, uid) || string.IsNullOrEmpty(metadata.ResourceVersion) ||
            Reserved.Any(key => metadata.Labels?.ContainsKey(key) == true || metadata.Annotations?.ContainsKey(key) == true))
            throw new InvalidDataException("Adoption takeover preconditions refused.");
        var patch = Preconditions(metadata, uid);
        Write(patch, metadata, ownership);
        return patch;
    }

    internal static JsonArray Preconditions(V1ObjectMeta metadata, string uid) =>
    [
        new JsonObject { ["op"] = "test", ["path"] = "/metadata/uid", ["value"] = uid },
        new JsonObject { ["op"] = "test", ["path"] = "/metadata/resourceVersion", ["value"] = metadata.ResourceVersion }
    ];

    internal static void Write(JsonArray patch, V1ObjectMeta metadata, AdoptionOwnership ownership)
    {
        AddMap("labels", metadata.Labels, OwnerKey, ownership.Owner.ToString("N"), ManagedKey, ownership.Managed.ToString("N"));
        AddMap("annotations", metadata.Annotations, OperationKey, ownership.Operation.ToString("N"),
            GenerationKey, ownership.Generation.ToString(CultureInfo.InvariantCulture));

        void AddMap(string label, IDictionary<string, string>? previous, string first, string firstValue, string second, string secondValue)
        {
            var path = "/metadata/" + label;
            if (previous is null or { Count: 0 })
                Add(path, new JsonObject { [first] = firstValue, [second] = secondValue });
            else
            {
                Add(path + "/" + DeploymentObjects.Pointer(first), JsonValue.Create(firstValue)!);
                Add(path + "/" + DeploymentObjects.Pointer(second), JsonValue.Create(secondValue)!);
            }
        }

        void Add(string path, JsonNode value) => patch.Add(new JsonObject { ["op"] = "add", ["path"] = path, ["value"] = value });
    }

    internal static bool Confirmed(V1ObjectMeta metadata, string scope, string name, string uid, AdoptionOwnership ownership) =>
        SameObject(metadata, scope, name, uid) &&
        Value(metadata.Labels, OwnerKey) == ownership.Owner.ToString("N") &&
        Value(metadata.Labels, ManagedKey) == ownership.Managed.ToString("N") &&
        Value(metadata.Annotations, OperationKey) == ownership.Operation.ToString("N") &&
        Value(metadata.Annotations, GenerationKey) == ownership.Generation.ToString(CultureInfo.InvariantCulture) &&
        metadata.Labels?.ContainsKey(OperationKey) != true && metadata.Labels?.ContainsKey(GenerationKey) != true &&
        metadata.Annotations?.ContainsKey(OwnerKey) != true && metadata.Annotations?.ContainsKey(ManagedKey) != true;

    private static string? Value(IDictionary<string, string>? map, string key) =>
        map is not null && map.TryGetValue(key, out var value) ? value : null;

    private static bool SameObject(V1ObjectMeta metadata, string scope, string name, string uid) =>
        !string.IsNullOrWhiteSpace(uid) && metadata.Uid == uid && metadata.NamespaceProperty == scope && metadata.Name == name &&
        ActiveWithoutOwner(metadata.DeletionTimestamp is not null, metadata.OwnerReferences is { Count: > 0 });

    internal static bool ActiveWithoutOwner(bool terminating, bool hasOwnerReferences) => !terminating && !hasOwnerReferences;
}
