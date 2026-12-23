using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using SampleConfiguration = Haby.Operator.Composition.Sample.ReferenceAdapter.Configuration;
using Codec = Haby.Operator.Composition.Sample.ReferenceAdapter.Codec;

namespace Haby.Operator.Composition.Sample;

// Closed verification adapter. Observation is deliberately synthetic, never a production service client.
internal static class ImportAdapter
{
    internal static readonly ResourceTypeId Resource = ResourceTypeId.Create("sample.import/v1");
    internal static readonly ProviderAdapterKey Provider = new("sample.service/v1", "sample.service.configuration/v1", "sample.service.impl/v1");
    internal static readonly DurableActionExecutionKey Action = new(new(Resource, Provider) { Mode = ResourceAcquisitionMode.Reference }, OperationContractId.Create("sample.import-verify/v1"));
    internal static readonly ExternalOperationOutputIdentity Output = new("sample.import-access/v1", "access");
    internal static readonly ConfigurationRendererId Renderer = ConfigurationRendererId.Create("sample.import-json/v1");
    internal static readonly ConfigurationFormatterId Formatter = ConfigurationFormatterId.Create("sample.import-format/v1");
    internal static readonly ManifestLocalId Implementation = ManifestLocalId.Create("sample-import-v1");
    internal const string OptionsSchema = """{"type":"object","properties":{"label":{"type":"string","minLength":1,"maxLength":32}},"additionalProperties":false}""";

    internal static void Register(IServiceCollection services)
    {
        services.AddSingleton(new ResourceTypeDefinition(Resource, """{"type":"object","additionalProperties":false}""", OptionsSchema));
        services.AddSingleton(new OutputContractDefinition(OutputContractId.Create(Output.Contract), OptionsSchema));
        services.AddSingleton<IResourceAcquisitionPreparer, Preparer>();
        services.AddSingleton<Handler>();
        services.AddSingleton<IDurableActionAdmissionHandler>(p => p.GetRequiredService<Handler>());
        services.AddSingleton<IDurableActionHandler>(p => p.GetRequiredService<Handler>());
        services.AddSingleton<IDurableResourceReuseVerifier, ReuseVerifier>();
        services.AddSingleton<IExternalOperationOutputContract, Evidence>();
        services.AddSingleton<ConfigurationRendererContract>(new RenderContract());
        services.AddSingleton<ConfigurationFormatterContract>(new FormatContract());
        services.AddSingleton(new ConfigurationFormatterImplementation(Implementation, Formatter));
        services.AddSingleton<Rendering>();
        services.AddSingleton<IConfigurationRenderer>(p => p.GetRequiredService<Rendering>());
        services.AddSingleton<IConfigurationFormatter>(p => p.GetRequiredService<Rendering>());
        services.AddSingleton<IConfigurationResolutionBinding>(p => p.GetRequiredService<Rendering>());
    }

    internal static Input? Read(DurableActionPayload payload)
    {
        try { return payload.Format == "sample.import-input/v1" && JsonSerializer.Deserialize(payload.Json, ImportJson.Default.Input) is { Identity: "sample-service" } value ? value : null; }
        catch (JsonException) { return null; }
    }
    private static ProtectedCredentialReference? Credential(ResourceOperationInputs inputs, ManifestLocalId resource)
    {
        var request = inputs.Owned.Acquisition.GroupId;
        return inputs.Members.Values.Select(member => member.Acquisition).SingleOrDefault(x => x.GroupId == request && x.Credential is not null)?.Credential;
    }
    private static Access AccessFor(AcceptedOperation own, SampleConfiguration config) => new(own.Inputs.Environment.ToString(),
        own.Inputs.Revision.ApplicationRecordId.ToString(), own.Node.ResourceId.Value, own.Provider.Instance.ToString(), own.Provider.Configuration.Value,
        config.Endpoint, Credential(own.Inputs, own.Node.ResourceId)!.Reference.SecretId.ToString(), Credential(own.Inputs, own.Node.ResourceId)!.Reference.SecretVersionId.ToString());
    private static DurableActionPayload Observation(AcceptedOperation own) => new("sample.import-observation/v1", JsonSerializer.Serialize(
        new Observed(own.Inputs.Environment.ToString(), own.Inputs.Revision.ApplicationRecordId.ToString(), own.Provider.Instance.ToString(),
            own.Provider.Configuration.Value, Read(own.Node.Input)!.Identity, own.ObservationGroup!.Operations.Select(x => x.Value).ToArray()), ImportJson.Default.Observed));
    private static Access? Decode(string json)
    {
        try { return JsonSerializer.Deserialize(json, ImportJson.Default.Access); }
        catch (JsonException) { return null; }
    }

