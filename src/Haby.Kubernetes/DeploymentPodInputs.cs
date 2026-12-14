using System.Collections.Immutable;
using System.Text.Json.Nodes;
using Haby.Configuration.Contracts;
using Haby.Kubernetes.Contracts;
using static Haby.Kubernetes.DeploymentIntents;
using static Haby.Kubernetes.DeploymentObjects;

namespace Haby.Kubernetes;

public sealed record DeploymentPodInputs(ImmutableSortedDictionary<string, EnvironmentValue> Environment,
    ImmutableSortedDictionary<string, ExistingVolume> Volumes, ImmutableArray<VolumeMount> Mounts)
{
    internal static DeploymentPodInputs? From(KubernetesWorkload workload) =>
        workload.Environment.Count == 0 && workload.Volumes.Count == 0 && workload.Mounts.IsEmpty ? null :
            new(workload.Environment.ToImmutableSortedDictionary(StringComparer.Ordinal),
                workload.Volumes.ToImmutableSortedDictionary(StringComparer.Ordinal),
                workload.Mounts.OrderBy(x => x.MountPath, StringComparer.Ordinal).ToImmutableArray());

    internal static JsonObject Declaration(DeploymentPodInputs? inputs)
    {
        if (inputs is null) return new();
        Need(inputs.Environment is not null && inputs.Volumes is not null && !inputs.Mounts.IsDefault &&
            !inputs.Environment.ContainsKey(RuntimeBootstrap.Variable) && !inputs.Volumes.ContainsKey("haby-runtime-token") &&
            !inputs.Mounts.Any(mount => CollidesWithRuntimeMount(mount.MountPath)), "runtime-collision");
        var environment = new JsonObject();
        foreach (var (name, value) in inputs.Environment)
            environment[name] = value switch
            {
                EnvironmentValue.Literal literal => new JsonObject { ["value"] = literal.Value },
                EnvironmentValue.ConfigMap map => new JsonObject { ["configMapKey"] = Key(map.Reference) },
                EnvironmentValue.Secret secret => new JsonObject { ["secretKey"] = Key(secret.Reference) },
                _ => throw new WorkloadContractException("environment-shape")
            };
        var volumes = new JsonObject();
        foreach (var (name, volume) in inputs.Volumes)
        {
            var source = new JsonObject { ["name"] = volume.Name };
            if (volume.Kind == "persistentVolumeClaim") source["readOnly"] = volume.ReadOnly;
            else source["optional"] = volume.Optional;
            volumes[name] = new JsonObject { [volume.Kind] = source };
        }
        var mounts = new JsonArray(inputs.Mounts.Select(mount =>
        {
            var item = Mount(mount);
            item.Remove("name");
            item["volume"] = mount.Volume;
            return (JsonNode)item;
        }).ToArray());
        return new() { ["env"] = environment, ["volumes"] = volumes, ["mounts"] = mounts };
    }

    internal static void Create(JsonNode pod, JsonNode container, DeploymentPodInputs inputs)
    {
        foreach (var (location, field, _, values) in Entries(pod, container, inputs))
            if (values.Length > 0) location[field] = new JsonArray(values);
    }

    internal static void Matches(JsonNode pod, JsonNode container, DeploymentPodInputs inputs)
    {
        foreach (var (location, field, key, values) in Entries(pod, container, inputs))
        {
            if (values.Length == 0) continue;
            Need(location[field] is JsonArray, "pod-inputs-drift");
            var entries = location[field]!.AsArray();
            foreach (var expected in values)
            {
                var wanted = String(expected, key)!;
                var matching = entries.Where(node => node is JsonObject && String(node, key) == wanted).ToArray();
                Need(matching.Length == 1, "pod-inputs-drift");
                var actual = matching[0]!.DeepClone().AsObject();
                Normalize(field, actual);
                var canonical = expected.DeepClone().AsObject();
                Normalize(field, canonical);
                Need(JsonNode.DeepEquals(actual, canonical), "pod-inputs-drift");
            }
        }
    }

    private static void Normalize(string field, JsonObject item)
    {
        if (field == "env" && item["valueFrom"] is null && item["value"] is null)
            item["value"] = "";
        if (field == "volumeMounts" && item["readOnly"] is null)
            item["readOnly"] = false;
        foreach (var sourceName in new[] { "configMap", "secret", "persistentVolumeClaim" })
            if (item[sourceName] is JsonObject source)
            {
                if (sourceName != "persistentVolumeClaim" && source["optional"] is null) source["optional"] = false;
                if (sourceName == "persistentVolumeClaim" && source["readOnly"] is null) source["readOnly"] = false;
                if (sourceName != "persistentVolumeClaim" && source["defaultMode"]?.GetValue<int>() == 420) source.Remove("defaultMode");
            }
        if (item["valueFrom"] is JsonObject from)
            foreach (var name in new[] { "configMapKeyRef", "secretKeyRef" })
                if (from[name] is JsonObject source && source["optional"] is null) source["optional"] = false;
    }

    private static IEnumerable<(JsonNode Location, string Field, string Key, JsonObject[] Values)> Entries(
        JsonNode pod, JsonNode container, DeploymentPodInputs inputs)
    {
        yield return (container, "env", "name", inputs.Environment.Select(pair => EnvironmentEntry(pair.Key, pair.Value)).ToArray());
        yield return (pod, "volumes", "name", inputs.Volumes.Select(pair => Volume(pair.Key, pair.Value)).ToArray());
        yield return (container, "volumeMounts", "mountPath", inputs.Mounts.Select(Mount).ToArray());
    }

    private static JsonObject EnvironmentEntry(string name, EnvironmentValue value) => value switch
    {
        EnvironmentValue.Literal literal => new() { ["name"] = name, ["value"] = literal.Value },
        EnvironmentValue.ConfigMap map => new() { ["name"] = name, ["valueFrom"] = new JsonObject { ["configMapKeyRef"] = Key(map.Reference) } },
        EnvironmentValue.Secret secret => new() { ["name"] = name, ["valueFrom"] = new JsonObject { ["secretKeyRef"] = Key(secret.Reference) } },
        _ => throw new WorkloadContractException("environment-shape")
    };

    private static JsonObject Key(ObjectKey key) => new() { ["name"] = key.Name, ["key"] = key.Key, ["optional"] = key.Optional };

    private static JsonObject Volume(string name, ExistingVolume volume)
    {
        var source = volume.Kind switch
        {
            "configMap" => new JsonObject { ["name"] = volume.Name, ["optional"] = volume.Optional },
            "secret" => new JsonObject { ["secretName"] = volume.Name, ["optional"] = volume.Optional },
            "persistentVolumeClaim" => new JsonObject { ["claimName"] = volume.Name, ["readOnly"] = volume.ReadOnly },
            _ => throw new WorkloadContractException("volume-shape")
        };
        return new() { ["name"] = name, [volume.Kind] = source };
    }

    private static JsonObject Mount(VolumeMount mount)
    {
        var item = new JsonObject { ["name"] = mount.Volume, ["mountPath"] = mount.MountPath, ["readOnly"] = mount.ReadOnly };
        if (mount.SubPath is not null) item["subPath"] = mount.SubPath;
        return item;
    }
}
