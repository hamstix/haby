using Haby.Domain;
using Xunit;

namespace Haby.Application.Tests;

public sealed class ResourceImportIntentTests
{
    private static readonly DurablePlanningInputs Inputs = Haby.Tests.DurableInputSamples.Create(
        EnvironmentRecordId.New(), EnvironmentId.Create("pilot"),
        ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1)),
        ProviderAlias.Create("sample.primary"), ProviderInstanceId.New(),
        ProviderConfigurationRevisionNumber.Create(1), "sample.impl/v1", "one-resource");
    private static readonly ProviderAdapterKey Provider = new("sample/v1", "sample.configuration/v1", "sample.impl/v1");
    private static readonly Guid Group = Guid.NewGuid();
    private static ResourceAcquisitionIntent Acquisition(string identity = "existing", ResourceAcquisitionMode mode = ResourceAcquisitionMode.Reference) =>
        new(Intent(identity).Resources.Select(member => new ResourceAcquisitionRequest(member.Resource, mode, member.Input, member.Credential) { GroupId = Group }));
    private static ResourceObservationInputs Intent(string identity = "existing") => new([
        new(ManifestLocalId.Create("one-resource"), new("sample.import/v1", "{\"identity\":\"" + identity + "\"}"))]);

    [Fact]
    public void Intent_copies_requests_and_closed_codec_refuses_ambiguous_or_unknown_inputs()
    {
        var requests = Intent().Resources.ToArray();
        var intent = new ResourceObservationInputs(requests);
        var encoded = ResourceObservationInputsCodec.Encode(intent)!;
        requests[0] = requests[0] with { Input = new("sample.import/v1", "{}") };
        Assert.Equal(Intent(), intent);
        Assert.Equal(intent, ResourceObservationInputsCodec.Decode(encoded));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.Decode(encoded.Replace("\"Version\":3", "\"Version\":99", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.Decode(encoded.Replace("\"Version\":3", "\"Version\":3,\"Version\":3", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.Decode(encoded.Replace("\"Version\":3", "\"Unknown\":true,\"Version\":3", StringComparison.Ordinal)));
        Assert.Throws<ArgumentException>(() => new ResourceObservationInputs([requests[0], requests[0]]));
    }

    [Fact]
    public void Protected_input_reference_freezes_exact_stage_and_secret_version_without_material()
    {
        var credential = new ProtectedCredentialReference(Guid.NewGuid(), new(SecretId.New(), SecretVersionId.New()));
        var intent = new ResourceObservationInputs([Intent().Resources.Single() with { Credential = credential }]);
        var encoded = ResourceObservationInputsCodec.Encode(intent)!;
        Assert.Equal(intent, ResourceObservationInputsCodec.Decode(encoded));
        Assert.Equal(credential, ResourceObservationInputsCodec.Decode(encoded)!.Resources.Single().Credential);
        Assert.Equal(intent, ResourceObservationInputsCodec.DecodePrepared(encoded, out var historicalSlot));
        Assert.Null(historicalSlot);
        var prepared = ResourceObservationInputsCodec.EncodePrepared(intent, "application-password");
        Assert.Equal(intent, ResourceObservationInputsCodec.DecodePrepared(prepared, out var exactSlot));
        Assert.Equal("application-password", exactSlot);
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.Decode(prepared));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.DecodePrepared(prepared.Replace("\"CredentialSlot\":\"application-password\"", "\"CredentialSlot\":null", StringComparison.Ordinal), out _));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.DecodePrepared(prepared.Replace("\"Version\":4", "\"Version\":3", StringComparison.Ordinal), out _));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.EncodePrepared(intent, null));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.EncodePrepared(Intent(), "application-password"));
        Assert.Equal(ResourceObservationInputsCodec.Encode(Intent()), ResourceObservationInputsCodec.EncodePrepared(Intent(), null));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.Decode(encoded.Replace(credential.Reference.SecretVersionId.ToString(), "latest", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.Decode(encoded.Replace("\"Secret\":", "\"material\":\"forbidden\",\"Secret\":", StringComparison.Ordinal)));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.Decode(encoded.Replace(credential.Reference.SecretVersionId.ToString(), "", StringComparison.Ordinal)));
    }

    [Fact]
    public void Intent_encoding_cannot_persist_a_document_its_reader_refuses()
    {
        var requests = Enumerable.Range(0, 20).Select(i => new ResourceObservationMemberInput(ManifestLocalId.Create("resource-" + i),
            new("sample.import/v1", "{\"identity\":\"" + new string('a', 60000) + "\"}")));
        Assert.Throws<InvalidDataException>(() => ResourceObservationInputsCodec.Encode(new(requests)));
    }

    [Fact]
    public void Provision_registration_never_admits_import_or_a_different_exact_resource_type()
    {
        var provision = new Admission(ResourceAcquisitionMode.Provision);
        var admission = new DurableActionAdmission(new([provision], []));
        var imported = Inputs with { Acquisitions = Acquisition(mode: ResourceAcquisitionMode.Adopt) };
        var referenced = Inputs with { Acquisitions = new([new(ManifestLocalId.Create("one-resource"), ResourceAcquisitionMode.Reference, Intent().Resources.Single().Input)]) };
        Assert.Equal(DurablePlanStatus.ReferenceNotSupported, admission.Admit(Inputs.Providers.Declaration.Spec, Provider, referenced));
        Assert.Equal(DurablePlanStatus.Planned, admission.Admit(Inputs.Providers.Declaration.Spec, Provider, Inputs));
        Assert.Equal(DurablePlanStatus.AdoptNotSupported, admission.Admit(Inputs.Providers.Declaration.Spec, Provider, imported));
        Assert.Equal(DurablePlanStatus.AdoptNotSupported, admission.PlanningSupportStatus(Inputs.Providers.Declaration.Spec, Provider, imported));
        var different = new Admission(ResourceAcquisitionMode.Reference, "sample.other/v1");
        admission = new(new([different], []));
        Assert.Equal(DurablePlanStatus.AdoptNotSupported, admission.Admit(Inputs.Providers.Declaration.Spec, Provider, imported));
    }

    [Fact]
    public void Frozen_import_identity_mode_and_output_obligation_survive_reload_and_reject_tampering()
    {
        var imported = Inputs with { Acquisitions = Acquisition() };
        var handler = new Admission(ResourceAcquisitionMode.Reference);
        var node = Assert.Single(handler.Plan(ResourceOperationProjection.Empty.Select(imported, ManifestLocalId.Create("one-resource"))));
        var graph = new DurableOperationGraph([node]) { Acquisitions = imported.Acquisitions };
        graph.ValidateReferences(imported);
        var frozen = DurableOperationGraphCodec.Decode(DurableOperationGraphCodec.Encode(graph));
        frozen.ValidateReferences(imported);
        Assert.Equal(graph, frozen);
        Assert.Throws<InvalidDataException>(() => frozen.ValidateReferences(imported with { Acquisitions = Acquisition("different") }));
        Assert.Throws<InvalidDataException>(() => frozen.ValidateReferences(Inputs));
        Assert.Throws<InvalidDataException>(() => new DurableOperationGraph([node with {
            Action = node.Action with { Admission = node.Action.Admission with { Mode = ResourceAcquisitionMode.Provision } }
        }])
        { Acquisitions = imported.Acquisitions }.ValidateReferences(imported));
        Assert.Throws<InvalidDataException>(() => new DurableOperationGraph([node with {
            RequiresExternalOutput = false, RequiredOutput = null
        }])
        { Acquisitions = imported.Acquisitions }.ValidateReferences(imported));
    }

    private sealed class Admission(ResourceAcquisitionMode mode, string type = "sample.resource/v1") : IDurableActionAdmissionHandler
    {
        public DurableActionExecutionKey Key { get; } = new(new(ResourceTypeId.Create(type), Provider) { Mode = mode }, OperationContractId.Create("sample.verify/v1"));
        public bool Validate(ResourceOperationInputs inputs) => true;
        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs)
        {
            var provider = inputs.Owned.Provider;
            return [new(OperationId.Create("verify"), inputs.Resource, Key,
                new(provider.Environment, provider.Instance, provider.Configuration, provider.Implementation.Value),
                inputs.Owned.Acquisition.Input ?? new("sample.provision/v1", "{}"), [])
                { RequiresExternalOutput = true, RequiredOutput = new("sample.receipt/v1", "verified") }];
        }
    }
}
