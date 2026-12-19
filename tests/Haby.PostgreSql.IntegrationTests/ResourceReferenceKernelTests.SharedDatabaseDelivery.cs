using System.Data.Common;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Configuration.Contracts;
using Haby.Manifest;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;
using Xunit;
using ConfigurationDocumentStatus = Haby.Operator.Contracts.ConfigurationDocumentStatus;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ResourceReferenceKernelTests
{
    private static readonly ResourceTypeId DeliveryType = ResourceTypeId.Create("test.shared-database/v1");
    private static readonly ConfigurationRendererId DeliveryRenderer = ConfigurationRendererId.Create("test.shared-database/v1");
    private static readonly ConfigurationFormatterId DeliveryFormatter = ConfigurationFormatterId.Create("test.shared-connection/v1");
    private static readonly ManifestLocalId DeliveryImplementation = ManifestLocalId.Create("test-shared-delivery-v1");
    private const string DeliveryFormat = "test.shared-database-input/v1";
    private const string DeliverySlot = "application";
    private const string SystemSlot = "system";
    private const string ApiTokenSlot = "apiToken";
    private const string SigningKeySlot = "signingKey";
    private static readonly ProviderAdapterKey DeliveryProvider = new("test.shared-database/v1", "test.shared-database-config/v1", "test.shared-database/v1");
    private static readonly ExternalOperationOutputIdentity DeliveryOutput = new("test.shared-database-output/v1", "database");

    private static DurableActionExecutionKey DeliveryAction(ResourceAcquisitionMode mode) => new(
        new(DeliveryType, DeliveryProvider) { Mode = mode },
        OperationContractId.Create(mode == ResourceAcquisitionMode.Provision ? "test.create-database/v1" : "test.observe-database/v1"));

    internal sealed record SharedDatabaseInput(string Name, uint? ExistingOid = null);
    internal sealed record SharedDatabaseOutput(string Name, uint Oid, string Host, int Port, string User,
        string Environment, string Provider, long Revision, string? Secret, string? Version, int Timeout = 15, string? SigningSecret = null, string? SigningVersion = null, string ApplicationSlot = DeliverySlot);
    internal sealed record SharedDatabaseSettings(string Host, int Port, string User, int Timeout = 15, string Authentication = "certificate");
    internal sealed record SharedDatabaseConfiguration(SharedDatabaseSettings Settings, string SystemSecret, string SystemVersion,
        string? ApplicationSecret, string? ApplicationVersion, string? SigningSecret = null, string? SigningVersion = null, string ApplicationSlot = DeliverySlot);
    [JsonSerializable(typeof(SharedDatabaseSettings))]
    [JsonSerializable(typeof(SharedDatabaseConfiguration))]
    [JsonSerializable(typeof(SharedDatabaseInput))]
    [JsonSerializable(typeof(SharedDatabaseOutput))]
    internal partial class SharedDatabaseJson : JsonSerializerContext;

    private static SharedDatabaseOutput? DecodeSharedOutput(ExternalOperationOutput output) =>
        output.Contract == DeliveryOutput.Contract && output.Key == DeliveryOutput.Key
            ? JsonSerializer.Deserialize(output.Payload, SharedDatabaseJson.Default.SharedDatabaseOutput)
            : null;

    private sealed record SharedDatabaseRendererContract() : ConfigurationRendererContract(DeliveryRenderer, DeliveryType,
        DeliveryOutput.Contract, DeliveryOutput.Key, DeliveryAction(ResourceAcquisitionMode.Provision), DeliveryFormatter)
    {
        public override bool SupportsProducer(DurableActionExecutionKey producer) => producer == ProducerAction ||
            producer == DeliveryAction(ResourceAcquisitionMode.Reference);
        public override IReadOnlyList<string> SharedApplicationDeliverySlots(DurableActionExecutionKey producer, ConfigurationObject options) =>
            SupportsProducer(producer) ? [DeliverySlot] : [];
        public override ConfigurationObject Defaults => new(new Dictionary<string, ConfigurationValue> { ["timeout"] = ConfigurationNumber.Parse("15") });
        public override bool ValidateOptions(ConfigurationObject options, bool complete) =>
            options.Members.Count == 0 ? !complete : options.Members.Count == 1 &&
            options.Members.TryGetValue("timeout", out var value) && value is ConfigurationNumber number &&
            Enumerable.Range(1, 30).Any(i => ConfigurationNumber.Parse(i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Equals(number));
        public override ConfigurationObject NormalizeOptions(ConfigurationObject options) => options;
    }

    private sealed record SharedDatabaseFormatterContract() : ConfigurationFormatterContract(DeliveryFormatter)
    {
        public override bool ValidateArguments(ConfigurationObject arguments) => arguments.Members.Count == 3 &&
            arguments.Members.GetValueOrDefault("output") is ConfigurationString &&
            arguments.Members.GetValueOrDefault("secret") is ConfigurationSecretReference &&
            arguments.Members.GetValueOrDefault("options") is ConfigurationObject options && new SharedDatabaseRendererContract().ValidateOptions(options, true);
    }

    private sealed class SharedDatabaseRendering : IConfigurationRenderer, IConfigurationFormatter, IConfigurationResolutionBinding
    {
        ConfigurationRendererId IConfigurationRenderer.Contract => DeliveryRenderer;
        ConfigurationFormatterId IConfigurationFormatter.Contract => DeliveryFormatter;
        public ManifestLocalId Identity => DeliveryImplementation;
        public ConfigurationFormatterId Formatter => DeliveryFormatter;
        public ManifestLocalId Implementation => DeliveryImplementation;
        public int Calls;
        public Func<SharedCredentialScope, SharedCredentialScope>? ChangeScope;

        public ConfigurationFragment? Render(ExternalOperationOutput output, ConfigurationObject settings)
        {
            var database = DecodeSharedOutput(output);
            return database is not { Secret: not null, Version: not null } ? null : new(new ConfigurationDeferredValue(DeliveryFormatter, new(new Dictionary<string, ConfigurationValue>
            {
                ["output"] = new ConfigurationString(output.Payload),
                ["secret"] = new ConfigurationSecretReference(new(SecretId.Parse(database.Secret), SecretVersionId.Parse(database.Version))),
                ["options"] = settings
            })));
        }

        public SecretResolutionReference? Bind(ConfigurationRenderPin pin, ExternalOperationOutput output, ConfigurationDeferredValue value)
        {
            if (DecodeSharedOutput(output) is not { Secret: not null, Version: not null } db || !new SharedDatabaseFormatterContract().ValidateArguments(value.Arguments) ||
                ((ConfigurationString)value.Arguments.Members["output"]).Value != output.Payload ||
                !value.Arguments.Members["options"].Equals(pin.Options)) return null;
            var exact = new SecretRef(SecretId.Parse(db.Secret), SecretVersionId.Parse(db.Version));
            if (((ConfigurationSecretReference)value.Arguments.Members["secret"]).Reference != exact) return null;
            var scope = new SharedCredentialScope(EnvironmentRecordId.Parse(db.Environment), ProviderInstanceId.Parse(db.Provider),
                ProviderConfigurationRevisionNumber.Create(db.Revision), DeliverySlot, SharedCredentialUse.ApplicationDelivery, exact);
            return new(exact, SecretPurpose.SharedApplicationCredential, ChangeScope?.Invoke(scope) ?? scope);
        }

        public bool ValidateMaterial(ReadOnlySpan<char> material) => !material.IsEmpty;

        public ConfidentialConfigurationValue Format(ConfigurationObject arguments, ReadOnlySpan<char> material)
        {
            Calls++;
            var db = JsonSerializer.Deserialize(((ConfigurationString)arguments.Members["output"]).Value, SharedDatabaseJson.Default.SharedDatabaseOutput)!;
            var options = (ConfigurationObject)arguments.Members["options"];
            var timeout = Enumerable.Range(1, 30).Single(i => ConfigurationNumber.Parse(i.ToString(System.Globalization.CultureInfo.InvariantCulture)).Equals(options.Members["timeout"]));
            return new(new NpgsqlConnectionStringBuilder
            {
                Host = db.Host,
                Port = db.Port,
                Username = db.User,
                Database = db.Name,
                Timeout = timeout,
                Password = material.ToString(),
                Pooling = false
            }.ConnectionString);
        }
    }
    private sealed class SharedDatabaseCodec : ProviderConfigurationCodec<SharedDatabaseConfiguration>
    {
        public override string ProviderKindId => DeliveryProvider.ProviderKind;
        public override string ShapeId => DeliveryProvider.ConfigurationContract;
        public override int PayloadFormatVersion => 1;
        public override ConfigurationObject? SharedDeliveryFacts(SharedDatabaseConfiguration configuration, IReadOnlyList<string> names) =>
            names is ["authentication"] ? new(new Dictionary<string, ConfigurationValue>
            { ["authentication"] = new ConfigurationString(configuration.Settings.Authentication) }) : null;
        public override SharedDatabaseConfiguration DecodeTyped(string json) =>
            JsonSerializer.Deserialize(json, SharedDatabaseJson.Default.SharedDatabaseConfiguration)!;
        public override PreparedProviderConfiguration Encode(SharedDatabaseConfiguration value)
        {
            var references = new List<ProviderConfigurationSecretReference> { new(SystemSlot, Secret(value.SystemSecret, value.SystemVersion), SharedCredentialUse.SystemAccess) };
            if ((value.ApplicationSecret is null) != (value.ApplicationVersion is null) || (value.SigningSecret is null) != (value.SigningVersion is null) ||
                value.ApplicationSlot == DeliverySlot && (value.ApplicationSecret is null || value.SigningSecret is not null) ||
                value.ApplicationSlot == ApiTokenSlot && (value.Settings.Authentication is "password" or "certificate" && value.ApplicationSecret is null ||
                    value.Settings.Authentication == "certificate" && value.SigningSecret is null)) throw new InvalidDataException("Invalid application delivery references.");
            if (value.ApplicationSecret is { } application) references.Add(new(value.ApplicationSlot, Secret(application, value.ApplicationVersion!), SharedCredentialUse.ApplicationDelivery));
            if (value.SigningSecret is { } signing) references.Add(new(SigningKeySlot, Secret(signing, value.SigningVersion!), SharedCredentialUse.ApplicationDelivery));
            return new(ProviderKindId, new(1, $"{value.Settings.Host}:{value.Settings.Port}"), DeliveryProvider.ImplementationId, ShapeId, 1,
                JsonSerializer.Serialize(value, SharedDatabaseJson.Default.SharedDatabaseConfiguration), references);
        }
    }

    private static SecretRef Secret(string id, string version) => new(SecretId.Parse(id), SecretVersionId.Parse(version));

    private sealed class SharedDatabaseProviderAdapter(SharedDatabaseCodec codec, bool opaque = false) : IProviderDeclarationAdapter
    {
        public ProviderAdapterKey Key => DeliveryProvider;
        public IProviderConfigurationCodec Codec => codec;
        public IReadOnlyList<string> RequiredSecretSlots => opaque ? [SystemSlot] : [SystemSlot, DeliverySlot];
        public IReadOnlyList<string> AllowedSecretSlots => opaque ? [SystemSlot, ApiTokenSlot, SigningKeySlot] : [SystemSlot, DeliverySlot];
        public IReadOnlyDictionary<string, SharedCredentialUse> SharedCredentialSlots { get; } = opaque
            ? new Dictionary<string, SharedCredentialUse> { [SystemSlot] = SharedCredentialUse.SystemAccess, [ApiTokenSlot] = SharedCredentialUse.ApplicationDelivery, [SigningKeySlot] = SharedCredentialUse.ApplicationDelivery }
            : new Dictionary<string, SharedCredentialUse>
            {
                [SystemSlot] = SharedCredentialUse.SystemAccess,
                [DeliverySlot] = SharedCredentialUse.ApplicationDelivery
            };
        public object ParseProperties(JsonElement properties) =>
            properties.Deserialize(SharedDatabaseJson.Default.SharedDatabaseSettings) ?? throw new InvalidDataException();
        public object Bind(object properties, IReadOnlyDictionary<string, SecretRef> secrets)
        {
            var slot = opaque ? ApiTokenSlot : DeliverySlot;
            var application = secrets.GetValueOrDefault(slot);
            var signing = secrets.GetValueOrDefault(SigningKeySlot);
            return new SharedDatabaseConfiguration((SharedDatabaseSettings)properties, secrets[SystemSlot].SecretId.ToString(),
                secrets[SystemSlot].SecretVersionId.ToString(), application?.SecretId.ToString(), application?.SecretVersionId.ToString(),
                signing?.SecretId.ToString(), signing?.SecretVersionId.ToString(), slot);
        }
        public bool CanReplace(ProviderAdapterKey previous) => previous == Key;
        public bool Equivalent(object previous, object candidate) => Equals(previous, candidate);
        public bool SameEndpoint(object previous, object candidate) => ((SharedDatabaseConfiguration)previous).Settings with { Timeout = 0, Authentication = "" } == ((SharedDatabaseConfiguration)candidate).Settings with { Timeout = 0, Authentication = "" };
    }

    private sealed class SharedDatabasePreflight(SharedDatabaseCodec codec) : ProviderPreflightHandler<SharedDatabaseConfiguration>(codec)
    {
        public override IReadOnlyList<ProviderAdapterKey> Keys { get; } = [DeliveryProvider];
        public override ValueTask<ProviderPreflightResult> CheckTypedAsync(ProviderPreflightContext context,
            SharedDatabaseConfiguration configuration, CancellationToken token) =>
            ValueTask.FromResult(new ProviderPreflightResult(ProviderPreflightOutcome.Ready));
    }

    private static SharedApplicationDelivery? DeliveryCapabilities(SharedDatabaseOutput output)
    {
        var scopes = new List<SharedCredentialScope>();
        if (output.Secret is { } application && output.Version is { } version) scopes.Add(Scope(output, output.ApplicationSlot, Secret(application, version)));
        if (output.SigningSecret is { } signing && output.SigningVersion is { } signingVersion) scopes.Add(Scope(output, SigningKeySlot, Secret(signing, signingVersion)));
        return scopes.Count == 0 ? null : new(scopes);
    }

    private static SharedCredentialScope Scope(SharedDatabaseOutput output, string slot, SecretRef secret) =>
        new(EnvironmentRecordId.Parse(output.Environment), ProviderInstanceId.Parse(output.Provider),
            ProviderConfigurationRevisionNumber.Create(output.Revision), slot, SharedCredentialUse.ApplicationDelivery, secret);

    private sealed class SharedDatabaseEvidence(ResourceAcquisitionMode mode) : IResourceReferenceOutputContract
    {
        public DurableActionExecutionKey Producer => DeliveryAction(mode);
        public ExternalOperationOutputIdentity Identity => DeliveryOutput;

        public bool Validate(DurableOperationNode node, ExternalOperationOutput output) =>
            node.Action == Producer && DecodeInput(node) is { } input && DecodeSharedOutput(output) is { } database &&
            database.Name == input.Name && database.Oid != 0 && (input.ExistingOid is null || database.Oid == input.ExistingOid) &&
            database.Environment == node.References.Environment.ToString() && database.Provider == node.References.ProviderInstance.ToString() &&
            database.Revision == node.References.ConfigurationRevision.Value;

        public SharedApplicationDelivery? ExportApplicationDelivery(AcceptedOperation accepted, ExternalOperationOutput output,
            ManifestLocalId? accessProfile) =>
            accessProfile is null && Validate(accepted.Node, output) && DecodeSharedOutput(output) is { } database
                ? DeliveryCapabilities(database)
                : null;

        public ExternalOperationOutput? ProjectConnection(AcceptedOperation historical, ExternalOperationOutput output,
            ExactProviderResolution target, PreparedProviderConfiguration configuration, SecretRef? credential = null)
        {
            if (credential is not null || !Validate(historical.Node, output) || DecodeSharedOutput(output) is not { } original ||
                configuration.ProviderKindId != DeliveryProvider.ProviderKind || configuration.ShapeId != DeliveryProvider.ConfigurationContract ||
                configuration.ImplementationId != DeliveryProvider.ImplementationId) return null;
            var current = new SharedDatabaseCodec().DecodeTyped(configuration.PayloadJson);
            if (current.Settings.User != original.User) return null;
            var projected = original with
            {
                Host = current.Settings.Host,
                Port = current.Settings.Port,
                Revision = target.Configuration.Value,
                Secret = current.ApplicationSecret,
                Version = current.ApplicationVersion,
                Timeout = current.Settings.Timeout,
                SigningSecret = current.SigningSecret,
                SigningVersion = current.SigningVersion,
                ApplicationSlot = current.ApplicationSlot
            };
            return new(output.Contract, output.Key, JsonSerializer.Serialize(projected, SharedDatabaseJson.Default.SharedDatabaseOutput));
        }

        public SharedApplicationDelivery? ExportRefreshedApplicationDelivery(AcceptedOperation historical, ExternalOperationOutput original,
            ExternalOperationOutput effective, ExactProviderResolution target, ManifestLocalId? accessProfile) =>
            accessProfile is null && Validate(historical.Node, original) && DecodeSharedOutput(original) is { } before &&
            DecodeSharedOutput(effective) is { } next && next.Name == before.Name && next.Oid == before.Oid && next.User == before.User &&
            next.Environment == target.Environment.ToString() && next.Provider == target.Instance.ToString() && next.Revision == target.Configuration.Value
                ? DeliveryCapabilities(next) : null;

        public bool ValidateReferenceIdentities(AcceptedOperation accepted, IReadOnlyList<ProviderResourceReservation> identities) =>
            mode == ResourceAcquisitionMode.Reference && DecodeInput(accepted.Node) is { } input && identities.Count == 1 &&
            identities[0] == new ProviderResourceReservation(accepted.Provider.Instance, accepted.Inputs.Environment,
                accepted.Inputs.Revision.ApplicationRecordId, accepted.Node.ResourceId, "test.database", input.Name);

        public bool ValidateObservationEvidence(AcceptedOperation accepted, DurableActionPayload evidence) =>
            evidence.Format == "test.shared-database-observed/v1" &&
            Validate(accepted.Node, new(DeliveryOutput.Contract, DeliveryOutput.Key, evidence.Json));
    }

    private static SharedDatabaseInput? DecodeInput(DurableOperationNode node) => node.Input.Format == DeliveryFormat
        ? JsonSerializer.Deserialize(node.Input.Json, SharedDatabaseJson.Default.SharedDatabaseInput)
        : null;

    private sealed class SharedDatabaseImportPreparer(string name, Func<CancellationToken, Task<uint?>> observe, bool adopt = false) : IResourceAcquisitionPreparer
    {
        public string InputFormat => DeliveryFormat;
        public bool SupportsCredentialless => true;
        public bool SupportsMode(ResourceAcquisitionMode mode) => mode == ResourceAcquisitionMode.Reference || adopt && mode == ResourceAcquisitionMode.Adopt;

        public async ValueTask<ResourceAcquisitionPreparationResult> PrepareAsync(ResourceAcquisitionPreparationRequest request,
            IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources, CancellationToken token)
        {
            if (!resources.TryGetValue(Referenced, out var resource) || resource.Type != DeliveryType ||
                JsonSerializer.Deserialize(request.Input.Json, SharedDatabaseJson.Default.SharedDatabaseInput) != new SharedDatabaseInput(name))
                return new(ResourceAcquisitionPreparationStatus.InvalidInput);
            if (await observe(token) is not { } oid) return new(ResourceAcquisitionPreparationStatus.SecretUnavailable);
            var input = new DurableActionPayload(DeliveryFormat, JsonSerializer.Serialize(new SharedDatabaseInput(name, oid), SharedDatabaseJson.Default.SharedDatabaseInput));
            return new(ResourceAcquisitionPreparationStatus.Prepared,
                new(request.RequestId, request.Environment, request.Revision, null, new([new(Referenced, input)])) { Credentialless = true, Mode = request.Mode });
        }
    }

    private sealed class ImportedSharedDatabase(IServiceProvider services,
        Func<string, SharedCredentialScope, IServiceProvider, CancellationToken, Task<uint?>> observe, ResourceAcquisitionMode mode = ResourceAcquisitionMode.Reference,
        Action<ResourceObservationAcceptanceStatus>? adoptProbe = null)
        : SharedDatabaseAction(mode, services, observe, null, adoptProbe), IReadOnlyResourceObservationHandler, IDurableResourceNamingCompatibility
    {
        public bool SameNames(ResourceOperationInputs original, ResourceOperationInputs proposed) =>
            original.Owned.Provider.ResourceNaming() == proposed.Owned.Provider.ResourceNaming();

        public ProviderResourceReservation? PlannedName(ResourceOperationInputs inputs)
        {
            if (Key.Admission.Mode != ResourceAcquisitionMode.Adopt) return null;
            var payload = inputs.Owned.Acquisition.Input;
            if (payload?.Format != DeliveryFormat ||
                JsonSerializer.Deserialize(payload.Json, SharedDatabaseJson.Default.SharedDatabaseInput) is not { ExistingOid: not null } prepared)
                throw new InvalidDataException("An exact adopted database name is required.");
            return new(inputs.Owned.Provider.Instance, inputs.Environment, inputs.Revision.ApplicationRecordId,
                inputs.Resource, "test.database", prepared.Name);
        }
    }

    private class SharedDatabaseAction(ResourceAcquisitionMode mode, IServiceProvider services,
        Func<string, SharedCredentialScope, IServiceProvider, CancellationToken, Task<uint?>> observe,
        Func<string, CancellationToken, Task>? create, Action<ResourceObservationAcceptanceStatus>? adoptProbe = null)
        : DurableActionHandler<SharedDatabaseInput>, IResourceNamingPolicyHandler, IDurableResourceReusePolicy, IDurableResourceRetentionPolicy
    {
        public bool CanReuse(ResourceOperationInputs accepted, ResourceOperationInputs target, PreparedProviderConfiguration configuration) =>
            accepted.Owned.Declaration is var previous && target.Owned.Declaration is var next &&
            previous.Type == next.Type && previous.ProviderRef == next.ProviderRef && previous.DeletionPolicy == next.DeletionPolicy &&
            previous.Properties.Equals(next.Properties);
        public bool CanRetain(ResourceOperationInputs original, IReadOnlySet<ManifestLocalId> remainingMembers, PreparedProviderConfiguration configuration) =>
            remainingMembers.Count == 0 && original.Owned.Declaration.DeletionPolicy == ResourceDeletionPolicy.Retain;
        public override DurableActionExecutionKey Key => DeliveryAction(mode);
        public override string InputFormat => DeliveryFormat;
        public override JsonTypeInfo<SharedDatabaseInput> InputTypeInfo => SharedDatabaseJson.Default.SharedDatabaseInput;
        public override bool RequiresExternalOutput => true;
        public override ExternalOperationOutputIdentity OutputIdentity => DeliveryOutput;
        public bool SupportsNaming(ResourceNamingPolicy policy) => policy.Mode is "exact" or "prefixed";
        public override SharedDatabaseInput? Prepare(NormalizedResource resource, DurableActionInputReferences inputs) =>
            resource.Properties.Members.GetValueOrDefault("name") is ConfigurationString { Value: var name }
                ? new((inputs.Naming.Policy.Prefix ?? "") + name) : null;

        public override IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs)
        {
            var resourceId = inputs.Resource;
            var id = OperationId.Create(resourceId.Value + "-database");
            if (mode == ResourceAcquisitionMode.Provision) return [PrepareNode(id, inputs)];
            var provider = inputs.Owned.Provider;
            return [new(id, resourceId, Key, new(provider.Environment, provider.Instance, provider.Configuration, provider.Implementation.Value),
                inputs.Owned.Acquisition.Input!, []) { RequiresExternalOutput = true, RequiredOutput = OutputIdentity }];
        }

        public override async ValueTask<DurableExecutionResult> ExecuteTypedAsync(DurableOperation operation, SharedDatabaseInput? input, CancellationToken token)
        {
            Assert.NotNull(input);
            var outputs = services.GetRequiredService<IExternalOperationOutputs>();
            var configuration = (await services.GetRequiredService<IProviderConfigurationStore>().FindRevisionAsync<SharedDatabaseConfiguration>(
                operation.Environment, operation.ProviderInstance, operation.ConfigurationRevision, token))!.Configuration;
            var journal = services.GetRequiredService<IDurableOperationJournal>();
            if (create is not null && operation.State == DurableOperationState.Dispatching)
                return new(DurableExecutionOutcome.NeedsAttention, operation);
            var attempt = operation.AttemptId ?? Assert.IsType<DurableBeginAttemptResult.Started>(
                await journal.TryBeginAttemptAsync(operation.Key, DateTimeOffset.UtcNow, token)).AttemptId;
            if (operation.State != DurableOperationState.Dispatching)
                Assert.IsType<DurableMarkerResult.Committed>(await journal.TryCommitDispatchMarkerAsync(operation.Key, attempt, DateTimeOffset.UtcNow, token));
            if (create is not null)
            {
                try { await create(input.Name, token); }
                catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.DuplicateDatabase)
                {
                    Assert.True(await journal.TryFinalizeFailureAsync(operation.Key, attempt, DurableOperationState.Failed,
                        DurableOperationReason.Conflict, DateTimeOffset.UtcNow, token));
                    return new(DurableExecutionOutcome.Failed, await journal.FindAsync(operation.Key, token));
                }
                catch (IOException)
                {
                    Assert.True(await journal.TryFinalizeFailureAsync(operation.Key, attempt, DurableOperationState.NeedsAttention,
                        DurableOperationReason.UncertainAfterDispatch, DateTimeOffset.UtcNow, token));
                    return new(DurableExecutionOutcome.NeedsAttention, await journal.FindAsync(operation.Key, token));
                }
            }

            var oid = await observe(input.Name, new(operation.Environment, operation.ProviderInstance,
                operation.ConfigurationRevision, SystemSlot, SharedCredentialUse.SystemAccess,
                Secret(configuration.SystemSecret, configuration.SystemVersion)), services, token);
            if (oid is null || input.ExistingOid is { } exact && exact != oid)
                return new(DurableExecutionOutcome.InputUnavailable, operation);
            var settings = configuration.Settings;
            var accepted = new SharedDatabaseOutput(input.Name, oid.Value, settings.Host, settings.Port, settings.User,
                operation.Environment.ToString(), operation.ProviderInstance.ToString(), operation.ConfigurationRevision.Value,
                configuration.ApplicationSecret, configuration.ApplicationVersion, settings.Timeout, configuration.SigningSecret, configuration.SigningVersion, configuration.ApplicationSlot);
            var payload = JsonSerializer.Serialize(accepted, SharedDatabaseJson.Default.SharedDatabaseOutput);
            var output = new ExternalOperationOutput(DeliveryOutput.Contract, DeliveryOutput.Key, payload);
            if (mode == ResourceAcquisitionMode.Provision)
                Assert.True(await outputs.CompleteAsync(operation.Key, attempt, output, DateTimeOffset.UtcNow, token));
            else
            {
                var acceptance = services.GetRequiredService<IResourceObservationAcceptance>();
                var request = new ResourceObservationAcceptance([new(operation.Key, attempt, output)], [],
                    [new(operation.ProviderInstance, operation.Environment, operation.Application, operation.Node.ResourceId, "test.database", input.Name)],
                    new("test.shared-database-observed/v1", payload));
                if (mode == ResourceAcquisitionMode.Adopt)
                {
                    var missing = await acceptance.CompleteAsync(request with { Reservations = [] }, DateTimeOffset.UtcNow, token);
                    adoptProbe?.Invoke(missing.Status);
                    Assert.Equal(ResourceObservationAcceptanceStatus.InputUnavailable, missing.Status);
                    await using var catalog = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync(token);
                    var deployment = Guid.Parse(operation.Key.DeploymentId.ToString());
                    Assert.False(await catalog.ResourceObservationReceipts.AsNoTracking().AnyAsync(row => row.Deployment == deployment, token));
                    Assert.False(await catalog.OperationOutputs.AsNoTracking().AnyAsync(row => row.DeploymentId == deployment, token));
                }
                var confirmation = await acceptance.CompleteAsync(request, DateTimeOffset.UtcNow, token);
                Assert.True(confirmation.IsSuccess, confirmation.Status.ToString());
            }
            return new(DurableExecutionOutcome.Succeeded, await journal.FindAsync(operation.Key, token));
        }
    }

    private static async Task<uint?> ObserveSharedDatabaseAsync(NpgsqlConnectionStringBuilder source, string name, string login,
        SharedCredentialScope scope, IServiceProvider services, CancellationToken token, string? expectedOwner = null)
    {
        using var material = await services.GetRequiredService<ISharedCredentialSystemAccess>().ResolveAsync(scope, 128, token);
        if (material is null) return null;
        var bytes = material.CopyBytes();
        try
        {
            var config = new NpgsqlConnectionStringBuilder(source.ConnectionString)
            { Database = name, Username = login, Password = Encoding.UTF8.GetString(bytes), Pooling = false };
            await using var connection = new NpgsqlConnection(config.ConnectionString);
            await connection.OpenAsync(token);
            await using var command = new NpgsqlCommand(expectedOwner is null
                ? "SELECT oid FROM pg_database WHERE datname=current_database()"
                : "SELECT d.oid FROM pg_database d JOIN pg_roles r ON r.oid=d.datdba WHERE d.datname=current_database() AND r.rolname=$1", connection);
            if (expectedOwner is not null) command.Parameters.AddWithValue(expectedOwner);
            return (uint?)await command.ExecuteScalarAsync(token);
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
    }

    private static void ConfigureSharedDatabaseAdapter<T>(IServiceCollection services, string existingDatabase, Func<SharedCredentialScope> systemScope,
        Func<string, SharedCredentialScope, IServiceProvider, CancellationToken, Task<uint?>> observe, Func<string, CancellationToken, Task> create,
        T rendering, bool opaque = false, Action<ResourceObservationAcceptanceStatus>? adoptProbe = null)
        where T : class, IConfigurationRenderer, IConfigurationFormatter, IConfigurationResolutionBinding
    {
        var codec = new SharedDatabaseCodec();
        var options = opaque ? OpaqueOptions : """{"type":"object","properties":{"timeout":{"type":"integer","minimum":1,"maximum":30}},"additionalProperties":false}""";
        services.AddSingleton(new ResourceTypeDefinition(DeliveryType, """{"type":"object","properties":{"name":{"type":"string"}},"required":["name"],"additionalProperties":false}""", options));
        services.AddSingleton(new OutputContractDefinition(OutputContractId.Create(DeliveryOutput.Contract), opaque ? options : "{}"));
        services.AddSingleton<IProviderConfigurationCodec>(codec);
        services.AddSingleton<IProviderDeclarationAdapter>(new SharedDatabaseProviderAdapter(codec, opaque));
        services.AddSingleton<IProviderPreflightHandler>(new SharedDatabasePreflight(codec));
        services.AddSingleton<IResourceAcquisitionPreparer>(sp => new SharedDatabaseImportPreparer(existingDatabase,
            token => observe(existingDatabase, systemScope(), sp, token), opaque));
        foreach (var mode in opaque ? new[] { ResourceAcquisitionMode.Provision, ResourceAcquisitionMode.Reference, ResourceAcquisitionMode.Adopt }
            : new[] { ResourceAcquisitionMode.Provision, ResourceAcquisitionMode.Reference })
        {
            services.AddSingleton<IDurableActionAdmissionHandler>(sp => mode == ResourceAcquisitionMode.Provision
                ? new SharedDatabaseAction(mode, sp, observe, create) : new ImportedSharedDatabase(sp, observe, mode, adoptProbe));
            services.AddSingleton<IDurableActionHandler>(sp => mode == ResourceAcquisitionMode.Provision
                ? new SharedDatabaseAction(mode, sp, observe, create) : new ImportedSharedDatabase(sp, observe, mode, adoptProbe));
            services.AddSingleton<IExternalOperationOutputContract>(new SharedDatabaseEvidence(mode));
        }
        services.AddSingleton<ConfigurationRendererContract>(opaque ? new OpaqueRendererContract() : new SharedDatabaseRendererContract());
        services.AddSingleton<ConfigurationFormatterContract>(opaque ? new OpaqueFormatterContract() : new SharedDatabaseFormatterContract());
        services.AddSingleton(new ConfigurationFormatterImplementation(DeliveryImplementation, DeliveryFormatter));
        services.AddSingleton<IConfigurationRenderer>(rendering);
        services.AddSingleton<IConfigurationFormatter>(rendering);
        services.AddSingleton<IConfigurationResolutionBinding>(rendering);
    }

    private sealed class SharedDatabaseMaterialReads : DbCommandInterceptor
    {
        public int Count;
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.Contains("secret_payloads", StringComparison.OrdinalIgnoreCase)) Interlocked.Increment(ref Count);
            return ValueTask.FromResult(result);
        }
    }

    // This controls the already-authenticated runtime document boundary only. The actual
    // immutable catalog artifact, shared-use decision and formatter stay in production code.
    private sealed class SharedDatabaseRuntime(SharedCredentialScope scope) : IRuntimeIdentityStore, IRuntimeAuthenticator, IRuntimeConfigurationStore
    {
        private readonly RuntimeTrust trust = new(Guid.NewGuid(), Guid.NewGuid(), Guid.Parse(scope.Environment.ToString()), Guid.NewGuid(),
            Guid.Parse(scope.Provider.ToString()), scope.Revision.Value, "test-impl", "test-provider/v1", "test-config/v1", 1, "{}",
            "test-auth", "test-audience", "test-identity/v1", 1, "{}", "test-inventory/v1", 1, "{}", false);
        public Guid Binding => trust.Binding;
        public RuntimeAuthenticatorContract Contract => new(trust.Authenticator, trust.Contract, trust.Format,
            trust.ProviderKind, trust.ConfigurationShape, trust.ConfigurationFormat, trust.Implementation);
        public Dictionary<ConfigurationDocumentRevisionId, ConfigurationDeliveryArtifact> Documents { get; } = [];
        public ValueTask<RuntimeTrust?> ReadAsync(Guid binding, CancellationToken token) => ValueTask.FromResult(binding == trust.Binding ? trust : null);
        public ValueTask<bool> IsCurrentAsync(RuntimeTrust expected, CancellationToken token) => ValueTask.FromResult(expected == trust);
        public bool Validate(RuntimeTrust value) => value == trust;
        public ValueTask<RuntimeAuthenticationOutcome> AuthenticateAsync(RuntimeTrust value, ReadOnlyMemory<byte> credential, CancellationToken token) =>
            ValueTask.FromResult(credential.Span.SequenceEqual("scoped-fixture-runtime-token"u8)
                ? RuntimeAuthenticationOutcome.Authenticated : RuntimeAuthenticationOutcome.Unauthenticated);

        public ValueTask<RuntimeConfigurationAuthority?> AuthorizeAsync(RuntimeAuthenticatedContext identity,
            ConfigurationDocumentRevisionId revision, CancellationToken token)
        {
            if (identity.Binding != trust.Binding || identity.Environment != trust.Environment ||
                !Documents.TryGetValue(revision, out var artifact)) return ValueTask.FromResult<RuntimeConfigurationAuthority?>(null);
            var metadata = artifact.Revision.Metadata;
            return ValueTask.FromResult<RuntimeConfigurationAuthority?>(new(identity, trust.Installation, revision, metadata.Target,
                Guid.Parse(metadata.Revision.ApplicationRecordId.ToString()), Guid.Parse(metadata.Plan.ToString()),
                metadata.Revision.RevisionNumber.Value, metadata.Fingerprint, metadata.FrozenInputFingerprint, trust.ManagedWorkload));
        }

        public ValueTask<ConfigurationDeliveryArtifact?> ReadAsync(RuntimeConfigurationAuthority authority, CancellationToken token)
        {
            authority.Consume();
            return ValueTask.FromResult(Documents.GetValueOrDefault(authority.Revision));
        }
    }

    [Fact]
    public async Task Public_shared_database_delivery_formats_confirmed_import_and_provision_with_same_real_account()
    {
        var catalog = await CreateDatabaseAsync("shared_delivery_catalog_");
        var imported = new NpgsqlConnectionStringBuilder(await CreateDatabaseAsync("shared_delivery_source_"));
        var suffix = Guid.NewGuid().ToString("N")[..12];
        var user = "delivery_" + suffix;
        var provisioned = "owned_orders_" + suffix;
        var occupied = "owned_occupied_" + suffix;
        var uncertain = "owned_uncertain_" + suffix;
        var password = "test;" + Guid.NewGuid().ToString("N") + "='" + (char)34;
        var args = new[] { "--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
        var rendering = new SharedDatabaseRendering();
        var materialReads = new SharedDatabaseMaterialReads();
        SharedCredentialScope? systemScope = null;
        var externalChecks = 0;
        var unconfirmed = new List<DurableCommitSummary>();

        async Task<string?> ImportedStateAsync()
        {
            await using var verify = new NpgsqlConnection(imported.ConnectionString);
            await verify.OpenAsync();
            return (string?)await new NpgsqlCommand("""
                SELECT d.oid::text || ':' || d.datdba::text || ':' || coalesce(d.datacl::text, '') || ':' ||
                    c.oid::text || ':' || c.relowner::text || ':' || coalesce(c.relacl::text, '') || ':' || t.value::text
                FROM pg_database d CROSS JOIN pg_class c CROSS JOIN sample_owned t
                WHERE d.datname=current_database() AND c.oid='sample_owned'::regclass
                """, verify).ExecuteScalarAsync();
        }
        var dispatchedCreates = 0;

        await using var administrator = new NpgsqlConnection(fixture.ConnectionString);
        await administrator.OpenAsync();
        await using (var role = new NpgsqlCommand($"CREATE ROLE \"{user}\" LOGIN PASSWORD '{password.Replace("'", "''", StringComparison.Ordinal)}'", administrator))
            await role.ExecuteNonQueryAsync();

        try
        {
            await using (var source = new NpgsqlConnection(imported.ConnectionString))
            {
                await source.OpenAsync();
                await new NpgsqlCommand("CREATE TABLE sample_owned (value integer NOT NULL); INSERT INTO sample_owned VALUES (42)", source).ExecuteNonQueryAsync();
            }
            var original = Assert.IsType<string>(await ImportedStateAsync());
            await new NpgsqlCommand($"CREATE DATABASE \"{occupied}\"", administrator).ExecuteNonQueryAsync();
            Task<uint?> Observe(string name, SharedCredentialScope scope, IServiceProvider services, CancellationToken token)
            {
                Interlocked.Increment(ref externalChecks);
                return ObserveSharedDatabaseAsync(imported, name, user, scope, services, token);
            }

            async Task Create(string name, CancellationToken token)
            {
                Assert.Contains(name, new[] { provisioned, occupied, uncertain });
                Interlocked.Increment(ref dispatchedCreates);
                await new NpgsqlCommand($"CREATE DATABASE \"{name}\"", administrator).ExecuteNonQueryAsync(token);
                if (name == uncertain) throw new IOException("Synthetic interruption after external create.");
            }

            void Compose(IServiceCollection services)
            {
                ConfigureSharedDatabaseAdapter(services, imported.Database!, () => systemScope!, Observe, Create, rendering);
                services.AddDbContextFactory<ManifestCatalogDbContext>(o => o.AddInterceptors(materialReads));
            }

            var grants = new List<(string Application, string Database, ConfigurationAccessReply Grant, DurableCommitSummary Commit)>();
            string credential;
            SharedCredentialScope applicationScope;
            await using (var host = OperatorHostApplication.Build(args, Compose))
            {
                await host.Services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                credential = OperatorTestCredentials.Credential(host.Urls.Single());
                var env = await client.CreateEnvironmentAsync(new() { Name = "pilot" });
                var secret = await client.CreateSecretAsync(new()
                {
                    Environment = "pilot",
                    Name = "shared",
                    Purpose = "SharedApplicationCredential",
                    RequestId = Guid.NewGuid().ToString("D"),
                    Material = ByteString.CopyFromUtf8(password)
                });
                Assert.Equal(SecretStatus.Created, secret.Status);
                var providerJson = JsonNode.Parse("""
                    {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"shared","environment":"pilot"},"spec":{
                    "revision":1,"providerKind":"test.shared-database/v1","configurationContract":"test.shared-database-config/v1",
                    "implementationId":"test.shared-database/v1","properties":{},
                    "secretRefs":{"system":{"secretName":"shared","version":1},"application":{"secretName":"shared","version":1}}}}
                    """u8)!;
                providerJson["spec"]!["properties"] = JsonSerializer.SerializeToNode(new SharedDatabaseSettings(imported.Host!, imported.Port, user), SharedDatabaseJson.Default.SharedDatabaseSettings);
                var provider = await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(providerJson.ToJsonString()) });
                Assert.Equal(ProviderStatus.Created, provider.Status);
                var reference = Secret(secret.Secret.SecretId, Assert.Single(secret.Secret.Versions).VersionId);
                systemScope = new(EnvironmentRecordId.Parse(env.Environment.RecordId), ProviderInstanceId.Parse(provider.Provider.InstanceId),
                    ProviderConfigurationRevisionNumber.Create(1), SystemSlot, SharedCredentialUse.SystemAccess, reference);
                applicationScope = systemScope with { Slot = DeliverySlot, Use = SharedCredentialUse.ApplicationDelivery };
                Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
                { Environment = "pilot", Alias = "shared.primary", ExpectedAbsent = true, Target = new() { Name = "shared", Revision = 1 } })).Status);
                Assert.Equal(ResourceNamingStatus.Created, (await client.CreateResourceNamingAsync(new()
                {
                    Reference = new() { Environment = "pilot", Name = "isolated", Revision = 1 },
                    DeclarationJson = """{"mode":"prefixed","prefix":"owned_"}"""
                })).Status);
                var naming = await client.SelectResourceNamingAsync(new()
                {
                    Binding = new() { Environment = "pilot", Alias = "shared.primary" },
                    Name = "isolated",
                    Revision = 1,
                    ExpectedProviderInstanceId = provider.Provider.InstanceId,
                    ExpectedConfigurationRevision = 1,
                    ExpectedAbsence = true
                });
                Assert.Equal(ResourceNamingStatus.Changed, naming.Status);

                foreach (var (application, logical, actual, importing, expected) in new[]
                {
                    ("database-import", "portable", imported.Database!, true, GenerationExecutionStatus.Succeeded),
                    ("database-provision", "orders_" + suffix, provisioned, false, GenerationExecutionStatus.Succeeded),
                    ("database-occupied", "occupied_" + suffix, occupied, false, GenerationExecutionStatus.Failed),
                    ("database-uncertain", "uncertain_" + suffix, uncertain, false, GenerationExecutionStatus.NeedsAttention)
                })
                {
                    var manifest = JsonNode.Parse("""
                        {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"placeholder"},"spec":{
                        "resources":{"referenced":{"type":"test.shared-database/v1","providerRef":"shared.primary","properties":{"name":"placeholder"}}},
                        "components":{"api":{"documents":{"settings":{"fileName":"appsettings.json","format":"json","template":{}}},
                        "bindings":{"database":{"target":{"kind":"local-resource","resourceRef":"referenced"},"options":{"timeout":8},
                        "documentProjections":[{"documentRef":"settings","path":"/ConnectionString","rendererRef":"test.shared-database/v1"}]}}}}}}}
                        """u8)!;
                    manifest["manifest"]!["metadata"]!["id"] = application;
                    manifest["manifest"]!["spec"]!["resources"]!["referenced"]!["properties"]!["name"] = logical;
                    var importedManifest = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(manifest.ToJsonString()) });
                    Assert.Equal(ImportReply.OutcomeOneofCase.Created, importedManifest.OutcomeCase);
                    var request = new CreatePlanRequest
                    {
                        EnvironmentId = "pilot",
                        Reference = importedManifest.Created.Revision.Reference,
                        Precondition = PlanningPrecondition.ExpectedAbsence
                    };
                    if (importing)
                    {
                        var group = new PlanAcquisitionGroup
                        {
                            Credentialless = true,
                            Input = new() { Format = DeliveryFormat, Json = JsonSerializer.Serialize(new SharedDatabaseInput(actual), SharedDatabaseJson.Default.SharedDatabaseInput) }
                        };
                        group.Resources.Add(Referenced.Value);
                        request.Acquisitions = new();
                        request.Acquisitions.ReferenceGroups.Add(group);
                    }

                    var plan = await client.CreatePlanAsync(request);
                    Assert.Equal(PlanningStatus.Planned, plan.Status);
                    Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId })).Status);
                    var accepted = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
                    Assert.Equal(CommitStatus.Committed, accepted.Status);
                    var commit = accepted.Commit;
                    var selector = new ConfigurationDocumentRequest
                    {
                        Environment = "pilot",
                        ApplicationId = application,
                        Generation = commit.Generation,
                        ComponentId = "api",
                        DocumentId = "settings"
                    };
                    Assert.Equal(ConfigurationDocumentStatus.NotApplied, (await client.MaterializeConfigurationAsync(selector)).Status);
                    var result = await client.ExecuteGenerationAsync(new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation });
                    Assert.Equal(expected, result.Status);
                    if (expected != GenerationExecutionStatus.Succeeded)
                    {
                        unconfirmed.Add(commit);
                        Assert.Equal(ConfigurationDocumentStatus.NotApplied, (await client.MaterializeConfigurationAsync(selector)).Status);
                        continue;
                    }
                    var document = await client.MaterializeConfigurationAsync(selector);
                    Assert.Equal(ConfigurationDocumentStatus.Created, document.Status);
                    var preview = await client.PreviewConfigurationAsync(selector);
                    Assert.False(preview.PreviewJson.ToStringUtf8().Contains(password, StringComparison.Ordinal), "Preview contained synthetic material.");
                    using var json = JsonDocument.Parse(preview.PreviewJson.Memory);
                    Assert.Equal("/ConnectionString", Assert.Single(json.RootElement.GetProperty("redactedPaths"u8).EnumerateArray()).GetString());
                    var grant = await client.CreateConfigurationAccessAsync(new() { Selector = selector });
                    Assert.Equal(ConfigurationAccessStatus.Created, grant.Status);
                    grants.Add((application, actual, grant, commit));
                }
                var dependencies = await client.GetSharedCredentialBindingsAsync(new()
                { Environment = "pilot", ProviderInstanceId = provider.Provider.InstanceId, Revision = 1 });
                Assert.Equal(2, dependencies.Bindings.Single(x => x.Use == "ApplicationDelivery").Dependencies.Count);
                Assert.Empty(dependencies.Bindings.Single(x => x.Use == "SystemAccess").Dependencies);
                Assert.Equal(ResourceNamingStatus.Created, (await client.CreateResourceNamingAsync(new()
                {
                    Reference = new() { Environment = "pilot", Name = "isolated", Revision = 2 },
                    DeclarationJson = """{"mode":"prefixed","prefix":"different_"}"""
                })).Status);
                Assert.Equal(ResourceNamingStatus.Changed, (await client.SelectResourceNamingAsync(new()
                {
                    Binding = new() { Environment = "pilot", Alias = "shared.primary" },
                    Name = "isolated",
                    Revision = 2,
                    ExpectedProviderInstanceId = provider.Provider.InstanceId,
                    ExpectedConfigurationRevision = 1,
                    ExpectedToken = naming.Token
                })).Status);
                await using (var db = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                {
                    var uses = await db.ConfigurationSharedUses.AsNoTracking().ToArrayAsync();
                    var associations = uses.Select(x => x.Association).ToArray();
                    var origins = await db.ResourceManagement.AsNoTracking().Where(x => associations.Contains(x.Id)).Select(x => x.Origin).ToArrayAsync();
                    Assert.Equal(new[] { ResourceOrigin.Provisioned, ResourceOrigin.Referenced }, origins.Order());
                    foreach (var json in await db.ConfigurationDocuments.AsNoTracking().Select(x => x.Payload).ToArrayAsync())
                        Assert.False(json.Contains(password, StringComparison.Ordinal), "Artifact contained synthetic material.");
                    foreach (var json in await db.OperationOutputs.AsNoTracking().Select(x => x.Payload).ToArrayAsync())
                        Assert.False(json.Contains(password, StringComparison.Ordinal), "Operation output contained synthetic material.");
                }
                await host.StopAsync();
            }

            Assert.Equal(3, dispatchedCreates);
            Assert.Equal(original, await ImportedStateAsync());
            Assert.Equal(0, rendering.Calls);
            var priorChecks = externalChecks;
            var runtime = new SharedDatabaseRuntime(applicationScope);
            await using (var restarted = OperatorHostApplication.Build(args, services =>
            {
                Compose(services);
                services.RemoveAll<IRuntimeIdentityStore>().AddSingleton<IRuntimeIdentityStore>(runtime);
                services.RemoveAll<IRuntimeAuthenticator>().AddSingleton<IRuntimeAuthenticator>(runtime);
                services.RemoveAll<IRuntimeConfigurationStore>().AddSingleton<IRuntimeConfigurationStore>(runtime);
            }))
            {
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
                using var channel = GrpcChannel.ForAddress(restarted.Urls.Single());
                var client = OperatorTestCredentials.Client(channel, credential);
                var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
                foreach (var commit in unconfirmed)
                {
                    var replay = await client.ExecuteGenerationAsync(new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation });
                    Assert.NotEqual(GenerationExecutionStatus.Succeeded, replay.Status);
                }
                Metadata runtimeHeaders = new() { { "authorization", "Bearer scoped-fixture-runtime-token" } };
                DeliverRuntimeConfigurationRequest RuntimeRequest(ConfigurationAccessReply grant) =>
                    new() { BindingId = runtime.Binding.ToString(), RevisionId = grant.Grant.Document.RevisionId };
                var crossDocument = await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverAsync(
                    new() { RevisionId = grants[1].Grant.Grant.Document.RevisionId },
                    new Metadata { { "authorization", "Bearer " + grants[0].Grant.Credential } }));
                Assert.Equal(StatusCode.PermissionDenied, crossDocument.StatusCode);
                foreach (var (_, database, grant, commit) in grants)
                {
                    Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, (await client.ExecuteGenerationAsync(
                        new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation })).Status);
                    var revision = ConfigurationDocumentRevisionId.Parse(grant.Grant.Document.RevisionId);
                    var authorized = await restarted.Services.GetRequiredService<IConfigurationAccessStore>().AuthorizeAsync(grant.Credential, revision, default);
                    Assert.NotNull(authorized);
                    var artifact = await restarted.Services.GetRequiredService<IConfigurationDeliveryDocumentStore>().ReadAsync(authorized, default);
                    Assert.NotNull(artifact);
                    runtime.Documents.Add(revision, artifact);
                    var request = new DeliverConfigurationRequest { RevisionId = grant.Grant.Document.RevisionId };
                    var headers = new Metadata { { "authorization", "Bearer " + grant.Credential } };
                    var beforeDenied = materialReads.Count;
                    foreach (var substitute in new Func<SharedCredentialScope, SharedCredentialScope>[]
                    {
                        x => x with { Provider = ProviderInstanceId.New() },
                        x => x with { Revision = ProviderConfigurationRevisionNumber.Create(2) },
                        x => x with { Reference = new(x.Reference.SecretId, SecretVersionId.New()) }
                    })
                    {
                        rendering.ChangeScope = substitute;
                        var denied = await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverAsync(request, headers));
                        Assert.Contains(denied.StatusCode, new[] { StatusCode.PermissionDenied, StatusCode.FailedPrecondition });
                    }
                    rendering.ChangeScope = null;
                    Assert.Equal(beforeDenied, materialReads.Count);
                    var received = await delivery.DeliverAsync(request, headers);
                    var viaRuntime = await delivery.DeliverRuntimeAsync(RuntimeRequest(grant), runtimeHeaders);
                    Assert.True(received.Json.Equals(viaRuntime.Json), "Static and runtime routes returned different configuration.");
                    using var json = JsonDocument.Parse(received.Json.Memory);
                    var builder = new NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("ConnectionString"u8).GetString());
                    Assert.Equal(database, builder.Database);
                    Assert.Equal(user, builder.Username);
                    Assert.True(builder.Password == password, "Typed driver round-trip did not preserve the synthetic credential.");
                    Assert.Equal(8, builder.Timeout);
                    await using var connection = new NpgsqlConnection(builder.ConnectionString);
                    await connection.OpenAsync();
                    Assert.Equal(database, await new NpgsqlCommand("SELECT current_database()", connection).ExecuteScalarAsync());
                }
                Assert.Equal(priorChecks, externalChecks);
                Assert.Equal(4, rendering.Calls);
                Assert.Equal(SharedCredentialRevocationOutcome.Revoked, await restarted.Services.GetRequiredService<ISharedCredentialAdministration>()
                    .RevokeAsync(applicationScope, "test-revoker", default));
                var beforeRevoked = materialReads.Count;
                foreach (var (_, _, grant, _) in grants)
                {
                    var denied = await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverAsync(
                        new() { RevisionId = grant.Grant.Document.RevisionId }, new Metadata { { "authorization", "Bearer " + grant.Credential } }));
                    Assert.Equal(StatusCode.PermissionDenied, denied.StatusCode);
                    var runtimeDenied = await Assert.ThrowsAsync<RpcException>(async () =>
                        await delivery.DeliverRuntimeAsync(RuntimeRequest(grant), runtimeHeaders));
                    Assert.Equal(StatusCode.PermissionDenied, runtimeDenied.StatusCode);
                }
                Assert.Equal(4, rendering.Calls);
                Assert.Equal(beforeRevoked, materialReads.Count);
                await restarted.StopAsync();
            }

            Assert.Equal(3, dispatchedCreates);
            Assert.Equal(original, await ImportedStateAsync());
        }
        finally
        {
            foreach (var name in new[] { provisioned, occupied, uncertain })
                await new NpgsqlCommand($"DROP DATABASE IF EXISTS \"{name}\"", administrator).ExecuteNonQueryAsync();
            await new NpgsqlCommand($"DROP ROLE \"{user}\"", administrator).ExecuteNonQueryAsync();
        }
    }

}
