using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;

namespace Haby.PostgreSql;

/// <summary>Exact observed identities supplied through the separate import intent. No credential material.</summary>
public sealed record PostgreSqlExistingPairInput(string DatabaseResource, string LoginResource, string DatabaseName,
    uint DatabaseOid, string LoginName, uint LoginOid, string Schema, uint SchemaOid, uint PublicSchemaOid);
internal sealed record PostgreSqlExistingPairActionInput(PostgreSqlExistingPairInput Pair, Guid Staged,
    string Secret, string Version);

public static class PostgreSqlExistingPairContracts
{
    internal const string ActionFormat = "haby.postgresql.import-pair-action/v1";
    public static DurableActionExecutionKey DatabaseFor(ResourceAcquisitionMode mode) => new(PostgreSqlDatabaseCreateAction.RegistrationKey.Admission with
    { Mode = mode }, OperationContractId.Create(mode switch
    {
        ResourceAcquisitionMode.Reference => "postgresql.database.reference/v1",
        ResourceAcquisitionMode.Adopt => "postgresql.database.adopt/v1",
        _ => throw new ArgumentOutOfRangeException(nameof(mode))
    }));
    public static DurableActionExecutionKey LoginFor(ResourceAcquisitionMode mode) => new(DatabaseFor(mode).Admission with { ResourceContract = PostgreSqlApplicationLoginContract.Id },
        OperationContractId.Create(mode == ResourceAcquisitionMode.Reference ? "postgresql.application-login.reference/v1" : "postgresql.application-login.adopt/v1"));
    internal static bool IsLogin(DurableActionExecutionKey key) => key.Admission.Mode is ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Adopt &&
        key == LoginFor(key.Admission.Mode);

    internal static bool ValidPair(PostgreSqlExistingPairInput? value)
    {
        try
        {
            return value is not null && value.DatabaseOid != 0 && value.LoginOid != 0 && value.SchemaOid != 0 && value.PublicSchemaOid != 0 &&
                value.DatabaseResource != value.LoginResource && PostgreSqlDatabaseGateway.SafeDatabase.IsMatch(value.DatabaseName) &&
                PostgreSqlResourceNaming.ValidExistingRoleName(value.LoginName) && PostgreSqlApplicationLoginContract.ValidSchema(value.Schema) &&
                ManifestLocalId.Create(value.DatabaseResource) is not null && ManifestLocalId.Create(value.LoginResource) is not null;
        }
        catch (ArgumentException) { return false; }
    }
    internal static PostgreSqlExistingPairActionInput? Decode(DurableOperationNode node)
    {
        var mode = node.Action.Admission.Mode;
        if (mode is not (ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Adopt) ||
            (node.Action != DatabaseFor(mode) && node.Action != LoginFor(mode)) || node.Input.Format != ActionFormat || node.Dependencies.Count != 0 ||
            node.OutputReferences.Count != 0) return null;
        try
        {
            var input = JsonSerializer.Deserialize(node.Input.Json, PostgreSqlExistingPairJsonContext.Default.PostgreSqlExistingPairActionInput);
            if (input is null || !ValidPair(input.Pair) || input.Staged == Guid.Empty) return null;
            _ = SecretId.Parse(input.Secret); _ = SecretVersionId.Parse(input.Version);
            return node.Action == DatabaseFor(mode) && node.ResourceId.Value == input.Pair.DatabaseResource && node.Id.Value == input.Pair.DatabaseResource + "-import" ||
                node.Action == LoginFor(mode) && node.ResourceId.Value == input.Pair.LoginResource && node.Id.Value == input.Pair.LoginResource + "-access" ? input : null;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException) { return null; }
    }

    internal static SecretRef Reference(PostgreSqlExistingPairActionInput input) => new(SecretId.Parse(input.Secret), SecretVersionId.Parse(input.Version));
}

