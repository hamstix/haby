using System.Collections.Immutable;
using Haby.Domain;
using Haby.Manifest;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Application;

/// <summary>A declared member of the operation scope, with its exact Provider and acquisition.</summary>
public sealed record ResourceOperationMember(
    NormalizedResource Declaration, ExactProviderResolution Provider, ResourceAcquisitionRequest Acquisition);

/// <summary>One Resource operation's inputs. The owning Application's manifest and Plan stay with Haby.</summary>
public sealed record ResourceOperationInputs
{
    internal ResourceOperationInputs(ApplicationId applicationId, ManifestRevisionRef revision, ManifestLocalId resource,
        ImmutableDictionary<ManifestLocalId, ResourceOperationMember> members)
    {
        ApplicationId = applicationId;
        Revision = revision;
        Resource = resource;
        Members = members;
    }

    /// <summary>The logical Application ID from the frozen declaration.</summary>
    public ApplicationId ApplicationId { get; }
    public ManifestRevisionRef Revision { get; }
    public EnvironmentRecordId Environment => Owned.Provider.Environment;
    public ManifestLocalId Resource { get; }
    public ImmutableDictionary<ManifestLocalId, ResourceOperationMember> Members { get; }
    public ResourceOperationMember Owned => Members[Resource];

    public ResourceOperationInputs ForMember(ManifestLocalId resource) =>
        Members.ContainsKey(resource) ? new(ApplicationId, Revision, resource, Members) : throw new InvalidDataException("Resource is outside this operation scope.");
}

/// <summary>Haby's in-memory view of declared Resource dependencies and exact acquisition groups.</summary>
public sealed class ResourceOperationProjection
{
    internal static ResourceOperationProjection Empty { get; } = new([]);
    private readonly Dictionary<ResourceTypeId, ResourceDependencyDefinition> dependencies;

    public ResourceOperationProjection(IEnumerable<ResourceTypeDefinition> definitions)
    {
        dependencies = new();
        foreach (var group in definitions.GroupBy(definition => definition.Id))
        {
            var rules = group.Select(definition => definition.Dependency).Distinct().ToArray();
            if (rules.Length != 1) throw new InvalidOperationException("Resource dependency metadata is ambiguous.");
            if (rules[0] is { } rule) dependencies.Add(group.Key, rule);
        }
    }

    internal ResourceOperationInputs Select(DurablePlanningInputs inputs, ManifestLocalId resource)
    {
        var resources = inputs.Providers.Declaration.Spec.Resources;
        var provider = inputs.Providers.Resource(resource);
        var acquisition = inputs.Acquisitions.Resource(resource);
        var owned = acquisition.GroupId is { } group
            ? inputs.Acquisitions.Resources.Where(member => member.GroupId == group)
                .Select(member => member.Resource).ToHashSet()
            : new HashSet<ManifestLocalId> { resource };
        if (owned.Any(id => !SameProvider(provider, inputs.Providers.Resource(id))))
            throw new InvalidDataException("A Resource acquisition group requires one exact Provider.");

        var selected = new HashSet<ManifestLocalId>(owned);
        foreach (var member in owned)
            if (Dependency(resources[member], resources) is { } dependency) selected.Add(dependency);
        if (acquisition.Mode == ResourceAcquisitionMode.Provision)
        {
            foreach (var entry in resources)
                if (dependencies.TryGetValue(entry.Value.Type, out var rule) &&
                    rule.TargetType == resources[resource].Type &&
                    entry.Value.Properties.Members.GetValueOrDefault(rule.PropertyName) is ConfigurationString target &&
                    target.Value == resource.Value && SameProvider(provider, inputs.Providers.Resource(entry.Key)))
                    selected.Add(entry.Key);
        }

        return new(inputs.Providers.Declaration.ApplicationId, inputs.Revision, resource, selected.ToImmutableDictionary(id => id, Member));

        ResourceOperationMember Member(ManifestLocalId id)
        {
            var pin = inputs.Providers.Resource(id);
            var request = inputs.Acquisitions.Resource(id);
            return ScopeMember(provider, new(resources[id], pin, request));
        }
    }

    private ManifestLocalId? Dependency(NormalizedResource declaration,
        IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources)
    {
        if (!dependencies.TryGetValue(declaration.Type, out var rule) ||
            !declaration.Properties.Members.TryGetValue(rule.PropertyName, out var value)) return null;
        if (value is ConfigurationString name)
        {
            var target = ManifestLocalId.Create(name.Value);
            if (resources.TryGetValue(target, out var dependency) && dependency.Type == rule.TargetType) return target;
        }
        throw new InvalidDataException("A direct Resource dependency is unavailable.");
    }

    // Foreign dependencies do not confer access to their acquisition credential.
    internal static ResourceOperationMember ScopeMember(ExactProviderResolution owner, ResourceOperationMember member) =>
        SameProvider(owner, member.Provider) ? member : member with { Acquisition = member.Acquisition with { Credential = null } };

    private static bool SameProvider(ExactProviderResolution left, ExactProviderResolution right) =>
        left.Environment == right.Environment && left.Alias == right.Alias &&
        left.Instance == right.Instance && left.Configuration == right.Configuration &&
        left.Implementation == right.Implementation && left.Naming == right.Naming;
}