    private static ManifestLocalId? Local(string value)
    {
        try { return ManifestLocalId.Create(value); }
        catch (ArgumentException) { return null; }
    }
    internal sealed record Input(string Identity, string Resource, string Environment, string Provider, long Revision, string Implementation, string CredentialResource);
    internal sealed record Names(string Resource, string Identity, string? Companion = null);
    internal sealed record Access(string Environment, string Application, string Resource, string Provider, long Revision, string Endpoint, string Secret, string Version);
    internal sealed record Observed(string Environment, string Application, string Provider, long Revision, string Identity, string[] Operations);

    private sealed class Preparer(IProviderAliasResolver aliases) : IResourceAcquisitionPreparer
    {
        public string InputFormat => "sample.import-names/v1";
        public AcquisitionCredentialSlot CredentialSlot => new("application-password", SecretPurpose.ApplicationLogin);
        public async ValueTask<ResourceAcquisitionPreparationResult> PrepareAsync(ResourceAcquisitionPreparationRequest request, IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources, CancellationToken token)
        {
            Names? names;
            try { names = JsonSerializer.Deserialize(request.Input.Json, ImportJson.Default.Names); }
            catch (Exception error) when (error is JsonException or ArgumentException) { return new(ResourceAcquisitionPreparationStatus.InvalidInput); }
            if (names is not { Identity: "sample-service" } || Local(names.Resource) is not { } owner || !resources.TryGetValue(owner, out var resource) || resource.Type != Resource)
                return new(ResourceAcquisitionPreparationStatus.UnsupportedMode);
            var selected = await aliases.ResolveAsync(request.Environment, resource.ProviderRef, token);
            if (selected is null || selected.ImplementationId != Provider.ImplementationId) return new(ResourceAcquisitionPreparationStatus.ProviderUnavailable);
            var ids = (names.Companion is null ? new[] { names.Resource } : new[] { names.Resource, names.Companion }).Select(Local).ToArray();
            if (ids.Any(id => id is null)) return new(ResourceAcquisitionPreparationStatus.InvalidInput);
            var group = ids.OfType<ManifestLocalId>().ToArray();
            if (group.Distinct().Count() != group.Length || group.Any(id => !resources.TryGetValue(id, out var member) || member.Type != Resource || member.ProviderRef != resource.ProviderRef))
                return new(ResourceAcquisitionPreparationStatus.UnsupportedMode);
            return new(ResourceAcquisitionPreparationStatus.Prepared, new(request.RequestId, request.Environment, request.Revision, ManifestLocalId.Create(names.Resource),
                new(group.Select(id => new ResourceObservationMemberInput(id, new("sample.import-input/v1", JsonSerializer.Serialize(new Input(names.Identity, id.Value,
                    request.Environment.ToString(), selected.Binding.InstanceId.ToString(), selected.Binding.RevisionNumber.Value, selected.ImplementationId, names.Resource), ImportJson.Default.Input)))))));
        }
    }

