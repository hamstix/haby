using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Microsoft.Extensions.DependencyInjection;

namespace Haby.Operator.Composition.Sample;

// One read-only Resource with a synthetic status endpoint. The observation uses no network or secrets.
internal static class CredentiallessReferenceAdapter
{
    private static readonly ResourceTypeId Resource = ResourceTypeId.Create("sample.status/v1");
    private static readonly ProviderAdapterKey Provider = new("sample.status-service/v1", "sample.status-config/v1", "sample.status-impl/v1");
    private static readonly DurableActionExecutionKey Action = new(new(Resource, Provider) { Mode = ResourceAcquisitionMode.Reference },
        OperationContractId.Create("sample.read-status/v1"));
    private static readonly ExternalOperationOutputIdentity Output = new("sample.status-result/v1", "status");
    private static readonly ConfigurationRendererId Renderer = ConfigurationRendererId.Create("sample.status-json/v1");
    private const string InputFormat = "sample.status-input/v1";
    private const string EmptySchema = """{"type":"object","additionalProperties":false}""";

    internal static void Register(IServiceCollection services)
    {
        services.AddSingleton(new ResourceTypeDefinition(Resource, EmptySchema, EmptySchema));
        services.AddSingleton(new OutputContractDefinition(OutputContractId.Create(Output.Contract), EmptySchema));
        services.AddSingleton<Codec>();
        services.AddSingleton<IProviderConfigurationCodec>(p => p.GetRequiredService<Codec>());
        services.AddSingleton<IProviderDeclarationAdapter, Declaration>();
        services.AddSingleton<IProviderPreflightHandler, Preflight>();
        services.AddSingleton<IDurableActionAdmissionHandler, Admission>();
        services.AddSingleton<IDurableActionHandler, Observer>();
        services.AddSingleton<IExternalOperationOutputContract, Evidence>();
        services.AddSingleton<ConfigurationRendererContract, RenderContract>();
        services.AddSingleton<IConfigurationRenderer, Rendering>();
    }

    internal sealed record Configuration(string Site);
    internal sealed record Target(string Name);
    internal sealed record Status(string Name, string Value);

    private static Target? ReadTarget(AcceptedOperation accepted) =>
        ReadTarget(accepted.Node) is { } target && target.Name == accepted.Inputs.ApplicationId.Value ? target : null;

    private static Target? ReadTarget(DurableOperationNode node) =>
        node.Action == Action ? ReadTarget(node.Input) : null;

    private static Target? ReadTarget(DurableActionPayload? payload)
    {
        try
        {
            return payload?.Format == InputFormat &&
                JsonSerializer.Deserialize(payload.Json, CredentiallessReferenceJson.Default.Target) is { Name: "service-status" } target
                ? target : null;
        }
        catch (JsonException) { return null; }
    }

    private static ExternalOperationOutput EncodeStatus(Status status) =>
        new(Output.Contract, Output.Key, JsonSerializer.Serialize(status, CredentiallessReferenceJson.Default.Status));

    private static Status? ReadStatus(ExternalOperationOutput output)
    {
        try
        {
            return output.Contract == Output.Contract && output.Key == Output.Key &&
                JsonSerializer.Deserialize(output.Payload, CredentiallessReferenceJson.Default.Status) is { Name: "service-status", Value: "ready" } status
                ? status : null;
        }
        catch (JsonException) { return null; }
    }

    private static DurableActionPayload Observation(Status status) =>
        new("sample.status-observation/v1", JsonSerializer.Serialize(status, CredentiallessReferenceJson.Default.Status));
    private static ProviderResourceReservation Association(AcceptedOperation accepted, Target target) =>
        new(accepted.Provider.Instance, accepted.Inputs.Environment, accepted.Inputs.Revision.ApplicationRecordId,
            accepted.Node.ResourceId, "sample.status-service", target.Name);

    private sealed class Codec : ProviderConfigurationCodec<Configuration>
    {
        public override string ProviderKindId => Provider.ProviderKind;
        public override string ShapeId => Provider.ConfigurationContract;
        public override int PayloadFormatVersion => 1;
        public override PreparedProviderConfiguration Encode(Configuration value) => value.Site == "demo"
            ? new(ProviderKindId, new(1, value.Site), Provider.ImplementationId, ShapeId, 1,
                JsonSerializer.Serialize(value, CredentiallessReferenceJson.Default.Configuration), [])
            : throw new ArgumentException("Expected the demo site.");
        public override Configuration DecodeTyped(string json) =>
            JsonSerializer.Deserialize(json, CredentiallessReferenceJson.Default.Configuration) is { Site: "demo" } value
                ? value : throw new JsonException();
    }

    private sealed class Declaration(Codec codec) : IProviderDeclarationAdapter
    {
        public ProviderAdapterKey Key => Provider;
        public IProviderConfigurationCodec Codec => codec;
        public IReadOnlyList<string> RequiredSecretSlots => [];
        public object ParseProperties(JsonElement properties) => codec.DecodeTyped(properties.GetRawText());
        public object Bind(object properties, IReadOnlyDictionary<string, SecretRef> secrets) =>
            secrets.Count == 0 ? properties : throw new ArgumentException("This Provider has no secret slots.");
        public bool CanReplace(ProviderAdapterKey previous) => previous == Provider;
        public bool Equivalent(object previous, object candidate) => previous.Equals(candidate);
        public bool SameEndpoint(object previous, object candidate) => previous.Equals(candidate);
    }

