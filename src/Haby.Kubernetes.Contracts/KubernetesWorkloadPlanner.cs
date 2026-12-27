using System.Collections.Immutable;
using Haby.Application;
using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;
using static Haby.Kubernetes.Contracts.KubernetesContract;

namespace Haby.Kubernetes.Contracts;

/// <summary>Exact Placement binding; namespace authority is the immutable declaration.</summary>
public sealed record PlacementRevisionInput(EnvironmentRecordId Environment, ProviderAlias Alias,
    ProviderInstanceId Provider, ProviderConfigurationRevisionNumber Configuration,
    ProviderImplementationId Implementation, KubernetesPlacement Declaration);
public sealed record PlacementScope(EnvironmentRecordId Environment, ProviderAlias Alias,
    ApplicationId? Application = null, ManifestLocalId? Component = null, ManifestLocalId? Selector = null);
public sealed record PlacementAssignment(PlacementScope Scope, PlacementReference Revision);

/// <summary>Detaches mutable caller collections at construction; selection has no IO or current-alias lookup.</summary>
public sealed class PlacementInputs
{
    public PlacementInputs(IEnumerable<PlacementRevisionInput> revisions, IEnumerable<PlacementAssignment> assignments)
    {
        Revisions = revisions.ToImmutableArray(); Assignments = assignments.ToImmutableArray();
        Require(Revisions.Select(x => (x.Environment, x.Alias, x.Declaration.Reference)).Distinct().Count() == Revisions.Length, "placement.duplicate-revision");
        Require(Assignments.Select(x => x.Scope).Distinct().Count() == Assignments.Length, "placement.duplicate-assignment");
        Require(Assignments.All(x => (x.Scope.Component is null || x.Scope.Application is not null) &&
            (x.Scope.Selector is null || x.Scope.Application is null && x.Scope.Component is null)), "placement.scope");
    }
    public ImmutableArray<PlacementRevisionInput> Revisions { get; }
    public ImmutableArray<PlacementAssignment> Assignments { get; }
}
public sealed record ObjectName(ProviderInstanceId Provider, string Namespace, string Group, string Kind, string Name);
public sealed record EffectiveService(string Key, string Name, bool Headless, ImmutableDictionary<string, ServicePort> Ports);
public sealed record EffectiveIngress(string Key, string Name, ImmutableArray<IngressRoute> Routes);
public sealed record EffectiveWorkload(ProviderInput.Workload Input, ExactProviderResolution Provider,
    PlacementRevisionInput Placement, KubernetesWorkload Declaration, string ImageReference,
    OperationalSettings Settings, ImmutableArray<ObjectName> Objects,
    ImmutableDictionary<string, ContainerPort> Ports, Probes Probes,
    ImmutableArray<EffectiveService> Services = default, ImmutableArray<EffectiveIngress> Ingresses = default);

/// <summary>Pure immutable effective resolution; this result cannot be passed to durable Commit/Execute.</summary>
public static class KubernetesWorkloadPlanner
{
    public static ImmutableArray<EffectiveWorkload> Resolve(NormalizedApplicationManifest manifest, ApplicationVersion version,
        ExactProviderResolutionSet providers, PlacementInputs placements, string? expectedNamespace = null)
    {
        return ResolveCore(manifest, version, providers, placements, expectedNamespace, null);
    }

    internal static ImmutableArray<EffectiveWorkload> ResolvePreparation(NormalizedApplicationManifest manifest, ApplicationVersion version,
        ExactProviderResolutionSet providers, PlacementInputs placements, ConfigurationPlanningSnapshot configuration)
    {
        Require(configuration.Manifest.Equals(manifest), "configuration.declaration-mismatch");
        return ResolveCore(manifest, version, providers, placements, null, configuration);
    }

