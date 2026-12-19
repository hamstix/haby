using Haby.Manifest;
using Haby.Domain;
using Haby.Tests;
using Xunit;

namespace Haby.Application.Tests;

public sealed class ResourceAcquisitionTests
{
    private static readonly ManifestLocalId First = ManifestLocalId.Create("first");
    private static readonly ManifestLocalId Second = ManifestLocalId.Create("second");
    private static readonly DurablePlanningInputs Inputs = DurableInputSamples.Create(EnvironmentRecordId.New(), EnvironmentId.Create("pilot"),
        ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1)), ProviderAlias.Create("sample.primary"), ProviderInstanceId.New(),
        ProviderConfigurationRevisionNumber.Create(3), "sample.impl/v1", "first", "second");
    private static readonly DurableActionPayload Input = new("test.reference/v1", "{\"Identity\":\"service-1\"}");
    private static readonly Guid AdoptionGroup = Guid.NewGuid();
    private static ResourceAcquisitionIntent Intent() => new([new(First, ResourceAcquisitionMode.Reference, Input),
        new(Second, ResourceAcquisitionMode.Adopt, Input) { GroupId = AdoptionGroup }]);
    private static DurableOperationNode Node(ManifestLocalId resource, ResourceAcquisitionMode mode, string id)
    {
        var p = Inputs.Providers.Resource(resource);
        return new(OperationId.Create(id), resource,
            new(new(ResourceTypeId.Create("sample.resource/v1"), new ProviderAdapterKey("sample/v1", "sample.configuration/v1", "sample.impl/v1")) { Mode = mode }, OperationContractId.Create("sample.observe/v1")),
            new(p.Environment, p.Instance, p.Configuration, p.Implementation.Value), Input, [])
        { RequiresExternalOutput = true, RequiredOutput = new("sample.capability/v1", "access") };
    }
    [Fact]
    public void Acquisition_set_rejects_missing_foreign_duplicate_unknown_and_credential_escalation()
    {
        Assert.Throws<InvalidDataException>(() => new ResourceAcquisitionIntent([]).Validate(Inputs.Providers.Declaration.Spec));
        Assert.Throws<InvalidDataException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Reference, Input)]).Validate(Inputs.Providers.Declaration.Spec));
        Assert.Throws<InvalidDataException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Reference, Input), new(ManifestLocalId.Create("foreign"), ResourceAcquisitionMode.Provision)]).Validate(Inputs.Providers.Declaration.Spec));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Provision), new(First, ResourceAcquisitionMode.Provision)]));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, (ResourceAcquisitionMode)99, Input)]));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Reference, Input, new(Guid.NewGuid(), new(SecretId.New(), SecretVersionId.New())))]));
    }
    [Fact]
    public void Closed_acquisition_codec_preserves_exact_input_mode_and_rejects_unknown_or_ambiguous_documents()
    {
        var intent = Intent();
        var json = ResourceAcquisitionIntentCodec.Encode(intent);
        Assert.Equal(intent, ResourceAcquisitionIntentCodec.Decode(json));
        var shared = new ResourceAcquisitionIntent(intent.Resources.Select(x => x.Mode == ResourceAcquisitionMode.Reference
            ? x with { SharingRequest = new("test.sharing/v1", "{\"Group\":\"readers\"}") } : x));
        Assert.Equal(shared, ResourceAcquisitionIntentCodec.Decode(ResourceAcquisitionIntentCodec.Encode(shared)));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Provision) { SharingRequest = Input }]));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Adopt, Input) { SharingRequest = Input, GroupId = AdoptionGroup }]));
        foreach (var malformed in new[] { json.Replace("\"Mode\":2", "\"Mode\":99", StringComparison.Ordinal), json.Replace("\"Version\":3", "\"Version\":3,\"Version\":3", StringComparison.Ordinal), json.Replace("\"Version\":3", "\"Unknown\":true,\"Version\":3", StringComparison.Ordinal) })
            Assert.Throws<InvalidDataException>(() => ResourceAcquisitionIntentCodec.Decode(malformed));
    }
    [Fact]
    public void Frozen_groups_partition_observations_by_mode_and_reject_missing_duplicate_foreign_or_provision_members()
    {
        var a = Node(First, ResourceAcquisitionMode.Reference, "reference");
        var b = Node(Second, ResourceAcquisitionMode.Adopt, "adopt");
        var graph = new DurableOperationGraph([a, b]) { Acquisitions = Intent() };
        var inputs = Inputs with { Acquisitions = Intent() };
        graph.ValidateReferences(inputs);
        var decoded = DurableOperationGraphCodec.Decode(DurableOperationGraphCodec.Encode(graph));
        decoded.ValidateReferences(inputs);
        Assert.Equal(graph, decoded);
        Assert.Equal(2, decoded.ObservationGroups.Count);
        foreach (var groups in new IReadOnlyList<ResourceObservationGroup>[] {
            [], [new("one", ResourceAcquisitionMode.Reference, [a.Id]), new("two", ResourceAcquisitionMode.Reference, [a.Id])],
            [new("one", ResourceAcquisitionMode.Reference, [a.Id, b.Id])],
            [new("one", ResourceAcquisitionMode.Reference, [a.Id, OperationId.Create("foreign")])],
            [new("one", ResourceAcquisitionMode.Provision, [a.Id, b.Id])] })
            Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Encode(new([a, b]) { Acquisitions = Intent(), ObservationGroups = groups }));
        Assert.Throws<InvalidDataException>(() => decoded.ValidateReferences(inputs with { Acquisitions = ResourceAcquisitionIntent.Provision([First, Second]) }));
    }
    [Fact]
    public void Intragroup_dependencies_refuse_but_frozen_crossgroup_prerequisites_remain_explicit()
    {
        var a = Node(First, ResourceAcquisitionMode.Reference, "first-observation");
        var b = a with { Id = OperationId.Create("second-observation"), Dependencies = [a.Id] };
        var group = new ResourceObservationGroup("together", ResourceAcquisitionMode.Reference, [a.Id, b.Id]);
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Encode(new([a, b]) { ObservationGroups = [group] }));
        var separate = new DurableOperationGraph([a, b with { ResourceId = Second }]);
        var decoded = DurableOperationGraphCodec.Decode(DurableOperationGraphCodec.Encode(separate));
        Assert.Equal(a.Id, Assert.Single(decoded.Nodes.Single(x => x.Id == b.Id).Dependencies));
    }
    [Fact]
    public void Distinct_protected_import_requests_cannot_be_merged_or_split_into_other_acceptance_groups()
    {
        var firstRequest = Guid.NewGuid(); var secondRequest = Guid.NewGuid();
        var a = Node(First, ResourceAcquisitionMode.Reference, "first-import");
        var b = Node(Second, ResourceAcquisitionMode.Reference, "second-import");
        var intent = new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Reference, Input) { GroupId = firstRequest },
            new(Second, ResourceAcquisitionMode.Reference, Input) { GroupId = secondRequest }]);
        var graph = new DurableOperationGraph([a, b]) { Acquisitions = intent };
        Assert.Equal(2, graph.ObservationGroups.Count);
        Assert.Equal(graph, DurableOperationGraphCodec.Decode(DurableOperationGraphCodec.Encode(graph)));
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Encode(new([a, b])
        {
            Acquisitions = intent,
            ObservationGroups = [new("mixed", ResourceAcquisitionMode.Reference, [a.Id, b.Id])]
        }));
        var coupled = new ResourceAcquisitionIntent(intent.Resources.Select(x => x with { GroupId = firstRequest }));
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Encode(new([a, b])
        {
            Acquisitions = coupled,
            ObservationGroups = [new("first", ResourceAcquisitionMode.Reference, [a.Id]), new("second", ResourceAcquisitionMode.Reference, [b.Id])]
        }));
    }

    [Fact]
    public void Prepared_group_survives_codec_and_cannot_authorize_another_mode_or_legacy_grant()
    {
        var request = Guid.NewGuid();
        var intent = new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Reference, Input) { GroupId = request }]);
        var encoded = ResourceAcquisitionIntentCodec.Encode(intent);
        Assert.Contains($"\"GroupId\":\"{request:D}\"", encoded, StringComparison.Ordinal);
        Assert.Equal(intent, ResourceAcquisitionIntentCodec.Decode(encoded));
        Assert.Throws<InvalidDataException>(() => ResourceAcquisitionIntentCodec.Decode(encoded.Replace("\"GroupId\"", "\"ImportRequestId\"", StringComparison.Ordinal)));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Provision) { GroupId = request }]));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Reference, Input) { GroupId = Guid.Empty }]));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Reference, Input) { GroupId = request },
            new(Second, ResourceAcquisitionMode.Adopt, Input) { GroupId = request }]));
        Assert.Throws<InvalidDataException>(() => ResourceAcquisitionIntentCodec.Decode(encoded.Replace("\"Version\":3", "\"Version\":2", StringComparison.Ordinal)));
    }

    [Fact]
    public void Operation_projection_pins_direct_members_without_leaking_foreign_import_credentials()
    {
        var ownerType = ResourceTypeId.Create("sample.owner/v1");
        var dependencyType = ResourceTypeId.Create("sample.dependency/v1");
        ResourceTypeDefinition[] contracts = [
            new(ownerType, """{"type":"object","properties":{"source":{"type":"string"}}}""",
                Dependency: new("source", dependencyType)),
            new(dependencyType, "{}")];
        var manifest = Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"scope"},
             "spec":{"resources":{"first":{"type":"sample.owner/v1","providerRef":"own","properties":{"source":"second"}},
             "second":{"type":"sample.dependency/v1","providerRef":"foreign","properties":{}}}}}}
            """u8.ToArray(), new(contracts, [], [], []))).Candidate.Declaration;
        var owner = Inputs.Providers.Resource(First) with { Alias = ProviderAlias.Create("own") };
        var foreign = Inputs.Providers.Resource(Second) with { Alias = ProviderAlias.Create("foreign"), Instance = ProviderInstanceId.New() };
        var ownedGroup = Guid.NewGuid();
        var credential = new ProtectedCredentialReference(Guid.NewGuid(), new(SecretId.New(), SecretVersionId.New()));
        var imported = new ResourceAcquisitionRequest(Second, ResourceAcquisitionMode.Reference, Input, credential)
        { GroupId = ownedGroup };
        var inputs = Inputs with
        {
            Providers = new(manifest, Inputs.Environment, [owner, foreign]),
            Acquisitions = new([new(First, ResourceAcquisitionMode.Provision), imported])
        };
        var projection = new ResourceOperationProjection(contracts);
        var scoped = projection.Select(inputs, First);
        Assert.Equal(manifest.ApplicationId, scoped.ApplicationId);
        Assert.Equal(inputs.Revision, scoped.Revision);
        var dependency = scoped.ForMember(Second);
        Assert.Equal(manifest.ApplicationId, dependency.ApplicationId);
        Assert.Equal(scoped.Revision, dependency.Revision);
        Assert.Null(dependency.Owned.Acquisition.Credential);
        Assert.Equal(2, scoped.Members.Count);
        Assert.Equal(owner, scoped.Owned.Provider);
        Assert.Equal(foreign, scoped.Members[Second].Provider);
        Assert.Null(scoped.Members[Second].Acquisition.Credential);
        Assert.Equal(credential, projection.Select(inputs, Second).Owned.Acquisition.Credential);

        var crossProviderGroup = inputs with
        {
            Acquisitions = new([
            new(First, ResourceAcquisitionMode.Reference, Input) { GroupId = ownedGroup }, imported])
        };
        Assert.Throws<InvalidDataException>(() => projection.Select(crossProviderGroup, First));
    }
}