    private sealed class Preflight(Codec codec) : ProviderPreflightHandler<Configuration>(codec)
    {
        public override IReadOnlyList<ProviderAdapterKey> Keys => [Provider];
        public override ValueTask<ProviderPreflightResult> CheckTypedAsync(ProviderPreflightContext context, Configuration configuration,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return new(new ProviderPreflightResult(configuration.Site == "demo"
                ? ProviderPreflightOutcome.Ready : ProviderPreflightOutcome.ConfigurationUnavailable));
        }
    }

    private sealed class Admission : IDurableActionAdmissionHandler
    {
        public DurableActionExecutionKey Key => Action;
        public bool Validate(ResourceOperationInputs inputs) =>
            ReadTarget(inputs.Owned.Acquisition.Input) is { } target && target.Name == inputs.ApplicationId.Value;

        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs)
        {
            var resource = inputs.Resource;
            var provider = inputs.Owned.Provider;
            return [new(OperationId.Create(resource.Value + "-reference"), resource, Key,
                new(provider.Environment, provider.Instance, provider.Configuration, provider.Implementation.Value),
                inputs.Owned.Acquisition.Input!, []) { RequiresExternalOutput = true, RequiredOutput = Output }];
        }
    }

    private sealed class Observer(IDurableOperationJournal journal, IExternalOperationOutputs outputs,
        IResourceObservationAcceptance acceptance, IProviderConfigurationStore configurations, TimeProvider clock) : IReadOnlyResourceObservationHandler
    {
        public DurableActionExecutionKey Key => Action;
        public bool RequiresExternalOutput => true;
        public ExternalOperationOutputIdentity OutputIdentity => Output;
        public bool Supports(DurableOperationNode node) => ReadTarget(node) is not null;

        public async ValueTask<DurableExecutionResult> ExecuteAsync(DurableOperation operation, CancellationToken token)
        {
            var own = await outputs.FindAcceptedAsync(operation.Key, token);
            if (own is null || ReadTarget(own) is not { } target ||
                own.ObservationGroup is not
                { Mode: ResourceAcquisitionMode.Reference, Operations.Count: 1 } ||
                await configurations.FindRevisionAsync<Configuration>(own.Inputs.Environment, own.Provider.Instance, own.Provider.Configuration, token)
                is not { Configuration.Site: "demo" })
                return new(DurableExecutionOutcome.InputUnavailable, operation);
            if (await acceptance.FindAsync(operation.Key, token) is not null)
                return new(DurableExecutionOutcome.Succeeded, await journal.FindAsync(operation.Key, token));

            var (attemptId, failure) = await ResourceObservationAttempt.PrepareAsync(journal, operation.Key, clock, token);
            if (attemptId is not { } attempt) return failure!;

            // Replace this pure read with the service's read-only client and verify its stable identity.
            var status = new Status(target.Name, "ready");
            var result = await acceptance.CompleteAsync(new([new(operation.Key, attempt, EncodeStatus(status))], [],
                [Association(own, target)], Observation(status)), clock.GetUtcNow(), token);
            return new(result.IsSuccess ? DurableExecutionOutcome.Succeeded : DurableExecutionOutcome.InputUnavailable,
                await journal.FindAsync(operation.Key, token));
        }
    }

    private sealed class Evidence : IResourceReferenceOutputContract
    {
        public DurableActionExecutionKey Producer => Action;
        public ExternalOperationOutputIdentity Identity => Output;
        public bool Validate(DurableOperationNode node, ExternalOperationOutput output) =>
            ReadTarget(node) is { } target && ReadStatus(output)?.Name == target.Name;
        public bool ValidateObservationEvidence(AcceptedOperation accepted, DurableActionPayload evidence) =>
            ReadTarget(accepted) is { } target && evidence == Observation(new(target.Name, "ready"));
        public bool ValidateReferenceIdentities(AcceptedOperation accepted, IReadOnlyList<ProviderResourceReservation> identities) =>
            ReadTarget(accepted) is { } target && identities.Count == 1 && identities[0] == Association(accepted, target);
    }

    private sealed record RenderContract() : ConfigurationRendererContract(Renderer, CredentiallessReferenceAdapter.Resource,
        Output.Contract, Output.Key, Action, null)
    {
        public override ConfigurationObject Defaults => new(new Dictionary<string, ConfigurationValue>());
        public override bool ValidateOptions(ConfigurationObject options, bool complete) => options.Members.Count == 0;
        public override ConfigurationObject NormalizeOptions(ConfigurationObject options) => options;
    }

    private sealed class Rendering : IConfigurationRenderer
    {
        public ConfigurationRendererId Contract => Renderer;
        public ManifestLocalId Identity => ManifestLocalId.Create("sample-status-json-v1");
        public ConfigurationFragment? Render(ExternalOperationOutput confirmedOutput, ConfigurationObject settings) =>
            ReadStatus(confirmedOutput) is { } status && settings.Members.Count == 0 ? new(new ConfigurationString(status.Value)) : null;
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(CredentiallessReferenceAdapter.Configuration))]
[JsonSerializable(typeof(CredentiallessReferenceAdapter.Target))]
[JsonSerializable(typeof(CredentiallessReferenceAdapter.Status))]
internal partial class CredentiallessReferenceJson : JsonSerializerContext;
