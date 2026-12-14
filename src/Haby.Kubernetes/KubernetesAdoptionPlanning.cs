using System.Collections.Immutable;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Kubernetes.Contracts;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace Haby.Kubernetes;

internal sealed record AdoptionObjectProof(string Role, string Group, string Kind, string Name, string? Uid, AdoptionObjectAction Action);
internal sealed record AdoptionPort(string Name, string Protocol, int Port, int? NodePort);
internal sealed record AdoptionRoute(string Host, string Path, string PathType, string Port);
internal sealed record AdoptionService(string Type, string[] Addresses, string[] Families, string? FamilyPolicy, AdoptionPort[] Ports);
internal sealed record AdoptionDeployment(string Container, string Image, string Account, int Replicas, int MinReadySeconds, int DeadlineSeconds,
    string Strategy, string? MaxSurge, string? MaxUnavailable, string? Selector);
internal sealed record KubernetesAdoptionProof(int Version, string Component, string Workload, KubernetesBinding Provider, string Namespace,
    string Placement, int PlacementRevision, AdoptionObjectProof[] Objects,
    AdoptionDeployment? Baseline, AdoptionDeployment Target, AdoptionService? Service, AdoptionService? Headless,
    ImmutableSortedDictionary<string, string>? SelectorLabels, AdoptionRoute[] Routes,
    string? IngressClass, string? TlsSecret, string[] Documents, string[] Changes, bool PodTemplateRollout, bool HeadlessSelectsExistingPods);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(KubernetesAdoptionProof))]
internal partial class AdoptionProofJson : JsonSerializerContext;

/// <summary>Reads exact named objects only. No raw object, status, resourceVersion or credential enters the Plan.</summary>
internal static class KubernetesAdoptionPlanning
{
    internal const string Format = "haby.kubernetes.adoption-plan/v2";

    internal static AdoptionObjectAction SelectAction(WorkloadAcquisitionMode mode, ObjectName target,
        V1ObjectMeta? current, (string Uid, AdoptionOwnership Ownership)? previous)
    {
        if (!Enum.IsDefined(mode))
            throw new InvalidDataException("Invalid Workload acquisition mode.");
        if (previous is { } owned)
        {
            if (current is null || !KubernetesAdoptionOwnership.Confirmed(current, target.Namespace, target.Name, owned.Uid, owned.Ownership))
                throw new InvalidDataException("Managed object identity changed.");
            return AdoptionObjectAction.Update;
        }
        if (current is null) return AdoptionObjectAction.Create;
        if (mode == WorkloadAcquisitionMode.Create || target.Kind == "ServiceAccount")
            throw new InvalidDataException("Required creation name occupied.");
        _ = Identity(current, target.Namespace, target.Name, target.Kind, target.Group, target.Kind);
        return AdoptionObjectAction.Adopt;
    }

