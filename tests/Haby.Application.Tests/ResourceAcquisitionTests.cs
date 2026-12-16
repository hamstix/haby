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
    private static ResourceAcquisitionIntent Intent() => new([new(First, ResourceAcquisitionMode.Reference, Input), new(Second, ResourceAcquisitionMode.ImportUseAndRetain, Input)]);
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
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.ImportUseAndRetain, Input) { SharingRequest = Input }]));
        foreach (var malformed in new[] { json.Replace("\"Mode\":2", "\"Mode\":99", StringComparison.Ordinal), json.Replace("\"Version\":2", "\"Version\":2,\"Version\":2", StringComparison.Ordinal), json.Replace("\"Version\":2", "\"Unknown\":true,\"Version\":2", StringComparison.Ordinal) })
            Assert.Throws<InvalidDataException>(() => ResourceAcquisitionIntentCodec.Decode(malformed));
    }
    [Fact]
    public void Frozen_groups_partition_observations_by_mode_and_reject_missing_duplicate_foreign_or_provision_members()
    {
        var a = Node(First, ResourceAcquisitionMode.Reference, "reference");
        var b = Node(Second, ResourceAcquisitionMode.ImportUseAndRetain, "import");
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
        var a = Node(First, ResourceAcquisitionMode.ImportUseAndRetain, "first-import");
        var b = Node(Second, ResourceAcquisitionMode.ImportUseAndRetain, "second-import");
        var intent = new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.ImportUseAndRetain, Input) { ImportGroupId = firstRequest },
            new(Second, ResourceAcquisitionMode.ImportUseAndRetain, Input) { ImportGroupId = secondRequest }]);
        var graph = new DurableOperationGraph([a, b]) { Acquisitions = intent };
        Assert.Equal(2, graph.ObservationGroups.Count);
        Assert.Equal(graph, DurableOperationGraphCodec.Decode(DurableOperationGraphCodec.Encode(graph)));
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Encode(new([a, b])
        {
            Acquisitions = intent,
            ObservationGroups = [new("mixed", ResourceAcquisitionMode.ImportUseAndRetain, [a.Id, b.Id])]
        }));
        var coupled = new ResourceAcquisitionIntent(intent.Resources.Select(x => x with { ImportGroupId = firstRequest }));
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Encode(new([a, b])
        {
            Acquisitions = coupled,
            ObservationGroups = [new("first", ResourceAcquisitionMode.ImportUseAndRetain, [a.Id]), new("second", ResourceAcquisitionMode.ImportUseAndRetain, [b.Id])]
        }));
    }

    [Fact]
    public void Opaque_import_request_survives_codec_and_cannot_authorize_other_acquisition_modes()
    {
        var request = Guid.NewGuid();
        var intent = new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.ImportUseAndRetain) { ImportGroupId = request }]);
        var encoded = ResourceAcquisitionIntentCodec.Encode(intent);
        Assert.Contains($"\"ImportRequestId\":\"{request:D}\"", encoded, StringComparison.Ordinal);
        Assert.DoesNotContain("ImportGroupId", encoded, StringComparison.Ordinal);
        Assert.Equal(intent, ResourceAcquisitionIntentCodec.Decode(encoded));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Reference, Input) { ImportGroupId = request }]));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.ImportUseAndRetain) { ImportGroupId = Guid.Empty }]));
        var capability = OperationContractId.Create("sample.fixture-management/v1");
        var managed = new ResourceAcquisitionIntent(intent.Resources.Select(x => x with { ManagementCapability = capability }));
        Assert.NotEqual(intent, managed);
        Assert.Equal(managed, ResourceAcquisitionIntentCodec.Decode(ResourceAcquisitionIntentCodec.Encode(managed)));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.Reference, Input) { ManagementCapability = capability }]));
        Assert.Throws<ArgumentException>(() => new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.ImportUseAndRetain, Input) { ManagementCapability = capability }]));
        Assert.DoesNotContain("ImportRequestId", ResourceAcquisitionIntentCodec.Encode(Intent()), StringComparison.Ordinal);
        Assert.DoesNotContain("ManagementCapability", ResourceAcquisitionIntentCodec.Encode(intent), StringComparison.Ordinal);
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
        var imported = new ResourceAcquisitionRequest(Second, ResourceAcquisitionMode.ImportUseAndRetain, Input, credential)
        { ImportGroupId = ownedGroup };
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
            new(First, ResourceAcquisitionMode.ImportUseAndRetain, Input) { ImportGroupId = ownedGroup }, imported])
        };
        Assert.Throws<InvalidDataException>(() => projection.Select(crossProviderGroup, First));
    }

    [Fact]
    public void Management_requires_exact_capability_registration_and_never_admits_delete()
    {
        var fixture = new FixtureManagement();
        var provider = new ProviderAdapterKey("sample/v1", "sample.configuration/v1", "sample.impl/v1");
        var configuration = new PreparedProviderConfiguration(provider.ProviderKind, new(1, "test"), provider.ImplementationId,
            provider.ConfigurationContract, 1, "{}", []);
        var candidate = ManifestCandidatePipeline.Prepare("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"sample"},
            "spec":{"resources":{"first":{"type":"sample.resource/v1","providerRef":"sample.primary","properties":{},"lifecycle":{"deletionPolicy":"delete"}}}}}}
            """u8.ToArray(), new([new(ResourceTypeId.Create("sample.resource/v1"), "{}")], [], [], []));
        var deletion = Assert.IsType<ManifestCandidateResult.Valid>(candidate).Candidate.Declaration.Spec.Resources[First];
        Assert.Equal(ResourceDeletionPolicy.Delete, deletion.DeletionPolicy);
        var intent = new ResourceAcquisitionIntent([new(First, ResourceAcquisitionMode.ImportUseAndRetain)
        { ImportGroupId = Guid.NewGuid(), ManagementCapability = fixture.Capability }]);
        var inputs = Inputs with { Acquisitions = intent };
        var retained = inputs.Providers.Declaration.Spec.Resources[First];
        var admission = new DurableActionAdmission(new DurableActionRegistry([fixture], [], managementCapabilities: [fixture]));
        Assert.True(admission.SupportsManagement(First, retained, provider, inputs, configuration));
        Assert.False(admission.SupportsManagement(First, deletion, provider, inputs, configuration));
        Assert.False(admission.SupportsManagement(First, retained, provider with { ImplementationId = "other.impl/v1" }, inputs, configuration));
        Assert.False(new DurableActionAdmission(new DurableActionRegistry([fixture], [])).SupportsManagement(First, retained, provider, inputs, configuration));
        Assert.Throws<InvalidOperationException>(() => new DurableActionRegistry([fixture], [], managementCapabilities: [fixture, fixture]));
    }

    private sealed class FixtureManagement : IDurableActionAdmissionHandler, IResourceManagementCapability
    {
        public DurableActionAdmissionKey ImportAdapter { get; } = new(ResourceTypeId.Create("sample.resource/v1"),
            new ProviderAdapterKey("sample/v1", "sample.configuration/v1", "sample.impl/v1"))
        { Mode = ResourceAcquisitionMode.ImportUseAndRetain };
        public OperationContractId Capability { get; } = OperationContractId.Create("sample.fixture-management/v1");
        public DurableActionExecutionKey Key => new(ImportAdapter, OperationContractId.Create("sample.import/v1"));
        public bool Validate(ResourceOperationInputs inputs) => true;
        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs) => [];
        public bool Supports(ManifestLocalId resource, NormalizedResource declaration, DurableActionInputReferences provider,
            PreparedProviderConfiguration configuration) => true;
    }

}
