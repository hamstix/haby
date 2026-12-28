using System.Globalization;
using System.Text.Json.Nodes;
using k8s;
using k8s.Models;
using Haby.Configuration.Contracts;
using static Haby.Kubernetes.DeploymentIntents;

namespace Haby.Kubernetes;

/// <summary>SDK objects stop here. Haby evidence contains only the explicit owned projection.</summary>
internal static class DeploymentObjects
{
    internal static JsonObject Read(V1Deployment deployment) => JsonNode.Parse(KubernetesJson.Serialize(deployment))!.AsObject();
    // The SDK's IntOrString serializes "8080" as 8080. Keep wire types for the adopted
    // main container's probes and ports, without changing SDK handling of other fields.
    internal static async Task<(V1Deployment Deployment, JsonObject Preimage)> ReadAdoptionAsync(k8s.Kubernetes client,
        string name, string scope, string container, CancellationToken token, bool fullPreimage = false)
    {
        using var response = await client.CustomObjects.GetNamespacedCustomObjectWithHttpMessagesAsync<System.Text.Json.JsonElement>(
            "apps", "v1", scope, "deployments", name, cancellationToken: token);
        var json = response.Body.GetRawText();
        var deployment = KubernetesJson.Deserialize<V1Deployment>(json);
        var wire = JsonNode.Parse(json, documentOptions: new() { AllowDuplicateProperties = false });
        if (fullPreimage) return (deployment, wire!.AsObject());
        var body = Read(deployment);
        var raw = At(wire!, "spec", "template", "spec", "containers") as JsonArray;
        var containers = At(body, "spec", "template", "spec", "containers") as JsonArray;
        Need(raw is not null && containers is not null && raw.Count == containers.Count, "container-identity");
        for (var index = 0; index < containers.Count; index++)
        {
            var current = String(containers[index]!, "name");
            Need(raw[index] is JsonObject && String(raw[index]!, "name") == current, "container-identity");
            if (current != container) continue;
            foreach (var field in new[] { "ports", "startupProbe", "livenessProbe", "readinessProbe" })
                if (raw[index]![field] is { } value) containers[index]![field] = value.DeepClone();
        }
        return (deployment, body);
    }

