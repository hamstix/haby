using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Microsoft.Extensions.DependencyInjection;

namespace Haby.Operator.Composition.Sample;

// Build-checked public contracts for a synthetic account service.
internal static class ProvisionRecoveryAdapter
{
    private static readonly ResourceTypeId Resource = ResourceTypeId.Create("sample.account/v1");
    private static readonly ProviderAdapterKey Provider = new("sample.accounts/v1", "sample.accounts-config/v1", "sample.accounts-impl/v1");
    private static readonly DurableActionExecutionKey Create = new(new(Resource, Provider), OperationContractId.Create("sample.create-account/v1"));
    private static readonly DurableActionExecutionKey Use = new(Create.Admission, OperationContractId.Create("sample.use-account/v1"));
    private static readonly ExternalOperationOutputIdentity Output = new("sample.account-evidence/v1", "account");
    private const string InputFormat = "sample.account-input/v1";
    private const string TargetName = "demo-account";

    internal sealed record Configuration(string Site);
    internal sealed record AccountInput(string Name);
    internal sealed record AccountOutput(string Name, Guid Identity);
    internal sealed record ObservedAccount(AccountOutput Output, Guid? CreatingAttempt, bool Compatible);
    internal sealed record ServiceInspection(ObservedAccount? Account, bool PreviousAttemptCannotFinish);

    internal interface IAccountService
    {
        ValueTask<ServiceInspection> ReadAsync(DurableOperationKey key, Guid attempt, CancellationToken token);
        ValueTask<ObservedAccount?> CreateAsync(DurableOperationKey key, Guid attempt, string name, CancellationToken token);
        ValueTask<bool> UseAsync(DurableOperationKey creator, AccountOutput output, CancellationToken token);
    }

    internal static void Register(IServiceCollection services, IAccountService client, bool includeConsumer = true)
    {
        services.AddSingleton(client);
        services.AddSingleton(new ResourceTypeDefinition(Resource, """{"type":"object","additionalProperties":false}"""));
        services.AddSingleton(new OutputContractDefinition(OutputContractId.Create(Output.Contract)));
        services.AddSingleton<Codec>();
        services.AddSingleton<IProviderConfigurationCodec>(provider => provider.GetRequiredService<Codec>());
        services.AddSingleton<IProviderDeclarationAdapter, Declaration>();
        services.AddSingleton<IProviderPreflightHandler, Preflight>();
        services.AddSingleton<IDurableActionAdmissionHandler>(new Admission(includeConsumer));
        services.AddSingleton<CreateAccount>();
        services.AddSingleton<IDurableActionHandler>(provider => provider.GetRequiredService<CreateAccount>());
        services.AddSingleton<IProvisionRecoveryHandler>(provider => provider.GetRequiredService<CreateAccount>());
        services.AddSingleton<IDurableActionHandler, UseAccount>();
        services.AddSingleton<IExternalOperationOutputContract, Evidence>();
    }

    private sealed class Codec : ProviderConfigurationCodec<Configuration>
    {
        public override string ProviderKindId => Provider.ProviderKind;
        public override string ShapeId => Provider.ConfigurationContract;
        public override int PayloadFormatVersion => 1;
        public override PreparedProviderConfiguration Encode(Configuration value) => value.Site == "demo"
            ? new(ProviderKindId, new(1, value.Site), Provider.ImplementationId, ShapeId, 1,
                JsonSerializer.Serialize(value, AccountJson.Default.Configuration), [])
            : throw new ArgumentException("Expected the demo site.");
        public override Configuration DecodeTyped(string json) =>
            JsonSerializer.Deserialize(json, AccountJson.Default.Configuration) is { Site: "demo" } value
                ? value : throw new JsonException();
    }

    private sealed class Declaration(Codec codec) : IProviderDeclarationAdapter
    {
        public ProviderAdapterKey Key => Provider;
        public IProviderConfigurationCodec Codec => codec;
        public IReadOnlyList<string> RequiredSecretSlots => [];
        public object ParseProperties(JsonElement properties) => codec.DecodeTyped(properties.GetRawText());
        public object Bind(object properties, IReadOnlyDictionary<string, SecretRef> secrets) =>
            secrets.Count == 0 ? properties : throw new ArgumentException("This sample is credentialless.");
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