    private sealed class Evidence(Codec codec) : IResourceReferenceOutputContract
    {
        public DurableActionExecutionKey Producer => Action;
        public ExternalOperationOutputIdentity Identity => Output;
        public bool Validate(DurableOperationNode node, ExternalOperationOutput output) => node.Action == Action && output.Contract == Output.Contract &&
            output.Key == Output.Key && Decode(output.Payload) is { } value && value.Resource == node.ResourceId.Value &&
            value.Environment == node.References.Environment.ToString() && value.Provider == node.References.ProviderInstance.ToString() &&
            value.Revision == node.References.ConfigurationRevision.Value;
        public bool ValidatePublicationMetadata(DurableOperationKey key, AcceptedOperation accepted, ExternalOperationOutput output,
            IReadOnlyList<ConfirmedOperationOutput> sources, PreparedProviderConfiguration configuration, IReadOnlyCollection<ProviderResourceReservation> reservations) =>
            Validate(accepted.Node, output) && output.Payload == JsonSerializer.Serialize(AccessFor(accepted, codec.DecodeTyped(configuration.PayloadJson)), ImportJson.Default.Access);
        public bool ValidateReferenceIdentities(AcceptedOperation accepted, IReadOnlyList<ProviderResourceReservation> identities)
        {
            if (accepted.ObservationGroup is not { Mode: ResourceAcquisitionMode.Reference } group ||
                accepted.Inputs.Owned.Acquisition.GroupId is not { } request || group.Id != "group." + request.ToString("N") ||
                !group.Operations.Contains(accepted.Node.Id))
                return false;
            var members = accepted.Inputs.Members.Where(item => item.Value.Acquisition.GroupId == request).ToArray();
            var nodes = accepted.Nodes.Where(node => group.Operations.Contains(node.Id)).ToArray();
            if (members.Length != group.Operations.Count || nodes.Length != members.Length ||
                nodes.Select(node => node.Id).Distinct().Count() != nodes.Length ||
                !nodes.Select(node => node.Id).ToHashSet().SetEquals(group.Operations) ||
                nodes.Select(node => node.ResourceId).Distinct().Count() != nodes.Length || identities.Count != members.Length)
                return false;
            var expected = new HashSet<ProviderResourceReservation>();
            foreach (var node in nodes)
            {
                if (!accepted.Inputs.Members.TryGetValue(node.ResourceId, out var member) ||
                    member.Acquisition.GroupId != request || member.Acquisition.Mode != ResourceAcquisitionMode.Reference ||
                    member.Acquisition.Input != node.Input || node.Action != Action || Read(node.Input) is not { } input ||
                    input.Resource != node.ResourceId.Value || member.Provider.Instance != accepted.Provider.Instance ||
                    member.Provider.Environment != accepted.Inputs.Environment || member.Provider.Configuration != accepted.Provider.Configuration ||
                    member.Provider.Implementation != accepted.Provider.Implementation)
                    return false;
                expected.Add(new(member.Provider.Instance, accepted.Inputs.Environment, accepted.Inputs.Revision.ApplicationRecordId,
                    node.ResourceId, "sample.import", input.Identity + "." + node.ResourceId.Value));
            }
            return expected.Count == identities.Count && expected.SetEquals(identities);
        }
        public bool ValidateReuse(DurableOperationKey key, AcceptedOperation accepted, ExternalOperationOutput output,
            IReadOnlyList<ConfirmedOperationOutput> sources, PreparedProviderConfiguration configuration, IReadOnlyCollection<ProviderResourceReservation> reservations) =>
            ValidatePublicationMetadata(key, accepted, output, sources, configuration, reservations);
        public bool ValidateObservationEvidence(AcceptedOperation accepted, DurableActionPayload evidence) => evidence == Observation(accepted);

    }

    private sealed class ReuseVerifier(IProtectedApplicationCredentialIntake credentials) : IDurableResourceReuseVerifier
    {
        public DurableActionAdmissionKey Key => Action.Admission;

        public async ValueTask<ResourceReuseValidationStatus> VerifyAsync(AcceptedOperation original,
            ResourceObservationReceipt receipt, CancellationToken token)
        {
            if (original.Node.Action != Action || Read(original.Node.Input) is not { } input ||
                Credential(original.Inputs, original.Node.ResourceId) is not { } staged || receipt.Evidence != Observation(original))
                return ResourceReuseValidationStatus.InputUnavailable;
            using var material = await credentials.ResolveStagedAsync(staged, new(original.Inputs.Environment,
                original.Inputs.Revision.ApplicationRecordId, ManifestLocalId.Create(input.CredentialResource)), token);
            return material is null ? ResourceReuseValidationStatus.InputUnavailable :
                IsAcceptedMaterial(material) ? ResourceReuseValidationStatus.Confirmed : ResourceReuseValidationStatus.Conflict;
        }
    }

    private static bool IsAcceptedMaterial(SecretMaterial material)
    {
        var bytes = material.CopyBytes();
        try { return bytes.AsSpan().SequenceEqual("synthetic-import-material"u8); }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }

