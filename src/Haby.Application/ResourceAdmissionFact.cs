using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Domain;
using Haby.Manifest;

namespace Haby.Application;

// One accepted association's own non-secret inputs and nodes, plus exact
// selectors for its already-admitted direct operation scope.
internal sealed record ResourceAdmissionFact(int Version, Guid Management, Guid Deployment, long Generation,
    Guid Plan, string Fingerprint, Guid Environment, Guid Application, long Revision, string LogicalApplication,
    ResourceAdmissionMember Member, NodeDocument[] Nodes, ResourceAdmissionEdge[] Scope,
    OutputRefDocument[] ConsumerOutputs, ObservationGroupDocument? ObservationGroup,
    bool IsInitial, string[] StandaloneOperations);

internal sealed record ResourceAdmissionMember(string Type, string ProviderRef, string Properties, int DeletionPolicy,
    ProviderEntryDocument Provider, AcquisitionMember Acquisition);

internal sealed record ResourceAdmissionEdge(string Resource, Guid Management, long SourceGeneration,
    string[] Nodes, ResourceAdmissionMember? ReusedMember);

internal sealed record DecodedResourceAdmissionFact(ResourceAdmissionFact Fact, ResourceOperationMember Owner,
    DurableOperationNode[] OwnNodes, IReadOnlyDictionary<Guid, ResourceOperationMember> ReusedMembers);

internal static class ResourceAdmissionFactCodec
{
    internal const int Version = 1;
    internal const int MaximumBytes = 2_097_152;

    internal static string Capture(Guid management, Guid deployment, long generation, Guid plan, string fingerprint,
        DurablePlanningInputs inputs, DurableOperationGraph graph, ResourceOperationProjection projection,
        ManifestLocalId resource, IReadOnlyDictionary<ManifestLocalId, Guid> created)
    {
        var scope = projection.Select(inputs, resource);
        var ownNodes = graph.Nodes.Where(node => node.ResourceId == resource).ToArray();
        var ownOperations = ownNodes.Select(node => node.Id).ToHashSet();
        var edges = scope.Members.Where(member => member.Key != resource).OrderBy(member => member.Key.Value, StringComparer.Ordinal)
            .Select(member =>
            {
                if (created.TryGetValue(member.Key, out var association))
                    return new ResourceAdmissionEdge(member.Key.Value, association, generation,
                        graph.Nodes.Where(node => node.ResourceId == member.Key).Select(node => node.Id.Value).ToArray(), null);
                var reused = graph.ReusedResources.Single(item => item.Resource == member.Key);
                return new ResourceAdmissionEdge(member.Key.Value, reused.ManagementId, reused.SourceGeneration, [], EncodeMember(member.Value));
            }).ToArray();
        var group = graph.ObservationGroups.SingleOrDefault(item => item.Operations.Any(ownOperations.Contains));
        var fact = new ResourceAdmissionFact(Version, management, deployment, generation, plan, fingerprint,
            Guid.Parse(inputs.Environment.ToString()), Guid.Parse(inputs.Revision.ApplicationRecordId.ToString()),
            inputs.Revision.RevisionNumber.Value, scope.ApplicationId.Value, EncodeMember(scope.Owned),
            ownNodes.Select(DurableOperationGraphCodec.EncodeNode).ToArray(), edges,
            graph.Nodes.SelectMany(node => node.OutputReferences).Where(reference => ownOperations.Contains(reference.ProducerOperationId))
                .Distinct().OrderBy(reference => reference.ProducerOperationId.Value, StringComparer.Ordinal)
                .ThenBy(reference => reference.OutputContract, StringComparer.Ordinal).ThenBy(reference => reference.OutputKey, StringComparer.Ordinal)
                .Select(reference => new OutputRefDocument(reference.ProducerOperationId.Value, reference.OutputContract, reference.OutputKey)).ToArray(),
            group is null ? null : new(group.Id, (int)group.Mode, group.Operations.Select(operation => operation.Value).ToArray()),
            graph.Baseline is null, ownNodes.Where(node => ProvisionRecovery.IsStandalone(graph, node)).Select(node => node.Id.Value).ToArray());
        var json = Encode(fact);
        _ = Decode(json);
        return json;
    }

