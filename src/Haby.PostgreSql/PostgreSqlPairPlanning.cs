using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;

namespace Haby.PostgreSql;

/// <summary>Portable login metadata. Registering it does not register planning or external effects.</summary>
public static class PostgreSqlApplicationLoginContract
{
    public static ResourceTypeId Id { get; } = ResourceTypeId.Create("postgresql.application-login/v1alpha1");
    public const string Policy = "database-owner/v1";
    public const string DatabaseOutput = "postgresql.database-output/v2";
    public const string RoleOutput = "postgresql.role-evidence/v1";
    public const string ConnectionOutput = "postgresql.application-login-output/v1alpha1";
    public static ResourceTypeDefinition Definition { get; } = new(Id,
        """
        {"type":"object","required":["databaseRef","schema","privilegePolicy"],"additionalProperties":false,
         "properties":{"databaseRef":{"type":"string","pattern":"^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$","maxLength":63},
         "schema":{"type":"string","pattern":"^[a-z][a-z0-9_]{0,62}$","not":{"anyOf":[{"pattern":"^pg_"},{"enum":["information_schema"]}]}},
         "privilegePolicy":{"const":"database-owner/v1"}}}
        """, PostgreSqlConsumerOptions.Schema, new("databaseRef", PostgreSqlDatabaseContract.Id));

    public static PostgreSqlApplicationLoginProperties? Parse(ConfigurationObject properties)
    {
        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            foreach (var member in properties.Members)
            {
                if (member.Value is not ConfigurationString value) return null;
                writer.WriteString(member.Key, value.Value);
            }
            writer.WriteEndObject();
        }
        return ParseJson(Encoding.UTF8.GetString(buffer.ToArray()));
    }

    public static PostgreSqlApplicationLoginProperties? ParseJson(string json)
    {
        try
        {
            var value = JsonSerializer.Deserialize(json, PostgreSqlPairJsonContext.Default.PostgreSqlApplicationLoginProperties);
            if (value is null) return null;
            _ = ManifestLocalId.Create(value.DatabaseRef);
            if (!ValidSchema(value.Schema) || value.PrivilegePolicy != Policy) return null;
            return value;
        }
        catch (Exception e) when (e is ArgumentException or JsonException) { return null; }
    }

    internal static bool ValidSchema(string? schema) => schema is not null &&
        System.Text.RegularExpressions.Regex.IsMatch(schema, @"\A[a-z][a-z0-9_]{0,62}\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking) &&
        !schema.StartsWith("pg_", StringComparison.Ordinal) && schema != "information_schema";
}

public sealed record PostgreSqlApplicationLoginProperties(string DatabaseRef, string Schema, string PrivilegePolicy);
public sealed record PostgreSqlPairOwner(string Environment, string Application, string Resource);
public sealed record PostgreSqlDatabaseRestrictInput(string DatabaseName, OperationOutputRefDocument DatabaseSource, string ExpectedOwnerUserName);
public sealed record PostgreSqlLoginCreateInput(PostgreSqlPairOwner Owner, string DatabaseName,
    OperationOutputRefDocument DatabaseSource, string RoleName, OperationOutputRefDocument PasswordSource)
{
    [JsonRequired] public ResourceNamingPolicy Naming { get; init; } = ResourceNamingPolicy.Exact;
    [JsonRequired] public string Derivation { get; init; } = PostgreSqlResourceNaming.Algorithm;
}
public sealed record PostgreSqlLoginAccessInput(string DatabaseName, OperationOutputRefDocument DatabaseSource,
    string Schema, string Policy, OperationOutputRefDocument RoleSource, OperationOutputRefDocument PasswordSource);
public sealed record OperationOutputRefDocument(string ProducerOperationId, string OutputContract, string OutputKey)
{
    public OperationOutputRef ToReference() => new(OperationId.Create(ProducerOperationId), OutputContract, OutputKey);
}