    internal static string Pointer(string value) => value.Replace("~", "~0", StringComparison.Ordinal).Replace("/", "~1", StringComparison.Ordinal);
    private static JsonObject Labels(DeploymentIntent i) => new() { [OwnerKey] = i.Owner.ToString("N"), [ManagedKey] = i.ManagedWorkload.ToString("N") };
    private static JsonObject Selector(DeploymentIntent i) => (i.Target.Selection?.Selector ?? i.CreateSelector) is { } labels
        ? new(labels.Select(pair => KeyValuePair.Create<string, JsonNode?>(pair.Key, JsonValue.Create(pair.Value))))
        : Labels(i);
    private static JsonObject MetadataLabels(DeploymentIntent i)
    {
        var labels = Labels(i);
        if (i.Target.Selection is { } selection)
            foreach (var (key, value) in selection.Labels) labels[key] = value;
        return labels;
    }
    private static JsonObject TemplateLabels(DeploymentIntent i)
    {
        var labels = MetadataLabels(i);
        if (i.CreateSelector is { } inherited)
            foreach (var (key, value) in inherited)
            {
                Need(labels[key] is null || labels[key]!.GetValue<string>() == value, "selector-conflict");
                labels[key] = value;
            }
        return labels;
    }
    private static JsonObject Markers(DeploymentIntent i) => new() { [OperationKey] = i.Operation.ToString("N"), [GenerationKey] = i.TargetGeneration.ToString(CultureInfo.InvariantCulture) };
    private static JsonObject Strategy(DeploymentProjection p) => p.Strategy == "Recreate" ? new() { ["type"] = "Recreate" } :
        new() { ["type"] = "RollingUpdate", ["rollingUpdate"] = new JsonObject { ["maxSurge"] = Bound(p.MaxSurge!), ["maxUnavailable"] = Bound(p.MaxUnavailable!) } };
    private static JsonNode Bound(string value) => value.EndsWith('%') ? JsonValue.Create(value)! : JsonValue.Create(int.Parse(value, CultureInfo.InvariantCulture))!;
    internal static V1Deployment Create(DeploymentIntent i)
    {
        var p = i.Target;
        var nodes = new JsonObject(); foreach (var (k, v) in p.NodeSelector) nodes[k] = v;
        var pulls = new JsonArray(); foreach (var name in p.ImagePullSecrets) pulls.Add(new JsonObject { ["name"] = name });
        var body = new JsonObject
        {
            ["apiVersion"] = "apps/v1",
            ["kind"] = "Deployment",
            ["metadata"] = new JsonObject { ["namespace"] = i.Namespace, ["name"] = i.Name, ["labels"] = MetadataLabels(i), ["annotations"] = Markers(i) },
            ["spec"] = new JsonObject
            {
                ["replicas"] = p.Replicas,
                ["minReadySeconds"] = p.MinReadySeconds,
                ["progressDeadlineSeconds"] = p.ProgressDeadlineSeconds,
                ["strategy"] = Strategy(p),
                ["selector"] = new JsonObject { ["matchLabels"] = Selector(i) },
                ["template"] = new JsonObject
                {
                    ["metadata"] = new JsonObject { ["labels"] = TemplateLabels(i) },
                    ["spec"] = new JsonObject { ["containers"] = new JsonArray(new JsonObject { ["name"] = p.Container, ["image"] = p.Image }), ["nodeSelector"] = nodes, ["imagePullSecrets"] = pulls },
                },
            },
        };
        var pod = body["spec"]!["template"]!["spec"]!;
        var main = pod["containers"]![0]!;
        DeploymentPortsAndProbes.Create(main, p);
        if (p.PodInputs is { } inputs) DeploymentPodInputs.Create(pod, main, inputs);
        if (p.Resources is not null)
            body["spec"]!["template"]!["spec"]!["containers"]![0]!["resources"] = DeploymentResources.Json(p.Resources);
        if (p.Runtime is { } runtime)
        {
            pod["serviceAccountName"] = runtime.ServiceAccount;
            pod["automountServiceAccountToken"] = false;
            Add(pod, "volumes", TokenVolume(runtime));
            Add(main, "env", BootstrapVariable(runtime));
            Add(main, "volumeMounts", TokenMount());
        }
        return KubernetesJson.Deserialize<V1Deployment>(body.ToJsonString());

        static void Add(JsonNode parent, string field, JsonObject item)
        {
            if (parent[field] is JsonArray array) array.Add(item);
            else parent[field] = new JsonArray(item);
        }
    }
    internal static void Ownership(JsonObject obj, DeploymentIntent i)
    {
        Need(String(obj, "metadata", "namespace") == i.Namespace && String(obj, "metadata", "name") == i.Name, "object-identity");
        string[][] labelPaths = [["metadata", "labels"], ["spec", "template", "metadata", "labels"]];
        foreach (var path in labelPaths)
        {
            Need(At(obj, path) is JsonObject labels && String(labels, OwnerKey) == i.Owner.ToString("N") && String(labels, ManagedKey) == i.ManagedWorkload.ToString("N"), "ownership");
            Need(At(obj, path)?[OperationKey] is null && At(obj, path)?[GenerationKey] is null, "reserved-location");
        }
        if (i.Target.AdoptedSelector is { } selector) RequireAdoptedSelector(obj, selector);
        else Need(JsonNode.DeepEquals(At(obj, "spec", "selector"), new JsonObject { ["matchLabels"] = Selector(i) }), "selector-drift");
        Need(At(obj, "metadata", "annotations", OwnerKey) is null && At(obj, "metadata", "annotations", ManagedKey) is null &&
            Reserved.All(key => At(obj, "spec", "template", "metadata", "annotations", key) is null), "reserved-location");
        Text(String(obj, "metadata", "uid")!, 128); Text(String(obj, "metadata", "resourceVersion")!, 128);
    }
    internal static void Unmanaged(JsonObject obj, DeploymentIntent i)
    {
        Need(String(obj, "metadata", "namespace") == i.Namespace && String(obj, "metadata", "name") == i.Name, "object-identity");
        Need(Reserved.All(key => At(obj, "metadata", "labels", key) is null && At(obj, "metadata", "annotations", key) is null &&
            At(obj, "spec", "template", "metadata", "annotations", key) is null &&
            At(obj, "spec", "template", "metadata", "labels", key) is null), "reserved-location");
        RequireAdoptedSelector(obj, i.Target.AdoptedSelector!);
        Text(String(obj, "metadata", "resourceVersion")!, 128);
    }
    private static void RequireAdoptedSelector(JsonObject obj, string selector)
    {
        Need(KubernetesAdoptionOwnership.ActiveWithoutOwner(At(obj, "metadata", "deletionTimestamp") is not null,
            At(obj, "metadata", "ownerReferences") is not (null or JsonArray { Count: 0 })),
            "adopted-object-ownership");
        Need(At(obj, "spec", "selector", "matchExpressions") is null or JsonArray { Count: 0 } &&
            At(obj, "spec", "selector", "matchLabels") is JsonObject { Count: > 0 and <= 64 }, "selector-drift");
        var labels = At(obj, "spec", "selector", "matchLabels")!.AsObject()
            .ToDictionary(x => x.Key, x => x.Value!.GetValue<string>(), StringComparer.Ordinal);
        var template = At(obj, "spec", "template", "metadata", "labels");
        Need(KubernetesAdoptionPlanning.SelectorHash(labels) == selector && labels.All(pair => template?[pair.Key]?.GetValue<string>() == pair.Value) &&
            !labels.Keys.Any(Reserved.Contains), "selector-drift");
    }
    internal static void Matches(JsonObject obj, DeploymentProjection p) => Matches(obj, p, unmanagedAdoption: false, wireProbes: false);

