using System.Text;
using System.Text.Json;
using Haby.Domain;
using Haby.Manifest;
using Haby.Operator.Composition.Sample;
using Haby.Tests;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.Application.Tests;

public sealed class CredentiallessReferenceExampleTests
{
    [Fact]
    public void Credentialless_reference_renders_only_its_exact_typed_ordinary_output()
    {
        var registrations = new ServiceCollection();
        CredentiallessReferenceAdapter.Register(registrations);
        using var services = registrations.BuildServiceProvider();
        var declaration = services.GetRequiredService<IProviderDeclarationAdapter>();
        using var properties = JsonDocument.Parse("""{"Site":"demo"}""");
        var configuration = declaration.Codec.Encode(declaration.Bind(declaration.ParseProperties(properties.RootElement),
            new Dictionary<string, SecretRef>()));
        Assert.Empty(declaration.RequiredSecretSlots);
        Assert.Empty(configuration.SecretReferences);
        Assert.Equal(declaration.Key.ImplementationId, configuration.ImplementationId);
        Assert.Equal(configuration.PayloadJson, declaration.Codec.Encode(declaration.Codec.Decode(configuration.PayloadJson)).PayloadJson);

        var evidence = services.GetRequiredService<IExternalOperationOutputContract>();
        var renderer = services.GetRequiredService<IConfigurationRenderer>();
        var contract = services.GetRequiredService<ConfigurationRendererContract>();
        var admission = services.GetRequiredService<IDurableActionAdmissionHandler>();
        var action = admission.Key;
        Assert.Equal(ResourceAcquisitionMode.Reference, action.Admission.Mode);
        Assert.Equal(action, evidence.Producer);
        Assert.True(contract.SupportsProducer(action));
        Assert.False(contract.SupportsProducer(action with { ActionContract = OperationContractId.Create("sample.other/v1") }));
        Assert.Null(contract.Formatter);
        Assert.Equal(contract.Id, renderer.Contract);

        const string envelope = """
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application",
             "metadata":{"id":"service-status"},"spec":{"resources":{"status":{"type":"sample.status/v1","providerRef":"status.primary","properties":{}}}}}}
            """;
        var catalog = new ManifestContractCatalog(services.GetServices<ResourceTypeDefinition>(), [],
            services.GetServices<OutputContractDefinition>(), []);
        NormalizedApplicationManifest Prepare(string json) => Assert.IsType<ManifestCandidateResult.Valid>(
            ManifestCandidatePipeline.Prepare(Encoding.UTF8.GetBytes(json), catalog)).Candidate.Declaration;
        var manifest = Prepare(envelope);
        var resource = ManifestLocalId.Create("status");
        var target = new DurableActionPayload("sample.status-input/v1", """{"Name":"service-status"}""");
        var request = new ResourceAcquisitionRequest(resource, ResourceAcquisitionMode.Reference, target);
        var provider = ProviderInstanceId.New();
        var revision = ProviderConfigurationRevisionNumber.Create(2);
        var inputs = DurableInputSamples.ForManifest(manifest, EnvironmentRecordId.New(), EnvironmentId.Create("pilot"),
            ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1)),
            provider, revision, configuration.ImplementationId) with
        { Acquisitions = new([request]) };
        Assert.True(admission.Validate(ResourceOperationProjection.Empty.Select(inputs, resource)));
        var differentOwner = Prepare(envelope.Replace("service-status", "other-application", StringComparison.Ordinal));
        var wrongOwner = inputs with { Providers = new(differentOwner, inputs.Environment, inputs.Providers.Entries.Values) };
        Assert.False(admission.Validate(ResourceOperationProjection.Empty.Select(wrongOwner, resource)));
        Assert.False(admission.Validate(ResourceOperationProjection.Empty.Select(
            inputs with { Acquisitions = new([request with { Input = target with { Format = "unsupported/v1" } }]) }, resource)));
        var node = Assert.Single(admission.Plan(ResourceOperationProjection.Empty.Select(inputs, resource)));
        Assert.Equal(provider, node.References.ProviderInstance);
        Assert.Equal(revision, node.References.ConfigurationRevision);
        Assert.Equal(evidence.Identity, node.RequiredOutput);

        var output = new ExternalOperationOutput(evidence.Identity.Contract, evidence.Identity.Key, """{"Name":"service-status","Value":"ready"}""");
        Assert.True(evidence.Validate(node, output));
        Assert.False(evidence.Validate(node, output with { Key = "unexpected" }));
        Assert.Equal("ready", Assert.IsType<ConfigurationString>(renderer.Render(output, contract.Defaults)?.Value).Value);
        Assert.Null(renderer.Render(output with { Key = "unexpected" }, contract.Defaults));
        Assert.Null(renderer.Render(output with { Payload = """{"Name":"service-status","Value":"ready","Other":true}""" }, contract.Defaults));
        Assert.Null(renderer.Render(output with { Payload = """{"Name":"other","Value":"ready"}""" }, contract.Defaults));
    }
}