/// <summary>Pure PostgreSQL pair admission. The Host composes its database half with standalone admission.
/// It owns exactly the nodes of its declared Resource; no executor or success placeholder is provided.</summary>
public sealed class PostgreSqlPairResourceAdmission(ResourceTypeId contract) : IDurableActionAdmissionHandler, IDurableResourcePlanComposer, IDurableResourceReusePolicy, IDurableResourceAdditionPolicy, IDurableResourceRetentionPolicy, IDurableResourceNamingCompatibility, IResourceNamingPolicyHandler
{
    public bool SupportsNaming(ResourceNamingPolicy policy) => PostgreSqlResourceNaming.Supports(policy);

    public bool RequiresBoundedMembershipTransition => true;

    public ProviderResourceReservation? PlannedName(ResourceOperationInputs inputs) =>
        PostgreSqlResourceNaming.ProvisionName(inputs);

    public bool SameNames(ResourceOperationInputs original, ResourceOperationInputs proposed) =>
        PostgreSqlResourceNaming.SameNames(original.Owned.Declaration,
            original.Owned.Provider.ResourceNaming().Policy, proposed.Owned.Provider.ResourceNaming().Policy);

    public bool CanReuse(ResourceOperationInputs accepted, ResourceOperationInputs target,
        PreparedProviderConfiguration configuration) =>
        TryPair(accepted, configuration) is { } before && TryPair(target, configuration) is { } after &&
        before.Database == after.Database && before.Login == after.Login &&
        SameResource(accepted, target, before.Database) && SameResource(accepted, target, before.Login);

    private static bool SameResource(ResourceOperationInputs before, ResourceOperationInputs after, ManifestLocalId member)
    {
        var original = before.Members[member].Declaration;
        var proposed = after.Members[member].Declaration;
        return original.Type == proposed.Type && original.ProviderRef == proposed.ProviderRef &&
            original.DeletionPolicy == proposed.DeletionPolicy && original.Properties.Equals(proposed.Properties);
    }

    public bool CanRetain(ResourceOperationInputs original, IReadOnlySet<ManifestLocalId> remainingMembers,
        PreparedProviderConfiguration configuration) =>
        remainingMembers.Count == 0 && TryPair(original, configuration) is not null &&
        original.Members.Values.All(member => member.Declaration.DeletionPolicy == ResourceDeletionPolicy.Retain);

    public bool CanAdd(ResourceOperationInputs target, IReadOnlySet<ManifestLocalId> existingMembers,
        PreparedProviderConfiguration configuration) =>
        existingMembers.Count == 0 && TryPair(target, configuration) is not null;

    private static ProviderAdapterKey Provider => new("postgresql/v1", "haby.postgresql.connection/v1", PostgreSqlDatabaseCheckpointCapability.ImplementationId);
    public DurableActionExecutionKey Key { get; } = new(new(contract, Provider), OperationContractId.Create(
        contract == PostgreSqlDatabaseContract.Id ? "postgresql.database.create/v1alpha1" : "postgresql.application-login.create/v1alpha1"));

