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

internal sealed record AdoptionObjectProof(string Role, string Group, string Kind, string Name, string? Uid);
internal sealed record AdoptionPort(string Name, string Protocol, int Port, int? NodePort);
internal sealed record AdoptionRoute(string Host, string Path, string PathType, string Port);
internal sealed record AdoptionService(string Type, string[] Addresses, string[] Families, string? FamilyPolicy, AdoptionPort[] Ports);
internal sealed record AdoptionDeployment(string Container, string Image, string Account, int Replicas, int MinReadySeconds, int DeadlineSeconds,
    string Strategy, string? MaxSurge, string? MaxUnavailable, string Selector);
internal sealed record KubernetesAdoptionProof(int Version, string Component, string Workload, KubernetesBinding Provider, string Namespace,
    string Placement, int PlacementRevision, AdoptionConfigurationSource Source, AdoptionObjectProof[] Objects,
    AdoptionDeployment Baseline, AdoptionDeployment Target, AdoptionService Service, AdoptionRoute[] Routes,
    string? IngressClass, string? TlsSecret, string[] Documents, string[] Changes, bool PodTemplateRollout, bool HeadlessSelectsExistingPods);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(KubernetesAdoptionProof))]
internal partial class AdoptionProofJson : JsonSerializerContext;

/// <summary>Reads exact named objects only. No raw object, status, resourceVersion or credential enters the Plan.</summary>
internal static class KubernetesAdoptionPlanning
{
    internal const string Format = "haby.kubernetes.adoption-plan/v1";

    internal static async Task<DurableActionPayload> ObserveAsync(k8s.Kubernetes client, EffectiveWorkload target,
        AdoptionConfigurationSource source, WorkloadAdoptionMember request, CancellationToken token)
    {
        ValidateRequest(target, source, request);
        var ns = request.Scope;
        var name = target.Objects.Single(x => x.Kind == "Deployment").Name;
        try
        {
            var deployment = await client.AppsV1.ReadNamespacedDeploymentAsync(name, ns, cancellationToken: token);
            var service = await client.CoreV1.ReadNamespacedServiceAsync(name, ns, cancellationToken: token);
            var ingress = target.Settings.Ingress!.Enabled
                ? await client.NetworkingV1.ReadNamespacedIngressAsync(name, ns, cancellationToken: token) : null;
            var accountExists = await OccupiedAsync(() => client.CoreV1.ReadNamespacedServiceAccountAsync(name + "-runtime", ns, cancellationToken: token));
            var headlessExists = target.Settings.HeadlessService == true &&
                await OccupiedAsync(() => client.CoreV1.ReadNamespacedServiceAsync(name + "-headless", ns, cancellationToken: token));
            var proof = Project(target, source, request, deployment, service, ingress, accountExists, headlessExists);
            return new(Format, JsonSerializer.Serialize(proof, AdoptionProofJson.Default.KubernetesAdoptionProof));
        }
        catch (HttpOperationException)
        { throw new InvalidDataException("Required adoption observation unavailable."); }
        catch (HttpRequestException)
        { throw new InvalidDataException("Adoption Provider observation unavailable."); }
        catch (Exception error) when (error is JsonException or InvalidOperationException or NullReferenceException or FormatException)
        { throw new InvalidDataException("Observed adoption shape unavailable."); }
    }

    private static async Task<bool> OccupiedAsync<T>(Func<Task<T>> read)
    {
        try { _ = await read(); return true; }
        catch (HttpOperationException error) when (error.Response.StatusCode == HttpStatusCode.NotFound) { return false; }
    }