    private static AccountInput? ReadInput(DurableOperationNode node, DurableActionExecutionKey action)
    {
        try
        {
            return node.Action == action && node.Input.Format == InputFormat &&
                JsonSerializer.Deserialize(node.Input.Json, AccountJson.Default.AccountInput) is { Name: TargetName } input ? input : null;
        }
        catch (JsonException) { return null; }
    }

    private static ExternalOperationOutput Encode(AccountOutput output) =>
        new(Output.Contract, Output.Key, JsonSerializer.Serialize(output, AccountJson.Default.AccountOutput));

    private static AccountOutput? Decode(ExternalOperationOutput output)
    {
        try
        {
            return output.Contract == Output.Contract && output.Key == Output.Key &&
                JsonSerializer.Deserialize(output.Payload, AccountJson.Default.AccountOutput) is { Name: TargetName } account &&
                account.Identity != Guid.Empty ? account : null;
        }
        catch (JsonException) { return null; }
    }

    private sealed class Admission(bool includeConsumer) : IDurableActionAdmissionHandler, IDurableResourcePlanComposer
    {
        public DurableActionExecutionKey Key => Create;
        public bool Validate(ManifestLocalId resource, NormalizedResource declaration, DurablePlanningInputs inputs) =>
            declaration.Type == Resource && inputs.Acquisitions.Resource(resource).Mode == ResourceAcquisitionMode.Provision;
        public IReadOnlyList<DurableOperationNode> Plan(ManifestLocalId resource, NormalizedResource declaration, DurablePlanningInputs inputs)
        {
            var provider = inputs.Providers.Resource(resource);
            var references = new DurableActionInputReferences(provider.Environment, provider.Instance, provider.Configuration, provider.Implementation.Value);
            var input = new DurableActionPayload(InputFormat, JsonSerializer.Serialize(new AccountInput(TargetName), AccountJson.Default.AccountInput));
            var producer = OperationId.Create(resource.Value + "-create");
            var create = new DurableOperationNode(producer, resource, Create, references, input, []) { RequiresExternalOutput = true, RequiredOutput = Output };
            if (!includeConsumer) return [create];
            return [
                create,
                new(OperationId.Create(resource.Value + "-use"), resource, Use, references, input, [producer])
                    { OutputReferences = [new(producer, Output.Contract, Output.Key)] }
            ];
        }
        public bool Validate(NormalizedManifestSpec spec, ManifestLocalId resource, DurablePlanningInputs inputs, PreparedProviderConfiguration configuration) =>
            Validate(resource, spec.Resources[resource], inputs);
        public IReadOnlyList<DurableOperationNode> Plan(NormalizedManifestSpec spec, ManifestLocalId resource, DurablePlanningInputs inputs, PreparedProviderConfiguration configuration) =>
            Plan(resource, spec.Resources[resource], inputs);
        public bool ValidateGraph(NormalizedManifestSpec spec, ManifestLocalId resource, DurablePlanningInputs inputs, PreparedProviderConfiguration configuration, DurableOperationGraph graph) =>
            new DurableOperationGraph(Plan(resource, spec.Resources[resource], inputs))
                .Equals(new DurableOperationGraph(graph.Nodes.Where(node => node.ResourceId == resource)));
    }

    private sealed class Evidence : IExternalOperationOutputContract
    {
        public DurableActionExecutionKey Producer => Create;
        public ExternalOperationOutputIdentity Identity => Output;
        public bool Validate(DurableOperationNode node, ExternalOperationOutput output) =>
            ReadInput(node, Create) is { } input && Decode(output)?.Name == input.Name;
    }