    internal static void MatchesUnmanagedAdoption(JsonObject obj, DeploymentProjection p, bool wireProbes) =>
        Matches(obj, p, unmanagedAdoption: true, wireProbes);

    internal static void MatchesPreimage(JsonObject obj, DeploymentIntent intent) => Matches(obj, intent.LastConfirmed!, intent.AdoptsObject, intent.AdoptsObject);

    private static void RequireLabels(JsonObject obj, DeploymentProjection p, bool unmanagedAdoption)
    {
        if (p.Selection is { } selection)
            foreach (var (key, value) in selection.Labels)
            {
                var metadata = String(obj, "metadata", "labels", key);
                var template = String(obj, "spec", "template", "metadata", "labels", key);
                Need((metadata == value || unmanagedAdoption && metadata is null) &&
                    (template == value || unmanagedAdoption && template is null), "labels-drift");
            }
    }

    private static void Matches(JsonObject obj, DeploymentProjection p, bool unmanagedAdoption, bool wireProbes)
    {
        RequireLabels(obj, p, unmanagedAdoption);
        Need(At(obj, "spec", "template", "spec", "containers") is JsonArray, "container-identity");
        var containers = (JsonArray)At(obj, "spec", "template", "spec", "containers")!;
        Need(containers.All(c => c is JsonObject && !string.IsNullOrEmpty(String(c!, "name"))) && containers.Select(c => String(c!, "name")).Distinct(StringComparer.Ordinal).Count() == containers.Count, "container-identity");
        var found = containers.Where(c => String(c!, "name") == p.Container).ToArray();
        Need(found.Length == 1 && String(found[0]!, "image") == p.Image, "container-drift");
        DeploymentResources.Matches(found[0]!, p.Resources);
        DeploymentPortsAndProbes.Matches(found[0]!, p, wireProbes);
        if (p.PodInputs is { } inputs) DeploymentPodInputs.Matches(At(obj, "spec", "template", "spec")!, found[0]!, inputs);
        Need(Number(At(obj, "spec", "replicas"), 1) == p.Replicas && Number(At(obj, "spec", "minReadySeconds"), 0) == p.MinReadySeconds &&
            Number(At(obj, "spec", "progressDeadlineSeconds"), 600) == p.ProgressDeadlineSeconds, "scalar-drift");
        var strategy = At(obj, "spec", "strategy"); var kind = strategy?["type"]?.GetValue<string>() ?? "RollingUpdate";
        Need(kind == p.Strategy && (kind == "Recreate" ? strategy?["rollingUpdate"] is null :
            BoundText(strategy?["rollingUpdate"]?["maxSurge"], "25%") == p.MaxSurge && BoundText(strategy?["rollingUpdate"]?["maxUnavailable"], "25%") == p.MaxUnavailable), "strategy-drift");
        foreach (var (k, v) in p.NodeSelector) Need(String(obj, "spec", "template", "spec", "nodeSelector", k) == v, "node-selector-drift");
        var pulls = Pulls(obj);
        foreach (var key in p.ImagePullSecrets) Need(pulls.Any(n => String(n!, "name") == key), "pull-secret-drift");
        if (p.AdoptedAccount is { } account)
            Need((String(obj, "spec", "template", "spec", "serviceAccountName") ?? "default") == account &&
                (String(obj, "spec", "template", "spec", "serviceAccount") is null ||
                 String(obj, "spec", "template", "spec", "serviceAccount") == account), "adopted-account-drift");
        if (p.Runtime is { } runtime) MatchesRuntime(obj, found[0]!, containers, runtime);
    }
    private static JsonObject BootstrapVariable(DeploymentRuntime runtime) => new() { ["name"] = RuntimeBootstrap.Variable, ["value"] = runtime.Bootstrap };
    private static JsonObject TokenMount() => new() { ["name"] = "haby-runtime-token", ["mountPath"] = "/var/run/haby/runtime", ["readOnly"] = true };
    private static JsonObject TokenVolume(DeploymentRuntime runtime) => new()
    {
        ["name"] = "haby-runtime-token",
        ["projected"] = new JsonObject
        {
            ["defaultMode"] = 420,
            ["sources"] = new JsonArray(new JsonObject
            {
                ["serviceAccountToken"] = new JsonObject
                { ["audience"] = runtime.Audience, ["expirationSeconds"] = 3600, ["path"] = "token" }
            })
        }
    };
    private static void MatchesRuntime(JsonObject obj, JsonNode main, JsonArray containers, DeploymentRuntime runtime)
    {
        var spec = At(obj, "spec", "template", "spec")!;
        Need(String(spec, "serviceAccountName") == runtime.ServiceAccount &&
            (At(spec, "serviceAccount") is null || String(spec, "serviceAccount") == runtime.ServiceAccount) &&
            At(spec, "automountServiceAccountToken")?.GetValue<bool>() == false, "runtime-account-drift");
        JsonArray Keyed(JsonNode node, string field, string key)
        {
            Need(At(node, field) is null or JsonArray, "runtime-list-shape");
            var items = At(node, field)?.AsArray() ?? new JsonArray();
            Need(items.All(x => x is JsonObject && !string.IsNullOrEmpty(String(x!, key))) &&
                items.Select(x => String(x!, key)).Distinct(StringComparer.Ordinal).Count() == items.Count, "runtime-list-identity"); return items;
        }
        var variables = Keyed(main, "env", "name");
        Need(At(main, "envFrom") is null && variables.Count(x => String(x!, "name") == RuntimeBootstrap.Variable) == 1 &&
            JsonNode.DeepEquals(variables.Single(x => String(x!, "name") == RuntimeBootstrap.Variable), BootstrapVariable(runtime)), "runtime-bootstrap-drift");
        var volumes = Keyed(spec, "volumes", "name");
        Need(volumes.Count(x => String(x!, "name") == "haby-runtime-token") == 1 &&
            JsonNode.DeepEquals(volumes.Single(x => String(x!, "name") == "haby-runtime-token"), TokenVolume(runtime)), "runtime-volume-drift");
        var mounts = Keyed(main, "volumeMounts", "mountPath");
        Need(mounts.Count(x => String(x!, "name") == "haby-runtime-token") == 1 &&
            JsonNode.DeepEquals(mounts.Single(x => String(x!, "name") == "haby-runtime-token"), TokenMount()), "runtime-mount-drift");
        foreach (var mount in mounts.Where(x => String(x!, "name") != "haby-runtime-token"))
        {
            var path = String(mount!, "mountPath")!;
            Need(!CollidesWithRuntimeMount(path), "runtime-mount-collision");
        }
        var injected = containers.Where(x => !ReferenceEquals(x, main)).Concat(At(spec, "initContainers")?.AsArray() ?? []);
        foreach (var container in injected)
            Need(!Keyed(container!, "volumeMounts", "mountPath").Any(x => String(x!, "name") == "haby-runtime-token"), "runtime-token-injection");
    }
    internal static bool CollidesWithRuntimeMount(string? path) => path is not null &&
        (path == "/" || path == "/var/run/haby/runtime" || path.StartsWith("/var/run/haby/runtime/", StringComparison.Ordinal) ||
         "/var/run/haby/runtime".StartsWith(path.TrimEnd('/') + "/", StringComparison.Ordinal));