    private static string Encode(ResourceAdmissionFact fact) =>
        JsonSerializer.Serialize(fact, ResourceAdmissionJsonContext.Default.ResourceAdmissionFact);

    internal static DecodedResourceAdmissionFact Decode(string json)
    {
        try
        {
            if (string.IsNullOrEmpty(json) || json.Length > MaximumBytes || Encoding.UTF8.GetByteCount(json) > MaximumBytes)
                throw new InvalidDataException();
            var fact = JsonSerializer.Deserialize(json, ResourceAdmissionJsonContext.Default.ResourceAdmissionFact)
                ?? throw new InvalidDataException();
            var decoded = Validate(fact);
            if (Encode(fact) != json) throw new InvalidDataException();
            return decoded;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or FormatException or InvalidOperationException or NullReferenceException)
        { throw new InvalidDataException("Invalid Resource admission fact."); }
    }

    private static ResourceAdmissionMember EncodeMember(ResourceOperationMember member) =>
        new(member.Declaration.Type.Value, member.Declaration.ProviderRef.Value,
            ConfigurationJson.SerializeCanonical(member.Declaration.Properties).Json ?? throw new InvalidDataException(),
            (int)member.Declaration.DeletionPolicy, ExactProviderResolutionSetCodec.EncodeEntry(member.Provider),
            ResourceAcquisitionIntentCodec.EncodeMember(member.Acquisition));

    private static ResourceOperationMember DecodeMember(ResourceAdmissionMember member)
    {
        using var document = JsonDocument.Parse(member.Properties);
        var properties = ConfigurationValueMapper.FromValidatedJson(document.RootElement) as ConfigurationObject
            ?? throw new InvalidDataException();
        ConfigurationDocumentCodec.ValidateTree(properties);
        var provider = ExactProviderResolutionSetCodec.DecodeEntry(member.Provider);
        var acquisition = ResourceAcquisitionIntentCodec.DecodeMember(member.Acquisition);
        var declaration = new NormalizedResource(ResourceTypeId.Create(member.Type), ProviderAlias.Create(member.ProviderRef),
            properties, (ResourceDeletionPolicy)member.DeletionPolicy);
        _ = new ResourceAcquisitionIntent([acquisition]);
        if (provider.Input != new ProviderInput.Resource(acquisition.Resource) || provider.Alias != declaration.ProviderRef ||
            provider.Placement is not null || !Enum.IsDefined(declaration.DeletionPolicy) ||
            acquisition.Mode == ResourceAcquisitionMode.Adopt && acquisition.GroupId is null ||
            EncodeMember(new(declaration, provider, acquisition)) != member)
            throw new InvalidDataException("Invalid Resource admission member.");
        return new(declaration, provider, acquisition);
    }