    private sealed class CreateAccount(IAccountService service, IDurableOperationJournal journal, IExternalOperationOutputs outputs,
        TimeProvider clock) : IDurableActionHandler, IProvisionRecoveryHandler
    {
        public DurableActionExecutionKey Key => Create;
        public bool RequiresExternalOutput => true;
        public ExternalOperationOutputIdentity OutputIdentity => Output;
        public bool Supports(DurableOperationNode node) => ReadInput(node, Key) is not null;

        public async ValueTask<ProvisionObservation> InspectAsync(ProvisionRecoveryTarget target, CancellationToken token)
        {
            var expected = ReadInput(target.Accepted.Node, Key);
            if (expected is null) return new(ProvisionObservationState.Unknown);
            var actual = await service.ReadAsync(target.Operation.Key, target.Attempt.AttemptId, token);
            if (actual.Account is null) return new(ProvisionObservationState.Absent, expected.Name, RetrySafe: actual.PreviousAttemptCannotFinish);
            var account = actual.Account;
            if (!account.Compatible || account.Output.Name != expected.Name || account.Output.Identity == Guid.Empty)
                return new(ProvisionObservationState.Conflict);
            var provenance = account.CreatingAttempt == target.Attempt.AttemptId
                ? ProvisionObservationState.Confirmed : ProvisionObservationState.Exists;
            return new(provenance, $"{expected.Name}/{account.Output.Identity:D}", Encode(account.Output));
        }

        public async ValueTask<DurableExecutionResult> ExecuteAsync(DurableOperation operation, CancellationToken token)
        {
            var key = operation.Key;
            if (ReadInput(operation.Node, Key) is not { } input ||
                await journal.TryBeginAttemptAsync(key, clock.GetUtcNow(), token) is not DurableBeginAttemptResult.Started started)
                return new(DurableExecutionOutcome.InputUnavailable, operation);
            if (await journal.TryCommitDispatchMarkerAsync(key, started.AttemptId, clock.GetUtcNow(), token) is not DurableMarkerResult.Committed)
                return new(DurableExecutionOutcome.DispatchUncertain, operation);
            var acknowledged = await service.CreateAsync(key, started.AttemptId, input.Name, token);
            var confirmed = acknowledged is { Compatible: true } &&
                await outputs.CompleteAsync(key, started.AttemptId, Encode(acknowledged.Output), clock.GetUtcNow(), token);
            return new(confirmed ? DurableExecutionOutcome.Succeeded : DurableExecutionOutcome.DispatchUncertain, await journal.FindAsync(key, token));
        }
    }

    private sealed class UseAccount(IAccountService service, IDurableOperationJournal journal, IExternalOperationOutputs outputs,
        TimeProvider clock) : IDurableActionHandler
    {
        public DurableActionExecutionKey Key => Use;
        public bool Supports(DurableOperationNode node) => ReadInput(node, Key) is not null && node.OutputReferences is [var selector] &&
            node.Dependencies.SequenceEqual([selector.ProducerOperationId]) && selector.OutputContract == Output.Contract && selector.OutputKey == Output.Key;

        public async ValueTask<DurableExecutionResult> ExecuteAsync(DurableOperation operation, CancellationToken token)
        {
            var key = operation.Key;
            if (!Supports(operation.Node)) return new(DurableExecutionOutcome.InputUnavailable, operation);
            var selector = operation.Node.OutputReferences.Single();
            if (await outputs.ConsumeAsync(key, selector, token) is not { } output || Decode(output) is not { } account ||
                await journal.TryBeginAttemptAsync(key, clock.GetUtcNow(), token) is not DurableBeginAttemptResult.Started started)
                return new(DurableExecutionOutcome.InputUnavailable, operation);
            if (await journal.TryCommitDispatchMarkerAsync(key, started.AttemptId, clock.GetUtcNow(), token) is not DurableMarkerResult.Committed)
                return new(DurableExecutionOutcome.DispatchUncertain, operation);
            var confirmed = await service.UseAsync(key with { OperationId = selector.ProducerOperationId }, account, token) &&
                await journal.TryRecordSuccessAsync(key, started.AttemptId, clock.GetUtcNow(), token);
            return new(confirmed ? DurableExecutionOutcome.Succeeded : DurableExecutionOutcome.DispatchUncertain, await journal.FindAsync(key, token));
        }
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ProvisionRecoveryAdapter.Configuration))]
[JsonSerializable(typeof(ProvisionRecoveryAdapter.AccountInput))]
[JsonSerializable(typeof(ProvisionRecoveryAdapter.AccountOutput))]
internal partial class AccountJson : JsonSerializerContext;
