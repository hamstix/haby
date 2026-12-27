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
internal sealed record AdoptionPort(string Name, string Protocol, int Port, int? NodePort, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Target = null);
internal sealed record AdoptionRoute(string Host, string Path, string PathType, string Port, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Service = null);
internal sealed record AdoptionService(string Type, string[] Addresses, string[] Families, string? FamilyPolicy, AdoptionPort[] Ports,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableSortedDictionary<string, string>? ReplacementSelector = null);
internal sealed record NamedServiceProof(string Role, AdoptionService Service,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ImmutableSortedDictionary<string, string>? ExclusiveSelector = null);
internal sealed record NamedIngressProof(string Role, AdoptionRoute[] Routes);
internal sealed record AdoptionDeployment(string Container, string Image, string Account, int Replicas, int MinReadySeconds, int DeadlineSeconds,
    string Strategy, string? MaxSurge, string? MaxUnavailable, string? Selector);
internal sealed record KubernetesAdoptionProof(int Version, string Component, string Workload, KubernetesBinding Provider, string Namespace,
    string Placement, int PlacementRevision, AdoptionObjectProof[] Objects,
    AdoptionDeployment? Baseline, AdoptionDeployment Target, AdoptionService? Service, AdoptionService? Headless,
    ImmutableSortedDictionary<string, string>? SelectorLabels, AdoptionRoute[] Routes,
    string? IngressClass, string? TlsSecret, string[] Documents, string[] Changes, bool PodTemplateRollout, bool HeadlessSelectsExistingPods,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NamedServiceProof[]? NamedServices = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NamedIngressProof[]? NamedIngresses = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkloadSelection? Selection = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReplacementEvidence? Replacement = null);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(KubernetesAdoptionProof))]
internal partial class AdoptionProofJson : JsonSerializerContext;