public sealed class PostgreSqlExistingPairAdmission(ResourceTypeId type, ResourceAcquisitionMode mode) : IDurableActionAdmissionHandler, IDurableResourcePlanComposer,
    IDurableResourceReusePolicy, IDurableResourceRetentionPolicy, IDurableResourceNamingCompatibility, IResourceNamingPolicyHandler
{
    public DurableActionExecutionKey Key => type == PostgreSqlDatabaseContract.Id ? PostgreSqlExistingPairContracts.DatabaseFor(mode) : PostgreSqlExistingPairContracts.LoginFor(mode);
    public bool SupportsNaming(ResourceNamingPolicy policy) => PostgreSqlResourceNaming.Supports(policy);
    public ProviderResourceReservation? PlannedName(ResourceOperationInputs inputs)
    {
        var pair = Prepare(inputs)?.Pair ?? throw new InvalidDataException("An exact existing pair name is unavailable.");
        return type == PostgreSqlDatabaseContract.Id
            ? PostgreSqlResourceNaming.Claim(inputs, PostgreSqlResourceNaming.DatabaseReservationNamespace, pair.DatabaseName)
            : PostgreSqlResourceNaming.Claim(inputs, PostgreSqlApplicationLoginAction.RoleReservationNamespace, pair.LoginName);
    }

    public bool SameNames(ResourceOperationInputs original, ResourceOperationInputs proposed) =>
        original.Owned.Provider.ResourceNaming() == proposed.Owned.Provider.ResourceNaming();
    public bool Validate(ResourceOperationInputs inputs) => false;
    public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs) =>
        throw new InvalidDataException("Complete pair composition is required.");

    internal static PostgreSqlExistingPairActionInput? Prepare(ResourceOperationInputs inputs)
    {
        if (inputs.Owned.Acquisition.GroupId is not { } request || inputs.Members.Count != 2 ||
            inputs.Members.Values.Any(member => member.Acquisition is not { Input: not null } acquisition ||
                acquisition.Mode != inputs.Owned.Acquisition.Mode || acquisition.Mode == ResourceAcquisitionMode.Provision || acquisition.GroupId != request)) return null;
        var pair = PostgreSqlExistingPairPreparer.Decode(inputs.Owned.Acquisition.Input!)?.Pair;
        if (pair is null || inputs.Members.Values.Any(member =>
            PostgreSqlExistingPairPreparer.Decode(member.Acquisition.Input!)?.Pair != pair ||
            !PostgreSqlExistingPairPreparer.Matches(member.Acquisition.Input!, member.Provider))) return null;
        if (!inputs.Members.TryGetValue(ManifestLocalId.Create(pair.DatabaseResource), out var database) ||
            !inputs.Members.TryGetValue(ManifestLocalId.Create(pair.LoginResource), out var login) ||
            database.Declaration.Type != PostgreSqlDatabaseContract.Id || login.Declaration.Type != PostgreSqlApplicationLoginContract.Id ||
            PostgreSqlDatabaseCreateValidation.Name(database.Declaration) is null ||
            PostgreSqlApplicationLoginContract.Parse(login.Declaration.Properties) is not { } properties ||
            properties.DatabaseRef != pair.DatabaseResource || properties.Schema != pair.Schema ||
            database.Provider.Alias != login.Provider.Alias || database.Provider.Instance != login.Provider.Instance ||
            database.Provider.Configuration != login.Provider.Configuration ||
            database.Provider.Implementation != login.Provider.Implementation ||
            database.Acquisition.Credential is not null || login.Acquisition.Credential is not { } credential) return null;
        return new(pair, credential.Id, credential.Reference.SecretId.ToString(), credential.Reference.SecretVersionId.ToString());
    }

    public bool Validate(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) =>
        inputs.Owned.Declaration.Type == type && inputs.Owned.Acquisition.Mode == mode && configuration.ProviderKindId == PostgreSqlProviderConfigurationCodec.Kind &&
        Prepare(inputs) is not null;

    public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration)
    {
        var input = Prepare(inputs) ?? throw new InvalidDataException("Unsupported existing pair acquisition.");
        var resource = inputs.Resource;
        var provider = inputs.Owned.Provider;
        return [new(OperationId.Create(resource.Value + (type == PostgreSqlDatabaseContract.Id ? "-import" : "-access")), resource, Key,
            new(provider.Environment, provider.Instance, provider.Configuration, provider.Implementation.Value) { Naming = provider.ResourceNaming() },
            new(PostgreSqlExistingPairContracts.ActionFormat, JsonSerializer.Serialize(input, PostgreSqlExistingPairJsonContext.Default.PostgreSqlExistingPairActionInput)), [])
            { RequiresExternalOutput = true, RequiredOutput = type == PostgreSqlDatabaseContract.Id
                ? new(PostgreSqlDatabaseOutputContract.Contract, PostgreSqlDatabaseOutputContract.Key)
                : new(PostgreSqlApplicationConnectionContract.Contract, PostgreSqlApplicationConnectionContract.Key) }];
    }

    public bool ValidateGraph(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration,
        IReadOnlyList<DurableOperationNode> nodes)
    {
        var actual = nodes.Where(x => x.ResourceId == inputs.Resource).ToArray();
        if (actual.Length != 1) return false;
        var expected = Plan(inputs, configuration).Single();
        var node = actual[0];
        return node.Id == expected.Id && node.Action == expected.Action && node.References == expected.References && node.Input == expected.Input &&
            node.RequiresExternalOutput == expected.RequiresExternalOutput && node.RequiredOutput == expected.RequiredOutput &&
            node.Dependencies.Count == 0 && node.OutputReferences.Count == 0;
    }

    public bool CanReuse(ResourceOperationInputs accepted, ResourceOperationInputs target,
        PreparedProviderConfiguration configuration) =>
        Prepare(accepted) is not null &&
        accepted.Members.Count == target.Members.Count &&
        accepted.Members.All(member => target.Members.TryGetValue(member.Key, out var value) &&
            member.Value.Acquisition == value.Acquisition &&
            member.Value.Provider.Environment == value.Provider.Environment &&
            member.Value.Provider.Alias == value.Provider.Alias &&
            member.Value.Provider.Instance == value.Provider.Instance &&
            member.Value.Provider.Implementation == value.Provider.Implementation &&
            member.Value.Declaration.Type == value.Declaration.Type &&
            member.Value.Declaration.ProviderRef == value.Declaration.ProviderRef &&
            member.Value.Declaration.Properties.Equals(value.Declaration.Properties) &&
            member.Value.Declaration.DeletionPolicy == value.Declaration.DeletionPolicy);

    public bool CanRetain(ResourceOperationInputs original, IReadOnlySet<ManifestLocalId> remainingMembers,
        PreparedProviderConfiguration configuration) => remainingMembers.Count == 0 &&
        Prepare(original) is not null && original.Members.Values.All(member =>
            member.Declaration.DeletionPolicy == ResourceDeletionPolicy.Retain);

}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(PostgreSqlExistingPairInput))]
[JsonSerializable(typeof(PostgreSqlExistingPairActionInput))]
internal partial class PostgreSqlExistingPairJsonContext : JsonSerializerContext;