    internal static KubernetesAdoptionProof Project(EffectiveWorkload workload, AdoptionConfigurationSource source, WorkloadAdoptionMember request,
        V1Deployment deployment, V1Service service, V1Ingress? ingress, bool accountExists, bool headlessExists)
    {
        ValidateRequest(workload, source, request);
        if (accountExists || headlessExists) throw new InvalidDataException("Required creation name occupied.");
        var environment = workload.Provider.Environment.ToString();
        var binding = new KubernetesBinding(environment, workload.Provider.Instance.ToString(), workload.Provider.Configuration.Value, workload.Provider.Implementation.Value);
        var ns = request.Scope;
        var name = workload.Objects.Single(x => x.Kind == "Deployment").Name;
        var objects = new List<AdoptionObjectProof>
        {
            Identity(deployment.Metadata, ns, name, "deployment", "apps", "Deployment"),
            Identity(service.Metadata, ns, name, "service", "", "Service"),
            new("service-account", "", "ServiceAccount", name + "-runtime", null)
        };
        if (workload.Settings.HeadlessService == true) objects.Add(new("headless", "", "Service", name + "-headless", null));
        if ((ingress is not null) != workload.Settings.Ingress!.Enabled) throw new InvalidDataException("Required ingress observation differs.");
        if (ingress is not null) objects.Add(Identity(ingress.Metadata, ns, name, "ingress", "networking.k8s.io", "Ingress"));

        var body = DeploymentObjects.Read(deployment);
        var spec = body["spec"]?.AsObject() ?? throw new InvalidDataException("Deployment shape unavailable.");
        var pod = spec["template"]?["spec"]?.AsObject() ?? throw new InvalidDataException("Pod projection unavailable.");
        var template = deployment.Spec.Template.Metadata ?? throw new InvalidDataException("Pod metadata unavailable.");
        NoHabyIdentity(template);
        var selector = deployment.Spec.Selector;
        if (selector.MatchExpressions is { Count: > 0 } || selector.MatchLabels is not { Count: > 0 and <= 64 } labels ||
            template.Labels is null || labels.Any(x => !template.Labels.TryGetValue(x.Key, out var value) || x.Value != value))
            throw new InvalidDataException("Unsupported or mismatched immutable selector.");
        if (service.Spec.Selector is not { } serviceSelector || serviceSelector.Count != labels.Count ||
            labels.Any(x => !serviceSelector.TryGetValue(x.Key, out var value) || value != x.Value))
            throw new InvalidDataException("Service selector differs from Deployment selector.");
        var containers = pod["containers"]?.AsArray() ?? throw new InvalidDataException("Containers unavailable.");
        var matches = containers.Where(x => x?["name"]?.GetValue<string>() == workload.Declaration.ContainerName).ToArray();
        if (matches is not [var main] || main is null || containers.Count > 64)
            throw new InvalidDataException("Container identity conflict.");
        ValidateBootstrap(source, pod, containers, main);
        var image = main["image"]?.GetValue<string>() ?? throw new InvalidDataException("Observed image unavailable.");
        KubernetesContract.ImageReference(image);
        var account = pod["serviceAccountName"]?.GetValue<string>() ?? "default";
        KubernetesContract.Dns(account);
        var previous = ReadDeployment(spec, workload.Declaration.ContainerName, image, account, SelectorHash(labels));
        if (source == AdoptionConfigurationSource.PreviousSource && image != workload.ImageReference)
            throw new InvalidDataException("Previous-source adoption requires the existing image.");
        var projected = DeploymentIntents.ProjectionFor(source == AdoptionConfigurationSource.PreviousSource ?
            workload with { Declaration = workload.Declaration with { Documents = [] } } : workload);
        // Existing supported ports/probes/resources stay exact. Only explicitly captured
        // scalars, the main image and the ServiceAccount may change in this slice.
        DeploymentObjects.Matches(body, projected with
        {
            Image = image,
            Replicas = previous.Replicas,
            MinReadySeconds = previous.MinReadySeconds,
            ProgressDeadlineSeconds = previous.DeadlineSeconds,
            Strategy = previous.Strategy,
            MaxSurge = previous.MaxSurge,
            MaxUnavailable = previous.MaxUnavailable
        });
        var next = new AdoptionDeployment(previous.Container, workload.ImageReference, name + "-runtime", projected.Replicas,
            projected.MinReadySeconds, projected.ProgressDeadlineSeconds, projected.Strategy, projected.MaxSurge,
            projected.MaxUnavailable, previous.Selector);
        var serviceProof = ReadService(service, workload);
        var routes = ReadIngress(ingress, workload, name, serviceProof);
        var changes = new List<string> { "ownership" };
        if (previous.Image != next.Image) changes.Add("image");
        if (previous.Account != next.Account) changes.Add("service-account");
        if (previous.Replicas != next.Replicas) changes.Add("replicas");
        if (previous.MinReadySeconds != next.MinReadySeconds) changes.Add("min-ready-seconds");
        if (previous.DeadlineSeconds != next.DeadlineSeconds) changes.Add("progress-deadline-seconds");
        if ((previous.Strategy, previous.MaxSurge, previous.MaxUnavailable) != (next.Strategy, next.MaxSurge, next.MaxUnavailable)) changes.Add("strategy");
        if (source == AdoptionConfigurationSource.HabyDelivery) changes.Add("configuration-bootstrap");
        return new(1, request.Component, request.Workload, binding, ns, workload.Placement.Declaration.Reference.Name.Value,
            workload.Placement.Declaration.Reference.Revision, source, objects.OrderBy(x => x.Role, StringComparer.Ordinal).ToArray(), previous, next,
            serviceProof, routes, workload.Settings.Ingress.ClassName, workload.Settings.Ingress.TlsSecret,
            source == AdoptionConfigurationSource.HabyDelivery ? workload.Declaration.Documents.Select(x => x.Value).Order(StringComparer.Ordinal).ToArray() : [],
            changes.ToArray(), previous.Image != next.Image || previous.Account != next.Account || source == AdoptionConfigurationSource.HabyDelivery,
            workload.Settings.HeadlessService == true);
    }

