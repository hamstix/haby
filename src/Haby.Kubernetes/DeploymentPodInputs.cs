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

    internal static void PatchEnvironment(JsonNode main, DeploymentPodInputs? before, DeploymentPodInputs? after,
        string path, Action<string, string, JsonNode?> add)
    {
        var old = before?.Environment ?? ImmutableSortedDictionary<string, EnvironmentValue>.Empty;
        var target = after?.Environment ?? ImmutableSortedDictionary<string, EnvironmentValue>.Empty;
        if (old.SequenceEqual(target)) return;
        var entries = EnvironmentEntries(main);
        var indexes = Enumerable.Range(0, entries.Count).ToDictionary(n => String(entries[n]!, "name")!, StringComparer.Ordinal);
        var added = target.Keys.Except(old.Keys, StringComparer.Ordinal).ToArray();
        Need(!added.Any(indexes.ContainsKey), "env-collision");
        foreach (var (key, value) in old)
        {
            if (target.TryGetValue(key, out var replacement) && replacement == value) continue;
            var entry = $"{path}/{indexes[key]}";
            add("test", entry + "/name", JsonValue.Create(key));
            if (replacement is not null) add("replace", entry, EnvironmentEntry(key, replacement));
        }
        foreach (var index in old.Keys.Except(target.Keys, StringComparer.Ordinal).Select(key => indexes[key]).OrderDescending())
            add("remove", $"{path}/{index}", null);
        if (main["env"] is null && added.Length != 0) add("add", path, new JsonArray());
        foreach (var key in added) add("add", path + "/-", EnvironmentEntry(key, target[key]));
    }

    internal static void RemovedEnvironment(JsonNode main, DeploymentPodInputs? before, DeploymentPodInputs? after)
    {
        if (before is null) return;
        foreach (var key in before.Environment.Keys.Except(after?.Environment.Keys ?? [], StringComparer.Ordinal))
            Need(!EnvironmentEntries(main).Any(item => String(item!, "name") == key), "removed-env-present");
    }

    private static JsonArray EnvironmentEntries(JsonNode main)
    {
        Need(main["env"] is null or JsonArray, "env-shape");
        var entries = main["env"]?.AsArray() ?? [];
        Need(entries.All(entry => entry is JsonObject && !string.IsNullOrEmpty(String(entry, "name"))) &&
            entries.Select(entry => String(entry!, "name")).Distinct(StringComparer.Ordinal).Count() == entries.Count, "env-identity");
        return entries;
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

    // ReadBaseline checks the values of all declared settings. A new object would
    // also drop any undeclared setting, so reject those before projecting it.
    internal static void RequireReplacementTemplate(JsonObject body, DeploymentProjection target)
    {
        var spec = body["spec"]!.AsObject();
        var template = spec["template"]!.AsObject();
        var pod = template["spec"]!.AsObject();
        RequireReplacementInputs(pod, target);
        var main = pod["containers"]![0]!.AsObject();
        Need(body["metadata"]?["finalizers"] is null or JsonArray { Count: 0 } &&
            spec.All(p => p.Key is "selector" or "replicas" or "minReadySeconds" or "progressDeadlineSeconds" or
                "strategy" or "template" or "revisionHistoryLimit" or "paused") &&
            spec["paused"]?.GetValue<bool>() != true && (spec["revisionHistoryLimit"]?.GetValue<int>() ?? 10) == 10 &&
            template.All(p => p.Key is "metadata" or "spec") &&
            template["metadata"]!.AsObject().All(p => p.Key == "labels" || p.Key == "creationTimestamp" && p.Value is null),
            "replacement.template");
        Need(pod.All(p => p.Key is "containers" or "volumes" or "imagePullSecrets" or "nodeSelector" or "initContainers" or
            "ephemeralContainers" or "serviceAccountName" or "serviceAccount" or "restartPolicy" or "dnsPolicy" or
            "schedulerName" or "securityContext" or "terminationGracePeriodSeconds") &&
            pod["securityContext"] is null or JsonObject { Count: 0 } &&
            (pod["terminationGracePeriodSeconds"]?.GetValue<long>() ?? 30) == 30 &&
            String(pod, "serviceAccountName") is null or "default" && String(pod, "serviceAccount") is null or "default" &&
            String(pod, "restartPolicy") is null or "Always" && String(pod, "dnsPolicy") is null or "ClusterFirst" &&
            String(pod, "schedulerName") is null or "default-scheduler" &&
            (pod["nodeSelector"]?.AsObject().Count ?? 0) == target.NodeSelector.Count, "replacement.pod-settings");
        var pulls = pod["imagePullSecrets"]?.AsArray() ?? [];
        Need(pulls.All(item => item is JsonObject { Count: 1 }) &&
            pulls.Select(item => String(item!, "name")).SequenceEqual(target.ImagePullSecrets), "replacement.pull-credentials");
        Need(main.All(p => p.Key is "name" or "image" or "ports" or "env" or "volumeMounts" or "resources" or
            "startupProbe" or "livenessProbe" or "readinessProbe" or "terminationMessagePath" or "terminationMessagePolicy" or
            "imagePullPolicy" or "envFrom" or "volumeDevices") &&
            String(main, "terminationMessagePath") is null or "/dev/termination-log" &&
            String(main, "terminationMessagePolicy") is null or "File" &&
            (main["ports"]?.AsArray().Count ?? 0) == target.Ports.Count &&
            (main["startupProbe"] is null) == (target.Probes.Startup is null) &&
            (main["livenessProbe"] is null) == (target.Probes.Liveness is null) &&
            (main["readinessProbe"] is null) == (target.Probes.Readiness is null), "replacement.container-settings");
        var image = target.Image[(target.Image.LastIndexOf('/') + 1)..];
        var pullPolicy = !image.Contains('@') && (!image.Contains(':') || image.EndsWith(":latest", StringComparison.Ordinal))
            ? "Always" : "IfNotPresent";
        Need(main["imagePullPolicy"] is null || String(main, "imagePullPolicy") == pullPolicy, "replacement.imagePullPolicy");
        DeploymentResources.RequireReplacement(main, target.Resources);
    }

    internal static void RequireRecreatedTemplate(JsonObject body, DeploymentProjection target)
    {
        if (target.Runtime is not null)
        {
            // Validate Haby's exact bootstrap, account and token before comparing user inputs.
            DeploymentObjects.Matches(body, target);
            body = body.DeepClone().AsObject();
            var spec = body["spec"]!["template"]!["spec"]!.AsObject();
            var main = spec["containers"]![0]!;
            spec.Remove("serviceAccountName");
            spec.Remove("serviceAccount");
            spec.Remove("automountServiceAccountToken");
            RemoveOwned(spec["volumes"]!.AsArray(), "haby-runtime-token");
            RemoveOwned(main["env"]!.AsArray(), RuntimeBootstrap.Variable);
            RemoveOwned(main["volumeMounts"]!.AsArray(), "haby-runtime-token");
        }
        RequireReplacementTemplate(body, target);

        static void RemoveOwned(JsonArray entries, string name) =>
            entries.Remove(entries.Single(item => item?["name"]?.GetValue<string>() == name));
    }

    // Admission may add inputs only to Pods, leaving the Deployment template unchanged.
    internal static void RequireObservedPod(k8s.Models.V1PodSpec template, k8s.Models.V1PodSpec? observed)
    {
        if (observed is null || observed.Containers?.Count != 1 || observed.InitContainers is { Count: > 0 } ||
            observed.EphemeralContainers is { Count: > 0 } ||
            (observed.ServiceAccountName ?? "default") != (template.ServiceAccountName ?? "default"))
            throw new InvalidDataException("Replacement Pod composition differs.");
        var pod = JsonNode.Parse(k8s.KubernetesJson.Serialize(observed))!;
        var expected = JsonNode.Parse(k8s.KubernetesJson.Serialize(template))!;
        var volumes = pod["volumes"]?.AsArray();
        // Ignore only the standard API account projection and its corresponding read-only mount.
        if (volumes?.Count == (expected["volumes"]?.AsArray().Count ?? 0) + 1 &&
            volumes.SingleOrDefault(item => item?["projected"] is not null &&
                item["name"]?.GetValue<string>().StartsWith("kube-api-access-", StringComparison.Ordinal) == true) is { } account &&
            account is JsonObject { Count: 2 } &&
            JsonNode.DeepEquals(account["projected"], JsonNode.Parse("""
                {"defaultMode":420,"sources":[{"serviceAccountToken":{"expirationSeconds":3607,"path":"token"}},
                {"configMap":{"name":"kube-root-ca.crt","items":[{"key":"ca.crt","path":"ca.crt"}]}},
                {"downwardAPI":{"items":[{"path":"namespace","fieldRef":{"apiVersion":"v1","fieldPath":"metadata.namespace"}}]}}]}
                """u8)) &&
            pod["containers"]![0]!["volumeMounts"] is JsonArray mounts &&
            mounts.SingleOrDefault(item => JsonNode.DeepEquals(item?["name"], account["name"])) is JsonObject { Count: 3 } mount &&
            mount["mountPath"]?.GetValue<string>() == "/var/run/secrets/kubernetes.io/serviceaccount" &&
            mount["readOnly"]?.GetValue<bool>() == true)
        {
            volumes.Remove(account);
            mounts.Remove(mount);
            if (volumes.Count == 0) pod.AsObject().Remove("volumes");
            if (mounts.Count == 0) pod["containers"]![0]!.AsObject().Remove("volumeMounts");
        }
        if (expected["enableServiceLinks"] is null && observed.EnableServiceLinks == true)
            pod.AsObject().Remove("enableServiceLinks");
        // A scheduled Pod has a node name and may have the two standard eviction tolerations.
        if (expected["tolerations"] is null && pod["tolerations"] is JsonArray { Count: 2 } tolerations &&
            new[] { "node.kubernetes.io/not-ready", "node.kubernetes.io/unreachable" }.All(key =>
                tolerations.Any(entry => JsonNode.DeepEquals(entry, new JsonObject
                {
                    ["key"] = key,
                    ["operator"] = "Exists",
                    ["effect"] = "NoExecute",
                    ["tolerationSeconds"] = 300
                }))))
            pod.AsObject().Remove("tolerations");
        foreach (var field in new[] { "containers", "volumes", "imagePullSecrets", "securityContext", "nodeSelector",
            "hostNetwork", "hostPID", "hostIPC", "hostUsers", "shareProcessNamespace", "dnsPolicy", "dnsConfig",
            "affinity", "tolerations", "schedulerName", "runtimeClassName", "topologySpreadConstraints",
            "hostAliases", "automountServiceAccountToken", "enableServiceLinks", "terminationGracePeriodSeconds" })
            if (!JsonNode.DeepEquals(expected[field], pod[field])) throw new InvalidDataException("Replacement Pod " + field + " differs.");
    }

    // Before replacement, compare the unowned Pod inputs in both directions. An
    // in-place patch may preserve additional entries that a fresh create would lose.
    internal static void RequireReplacementInputs(JsonObject pod, DeploymentProjection target)
    {
        Need(pod["containers"] is JsonArray { Count: 1 } && pod["containers"]![0] is JsonObject &&
            HasKey(pod["containers"]![0], "name", target.Container), "replacement.containers");
        var main = pod["containers"]![0]!;
        Need(pod["initContainers"] is null or JsonArray { Count: 0 }, "replacement.initContainers");
        Need(pod["ephemeralContainers"] is null or JsonArray { Count: 0 }, "replacement.ephemeralContainers");
        Need(main["envFrom"] is null or JsonArray { Count: 0 }, "replacement.envFrom");
        Need(main["volumeDevices"] is null or JsonArray { Count: 0 }, "replacement.volumeDevices");
        var inputs = target.PodInputs ?? new(ImmutableSortedDictionary<string, EnvironmentValue>.Empty,
            ImmutableSortedDictionary<string, ExistingVolume>.Empty, []);
        foreach (var (location, field, key, values) in Entries(pod, main, inputs))
        {
            var code = "replacement." + field;
            Need(location[field] is null or JsonArray, code);
            var entries = location[field]?.AsArray() ?? [];
            Need(entries.Count == values.Length, code + ".count");
            for (var index = 0; index < values.Length; index++)
            {
                var expected = values[index];
                var actual = field == "env" ? entries[index] :
                    entries.FirstOrDefault(entry => HasKey(entry, key, String(expected, key)!));
                Need(actual is JsonObject, code + ".entry");
                var copy = actual.DeepClone().AsObject();
                foreach (var source in new[] { "configMap", "secret" })
                    if (copy[source] is JsonObject volume && volume["defaultMode"] is { } mode)
                        Need(field == "volumes" && mode is JsonValue value && value.TryGetValue<int>(out _), code + ".mode");
                Normalize(field, copy);
                Normalize(field, expected);
                Need(JsonNode.DeepEquals(copy, expected), code + ".changed");
            }
        }

        static bool HasKey(JsonNode? entry, string key, string expected) =>
            entry is JsonObject && entry[key] is JsonValue value && value.TryGetValue<string>(out var text) && text == expected;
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