    public bool Validate(ResourceOperationInputs inputs) => false;
    public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs) =>
        throw new InvalidDataException("Pair context required.");

    public bool Validate(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) =>
        inputs.Owned.Declaration.Type == contract && TryPair(inputs, configuration) is not null;

    private sealed record Pair(ManifestLocalId Database, ManifestLocalId Login, string Name,
        PostgreSqlApplicationLoginProperties Properties, string Administrator);

    private static Pair? TryPair(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration)
    {
        var provider = inputs.Owned.Provider;
        if (configuration.ProviderKindId != Provider.ProviderKind || configuration.ShapeId != Provider.ConfigurationContract ||
            configuration.ImplementationId != Provider.ImplementationId || provider.Implementation.Value != Provider.ImplementationId ||
            configuration.PayloadFormatVersion != 2 || inputs.Members.Count != 2 ||
            inputs.Members.Values.Any(member => member.Acquisition.Mode != ResourceAcquisitionMode.Provision ||
                !SameProvider(member.Provider, provider))) return null;

        if (inputs.Members.Where(member => member.Value.Declaration.Type == PostgreSqlDatabaseContract.Id).Take(2).ToArray() is not [var database] ||
            inputs.Members.Where(member => member.Value.Declaration.Type == PostgreSqlApplicationLoginContract.Id).Take(2).ToArray() is not [var login] ||
            PostgreSqlApplicationLoginContract.Parse(login.Value.Declaration.Properties) is not { } properties ||
            properties.DatabaseRef != database.Key.Value ||
            PostgreSqlDatabaseCreateValidation.Name(database.Value.Declaration) is not { } declaredName ||
            PostgreSqlResourceNaming.Database(declaredName, provider.ResourceNaming().Policy) is not { } name) return null;
        try
        {
            var snapshot = JsonSerializer.Deserialize(configuration.PayloadJson, PostgreSqlConfigurationJsonContext.Default.PostgreSqlConfigurationSnapshot);
            return snapshot is null || snapshot.ImplementationId != provider.Implementation.Value ||
                string.IsNullOrWhiteSpace(snapshot.AdministratorUserName)
                ? null : new(database.Key, login.Key, name, properties, snapshot.AdministratorUserName);
        }
        catch (JsonException) { return null; }
    }

    private static bool SameProvider(ExactProviderResolution left, ExactProviderResolution right) =>
        left.Environment == right.Environment && left.Alias == right.Alias &&
        left.Instance == right.Instance && left.Configuration == right.Configuration &&
        left.Implementation == right.Implementation && left.Naming == right.Naming;

    public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) =>
        Plan(inputs, TryPair(inputs, configuration) ?? throw new InvalidDataException("Unsupported PostgreSQL pair."));

    private IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs, Pair pair)
    {
        var resource = inputs.Resource;
        var provider = inputs.Owned.Provider;
        var references = new DurableActionInputReferences(provider.Environment, provider.Instance, provider.Configuration, provider.Implementation.Value);
        DurableOperationNode Node<T>(string id, string action, string format, T input, JsonTypeInfo<T> metadata,
            string[] dependencies, params OperationOutputRefDocument[] outputs) =>
            new(OperationId.Create(id), resource, new(Key.Admission, OperationContractId.Create(action)), references,
                new(format, JsonSerializer.Serialize(input, metadata)), dependencies.Select(OperationId.Create).ToArray())
            {
                OutputReferences = outputs.Select(o => o.ToReference()).ToArray(),
                RequiresExternalOutput = action != "postgresql.database.restrict/v1alpha1",
                RequiredOutput = action switch
                {
                    "postgresql.database.create/v1alpha1" => new(PostgreSqlDatabaseOutputContract.Contract, PostgreSqlDatabaseOutputContract.Key),
                    "postgresql.application-login.create/v1alpha1" => new(PostgreSqlRoleEvidenceContract.Contract, PostgreSqlRoleEvidenceContract.Key),
                    "postgresql.application-login.configure-access/v1alpha1" => new(PostgreSqlApplicationConnectionContract.Contract, PostgreSqlApplicationConnectionContract.Key),
                    _ => null
                }
            };
        var dbCreate = pair.Database.Value + "-create";
        var dbRestrict = pair.Database.Value + "-restrict";
        var loginMaterial = pair.Login.Value + "-material";
        var loginCreate = pair.Login.Value + "-create";
        var loginAccess = pair.Login.Value + "-access";
        var database = new OperationOutputRefDocument(dbCreate, PostgreSqlApplicationLoginContract.DatabaseOutput, "database");
        var password = new OperationOutputRefDocument(loginMaterial, GeneratedCredentialContracts.OutputContract, "password");
        var role = new OperationOutputRefDocument(loginCreate, PostgreSqlApplicationLoginContract.RoleOutput, "role");
        if (resource == pair.Database)
            return [Node(dbCreate, "postgresql.database.create/v1alpha1", PostgreSqlDatabaseCreateAction.Format,
                new PostgreSqlDatabaseActionInput(pair.Name), PostgreSqlActionJsonContext.Default.PostgreSqlDatabaseActionInput, []),
                Node(dbRestrict, "postgresql.database.restrict/v1alpha1", "haby.postgresql.database-restrict/v1",
                    new PostgreSqlDatabaseRestrictInput(pair.Name, database, pair.Administrator), PostgreSqlPairJsonContext.Default.PostgreSqlDatabaseRestrictInput,
                    [dbCreate], database)];
        var owner = new ManagedResourceKey(provider.Environment, inputs.Revision.ApplicationRecordId, pair.Login);
        var material = new DurableOperationNode(OperationId.Create(loginMaterial), pair.Login,
            new(Key.Admission, OperationContractId.Create(GeneratedCredentialContracts.Action)), references,
            GeneratedCredentialInputCodec.Encode(new(owner, GeneratedCredentialSlot.ApplicationPassword, GeneratedCredentialSlot.RandomPasswordV1)),
            [OperationId.Create(dbRestrict)]);
        return [material,
            Node(loginCreate, "postgresql.application-login.create/v1alpha1", "haby.postgresql.application-login-create/v1",
                new PostgreSqlLoginCreateInput(new(owner.EnvironmentRecordId.ToString(), owner.ApplicationRecordId.ToString(), owner.ResourceLocalId.Value),
                    pair.Name, database, PostgreSqlResourceNaming.Role(owner, provider.ResourceNaming().Policy)!, password)
                    { Naming = provider.ResourceNaming().Policy }, PostgreSqlPairJsonContext.Default.PostgreSqlLoginCreateInput,
                    [dbCreate, dbRestrict, loginMaterial], database, password),
            Node(loginAccess, "postgresql.application-login.configure-access/v1alpha1", "haby.postgresql.application-login-configure-access/v1",
                new PostgreSqlLoginAccessInput(pair.Name, database, pair.Properties.Schema, pair.Properties.PrivilegePolicy, role, password),
                PostgreSqlPairJsonContext.Default.PostgreSqlLoginAccessInput, [dbCreate, dbRestrict, loginCreate, loginMaterial], database, role, password)];
    }

    public bool ValidateGraph(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration,
        IReadOnlyList<DurableOperationNode> nodes)
    {
        if (TryPair(inputs, configuration) is not { } pair ||
            nodes.Count != 5 || !nodes.Select(node => node.ResourceId).ToHashSet().SetEquals([pair.Database, pair.Login])) return false;
        var expected = Plan(inputs, pair).OrderBy(node => node.Id.Value, StringComparer.Ordinal).ToArray();
        var actual = nodes.Where(node => node.ResourceId == inputs.Resource).OrderBy(node => node.Id.Value, StringComparer.Ordinal).ToArray();
        return expected.Length == actual.Length && expected.Zip(actual).All(p =>
            p.First.Id == p.Second.Id && p.First.Action == p.Second.Action && p.First.References == p.Second.References &&
            p.First.RequiresExternalOutput == p.Second.RequiresExternalOutput &&
            p.First.RequiredOutput == p.Second.RequiredOutput &&
            p.First.Input == p.Second.Input && p.First.Dependencies.OrderBy(d => d.Value, StringComparer.Ordinal).SequenceEqual(p.Second.Dependencies) &&
            p.First.OutputReferences.OrderBy(o => o.ProducerOperationId.Value, StringComparer.Ordinal).ThenBy(o => o.OutputContract, StringComparer.Ordinal)
                .ThenBy(o => o.OutputKey, StringComparer.Ordinal).SequenceEqual(p.Second.OutputReferences));
    }

    /// <summary>Canonical owner encoding: compact JSON array [environment UUID D lowercase, application UUID D lowercase, ResourceLocalId].</summary>
    public static string RoleName(ManagedResourceKey owner)
    {
        var json = JsonSerializer.Serialize(new[] { owner.EnvironmentRecordId.ToString().ToLowerInvariant(),
            owner.ApplicationRecordId.ToString().ToLowerInvariant(), owner.ResourceLocalId.Value }, PostgreSqlPairJsonContext.Default.StringArray);
        return "haby_a_" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant()[..48];
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(PostgreSqlApplicationLoginProperties))]
[JsonSerializable(typeof(PostgreSqlDatabaseRestrictInput))]
[JsonSerializable(typeof(PostgreSqlLoginCreateInput))]
[JsonSerializable(typeof(PostgreSqlLoginAccessInput))]
[JsonSerializable(typeof(string[]))]
internal partial class PostgreSqlPairJsonContext : JsonSerializerContext;