    internal static void ValidateBootstrap(AdoptionConfigurationSource source, JsonObject pod, JsonArray containers, JsonNode main)
    {
        if (containers.Any(x => x?["env"]?.AsArray().Any(v => v?["name"]?.GetValue<string>() == RuntimeBootstrap.Variable) == true ||
                x?["volumeMounts"]?.AsArray().Any(v => ReservedMount(v?["mountPath"]?.GetValue<string>())) == true) ||
            pod["volumes"]?.AsArray().Any(x => x?["name"]?.GetValue<string>() == "haby-runtime-token") == true)
            throw new InvalidDataException("Container reserved bootstrap conflict.");
        if (source == AdoptionConfigurationSource.HabyDelivery &&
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

    internal static void ValidateRequest(EffectiveWorkload workload, AdoptionConfigurationSource source, WorkloadAdoptionMember request)
    {
        if (request.Component != workload.Input.Component.Value || request.Workload != workload.Input.Id.Value ||
            request.Provider.ToString() != workload.Provider.Instance.ToString() || request.Configuration != workload.Provider.Configuration.Value ||
            request.Scope != workload.Placement.Declaration.Namespace || workload.Settings.Service != true ||
            workload.Declaration.Environment.Count != 0 || workload.Declaration.Volumes.Count != 0 || !workload.Declaration.Mounts.IsEmpty ||
            source == AdoptionConfigurationSource.HabyDelivery &&
                (workload.Declaration.Documents.IsEmpty || workload.Placement.Declaration.RuntimeConfiguration is null) ||
            !Enum.IsDefined(source))
            throw new InvalidDataException("Unsupported adoption target.");
        var expected = new List<AdoptionObjectIntent>
        {
            new("deployment", AdoptionObjectAction.Adopt), new("service", AdoptionObjectAction.Adopt),
            new("service-account", AdoptionObjectAction.Create)
        };
        if (workload.Settings.Ingress!.Enabled) expected.Add(new("ingress", AdoptionObjectAction.Adopt));
        if (workload.Settings.HeadlessService == true) expected.Add(new("headless", AdoptionObjectAction.Create));
        var name = workload.Objects.Single(x => x.Kind == "Deployment").Name;
        KubernetesContract.Dns(name + "-runtime");
        if (!expected.ToHashSet().SetEquals(request.Objects) || request.Objects.Length != expected.Count)
            throw new InvalidDataException("Adoption inventory does not match the effective declaration.");
    }

    private static AdoptionObjectProof Identity(V1ObjectMeta metadata, string ns, string name, string role, string group, string kind)
    {
        NoHabyIdentity(metadata);
        if (metadata.Name != name || metadata.NamespaceProperty != ns || metadata.DeletionTimestamp is not null ||
            metadata.OwnerReferences is { Count: > 0 } ||
            metadata.Uid is not { Length: > 0 and <= 128 } uid ||
            uid.Any(c => !(char.IsAsciiLetterOrDigit(c) || c == '-')))
            throw new InvalidDataException("Adoption object identity refused.");
        return new(role, group, kind, name, uid);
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

    internal static AdoptionService ReadService(V1Service service, EffectiveWorkload workload)
    {
        var body = JsonNode.Parse(KubernetesJson.Serialize(service))!;
        var spec = body["spec"] ?? throw new InvalidDataException("Service shape unavailable.");
        var type = spec["type"]?.GetValue<string>() ?? "ClusterIP";
        var ip = spec["clusterIP"]?.GetValue<string>();
        var addresses = spec["clusterIPs"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? (ip is null ? [] : [ip]);
        var families = spec["ipFamilies"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? [];
        var policy = spec["ipFamilyPolicy"]?.GetValue<string>();
        if (type is not ("ClusterIP" or "NodePort") || addresses.Length is < 1 or > 2 || ip != addresses[0] ||
            addresses.Any(x => !IPAddress.TryParse(x, out _)) || families.Length > 2 || families.Any(x => x is not ("IPv4" or "IPv6")) ||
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
        var expected = workload.Declaration.Routes.Select(x => new AdoptionRoute(x.HostLabel + "." + policy.Domain, x.Path, x.PathType, x.Port))
            .OrderBy(x => x.Host, StringComparer.Ordinal).ThenBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.PathType, StringComparer.Ordinal).ToArray();
        if (!actual.SequenceEqual(expected)) throw new InvalidDataException("Ingress routes differ.");
        var tls = spec["tls"]?.AsArray() ?? [];
        var hosts = actual.Select(x => x.Host).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        if (policy.TlsSecret is null ? tls.Count != 0 : tls.Count != 1 || tls[0]?["secretName"]?.GetValue<string>() != policy.TlsSecret ||
            !(tls[0]?["hosts"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? []).Order(StringComparer.Ordinal).SequenceEqual(hosts))
            throw new InvalidDataException("Ingress TLS references differ.");
        return actual;
    }
}