    internal static Dictionary<string, string> EffectiveLabels(V1Deployment deployment, DeploymentProjection previous, DeploymentProjection target,
        bool beforeWrite = true)
    {
        var obj = Read(deployment);
        if (beforeWrite) RequireLabels(obj, previous, false);
        _ = LabelEdits(obj, previous, target, template: false).Count();
        var labels = deployment.Spec.Template.Metadata.Labels.ToDictionary(StringComparer.Ordinal);
        foreach (var (key, value) in LabelEdits(obj, previous, target, template: true))
            if (value is null) labels.Remove(key);
            else labels[key] = value;
        return labels;
    }

    private static IEnumerable<(string Key, string? Value)> LabelEdits(JsonObject obj, DeploymentProjection previous,
        DeploymentProjection target, bool template)
    {
        var labels = template ? At(obj, "spec", "template", "metadata", "labels") : At(obj, "metadata", "labels");
        var selector = At(obj, "spec", "selector", "matchLabels");
        if (previous.Selection is { } before)
            foreach (var key in before.Labels.Keys)
                if (target.Selection?.Labels.ContainsKey(key) != true && (!template || selector?[key] is null))
                    yield return (key, null);
        if (target.Selection is not { } after) yield break;
        foreach (var (key, value) in after.Labels)
        {
            if (previous.Selection?.Labels.GetValueOrDefault(key) == value) continue;
            Need(selector?[key] is null || selector[key]!.GetValue<string>() == value, "selector-conflict");
            if (previous.Selection?.Labels.ContainsKey(key) != true && labels?[key] is { } existing)
            {
                Need(existing.GetValue<string>() == value, "labels-drift");
                continue;
            }
            yield return (key, value);
        }
    }