/// <summary>Read-only planning. Only replacement pins the Deployment resourceVersion. Never persist raw objects.</summary>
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
        WorkloadAcquisitionMode mode, CancellationToken token, ReplacementTarget? replacement = null)
    {
        var scope = target.Placement.Declaration.Namespace;
        var name = target.Objects.Single(x => x.Kind == "Deployment").Name;
        try
        {
            JsonObject? preimage = null;
            var deployment = await ReadOptionalAsync(async () =>
            {
                if (replacement is null && target.Probes is { Startup: null, Liveness: null, Readiness: null })
                    return await client.AppsV1.ReadNamespacedDeploymentAsync(name, scope, cancellationToken: token);
                var observed = await DeploymentObjects.ReadAdoptionAsync(client, name, scope, target.Declaration.ContainerName, token, fullPreimage: replacement is not null);
                preimage = observed.Preimage;
                return observed.Deployment;
            });
            var named = target.Declaration.Services is not null;
            var services = new Dictionary<string, V1Service?>(StringComparer.Ordinal);
            var ingresses = new Dictionary<string, V1Ingress?>(StringComparer.Ordinal);
            if (named)
            {
                foreach (var item in target.Services)
                    services.Add("service:" + item.Key, await ReadOptionalAsync(() => client.CoreV1.ReadNamespacedServiceAsync(item.Name, scope, cancellationToken: token)));
                foreach (var item in target.Ingresses)
                    ingresses.Add("ingress:" + item.Key, await ReadOptionalAsync(() => client.NetworkingV1.ReadNamespacedIngressAsync(item.Name, scope, cancellationToken: token)));
            }
            var service = !named && target.Settings.Service == true
                ? await ReadOptionalAsync(() => client.CoreV1.ReadNamespacedServiceAsync(name, scope, cancellationToken: token)) : null;
            var ingress = !named && target.Settings.Ingress!.Enabled
                ? await ReadOptionalAsync(() => client.NetworkingV1.ReadNamespacedIngressAsync(name, scope, cancellationToken: token)) : null;
            var account = target.Objects.SingleOrDefault(x => x.Kind == "ServiceAccount");
            var serviceAccount = account is null ? null : await ReadOptionalAsync(() => client.CoreV1.ReadNamespacedServiceAccountAsync(account.Name, scope, cancellationToken: token));
            var headless = !named && target.Settings.HeadlessService == true
                ? await ReadOptionalAsync(() => client.CoreV1.ReadNamespacedServiceAsync(name + "-headless", scope, cancellationToken: token)) : null;
            var objects = target.Objects.Select(item =>
            {
                var role = Role(target, item);
                var current = role switch
                {
                    "deployment" => deployment?.Metadata,
                    "service" => service?.Metadata,
                    "headless" => headless?.Metadata,
                    "ingress" => ingress?.Metadata,
                    "service-account" => serviceAccount?.Metadata,
                    _ when services.TryGetValue(role, out var namedService) => namedService?.Metadata,
                    _ when ingresses.TryGetValue(role, out var namedIngress) => namedIngress?.Metadata,
                    _ => throw new InvalidDataException("Unsupported Workload acquisition target.")
                };
                var action = SelectAction(mode, item, current, null);
                if (replacement is not null && role == "deployment")
                    action = action == AdoptionObjectAction.Adopt ? AdoptionObjectAction.Replace :
                        throw new InvalidDataException("Replacement requires the existing Deployment.");
                return new AdoptionObjectIntent(role, action);
            }).ToArray();
            var member = new WorkloadAdoptionMember(target.Input.Component.Value, target.Input.Id.Value,
                Guid.Parse(target.Provider.Instance.ToString()), target.Provider.Configuration.Value, scope, objects);
            var exclusive = named ? ExclusiveSelectors(deployment, services, replacement is null ? null : target.Declaration.Selection?.Selector) : new Dictionary<string, ImmutableSortedDictionary<string, string>>(StringComparer.Ordinal);
            // Singleton Services can already select the proposed subset. Diagnose this
            // mismatch without relaxing the in-place adoption proof or granting replacement.
            if (replacement is null && !named && deployment is not null && service is not null && headless is not null &&
                target.Declaration.Selection?.Selector is { } requested &&
                Selector(deployment, null, null) is { } current && !current.SequenceEqual(requested) &&
                requested.All(pair => current.TryGetValue(pair.Key, out var value) && value == pair.Value))
            {
                var routes = new[] { service, headless };
                if (routes.All(item => item.Spec.Selector is { } selector && selector.Count == requested.Count &&
                    requested.All(pair => selector.TryGetValue(pair.Key, out var value) && value == pair.Value)))
                {
                    if (serviceAccount is not null || ingress is { Metadata: null } ||
                        routes.Any(item => string.IsNullOrEmpty(item.Metadata?.ResourceVersion)))
                        throw new InvalidDataException("Adoption identity unavailable.");
                    try
                    {
                        _ = ReadBaseline(target, deployment, preimage, SelectorHash(current), DeploymentIntents.ProjectionFor(target));
                    }
                    catch (WorkloadContractException) { throw new InvalidDataException("Deployment projection unavailable."); }
                    var ordinary = ReadService(service, target);
                    _ = ReadService(headless, target, headless: true);
                    if (ingress is not null) _ = ReadIngress(ingress, target, name, ordinary);
                    var pinned = routes.Select(item => new SelectionService(item.Metadata.Name, item.Metadata.Uid,
                        item.Metadata.ResourceVersion, requested)).ToArray();
                    await NamedServiceExclusivity.RequireAsync(client, deployment, [current, requested], token, services: pinned);
                    throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.ImmutableSelectorMismatch);
                }
            }
            var proof = Project(target, member, deployment, service, ingress,
                serviceAccount is not null, headless, services, ingresses, exclusive, preimage);
            var known = services.Values.Append(service).Append(headless).OfType<V1Service>().Select(item =>
                new SelectionService(item.Metadata.Name, item.Metadata.Uid, item.Metadata.ResourceVersion,
                    item.Spec.Selector.ToImmutableSortedDictionary(StringComparer.Ordinal))).ToArray();
            if (replacement is not null)
            {
                var evidence = await ReplacementPreflight.CheckAsync(client, replacement, target, deployment!, proof, token);
                proof = proof with { Replacement = evidence };
                await NamedServiceExclusivity.RequireAsync(client, deployment!, [evidence.OldSelector], token, services: known);
            }
            var snapshot = await NamedServiceExclusivity.RequireTargetAsync(client, proof, deployment, known, null, token);
            var json = JsonSerializer.Serialize(proof, AdoptionProofJson.Default.KubernetesAdoptionProof);
            if (json.Length > 32768) throw new InvalidDataException("Workload acquisition proof exceeds its limit.");
            return new(member, new(Format, json), snapshot);
        }
        catch (WorkloadContractException error) when (replacement is not null)
        { throw new InvalidDataException("Replacement input refused.", error); }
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
        V1Deployment? deployment, V1Service? service, V1Ingress? ingress, bool accountExists, V1Service? headless,
        IReadOnlyDictionary<string, V1Service?>? namedServices = null, IReadOnlyDictionary<string, V1Ingress?>? namedIngresses = null,
        IReadOnlyDictionary<string, ImmutableSortedDictionary<string, string>>? exclusiveSelectors = null) =>
        Project(workload, request, deployment, service, ingress, accountExists, headless, namedServices, namedIngresses, exclusiveSelectors, null);

    private static KubernetesAdoptionProof Project(EffectiveWorkload workload, WorkloadAdoptionMember request,
        V1Deployment? deployment, V1Service? service, V1Ingress? ingress, bool accountExists, V1Service? headless,
        IReadOnlyDictionary<string, V1Service?>? namedServices, IReadOnlyDictionary<string, V1Ingress?>? namedIngresses,
        IReadOnlyDictionary<string, ImmutableSortedDictionary<string, string>>? exclusiveSelectors, JsonObject? preimage)
    {
        var replacing = request.Objects.Any(item => item.Action == AdoptionObjectAction.Replace);
        ValidateRequest(workload, request, replacement: replacing);
        if (accountExists) throw new InvalidDataException("Runtime ServiceAccount name occupied.");
        var environment = workload.Provider.Environment.ToString();
        var binding = new KubernetesBinding(environment, workload.Provider.Instance.ToString(), workload.Provider.Configuration.Value, workload.Provider.Implementation.Value);
        var ns = request.Scope;
        var name = workload.Objects.Single(x => x.Kind == "Deployment").Name;
        var objects = workload.Objects.Select(item =>
        {
            var role = Role(workload, item);
            var current = role switch
            {
                "deployment" => deployment?.Metadata,
                "service" => service?.Metadata,
                "headless" => headless?.Metadata,
                "ingress" => ingress?.Metadata,
                "service-account" => null,
                _ when namedServices is not null && namedServices.TryGetValue(role, out var namedService) => namedService?.Metadata,
                _ when namedIngresses is not null && namedIngresses.TryGetValue(role, out var namedIngress) => namedIngress?.Metadata,
                _ => throw new InvalidDataException("Unsupported Workload acquisition target.")
            };
            var action = request.Objects.Single(x => x.Role == role).Action;
            if ((current is null) != (action == AdoptionObjectAction.Create))
                throw new InvalidDataException("Planned object presence differs.");
            return current is null ? new(role, item.Group, item.Kind, item.Name, null, action) :
                Identity(current, ns, item.Name, role, item.Group, item.Kind) with { Action = action };
        }).OrderBy(x => x.Role, StringComparer.Ordinal).ToArray();

        var named = workload.Declaration.Services is not null;
        var old = replacing ? Selector(deployment, null, null) : null;
        var labels = replacing ? workload.Declaration.Selection?.Selector :
            Selector(deployment, named ? (deployment is null ? namedServices!.Values.FirstOrDefault(value => value is not null) : null) : service, headless);
        if (replacing)
        {
            if (old is null || labels is null || labels.SequenceEqual(old) || string.IsNullOrEmpty(deployment!.Metadata.ResourceVersion))
                throw new InvalidDataException("Replacement requires an existing Deployment and a different explicit selector.");
            foreach (var route in named ? namedServices!.Values.AsEnumerable() : new[] { service, headless })
            {
                if (route is null) continue;
                if (route.Spec.Selector is not { Count: > 0 } selector || string.IsNullOrEmpty(route.Metadata.ResourceVersion) ||
                    selector.Any(pair => !deployment.Spec.Template.Metadata.Labels.TryGetValue(pair.Key, out var actual) ||
                        actual != pair.Value || !workload.Declaration.Selection!.Labels.TryGetValue(pair.Key, out var nextValue) ||
                        nextValue != pair.Value))
                    throw new InvalidDataException("Service must route to both the old and new template.");
            }
        }
        if (named)
        {
            var required = ExclusiveSelectors(deployment, namedServices!, replacing ? labels : null);
            if (required.Count != (exclusiveSelectors?.Count ?? 0) || required.Any(pair =>
                !exclusiveSelectors!.TryGetValue(pair.Key, out var saved) || !pair.Value.SequenceEqual(saved)))
                throw new InvalidDataException("Service selector exclusivity unavailable.");
        }
        if (labels is not null && workload.Declaration.Selection is { } selection)
        {
            if (selection.Selector is { } requested && !requested.SequenceEqual(labels))
                throw deployment is null ? new InvalidDataException("Existing Service selector differs.") :
                    new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.ImmutableSelectorMismatch);
            if (selection.Labels.Any(pair => labels.TryGetValue(pair.Key, out var value) && value != pair.Value))
                throw new InvalidDataException("Declared labels conflict with the immutable selector.");
        }
        var hash = labels is null ? null : SelectorHash(labels);
        var projected = DeploymentIntents.ProjectionFor(workload);
        var documents = workload.Declaration.Documents.Select(x => x.Value).Order(StringComparer.Ordinal).ToArray();
        if (replacing) DeploymentPodInputs.RequireReplacementTemplate(preimage ?? DeploymentObjects.Read(deployment!), projected);
        var previous = deployment is null ? null : ReadBaseline(workload, deployment, preimage,
            old is null ? hash! : SelectorHash(old), projected);

        var next = TargetDeployment(projected, documents.Length != 0 ? name + "-runtime" : previous?.Account ?? "default", hash);
        var serviceProof = !named && workload.Settings.Service == true ? service is null ? ServiceTarget(workload, headless: false) : ReadService(service, workload, replacement: replacing) : null;
        var headlessProof = !named && workload.Settings.HeadlessService == true ? headless is null ? ServiceTarget(workload, headless: true) : ReadService(headless, workload, headless: true, replacement: replacing) : null;
        var routes = named || !workload.Settings.Ingress!.Enabled ? [] : ingress is null ? Routes(workload) :
            ReadIngress(ingress, workload, name, serviceProof ?? throw new InvalidDataException("Ingress requires Service evidence."));
        var namedServiceProof = named ? workload.Services.Select(item =>
        {
            var role = "service:" + item.Key;
            var observed = namedServices![role];
            return new NamedServiceProof(role, observed is null ? ServiceTarget(workload, item.Headless, item) : ReadService(observed, workload, item.Headless, item), exclusiveSelectors?.GetValueOrDefault(role));
        }).ToArray() : null;
        var namedIngressProof = named ? workload.Ingresses.Select(item =>
        {
            var role = "ingress:" + item.Key;
            var observed = namedIngresses![role];
            return new NamedIngressProof(role, observed is null ? Routes(workload, item) : ReadNamedIngress(observed, workload, item, namedServiceProof!));
        }).ToArray() : null;
        var changes = new List<string> { replacing ? "replace" : previous is null ? "create" : "ownership" };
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
            serviceProof, headlessProof, labels, routes, workload.Settings.Ingress!.ClassName, workload.Settings.Ingress.TlsSecret,
            // Even unchanged containers roll out when the canonical Pod template gains ownership labels.
            documents, changes.ToArray(), true,
            (named ? workload.Services.Any(item => item.Headless) : workload.Settings.HeadlessService == true) && deployment is not null, namedServiceProof, namedIngressProof, workload.Declaration.Selection);
    }

    internal static void ValidateSelection(EffectiveWorkload workload, KubernetesAdoptionProof proof)
    {
        var declared = workload.Declaration.Selection;
        var saved = proof.Selection;
        if ((declared is null) != (saved is null) ||
            declared is not null && (!declared.Labels.SequenceEqual(saved!.Labels) ||
                !(declared.Selector?.AsEnumerable() ?? []).SequenceEqual(saved.Selector?.AsEnumerable() ?? [])) ||
            (proof.SelectorLabels is null) != (proof.Target.Selector is null) ||
            proof.SelectorLabels is { } inherited && (inherited.Count is 0 or > 64 ||
                inherited.Keys.Any(DeploymentIntents.Reserved.Contains) || SelectorHash(inherited) != proof.Target.Selector ||
                saved?.Labels.Any(pair => inherited.TryGetValue(pair.Key, out var value) && value != pair.Value) == true ||
                saved?.Selector is { } requested && !requested.SequenceEqual(inherited.OrderBy(pair => pair.Key, StringComparer.Ordinal))))
            throw new InvalidDataException("Frozen Workload selection differs.");
    }

    internal static void ValidateNamedProof(EffectiveWorkload workload, KubernetesAdoptionProof proof)
    {
        if (workload.Declaration.Services is null)
        {
            foreach (var target in proof.Objects.Where(item => item.Kind == "Service"))
            {
                var saved = target.Role == "headless" ? proof.Headless : proof.Service;
                if (saved is null || (saved.ReplacementSelector is not null) != (proof.Replacement is not null && target.Action == AdoptionObjectAction.Adopt) ||
                    saved.ReplacementSelector is { } selector && (selector.Count is 0 or > 64 ||
                    selector.Any(pair => proof.Selection?.Labels.GetValueOrDefault(pair.Key) != pair.Value ||
                        proof.Replacement!.OldPodLabels.GetValueOrDefault(pair.Key) != pair.Value)))
                    throw new InvalidDataException("Replacement Service selector differs.");
            }
            if (proof.NamedServices is not null || proof.NamedIngresses is not null) throw new InvalidDataException("Unexpected named network proof.");
            return;
        }
        if (proof.NamedServices is not { } services || proof.NamedIngresses is not { } ingresses ||
            services.Length != workload.Services.Length || ingresses.Length != workload.Ingresses.Length ||
            proof.Service is not null || proof.Headless is not null || proof.Routes.Length != 0 ||
            proof.IngressClass != workload.Settings.Ingress!.ClassName || proof.TlsSecret != workload.Settings.Ingress.TlsSecret)
            throw new InvalidDataException("Named network proof roster differs.");
        foreach (var service in workload.Services)
        {
            var role = "service:" + service.Key;
            var saved = services.Single(item => item.Role == role);
            var target = proof.Objects.Single(item => item.Role == role);
            var expected = ServiceTarget(workload, service.Headless, service);
            if (!SameServicePorts(saved.Service.Ports, expected.Ports, workload) || saved.Service.Type != "ClusterIP" ||
                target.Action == AdoptionObjectAction.Create && (saved.ExclusiveSelector is not null || !saved.Service.Addresses.SequenceEqual(expected.Addresses) ||
                    saved.Service.Families.Length != 0 || saved.Service.FamilyPolicy is not null || !saved.Service.Ports.SequenceEqual(expected.Ports)) ||
                target.Action == AdoptionObjectAction.Adopt && !ValidNetwork(saved.Service, service.Headless))
                throw new InvalidDataException("Named Service proof differs.");
        }
        foreach (var ingress in workload.Ingresses)
            if (!ingresses.Single(item => item.Role == "ingress:" + ingress.Key).Routes.SequenceEqual(Routes(workload, ingress)))
                throw new InvalidDataException("Named Ingress proof differs.");
    }

    internal static bool SameServicePorts(AdoptionPort[] actual, AdoptionPort[] expected, EffectiveWorkload workload) =>
        actual.Length == expected.Length && actual.Zip(expected).All(pair => pair.First.Name == pair.Second.Name && pair.First.Protocol == pair.Second.Protocol &&
            pair.First.Port == pair.Second.Port && pair.First.NodePort is null && pair.Second.Target is { } target &&
            (pair.First.Target == target || pair.First.Target == workload.Ports[target].Number.ToString(System.Globalization.CultureInfo.InvariantCulture)));

    internal static bool ValidNetwork(AdoptionService service, bool headless) => service.Type == "ClusterIP" &&
        service.Addresses.Length is >= 1 and <= 2 && (headless ? service.Addresses is ["None"] : service.Addresses.All(address => IPAddress.TryParse(address, out _))) &&
        service.Families.Length <= 2 && service.Families.All(family => family is "IPv4" or "IPv6") &&
        service.FamilyPolicy is null or "SingleStack" or "PreferDualStack" or "RequireDualStack";

    internal static string Role(EffectiveWorkload workload, ObjectName item) => workload.Declaration.Services is null
        ? Role(item, workload.Objects.Single(x => x.Kind == "Deployment").Name) : item.Kind switch
        {
            "Service" => "service:" + workload.Services.Single(x => x.Name == item.Name).Key,
            "Ingress" => "ingress:" + workload.Ingresses.Single(x => x.Name == item.Name).Key,
            _ => Role(item, workload.Objects.Single(x => x.Kind == "Deployment").Name)
        };

    internal static string Role(ObjectName item, string deployment) => item.Kind switch
    {
        "Deployment" => "deployment",
        "Service" when item.Name == deployment => "service",
        "Service" => "headless",
        "Ingress" => "ingress",
        "ServiceAccount" => "service-account",
        _ => throw new InvalidDataException("Unsupported Workload acquisition target.")
    };

    private static Dictionary<string, ImmutableSortedDictionary<string, string>> ExclusiveSelectors(V1Deployment? deployment,
        IReadOnlyDictionary<string, V1Service?> services, IDictionary<string, string>? replacement = null)
    {
        var baseline = replacement ?? deployment?.Spec.Selector.MatchLabels ?? services.Values.FirstOrDefault(item => item is not null)?.Spec.Selector;
        var result = new Dictionary<string, ImmutableSortedDictionary<string, string>>(StringComparer.Ordinal);
        foreach (var (role, service) in services)
        {
            if (service is null) continue;
            var actual = service.Spec.Selector;
            if (actual is not { Count: > 0 and <= 64 } || actual.Keys.Any(DeploymentIntents.Reserved.Contains) ||
                actual.Any(pair => pair.Key.Length > 253 || pair.Value.Length > 63) || baseline is null)
                throw new InvalidDataException("Unsupported immutable Service selector.");
            if (actual.Count == baseline.Count && actual.All(pair => baseline.TryGetValue(pair.Key, out var value) && value == pair.Value)) continue;
            if (deployment is null) throw new InvalidDataException("Service selector exclusivity requires an existing Deployment.");
            result.Add(role, actual.ToImmutableSortedDictionary(StringComparer.Ordinal));
        }
        return result;
    }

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

    internal static AdoptionService ServiceTarget(EffectiveWorkload workload, bool headless, EffectiveService? service = null) => new("ClusterIP",
        headless ? ["None"] : [], [], null, service is null ? workload.Ports.OrderBy(port => port.Key, StringComparer.Ordinal)
            .Select(port => new AdoptionPort(port.Key, port.Value.Protocol, port.Value.Number, null)).ToArray() :
            service.Ports.OrderBy(port => port.Key, StringComparer.Ordinal).Select(port => new AdoptionPort(port.Key,
                workload.Ports[port.Value.TargetPort].Protocol, port.Value.Number, null, port.Value.TargetPort)).ToArray());

    internal static AdoptionDeployment ReadBaseline(EffectiveWorkload workload, V1Deployment deployment, JsonObject? preimage,
        string hash, DeploymentProjection projected)
    {
        var body = preimage ?? DeploymentObjects.Read(deployment);
        var spec = body["spec"]?.AsObject() ?? throw new InvalidDataException("Deployment shape unavailable.");
        var pod = spec["template"]?["spec"]?.AsObject() ?? throw new InvalidDataException("Pod projection unavailable.");
        var containers = pod["containers"]?.AsArray() ?? throw new InvalidDataException("Containers unavailable.");
        var matches = containers.Where(x => x?["name"]?.GetValue<string>() == workload.Declaration.ContainerName).ToArray();
        if (matches is not [var main] || main is null || containers.Count > 64)
            throw new InvalidDataException("Container identity conflict.");
        ValidateBootstrap(workload.Declaration.Documents.Length != 0, pod, containers, main);
        var oldImage = main["image"]?.GetValue<string>() ?? throw new InvalidDataException("Observed image unavailable.");
        KubernetesContract.ImageReference(oldImage);
        var account = pod["serviceAccountName"]?.GetValue<string>() ?? "default";
        KubernetesContract.Dns(account);
        var previous = ReadDeployment(spec, workload.Declaration.ContainerName, oldImage, account, hash);
        var baseline = projected with
        {
            Image = previous.Image,
            Replicas = previous.Replicas,
            MinReadySeconds = previous.MinReadySeconds,
            ProgressDeadlineSeconds = previous.DeadlineSeconds,
            Strategy = previous.Strategy,
            MaxSurge = previous.MaxSurge,
            MaxUnavailable = previous.MaxUnavailable
        };
        DeploymentObjects.MatchesUnmanagedAdoption(body, baseline, wireProbes: preimage is not null);
        return previous;
    }

    internal static AdoptionDeployment TargetDeployment(DeploymentProjection target, string account, string? selector) =>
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

    internal static void ValidateRequest(EffectiveWorkload workload, WorkloadAdoptionMember request, bool retainedNamedMembership = false, bool replacement = false)
    {
        if (request.Component != workload.Input.Component.Value || request.Workload != workload.Input.Id.Value ||
            request.Provider.ToString() != workload.Provider.Instance.ToString() || request.Configuration != workload.Provider.Configuration.Value ||
            request.Scope != workload.Placement.Declaration.Namespace || !workload.Declaration.Documents.IsEmpty &&
                workload.Placement.Declaration.RuntimeConfiguration is null)
            throw new InvalidDataException("Unsupported Workload acquisition target.");
        var name = workload.Objects.Single(x => x.Kind == "Deployment").Name;
        var expected = workload.Objects.Select(item => Role(workload, item)).ToHashSet(StringComparer.Ordinal);
        var roles = request.Objects.Select(item => item.Role);
        var namedTransition = retainedNamedMembership && workload.Declaration.Services is not null &&
            roles.All(role => role is "deployment" or "service-account" || WorkloadAdoptionAction.Member(role).Length != 0 && WorkloadAdoptionAction.Kind(role) is "service" or "ingress");
        if (roles.Distinct(StringComparer.Ordinal).Count() != request.Objects.Length || !(namedTransition ? expected.Where(role => WorkloadAdoptionAction.Member(role).Length == 0).ToHashSet(StringComparer.Ordinal)
                .SetEquals(roles.Where(role => WorkloadAdoptionAction.Member(role).Length == 0)) : expected.SetEquals(roles)) ||
            request.Objects.Any(item => item.Action is not (AdoptionObjectAction.Create or AdoptionObjectAction.Adopt) &&
                !(replacement && item.Role == "deployment" && item.Action == AdoptionObjectAction.Replace) ||
                item.Role == "service-account" && item.Action != AdoptionObjectAction.Create))
            throw new InvalidDataException("Acquisition inventory does not match the effective declaration.");
    }

    internal static AdoptionObjectProof Identity(V1ObjectMeta metadata, string ns, string name, string role, string group, string kind)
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

    internal static AdoptionService ReadService(V1Service service, EffectiveWorkload workload, bool headless = false, EffectiveService? named = null,
        bool replacement = false)
    {
        var body = JsonNode.Parse(KubernetesJson.Serialize(service))!;
        var spec = body["spec"] ?? throw new InvalidDataException("Service shape unavailable.");
        var type = spec["type"]?.GetValue<string>() ?? "ClusterIP";
        var ip = spec["clusterIP"]?.GetValue<string>();
        var addresses = spec["clusterIPs"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? (ip is null ? [] : [ip]);
        var families = spec["ipFamilies"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? [];
        var policy = spec["ipFamilyPolicy"]?.GetValue<string>();
        if (type is not ("ClusterIP" or "NodePort") || named is not null && type != "ClusterIP" || addresses.Length is < 1 or > 2 || ip != addresses[0] ||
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
            var expectedTarget = key;
            if (named is not null)
            {
                if (!named.Ports.TryGetValue(key, out var selected) || selected.Number != port || node is not null)
                    throw new InvalidDataException("Service port differs.");
                expectedTarget = selected.TargetPort;
            }
            if (!workload.Ports.TryGetValue(expectedTarget, out var expected) || expected.Protocol != protocol ||
                target != expectedTarget && target != expected.Number.ToString(System.Globalization.CultureInfo.InvariantCulture) ||
                port is < 1 or > 65535 || node is < 1 or > 65535)
                throw new InvalidDataException("Service port target differs.");
            return new AdoptionPort(key, protocol, port, node, named is null && !replacement ? null : target);
        }).OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
        if (!ports.Select(x => x.Name).SequenceEqual((named?.Ports.Keys ?? workload.Ports.Keys).Order(StringComparer.Ordinal)))
            throw new InvalidDataException("Service port inventory differs.");
        return new(type, addresses, families, policy, ports, replacement ? Selector(null, service, null) : null);
    }

    internal static AdoptionRoute[] ReadIngress(V1Ingress? ingress, EffectiveWorkload workload, string serviceName, AdoptionService service, EffectiveIngress? named = null, NamedServiceProof[]? namedServices = null)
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
                var backendName = backend?["name"]?.GetValue<string>();
                var expectedService = service;
                if (named is not null)
                {
                    var match = workload.Services.SingleOrDefault(item => item.Name == backendName);
                    if (match is null) throw new InvalidDataException("Shared or foreign Ingress backend.");
                    expectedService = namedServices!.Single(item => item.Role == "service:" + match.Key).Service;
                }
                if (named is null && backendName != serviceName || p?["backend"]?["resource"] is not null)
                    throw new InvalidDataException("Shared or foreign Ingress backend.");
                var port = backend?["port"];
                var selected = port?["name"]?.GetValue<string>();
                if (selected is null && port?["number"] is { } number)
                {
                    var portNumber = number.GetValue<int>();
                    selected = expectedService.Ports.SingleOrDefault(x => x.Port == portNumber && x.Protocol == "TCP")?.Name;
                }
                return new AdoptionRoute(host, p!["path"]!.GetValue<string>(), p["pathType"]!.GetValue<string>(),
                    selected ?? throw new InvalidDataException("Ingress service port unavailable."), named is null ? null : backendName);
            });
        }).OrderBy(x => x.Host, StringComparer.Ordinal).ThenBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.PathType, StringComparer.Ordinal).ToArray();
        if (!actual.SequenceEqual(named is null ? Routes(workload) : Routes(workload, named))) throw new InvalidDataException("Ingress routes differ.");
        var tls = spec["tls"]?.AsArray() ?? [];
        var hosts = actual.Select(x => x.Host).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal);
        if (policy.TlsSecret is null ? tls.Count != 0 : tls.Count != 1 || tls[0]?["secretName"]?.GetValue<string>() != policy.TlsSecret ||
            !(tls[0]?["hosts"]?.AsArray().Select(x => x!.GetValue<string>()).ToArray() ?? []).Order(StringComparer.Ordinal).SequenceEqual(hosts))
            throw new InvalidDataException("Ingress TLS references differ.");
        return actual;
    }
    internal static AdoptionRoute[] ReadNamedIngress(V1Ingress ingress, EffectiveWorkload workload, EffectiveIngress named, NamedServiceProof[] services) =>
        ReadIngress(ingress, workload, "", services.First().Service, named, services);

    internal static AdoptionRoute[] Routes(EffectiveWorkload workload, EffectiveIngress ingress) =>
        ingress.Routes.Select(x => new AdoptionRoute(x.HostLabel + "." + workload.Settings.Ingress!.Domain, x.Path, x.PathType, x.Port,
            workload.Services.Single(item => item.Key == x.ServiceRef).Name))
            .OrderBy(x => x.Host, StringComparer.Ordinal).ThenBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.PathType, StringComparer.Ordinal).ToArray();

    private static AdoptionRoute[] Routes(EffectiveWorkload workload) =>
        workload.Declaration.Routes.Select(x => new AdoptionRoute(x.HostLabel + "." + workload.Settings.Ingress!.Domain, x.Path, x.PathType, x.Port))
            .OrderBy(x => x.Host, StringComparer.Ordinal).ThenBy(x => x.Path, StringComparer.Ordinal).ThenBy(x => x.PathType, StringComparer.Ordinal).ToArray();
}