    private static ImmutableArray<EffectiveWorkload> ResolveCore(NormalizedApplicationManifest manifest, ApplicationVersion version,
        ExactProviderResolutionSet providers, PlacementInputs placements, string? expectedNamespace, ConfigurationPlanningSnapshot? configuration)
    {
        Require(providers.Declaration.Equals(manifest), "provider.declaration-mismatch");
        var results = ImmutableArray.CreateBuilder<EffectiveWorkload>();
        var names = new HashSet<ObjectName>();
        foreach (var (componentId, component) in manifest.Spec.Components.OrderBy(x => x.Key.Value, StringComparer.Ordinal))
            foreach (var (workloadId, workload) in component.Workloads.OrderBy(x => x.Key.Value, StringComparer.Ordinal))
            {
                var input = new ProviderInput.Workload(componentId, workloadId);
                Require(providers.Entries.TryGetValue(input, out var provider) && provider.Alias == workload.ProviderRef, "provider.missing");
                var exact = provider!;
                var scope = new PlacementScope(providers.Environment, workload.ProviderRef);
                var candidates = workload.PlacementRef is { } selector ? new[] { scope with { Selector = selector } } :
                    new[] { scope with { Application = manifest.ApplicationId, Component = componentId }, scope with { Application = manifest.ApplicationId }, scope };
                var assignment = candidates.Select(s => placements.Assignments.SingleOrDefault(x => x.Scope == s)).FirstOrDefault(x => x is not null);
                Require(assignment is not null, "placement.missing-selection");
                var placement = placements.Revisions.SingleOrDefault(x => x.Environment == providers.Environment && x.Alias == exact.Alias && x.Declaration.Reference == assignment!.Revision);
                Require(placement is not null, "placement.missing-revision");
                Require(placement!.Provider == exact.Instance && placement.Configuration == exact.Configuration && placement.Implementation == exact.Implementation, "placement.provider-mismatch");
                var selected = placement.Declaration;
                Require(expectedNamespace is null || expectedNamespace == selected.Namespace, "placement.namespace-mismatch");
                var declaration = Decode(workload);
                foreach (var document in declaration.Documents) Require(configuration is null ? component.Documents.ContainsKey(document) :
                    configuration.Layouts.Single(x => x.Component == componentId).Documents.Any(x => x.Definition.Id == document), "configuration.document-reference");
                var ports = declaration.HasPorts ? declaration.Ports : selected.Ports ?? ImmutableDictionary<string, ContainerPort>.Empty;
                var probes = declaration.HasProbes ? declaration.Probes : selected.Probes ?? new Probes(null, null, null);
                ValidateReferences(ports, probes, declaration.Routes);
                var settings = Effective(selected.Settings, declaration.Overrides);
                var named = declaration.Services is not null;
                if (!named)
                {
                    Require(settings.Ingress!.Enabled == false || settings.Service == true && declaration.Routes.Length > 0, "ingress.routes-service");
                    Require(settings.Service != true && settings.HeadlessService != true || ports.Count > 0, "service.ports");
                }
                var image = declaration.Image switch
                {
                    WorkloadImage.Complete c => c.Reference,
                    WorkloadImage.Composed c => Compose(c, selected, version),
                    _ => throw new WorkloadContractException("image.kind")
                };
                ImageReference(image);
                var baseName = declaration.NameOverride ?? manifest.ApplicationId.Value + "-" + componentId.Value + "-" + workloadId.Value;
                var objects = ImmutableArray.CreateBuilder<ObjectName>();
                void Add(string group, string kind, string name)
                {
                    Dns(name);
                    if (kind == "Service") Require(name.Length <= 63 && Match(name, "[a-z](?:[a-z0-9-]*[a-z0-9])?"), "name.service");
                    var key = new ObjectName(exact.Instance, selected.Namespace, group, kind, name);
                    Require(names.Add(key), "name.collision"); objects.Add(key);
                }
                var services = ImmutableArray.CreateBuilder<EffectiveService>();
                var ingresses = ImmutableArray.CreateBuilder<EffectiveIngress>();
                if (named)
                {
                    foreach (var (key, service) in declaration.Services!.OrderBy(item => item.Key, StringComparer.Ordinal))
                    {
                        Require(service.Ports.Values.All(port => ports.ContainsKey(port.TargetPort)), "service.target-port");
                        services.Add(new(key, service.NameOverride ?? baseName + "-" + key, service.Type == "Headless", service.Ports));
                    }
                    foreach (var (key, ingress) in declaration.Ingresses!.OrderBy(item => item.Key, StringComparer.Ordinal))
                    {
                        Require(settings.Ingress!.Enabled, "ingress.placement-disabled");
                        ingresses.Add(new(key, ingress.NameOverride ?? baseName + "-" + key, ingress.Routes));
                    }
                }
                else
                {
                    var servicePorts = ports.ToImmutableDictionary(item => item.Key, item => new ServicePort(item.Value.Number, item.Key), StringComparer.Ordinal);
                    if (settings.Service == true) services.Add(new("service", baseName, false, servicePorts));
                    if (settings.HeadlessService == true) services.Add(new("headless", baseName + "-headless", true, servicePorts));
                    if (settings.Ingress!.Enabled) ingresses.Add(new("ingress", baseName, declaration.Routes.Select(route =>
                        new IngressRoute(route.HostLabel, route.Path, "service", route.Port, route.PathType)).ToImmutableArray()));
                }
                Require(services.Count + ingresses.Count + (declaration.Documents.IsEmpty ? 1 : 2) <= 16, "network.inventory-bound");
                foreach (var route in ingresses.SelectMany(item => item.Routes))
                {
                    var service = services.SingleOrDefault(item => item.Key == route.ServiceRef);
                    Require(service is { Headless: false } && service.Ports.TryGetValue(route.Port, out var target) &&
                        ports[target.TargetPort].Protocol == "TCP", "ingress.service-port");
                    Dns(route.HostLabel + "." + settings.Ingress!.Domain);
                }
                Add("apps", "Deployment", baseName);
                foreach (var service in services) Add("", "Service", service.Name);
                foreach (var ingress in ingresses) Add("networking.k8s.io", "Ingress", ingress.Name);
                if (!declaration.Documents.IsEmpty) Add("", "ServiceAccount", baseName + "-runtime");
                // Different provider registrations do not prove that the clusters differ.
                if (declaration.Selection is { } current)
                    foreach (var other in results)
                        if (other.Placement.Declaration.Namespace == selected.Namespace && other.Declaration.Selection is { } peer)
                            Require(!Selects(current, peer) && !Selects(peer, current), "selector.overlap");
                results.Add(new(input, exact, placement, declaration, image, settings, objects.ToImmutable(), ports, probes, services.ToImmutable(), ingresses.ToImmutable()));
            }
        return results.ToImmutable();

        static bool Selects(WorkloadSelection owner, WorkloadSelection peer) =>
            owner.Selector?.All(pair => peer.Labels.TryGetValue(pair.Key, out var value) && value == pair.Value) == true;
    }
    private static string Compose(WorkloadImage.Composed image, KubernetesPlacement placement, ApplicationVersion version)
    {
        Require(placement.Registry is not null, "image.registry-required");
        var tag = image.FromApplicationVersion ? version.Value : image.Tag!; Tag(tag);
        return placement.Registry + "/" + (placement.RepositoryPrefix is null ? "" : placement.RepositoryPrefix + "/") + image.Name + ":" + tag;
    }
    private static OperationalSettings Effective(OperationalSettings defaults, OperationalSettings overrides) => new(
        overrides.Replicas ?? defaults.Replicas ?? 1,
        overrides.Strategy ?? defaults.Strategy ?? new("RollingUpdate", new(25, true), new(25, true)),
        overrides.MinReadySeconds ?? defaults.MinReadySeconds ?? 0,
        overrides.RolloutSeconds ?? defaults.RolloutSeconds ?? 600,
        overrides.Resources ?? defaults.Resources,
        overrides.Service ?? defaults.Service ?? false,
        overrides.HeadlessService ?? defaults.HeadlessService ?? false,
        overrides.Ingress ?? defaults.Ingress ?? new(false, null, null, null));
}