    internal static JsonArray Patch(JsonObject obj, DeploymentIntent i)
    {
        var old = i.LastConfirmed!; var target = i.Target;
        MatchesPreimage(obj, i);
        var patch = new JsonArray();
        void Add(string op, string path, JsonNode? value = null)
        {
            var item = new JsonObject { ["op"] = op, ["path"] = path }; if (op != "remove") item["value"] = value; patch.Add(item);
        }
        Add("test", "/metadata/uid", JsonValue.Create(i.ExpectedUid));
        Add("test", "/metadata/resourceVersion", JsonValue.Create(String(obj, "metadata", "resourceVersion")));
        var containers = At(obj, "spec", "template", "spec", "containers")!.AsArray();
        var index = Enumerable.Range(0, containers.Count).Single(n => String(containers[n]!, "name") == old.Container);
        Add("test", $"/spec/template/spec/containers/{index}/name", JsonValue.Create(old.Container));
        if (old.Runtime is { } runtime && target.Runtime is { } next && runtime.Bootstrap != next.Bootstrap)
        {
            var variables = containers[index]!["env"]!.AsArray();
            var variable = Enumerable.Range(0, variables.Count).Single(n => String(variables[n]!, "name") == RuntimeBootstrap.Variable);
            var path = $"/spec/template/spec/containers/{index}/env/{variable}";
            Add("test", path + "/name", JsonValue.Create(RuntimeBootstrap.Variable));
            Add("test", path + "/value", JsonValue.Create(runtime.Bootstrap));
            Add("replace", path + "/value", JsonValue.Create(next.Bootstrap));
        }
        if (i.AdoptsObject)
        {
            const string podPath = "/spec/template/spec";
            const string specPath = "/spec/template/spec/containers";
            var pod = At(obj, "spec", "template", "spec")!.AsObject();
            var main = containers[index]!;
            KubernetesAdoptionPlanning.ValidateBootstrap(target.Runtime is not null, pod, containers, main);
            if (old.AdoptedAccount != target.AdoptedAccount)
            {
                Add("add", podPath + "/serviceAccountName", JsonValue.Create(target.AdoptedAccount));
                if (pod["serviceAccount"] is not null) Add("add", podPath + "/serviceAccount", JsonValue.Create(target.AdoptedAccount));
            }
            if (target.Runtime is { } adoptionRuntime)
            {
                Add("add", podPath + "/automountServiceAccountToken", JsonValue.Create(false));
                Append(pod, podPath, "volumes", TokenVolume(adoptionRuntime));
                Append(main, $"{specPath}/{index}", "env", BootstrapVariable(adoptionRuntime));
                Append(main, $"{specPath}/{index}", "volumeMounts", TokenMount());
            }

            void Append(JsonNode node, string parent, string field, JsonNode value)
            {
                if (node[field] is null) Add("add", parent + "/" + field, new JsonArray(value));
                else Add("add", parent + "/" + field + "/-", value);
            }
        }
        DeploymentPodInputs.PatchEnvironment(containers[index]!, old.PodInputs, target.PodInputs, $"/spec/template/spec/containers/{index}/env", Add);
        if (old.Image != target.Image) Add("add", $"/spec/template/spec/containers/{index}/image", JsonValue.Create(target.Image));
        if (i.AdoptsObject || old.Resources != target.Resources)
            DeploymentResources.Patch(containers[index]!, old.Resources, target.Resources, $"/spec/template/spec/containers/{index}/resources", i.AdoptsObject, Add);
        if (i.AdoptsObject || old.Probes != target.Probes || !old.Ports.SequenceEqual(target.Ports))
            DeploymentPortsAndProbes.Patch(containers[index]!, old, target, $"/spec/template/spec/containers/{index}", i.AdoptsObject, Add);
        if (old.Replicas != target.Replicas) Add("add", "/spec/replicas", JsonValue.Create(target.Replicas));
        if (old.MinReadySeconds != target.MinReadySeconds) Add("add", "/spec/minReadySeconds", JsonValue.Create(target.MinReadySeconds));
        if (old.ProgressDeadlineSeconds != target.ProgressDeadlineSeconds) Add("add", "/spec/progressDeadlineSeconds", JsonValue.Create(target.ProgressDeadlineSeconds));
        if (old.Strategy != target.Strategy || old.MaxSurge != target.MaxSurge || old.MaxUnavailable != target.MaxUnavailable)
        {
            if (At(obj, "spec", "strategy") is null) Add("add", "/spec/strategy", new JsonObject());
            Add("add", "/spec/strategy/type", JsonValue.Create(target.Strategy));
            if (target.Strategy == "Recreate")
            {
                if (At(obj, "spec", "strategy", "rollingUpdate") is not null) Add("remove", "/spec/strategy/rollingUpdate");
            }
            else
            {
                if (At(obj, "spec", "strategy", "rollingUpdate") is null) Add("add", "/spec/strategy/rollingUpdate", new JsonObject());
                Add("add", "/spec/strategy/rollingUpdate/maxSurge", Bound(target.MaxSurge!));
                Add("add", "/spec/strategy/rollingUpdate/maxUnavailable", Bound(target.MaxUnavailable!));
            }
        }
        var nodes = At(obj, "spec", "template", "spec", "nodeSelector");
        foreach (var k in target.NodeSelector.Keys.Except(old.NodeSelector.Keys, StringComparer.Ordinal)) Need(nodes?[k] is null, "node-selector-collision");
        if (nodes is null && target.NodeSelector.Count > 0) Add("add", "/spec/template/spec/nodeSelector", new JsonObject());
        foreach (var k in old.NodeSelector.Keys.Except(target.NodeSelector.Keys, StringComparer.Ordinal)) Add("remove", "/spec/template/spec/nodeSelector/" + Pointer(k));
        foreach (var (k, v) in target.NodeSelector.Where(x => !old.NodeSelector.TryGetValue(x.Key, out var prior) || prior != x.Value))
            Add("add", "/spec/template/spec/nodeSelector/" + Pointer(k), JsonValue.Create(v));
        var pulls = Pulls(obj);
        foreach (var k in target.ImagePullSecrets.Except(old.ImagePullSecrets, StringComparer.Ordinal)) Need(!pulls.Any(n => String(n!, "name") == k), "pull-secret-collision");
        var remove = Enumerable.Range(0, pulls.Count).Where(n => old.ImagePullSecrets.Contains(String(pulls[n]!, "name")!) && !target.ImagePullSecrets.Contains(String(pulls[n]!, "name")!)).OrderDescending();
        // Guards precede every mutation of the keyed list. Descending removals keep their indexes stable.
        foreach (var n in Enumerable.Range(0, pulls.Count).Where(n => old.ImagePullSecrets.Contains(String(pulls[n]!, "name")!)))
            Add("test", $"/spec/template/spec/imagePullSecrets/{n}/name", JsonValue.Create(String(pulls[n]!, "name")));
        foreach (var n in remove) Add("remove", $"/spec/template/spec/imagePullSecrets/{n}");
        if (At(obj, "spec", "template", "spec", "imagePullSecrets") is null && target.ImagePullSecrets.Length > 0) Add("add", "/spec/template/spec/imagePullSecrets", new JsonArray());
        foreach (var key in target.ImagePullSecrets.Except(old.ImagePullSecrets, StringComparer.Ordinal)) Add("add", "/spec/template/spec/imagePullSecrets/-", new JsonObject { ["name"] = key });
        if (i.AdoptsObject)
        {
            WriteMetadata("labels", MetadataLabels(i));
            foreach (var (key, value) in MetadataLabels(i))
                Add("add", "/spec/template/metadata/labels/" + Pointer(key), value!.DeepClone());
        }
        else
        {
            foreach (var template in new[] { false, true })
            {
                var prefix = template ? "/spec/template/metadata/labels/" : "/metadata/labels/";
                foreach (var (key, value) in LabelEdits(obj, old, target, template))
                    Add(value is null ? "remove" : old.Selection?.Labels.ContainsKey(key) == true ? "replace" : "add",
                        prefix + Pointer(key), JsonValue.Create(value));
            }
        }
        WriteMetadata("annotations", Markers(i));

        void WriteMetadata(string name, JsonObject values)
        {
            var path = "/metadata/" + name;
            if (At(obj, "metadata", name) is null) Add("add", path, values);
            else foreach (var (key, value) in values) Add("add", path + "/" + Pointer(key), value!.DeepClone());
        }
        return patch;
    }
    internal static bool HasMarkers(JsonObject obj, DeploymentIntent i) => String(obj, "metadata", "annotations", OperationKey) == i.Operation.ToString("N") &&
        String(obj, "metadata", "annotations", GenerationKey) == i.TargetGeneration.ToString(CultureInfo.InvariantCulture);
    internal static DeploymentReceipt Receipt(JsonObject obj, DeploymentIntent i, ConfirmationSource source)
    {
        Ownership(obj, i); MatchesTarget(obj, i); Need(HasMarkers(obj, i), "operation-marker");
        var result = new DeploymentReceipt(4, i.Binding, i.Namespace, i.Name, i.Owner, i.ManagedWorkload,
            i.TargetGeneration, i.Operation, String(obj, "metadata", "uid")!, long.Parse(At(obj, "metadata", "generation")?.ToJsonString() ?? "0", CultureInfo.InvariantCulture), i.Target, source, i.StopReference);
        Validate(result); return result;
    }
    internal static void MatchesTarget(JsonObject obj, DeploymentIntent intent)
    {
        Matches(obj, intent.Target);
        if (intent.LastConfirmed is not { } previous) return;
        // Target membership alone cannot prove a requested removal. Only previously owned
        // entries participate; unrelated injected keys/names remain outside Haby ownership.
        var main = At(obj, "spec", "template", "spec", "containers")!.AsArray().Single(c => String(c!, "name") == intent.Target.Container)!;
        if (previous.Selection is { } before)
            foreach (var key in before.Labels.Keys.Where(key => intent.Target.Selection?.Labels.ContainsKey(key) != true))
                Need(At(obj, "metadata", "labels", key) is null && (At(obj, "spec", "selector", "matchLabels", key) is not null ||
                    At(obj, "spec", "template", "metadata", "labels", key) is null), "removed-label-present");
        DeploymentPodInputs.RemovedEnvironment(main, previous.PodInputs, intent.Target.PodInputs);
        DeploymentResources.Removed(main, previous.Resources, intent.Target.Resources);
        DeploymentPortsAndProbes.Removed(main, previous, intent.Target);
        var nodes = At(obj, "spec", "template", "spec", "nodeSelector")?.AsObject();
        foreach (var key in previous.NodeSelector.Keys.Except(intent.Target.NodeSelector.Keys, StringComparer.Ordinal))
            Need(nodes is null || !nodes.ContainsKey(key), "removed-node-selector-present");
        var pulls = Pulls(obj);
        foreach (var name in previous.ImagePullSecrets.Except(intent.Target.ImagePullSecrets, StringComparer.Ordinal))
            Need(!pulls.Any(item => String(item!, "name") == name), "removed-pull-secret-present");
    }
    private static JsonArray Pulls(JsonObject obj)
    {
        var value = At(obj, "spec", "template", "spec", "imagePullSecrets"); Need(value is null or JsonArray, "pull-secret-shape");
        var list = value?.AsArray() ?? new JsonArray();
        Need(list.All(n => n is JsonObject && !string.IsNullOrEmpty(String(n!, "name"))) && list.Select(n => String(n!, "name")).Distinct(StringComparer.Ordinal).Count() == list.Count, "pull-secret-identity");
        return list;
    }
    internal static JsonNode? At(JsonNode obj, params string[] path) { JsonNode? current = obj; foreach (var key in path) current = current?[key]; return current; }
    internal static string? String(JsonNode obj, params string[] path) => At(obj, path)?.GetValue<string>();
    private static int Number(JsonNode? node, int absent) => node?.GetValue<int>() ?? absent;
    private static string? BoundText(JsonNode? node, string absent) => node is null ? absent : node.ToJsonString().Trim('"');
}