    private static DecodedResourceAdmissionFact Validate(ResourceAdmissionFact fact)
    {
        if (fact.Version != Version || fact.Management == Guid.Empty || fact.Deployment == Guid.Empty ||
            fact.Plan == Guid.Empty || fact.Environment == Guid.Empty || fact.Application == Guid.Empty ||
            fact.Generation <= 0 || fact.Revision <= 0 || fact.Fingerprint is not { Length: 67 } ||
            !fact.Fingerprint.StartsWith("v6:", StringComparison.Ordinal) ||
            fact.Fingerprint.AsSpan(3).ContainsAnyExcept("0123456789ABCDEF".AsSpan()) ||
            fact.Nodes is not { Length: > 0 and <= 256 } || fact.Scope.Length > 255 || fact.ConsumerOutputs.Length > 65536)
            throw new InvalidDataException("Invalid Resource admission fact identity.");
        _ = Haby.Domain.ApplicationId.Create(fact.LogicalApplication);
        var member = DecodeMember(fact.Member);
        var nodes = fact.Nodes.Select(DurableOperationGraphCodec.DecodeNode).ToArray();
        var own = nodes.Select(node => node.Id.Value).ToHashSet(StringComparer.Ordinal);
        if (own.Count != nodes.Length || member.Provider.Environment.ToString() != fact.Environment.ToString() ||
            nodes.Any(node => node.ResourceId != member.Acquisition.Resource || node.Action.Admission.ResourceContract != member.Declaration.Type ||
                node.Action.Admission.Mode != member.Acquisition.Mode || node.References.Environment != member.Provider.Environment ||
                node.References.ProviderInstance != member.Provider.Instance || node.References.ConfigurationRevision != member.Provider.Configuration ||
                node.Action.Admission.ImplementationId != member.Provider.Implementation ||
                node.References.ImplementationId != member.Provider.Implementation.Value ||
                node.RequiresExternalOutput != (node.RequiredOutput is not null)))
            throw new InvalidDataException("Resource admission nodes differ from the owning member.");
        if (fact.Scope.Select(edge => edge.Resource).Distinct(StringComparer.Ordinal).Count() != fact.Scope.Length ||
            fact.Scope.Select(edge => edge.Management).Distinct().Count() != fact.Scope.Length ||
            fact.Scope.Any(edge => edge.Management == Guid.Empty || edge.Management == fact.Management ||
                edge.Resource == member.Acquisition.Resource.Value || edge.SourceGeneration <= 0 || edge.SourceGeneration > fact.Generation ||
                (edge.ReusedMember is null ? edge.SourceGeneration != fact.Generation || edge.Nodes.Length == 0 :
                    edge.SourceGeneration >= fact.Generation || edge.Nodes.Length != 0)))
            throw new InvalidDataException("Invalid Resource admission scope.");
        var reused = new Dictionary<Guid, ResourceOperationMember>();
        foreach (var edge in fact.Scope)
        {
            _ = ManifestLocalId.Create(edge.Resource);
            if (edge.ReusedMember is not { } saved) continue;
            var decoded = DecodeMember(saved);
            if (decoded.Acquisition.Resource.Value != edge.Resource)
                throw new InvalidDataException("Invalid Resource admission scope.");
            reused.Add(edge.Management, decoded);
        }
        var selected = fact.Scope.SelectMany(edge => edge.Nodes).Concat(own).ToArray();
        foreach (var id in selected) _ = OperationId.Create(id);
        if (selected.Length > 256 || selected.Distinct(StringComparer.Ordinal).Count() != selected.Length ||
            fact.StandaloneOperations.Distinct(StringComparer.Ordinal).Count() != fact.StandaloneOperations.Length ||
            fact.StandaloneOperations.Any(id => !own.Contains(id)) ||
            fact.ConsumerOutputs.Distinct().Count() != fact.ConsumerOutputs.Length ||
            fact.ConsumerOutputs.Any(reference => !own.Contains(reference.Producer) ||
                string.IsNullOrWhiteSpace(reference.Contract) || string.IsNullOrWhiteSpace(reference.Key)))
            throw new InvalidDataException("Invalid Resource admission operation selectors.");
        if (member.Acquisition.Mode == ResourceAcquisitionMode.Provision ? fact.ObservationGroup is not null :
            fact.ObservationGroup is not { } group || group.Mode != (int)member.Acquisition.Mode ||
            group.Id is not { Length: > 0 and <= 128 } || group.Operations.Distinct(StringComparer.Ordinal).Count() != group.Operations.Length ||
            !own.IsSubsetOf(group.Operations) || group.Operations.Any(operation => !selected.Contains(operation, StringComparer.Ordinal)))
            throw new InvalidDataException("Invalid Resource admission observation group.");
        return new(fact, member, nodes, reused);
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ResourceAdmissionFact))]
internal partial class ResourceAdmissionJsonContext : JsonSerializerContext;