    internal static async Task<ObservedWorkloadAcquisition> ObserveAcquisitionAsync(k8s.Kubernetes client, EffectiveWorkload target,
        WorkloadAcquisitionMode mode, CancellationToken token)
    {
        var scope = target.Placement.Declaration.Namespace;
        var name = target.Objects.Single(x => x.Kind == "Deployment").Name;
        try
        {
            var deployment = await ReadOptionalAsync(() => client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: token));
            var service = target.Settings.Service == true
                ? await ReadOptionalAsync(() => client.CoreV1.ReadNamespacedServiceAsync(name, scope, cancellationToken: token)) : null;
            var ingress = target.Settings.Ingress!.Enabled
                ? await ReadOptionalAsync(() => client.NetworkingV1.ReadNamespacedIngressAsync(name, scope, cancellationToken: token)) : null;
            var account = target.Objects.SingleOrDefault(x => x.Kind == "ServiceAccount");
            var serviceAccount = account is null ? null : await ReadOptionalAsync(() => client.CoreV1.ReadNamespacedServiceAccountAsync(account.Name, scope, cancellationToken: token));
            var headless = target.Settings.HeadlessService == true
                ? await ReadOptionalAsync(() => client.CoreV1.ReadNamespacedServiceAsync(name + "-headless", scope, cancellationToken: token)) : null;
            var objects = target.Objects.Select(item =>
            {
                var role = Role(item, name);
                var current = role switch
                {
                    "deployment" => deployment?.Metadata,
                    "service" => service?.Metadata,
                    "headless" => headless?.Metadata,
                    "ingress" => ingress?.Metadata,
                    "service-account" => serviceAccount?.Metadata,
                    _ => throw new InvalidDataException("Unsupported Workload acquisition target.")
                };
                return new AdoptionObjectIntent(role, SelectAction(mode, item, current, null));
            }).ToArray();
            var member = new WorkloadAdoptionMember(target.Input.Component.Value, target.Input.Id.Value,
                Guid.Parse(target.Provider.Instance.ToString()), target.Provider.Configuration.Value, scope, objects);
            var proof = Project(target, member, deployment, service, ingress,
                serviceAccount is not null, headless);
            return new(member, new(Format, JsonSerializer.Serialize(proof, AdoptionProofJson.Default.KubernetesAdoptionProof)));
        }
        catch (HttpOperationException) { throw new InvalidDataException("Required Workload observation unavailable."); }
        catch (HttpRequestException) { throw new InvalidDataException("Workload Provider observation unavailable."); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NullReferenceException or FormatException)
        { throw new InvalidDataException("Observed Workload shape unavailable."); }
    }

    private static async Task<T?> ReadOptionalAsync<T>(Func<Task<T>> read) where T : class
    {
        try { return await read(); }
        catch (HttpOperationException error) when (error.Response?.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    internal static KubernetesAdoptionProof Project(EffectiveWorkload workload, WorkloadAdoptionMember request,
        V1Deployment? deployment, V1Service? service, V1Ingress? ingress, bool accountExists, V1Service? headless)
    {
        ValidateRequest(workload, request);
        if (accountExists) throw new InvalidDataException("Runtime ServiceAccount name occupied.");
        var environment = workload.Provider.Environment.ToString();
        var binding = new KubernetesBinding(environment, workload.Provider.Instance.ToString(), workload.Provider.Configuration.Value, workload.Provider.Implementation.Value);
        var ns = request.Scope;
        var name = workload.Objects.Single(x => x.Kind == "Deployment").Name;
        var objects = workload.Objects.Select(item =>
        {
            var role = Role(item, name);
            var current = role switch
            {
                "deployment" => deployment?.Metadata,
                "service" => service?.Metadata,
                "headless" => headless?.Metadata,
                "ingress" => ingress?.Metadata,
                "service-account" => null,
                _ => throw new InvalidDataException("Unsupported Workload acquisition target.")
            };
            var action = request.Objects.Single(x => x.Role == role).Action;
            if ((current is null) != (action == AdoptionObjectAction.Create))
                throw new InvalidDataException("Planned object presence differs.");
            return current is null ? new(role, item.Group, item.Kind, item.Name, null, action) :
                Identity(current, ns, item.Name, role, item.Group, item.Kind);
        }).OrderBy(x => x.Role, StringComparer.Ordinal).ToArray();

        var labels = Selector(deployment, service, headless);
        var hash = labels is null ? null : SelectorHash(labels);
        var projected = DeploymentIntents.ProjectionFor(workload);
        var documents = workload.Declaration.Documents.Select(x => x.Value).Order(StringComparer.Ordinal).ToArray();
        AdoptionDeployment? previous = null;
        if (deployment is not null)
        {
            var body = DeploymentObjects.Read(deployment);
            var spec = body["spec"]?.AsObject() ?? throw new InvalidDataException("Deployment shape unavailable.");
            var pod = spec["template"]?["spec"]?.AsObject() ?? throw new InvalidDataException("Pod projection unavailable.");
            var containers = pod["containers"]?.AsArray() ?? throw new InvalidDataException("Containers unavailable.");
            var matches = containers.Where(x => x?["name"]?.GetValue<string>() == workload.Declaration.ContainerName).ToArray();
            if (matches is not [var main] || main is null || containers.Count > 64)
                throw new InvalidDataException("Container identity conflict.");
            ValidateBootstrap(documents.Length != 0, pod, containers, main);
            var oldImage = main["image"]?.GetValue<string>() ?? throw new InvalidDataException("Observed image unavailable.");
            KubernetesContract.ImageReference(oldImage);
            var account = pod["serviceAccountName"]?.GetValue<string>() ?? "default";
            KubernetesContract.Dns(account);
            previous = ReadDeployment(spec, workload.Declaration.ContainerName, oldImage, account, hash!);
            DeploymentObjects.Matches(body, projected with
            {
                Image = previous.Image,
                Replicas = previous.Replicas,
                MinReadySeconds = previous.MinReadySeconds,
                ProgressDeadlineSeconds = previous.DeadlineSeconds,
                Strategy = previous.Strategy,
                MaxSurge = previous.MaxSurge,
                MaxUnavailable = previous.MaxUnavailable
            });
        }

        var next = TargetDeployment(projected, documents.Length != 0 ? name + "-runtime" : previous?.Account ?? "default", hash);
        var serviceProof = workload.Settings.Service == true ? service is null ? ServiceTarget(workload, headless: false) : ReadService(service, workload) : null;
        var headlessProof = workload.Settings.HeadlessService == true ? headless is null ? ServiceTarget(workload, headless: true) : ReadService(headless, workload, headless: true) : null;
        var routes = !workload.Settings.Ingress!.Enabled ? [] : ingress is null ? Routes(workload) :
            ReadIngress(ingress, workload, name, serviceProof ?? throw new InvalidDataException("Ingress requires Service evidence."));
        var changes = new List<string> { previous is null ? "create" : "ownership" };
        if (previous is not null)
        {
            if (previous.Image != next.Image) changes.Add("image");
            if (previous.Account != next.Account) changes.Add("service-account");
            if (previous.Replicas != next.Replicas) changes.Add("replicas");
            if (previous.MinReadySeconds != next.MinReadySeconds) changes.Add("min-ready-seconds");
            if (previous.DeadlineSeconds != next.DeadlineSeconds) changes.Add("progress-deadline-seconds");
            if ((previous.Strategy, previous.MaxSurge, previous.MaxUnavailable) != (next.Strategy, next.MaxSurge, next.MaxUnavailable)) changes.Add("strategy");
        }
        if (documents.Length > 0) changes.Add("configuration-bootstrap");
        return new(2, request.Component, request.Workload, binding, ns, workload.Placement.Declaration.Reference.Name.Value,
            workload.Placement.Declaration.Reference.Revision, objects, previous, next,
            serviceProof, headlessProof, labels, routes, workload.Settings.Ingress.ClassName, workload.Settings.Ingress.TlsSecret,
            documents, changes.ToArray(), previous is null || previous.Image != next.Image || previous.Account != next.Account || documents.Length > 0,
            workload.Settings.HeadlessService == true && deployment is not null);
    }

    internal static string Role(ObjectName item, string deployment) => item.Kind switch
    {
        "Deployment" => "deployment",
        "Service" when item.Name == deployment => "service",
        "Service" => "headless",
        "Ingress" => "ingress",
        "ServiceAccount" => "service-account",
        _ => throw new InvalidDataException("Unsupported Workload acquisition target.")
    };

    private static ImmutableSortedDictionary<string, string>? Selector(V1Deployment? deployment, V1Service? service, V1Service? headless)
    {
        var labels = deployment is not null ? deployment.Spec.Selector.MatchLabels :
            service is not null ? service.Spec.Selector : headless?.Spec.Selector;
        if (deployment is null && service is null && headless is null) return null;
        if (labels is not { Count: > 0 and <= 64 } || labels.Keys.Any(DeploymentIntents.Reserved.Contains) ||
            labels.Any(pair => pair.Key.Length > 253 || pair.Value.Length > 63))
            throw new InvalidDataException("Unsupported immutable selector.");
        if (deployment is not null)
        {
            var template = deployment.Spec.Template.Metadata ?? throw new InvalidDataException("Pod metadata unavailable.");
            NoHabyIdentity(template);
            if (deployment.Spec.Selector.MatchExpressions is { Count: > 0 } ||
                template.Labels is null || labels.Any(pair => !template.Labels.TryGetValue(pair.Key, out var value) || pair.Value != value))
                throw new InvalidDataException("Deployment selector does not match the Pod template.");
        }
        foreach (var existing in new[] { service, headless })
            if (existing is not null && (existing.Spec.Selector is not { } actual || actual.Count != labels.Count ||
                labels.Any(pair => !actual.TryGetValue(pair.Key, out var value) || pair.Value != value)))
                throw new InvalidDataException("Service selector differs from the Workload selector.");
        return labels.ToImmutableSortedDictionary(StringComparer.Ordinal);
    }

    private static AdoptionService ServiceTarget(EffectiveWorkload workload, bool headless) => new("ClusterIP",
        headless ? ["None"] : [], [], null, workload.Ports.OrderBy(port => port.Key, StringComparer.Ordinal)
            .Select(port => new AdoptionPort(port.Key, port.Value.Protocol, port.Value.Number, null)).ToArray());

    private static AdoptionDeployment TargetDeployment(DeploymentProjection target, string account, string? selector) =>
        new(target.Container, target.Image, account, target.Replicas, target.MinReadySeconds, target.ProgressDeadlineSeconds,
            target.Strategy, target.MaxSurge, target.MaxUnavailable, selector);

    internal static void ValidateBootstrap(bool publishDocuments, JsonObject pod, JsonArray containers, JsonNode main)
    {
        if (containers.Any(x => x?["env"]?.AsArray().Any(v => v?["name"]?.GetValue<string>() == RuntimeBootstrap.Variable) == true ||
                x?["volumeMounts"]?.AsArray().Any(v => ReservedMount(v?["mountPath"]?.GetValue<string>())) == true) ||
            pod["volumes"]?.AsArray().Any(x => x?["name"]?.GetValue<string>() == "haby-runtime-token") == true)
            throw new InvalidDataException("Container reserved bootstrap conflict.");
        if (publishDocuments &&
            (main["envFrom"] is not null ||
             main["volumeMounts"]?.AsArray().Any(v => DeploymentObjects.CollidesWithRuntimeMount(v?["mountPath"]?.GetValue<string>())) == true ||
             containers.Concat(pod["initContainers"]?.AsArray() ?? []).Any(x =>
                 x?["volumeMounts"]?.AsArray().Any(v => v?["name"]?.GetValue<string>() == "haby-runtime-token") == true ||
                 x?["env"]?.AsArray().Any(v => v?["name"]?.GetValue<string>() == RuntimeBootstrap.Variable) == true)))
            throw new InvalidDataException("Unsupported runtime bootstrap projection.");
    }

    internal static bool ReservedMount(string? path) => path is not null &&
        (path == "/var/run/haby/runtime" || path.StartsWith("/var/run/haby/runtime/", StringComparison.Ordinal) ||
        "/var/run/haby/runtime".StartsWith(path + "/", StringComparison.Ordinal));

    internal static void ValidateRequest(EffectiveWorkload workload, WorkloadAdoptionMember request)
    {
        if (request.Component != workload.Input.Component.Value || request.Workload != workload.Input.Id.Value ||
            request.Provider.ToString() != workload.Provider.Instance.ToString() || request.Configuration != workload.Provider.Configuration.Value ||
            request.Scope != workload.Placement.Declaration.Namespace || !workload.Declaration.Documents.IsEmpty &&
                workload.Placement.Declaration.RuntimeConfiguration is null)
            throw new InvalidDataException("Unsupported Workload acquisition target.");
        var name = workload.Objects.Single(x => x.Kind == "Deployment").Name;
        var expected = workload.Objects.Select(item => Role(item, name)).ToHashSet(StringComparer.Ordinal);
        if (request.Objects.Length != expected.Count || !expected.SetEquals(request.Objects.Select(item => item.Role)) ||
            request.Objects.Any(item => item.Action is not (AdoptionObjectAction.Create or AdoptionObjectAction.Adopt) ||
                item.Role == "service-account" && item.Action != AdoptionObjectAction.Create))
            throw new InvalidDataException("Acquisition inventory does not match the effective declaration.");
    }

    private static AdoptionObjectProof Identity(V1ObjectMeta metadata, string ns, string name, string role, string group, string kind)
    {
        NoHabyIdentity(metadata);
        if (metadata.Name != name || metadata.NamespaceProperty != ns || metadata.DeletionTimestamp is not null ||
            metadata.OwnerReferences is { Count: > 0 } ||
            metadata.Uid is not { Length: > 0 and <= 128 } uid ||
            uid.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new InvalidDataException("Adoption object identity refused.");
        return new(role, group, kind, name, uid, AdoptionObjectAction.Adopt);
    }

    internal static void NoHabyIdentity(V1ObjectMeta metadata)
    {
        if (DeploymentIntents.Reserved.Any(k => metadata.Annotations?.ContainsKey(k) == true || metadata.Labels?.ContainsKey(k) == true))
            throw new InvalidDataException("Existing Haby ownership or operation marker.");
    }

    internal static string SelectorHash(IDictionary<string, string> labels)
    {
        var canonical = string.Join('\n', labels.OrderBy(x => x.Key, StringComparer.Ordinal).Select(x => $"{x.Key.Length}:{x.Key}{x.Value.Length}:{x.Value}"));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical)));
    }

    internal static AdoptionDeployment ReadDeployment(JsonObject spec, string container, string image, string account, string selector)
    {
        var strategy = spec["strategy"];
        var type = strategy?["type"]?.GetValue<string>() ?? "RollingUpdate";
        var rolling = strategy?["rollingUpdate"];
        string Bound(string key) => rolling?[key] is { } value
            ? value.TryGetValueAsStringOrNumber() : "25%";
        var surge = type == "RollingUpdate" ? Bound("maxSurge") : null;
        var unavailable = type == "RollingUpdate" ? Bound("maxUnavailable") : null;
        if (type is not ("RollingUpdate" or "Recreate") ||
            type == "Recreate" && rolling is not null ||
            type == "RollingUpdate" && (!ValidBound(surge!) || !ValidBound(unavailable!)))
            throw new InvalidDataException("Unsupported Deployment strategy.");
        return new(container, image, account, spec["replicas"]?.GetValue<int>() ?? 1, spec["minReadySeconds"]?.GetValue<int>() ?? 0,
            spec["progressDeadlineSeconds"]?.GetValue<int>() ?? 600, type, surge, unavailable, selector);
    }

    private static bool ValidBound(string value)
    {
        var digits = value.EndsWith('%') ? value[..^1] : value;
        return digits.Length is > 0 and <= 9 && digits.All(char.IsAsciiDigit);
    }

    private static string TryGetValueAsStringOrNumber(this JsonNode value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : value.ToJsonString();

    internal static AdoptionService ReadService(V1Service service, EffectiveWorkload workload, bool headless = false)
    {
        var body = JsonNode.Parse(KubernetesJson.Serialize(service))!;
        var spec = body["spec"] ?? throw new InvalidDataException("Service shape unavailable.");
        var type = spec["type"]?.GetValue<string>() ?? "ClusterIP";
        var ip = spec["clusterIP"]?.GetValue<string>();
        var addresses = spec["clusterIPs"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? (ip is null ? [] : [ip]);
        var families = spec["ipFamilies"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? [];
        var policy = spec["ipFamilyPolicy"]?.GetValue<string>();
        if (type is not ("ClusterIP" or "NodePort") || addresses.Length is < 1 or > 2 || ip != addresses[0] ||
            (headless ? type != "ClusterIP" || addresses is not ["None"] : addresses.Any(x => !IPAddress.TryParse(x, out _))) ||
            spec["publishNotReadyAddresses"]?.GetValue<bool>() == true || families.Length > 2 || families.Any(x => x is not ("IPv4" or "IPv6")) ||
            policy is not (null or "SingleStack" or "PreferDualStack" or "RequireDualStack") ||
            spec["externalIPs"]?.AsArray().Count > 0 || spec["externalName"] is not null)
            throw new InvalidDataException("Unsupported Service network identity.");
        var ports = (spec["ports"]?.AsArray() ?? throw new InvalidDataException("Missing Service ports.")).Select(x =>
        {
            var key = x?["name"]?.GetValue<string>() ?? throw new InvalidDataException("Service port name required.");
            var port = x["port"]!.GetValue<int>();
            var protocol = x["protocol"]?.GetValue<string>() ?? "TCP";
            var target = x["targetPort"]?.TryGetValueAsStringOrNumber() ?? port.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var node = x["nodePort"]?.GetValue<int>();
            if (!workload.Ports.TryGetValue(key, out var expected) || expected.Protocol != protocol ||
                target != key && target != expected.Number.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                port is < 1 or > 65535 || node is < 1 or > 65535)
                throw new InvalidDataException("Service port target differs.");
            return new AdoptionPort(key, protocol, port, node);
        }).OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
        if (!ports.Select(x => x.Name).SequenceEqual(workload.Ports.Keys.Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Service port inventory differs.");
        return new(type, addresses, families, policy, ports);
    }

    internal static AdoptionRoute[] ReadIngress(V1Ingress? ingress, EffectiveWorkload workload, string serviceName, AdoptionService service)
    {
        if (ingress is null) return [];
        var spec = JsonNode.Parse(KubernetesJson.Serialize(ingress))?["spec"] ?? throw new InvalidDataException("Ingress shape unavailable.");
        var policy = workload.Settings.Ingress!;
        if (spec["defaultBackend"] is not null || spec["ingressClassName"]?.GetValue<string>() != policy.ClassName)
            throw new InvalidDataException("Unsupported Ingress class or shared backend.");
        var actual = (spec["rules"]?.AsArray() ?? []).SelectMany(r =>
        {
            var host = r?["host"]?.GetValue<string>() ?? throw new InvalidDataException("Ingress host missing.");
            return (r["http"]?["paths"]?.AsArray() ?? []).Select(p =>
            {
                var backend = p?["backend"]?["service"];
                if (backend?["name"]?.GetValue<string>() != serviceName || p?["backend"]?["resource"] is not null)
                    throw new InvalidDataException("Shared or foreign Ingress backend.");
                var port = backend["port"];
                var selected = port?["name"]?.GetValue<string>();
                if (selected is null && port?["number"] is { } number)
                {
                    var portNumber = number.GetValue<int>();
                    selected = service.Ports.SingleOrDefault(x => x.Port == portNumber && x.Protocol == "TCP")?.Name;
                }
                return new AdoptionRoute(host, p!["path"]!.GetValue<string>(), p["pathType"]!.GetValue<string>(),
                    selected ?? throw new InvalidDataException("Ingress service port unavailable."));
            });
        }).OrderBy(x => x.Host, StringComparer.Ordinal).ThenBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.PathType, StringComparer.Ordinal).ToArray();
        if (!actual.SequenceEqual(Routes(workload))) throw new InvalidDataException("Ingress routes differ.");
        var tls = spec["tls"]?.AsArray() ?? [];
        var hosts = actual.Select(x => x.Host).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        if (policy.TlsSecret is null ? tls.Count != 0 : tls.Count != 1 || tls[0]?["secretName"]?.GetValue<string>() != policy.TlsSecret ||
            !(tls[0]?["hosts"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? []).Order(StringComparer.Ordinal).SequenceEqual(hosts))
            throw new InvalidDataException("Ingress TLS references differ.");
        return actual;
    }
    private static AdoptionRoute[] Routes(EffectiveWorkload workload) =>
        workload.Declaration.Routes.Select(x => new AdoptionRoute(x.HostLabel + "." + workload.Settings.Ingress!.Domain, x.Path, x.PathType, x.Port))
            .OrderBy(x => x.Host, StringComparer.Ordinal).ThenBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.PathType, StringComparer.Ordinal).ToArray();
}