    private sealed class Handler(IDurableOperationJournal journal, IExternalOperationOutputs outputs, IResourceObservationAcceptance acceptance,
        IProviderConfigurationStore configurations, IProtectedApplicationCredentialIntake credentials, TimeProvider clock) :
        IDurableActionAdmissionHandler, IDurableResourcePlanComposer, IReadOnlyResourceObservationHandler, IDurableResourceReusePolicy, IDurableResourceAdditionPolicy
    {
        public DurableActionExecutionKey Key => Action;
        public bool RequiresExternalOutput => true;
        public ExternalOperationOutputIdentity OutputIdentity => Output;
        public bool Validate(ResourceOperationInputs inputs) => Read(inputs.Owned.Acquisition.Input!) is { } input && input.Resource == inputs.Resource.Value && input.Environment == inputs.Environment.ToString() &&
            input.Provider == inputs.Owned.Provider.Instance.ToString() && input.Revision == inputs.Owned.Provider.Configuration.Value &&
            input.Implementation == inputs.Owned.Provider.Implementation.Value && Credential(inputs, inputs.Resource) is not null;
        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs)
        {
            var resource = inputs.Resource;
            var p = inputs.Owned.Provider;
            return [new(OperationId.Create(resource.Value + "-import"), resource, Action, new(p.Environment, p.Instance, p.Configuration, p.Implementation.Value),
                inputs.Owned.Acquisition.Input!, []) { RequiresExternalOutput = true, RequiredOutput = Output }];
        }
        public bool Validate(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) => Validate(inputs);
        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) => Plan(inputs);
        public bool ValidateGraph(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration, IReadOnlyList<DurableOperationNode> nodes)
        {
            var expected = Plan(inputs).Single();
            return nodes.Count(node => node.ResourceId == inputs.Resource) == 1 && nodes.Any(x => x.Id == expected.Id && x.Action == expected.Action &&
                x.Input == expected.Input && x.References == expected.References && x.Dependencies.Count == 0 && x.RequiredOutput == Output);
        }
        public bool Supports(DurableOperationNode node) => node.Action == Action && Read(node.Input) is not null;
        public bool CanReuse(ResourceOperationInputs accepted, ResourceOperationInputs target, PreparedProviderConfiguration configuration)
        {
            var before = accepted.Owned.Declaration;
            var after = target.Owned.Declaration;
            return target.Owned.Acquisition.Mode == ResourceAcquisitionMode.Reference &&
                before.Type == after.Type && before.ProviderRef == after.ProviderRef &&
                before.DeletionPolicy == after.DeletionPolicy && before.Properties.Equals(after.Properties);
        }
        public bool CanAdd(ResourceOperationInputs target, IReadOnlySet<ManifestLocalId> existingMembers,
            PreparedProviderConfiguration configuration) =>
            !existingMembers.Contains(target.Resource) && target.Owned.Acquisition.Mode == ResourceAcquisitionMode.Reference &&
            Validate(target, configuration);
        public async ValueTask<DurableExecutionResult> ExecuteAsync(DurableOperation operation, CancellationToken token)
        {
            var own = await outputs.FindAcceptedAsync(operation.Key, token);
            if (own is null) return new(DurableExecutionOutcome.InputUnavailable, null);
            var revision = await configurations.FindRevisionAsync<SampleConfiguration>(own.Inputs.Environment, own.Provider.Instance, own.Provider.Configuration, token);
            if (revision is null) return new(DurableExecutionOutcome.InputUnavailable, null);
            var staged = Credential(own.Inputs, own.Node.ResourceId)!;
            var credentialResource = ManifestLocalId.Create(Read(own.Node.Input)!.CredentialResource);
            using var material = await credentials.ResolveStagedAsync(staged, new(own.Inputs.Environment, own.Inputs.Revision.ApplicationRecordId, credentialResource), token);
            if (material is null) return new(DurableExecutionOutcome.InputUnavailable, null);
            if (await acceptance.FindAsync(operation.Key, token) is not null)
                return new(DurableExecutionOutcome.Succeeded, await journal.FindAsync(operation.Key, token));
            if (!IsAcceptedMaterial(material))
            {
                var (attemptId, failure) = await ResourceObservationAttempt.PrepareAsync(journal, operation.Key, clock, token);
                if (attemptId is not { } attempt) return failure!;
                // A definitive rejection from this synthetic read-only observer is terminal evidence.
                var closed = await journal.TryFinalizeFailureAsync(operation.Key, attempt, DurableOperationState.Failed,
                    DurableOperationReason.ServerRejected, clock.GetUtcNow(), token);
                return new(closed ? DurableExecutionOutcome.Failed : DurableExecutionOutcome.InputUnavailable, null);
            }
            // Synthetic external verification is read-only; accepted material is confirmed atomically below.
            var confirmations = new List<ObservationOperationConfirmation>();
            var identities = new List<ProviderResourceReservation>();
            foreach (var id in own.ObservationGroup!.Operations)
            {
                var key = operation.Key with { OperationId = id };
                var (attemptId, failure) = await ResourceObservationAttempt.PrepareAsync(journal, key, clock, token);
                if (attemptId is not { } attempt) return failure!;
                var accepted = await outputs.FindAcceptedAsync(key, token);
                if (accepted is null) return new(DurableExecutionOutcome.InputUnavailable, null);
                confirmations.Add(new(key, attempt, new(Output.Contract, Output.Key, JsonSerializer.Serialize(AccessFor(accepted, revision.Configuration), ImportJson.Default.Access))));
                identities.Add(new(accepted.Provider.Instance, accepted.Inputs.Environment, accepted.Inputs.Revision.ApplicationRecordId, accepted.Node.ResourceId, "sample.import", Read(accepted.Node.Input)!.Identity + "." + accepted.Node.ResourceId.Value));
            }
            var result = await acceptance.CompleteAsync(new(confirmations, [new(new(own.Inputs.Environment, own.Inputs.Revision.ApplicationRecordId, credentialResource), staged)], identities, Observation(own)), clock.GetUtcNow(), token);
            return new(result.IsSuccess ? DurableExecutionOutcome.Succeeded : DurableExecutionOutcome.InputUnavailable, await journal.FindAsync(operation.Key, token));
        }
    }

    private sealed record RenderContract() : ConfigurationRendererContract(Renderer, ImportAdapter.Resource, Output.Contract, Output.Key, Action, ImportAdapter.Formatter)
    {
        public override bool SupportsProtectedReferenceCredential(DurableActionExecutionKey producer) => producer == ProducerAction;
        public override ConfigurationObject Defaults => new(new Dictionary<string, ConfigurationValue> { ["label"] = new ConfigurationString("default") });
        public override bool ValidateOptions(ConfigurationObject options, bool complete) => (!complete || options.Members.Count == 1) &&
            options.Members.All(x => x.Key == "label" && x.Value is ConfigurationString { Value.Length: > 0 and <= 32 });
        public override ConfigurationObject NormalizeOptions(ConfigurationObject options) => options;
    }
    private sealed record FormatContract() : ConfigurationFormatterContract(Formatter)
    {
        public override bool ValidateArguments(ConfigurationObject args) => args.Members.Count == 3 && args.Members.GetValueOrDefault("output") is ConfigurationString output &&
            Decode(output.Value) is not null && args.Members.GetValueOrDefault("options") is ConfigurationObject options && new RenderContract().ValidateOptions(options, true) &&
            args.Members.GetValueOrDefault("credential") is ConfigurationSecretReference;
    }
    private sealed class Rendering : IConfigurationRenderer, IConfigurationFormatter, IConfigurationResolutionBinding
    {
        ConfigurationRendererId IConfigurationRenderer.Contract => Renderer;
        ConfigurationFormatterId IConfigurationFormatter.Contract => Formatter;
        public ManifestLocalId Identity => Implementation;
        public ConfigurationFormatterId Formatter => ImportAdapter.Formatter;
        public ManifestLocalId Implementation => ImportAdapter.Implementation;
        public ConfigurationFragment? Render(ExternalOperationOutput output, ConfigurationObject options)
        {
            var value = Decode(output.Payload);
            return value is null ? null : new(new ConfigurationDeferredValue(Formatter, new(new Dictionary<string, ConfigurationValue>
            {
                ["output"] = new ConfigurationString(output.Payload),
                ["options"] = options,
                ["credential"] = new ConfigurationSecretReference(new(SecretId.Parse(value.Secret), SecretVersionId.Parse(value.Version)))
            })));
        }
        public SecretResolutionReference? Bind(ConfigurationRenderPin pin, ExternalOperationOutput output, ConfigurationDeferredValue deferred)
        {
            var value = Decode(output.Payload);
            if (value is null || pin.ProducerAction != Action || pin.ResourceLocalId.Value != value.Resource || output.Contract != Output.Contract || output.Key != Output.Key ||
                deferred.Formatter != Formatter || !new FormatContract().ValidateArguments(deferred.Arguments) ||
                deferred.Arguments.Members["output"] is not ConfigurationString text || text.Value != output.Payload ||
                !deferred.Arguments.Members["options"].Equals(pin.Options) || deferred.Arguments.Members["credential"] is not ConfigurationSecretReference secret ||
                secret.Reference.SecretId.ToString() != value.Secret || secret.Reference.SecretVersionId.ToString() != value.Version) return null;
            return new(secret.Reference, SecretPurpose.ApplicationLogin);
        }
        public bool ValidateMaterial(ReadOnlySpan<char> material) => !material.IsEmpty;
        public ConfidentialConfigurationValue? Format(ConfigurationObject arguments, ReadOnlySpan<char> material)
        {
            var output = Decode(((ConfigurationString)arguments.Members["output"]).Value)!;
            return new(new ConfigurationObject(new Dictionary<string, ConfigurationValue>
            {
                ["endpoint"] = new ConfigurationString(output.Endpoint),
                ["credential"] = new ConfigurationString(material.ToString()),
                ["label"] = ((ConfigurationObject)arguments.Members["options"]).Members["label"]
            }));
        }
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ImportAdapter.Input))]
[JsonSerializable(typeof(ImportAdapter.Access))]
[JsonSerializable(typeof(ImportAdapter.Observed))]
[JsonSerializable(typeof(ImportAdapter.Names))]
internal partial class ImportJson : JsonSerializerContext;
