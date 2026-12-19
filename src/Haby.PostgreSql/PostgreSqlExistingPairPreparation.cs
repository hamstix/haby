using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Npgsql;

namespace Haby.PostgreSql;

public sealed record PostgreSqlExistingPairNames(string DatabaseName, string LoginName, string Schema);
internal sealed record PostgreSqlPreparedExistingPairInput(PostgreSqlExistingPairInput Pair, string Environment,
    string ProviderInstance, long ProviderRevision, string Implementation);

/// <summary>Observes exact existing identities; does not stage or authenticate an application password.</summary>
public sealed class PostgreSqlExistingPairPreparer(IProviderAliasResolver aliases, PostgreSqlExistingPairVerifier verifier) : IResourceAcquisitionPreparer
{
    public const string NamesFormat = "haby.postgresql.existing-pair-names/v1";
    internal const string PreparedFormat = "haby.postgresql.prepared-existing-pair/v1";
    public string InputFormat => NamesFormat;
    public bool SupportsMode(ResourceAcquisitionMode mode) => mode is ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Adopt;
    public AcquisitionCredentialSlot CredentialSlot => new("application-password", SecretPurpose.ApplicationLogin);
    public static DurableActionPayload Encode(PostgreSqlExistingPairNames names) => new(NamesFormat,
        JsonSerializer.Serialize(names, PostgreSqlExistingPairPreparationJsonContext.Default.PostgreSqlExistingPairNames));

    private static PostgreSqlExistingPairNames? DecodeNames(DurableActionPayload input)
    {
        if (input.Format != NamesFormat || input.Json.Length > 4096) return null;
        try
        {
            var names = JsonSerializer.Deserialize(input.Json, PostgreSqlExistingPairPreparationJsonContext.Default.PostgreSqlExistingPairNames);
            return names is not null && PostgreSqlDatabaseGateway.SafeDatabase.IsMatch(names.DatabaseName) &&
                PostgreSqlResourceNaming.ValidExistingRoleName(names.LoginName) && PostgreSqlApplicationLoginContract.ValidSchema(names.Schema) ? names : null;
        }
        catch (JsonException) { return null; }
    }

    public bool MatchesPreparedInput(DurableActionPayload input, IReadOnlyDictionary<ManifestLocalId, DurableActionPayload> prepared)
    {
        if (DecodeNames(input) is not { } names || prepared.Count != 2 || prepared.Values.Select(Decode).ToArray() is not [var first, var second] ||
            first is null || first != second) return false;
        var pair = first.Pair;
        return pair.DatabaseName == names.DatabaseName && pair.LoginName == names.LoginName && pair.Schema == names.Schema &&
            prepared.ContainsKey(ManifestLocalId.Create(pair.DatabaseResource)) && prepared.ContainsKey(ManifestLocalId.Create(pair.LoginResource));
    }
    public async ValueTask<ResourceAcquisitionPreparationResult> PrepareAsync(ResourceAcquisitionPreparationRequest request,
        IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources, CancellationToken token)
    {
        if (DecodeNames(request.Input) is not { } names) return new(ResourceAcquisitionPreparationStatus.InvalidInput);
        if (resources.Count != 2 || request.CredentialSlot != CredentialSlot.Name)
            return new(ResourceAcquisitionPreparationStatus.UnsupportedMode);
        var databases = resources.Where(x => x.Value.Type == PostgreSqlDatabaseContract.Id).ToArray();
        var logins = resources.Where(x => x.Value.Type == PostgreSqlApplicationLoginContract.Id).ToArray();
        if (databases.Length != 1 || logins.Length != 1) return new(ResourceAcquisitionPreparationStatus.UnsupportedMode);
        var database = databases[0]; var login = logins[0];
        if (PostgreSqlDatabaseCreateValidation.Name(database.Value) is null ||
            PostgreSqlApplicationLoginContract.Parse(login.Value.Properties) is not { } properties ||
            properties.DatabaseRef != database.Key.Value || properties.Schema != names.Schema || database.Value.ProviderRef != login.Value.ProviderRef)
            return new(ResourceAcquisitionPreparationStatus.UnsupportedMode);
        var selected = await aliases.ResolveAsync(request.Environment, database.Value.ProviderRef, token);
        if (selected is null) return new(ResourceAcquisitionPreparationStatus.ProviderUnavailable);
        var observed = await verifier.PreparePairAsync(request.Environment, selected, database.Key, login.Key, names, request.Mode, token);
        if (observed.Input is null) return new(observed.Status);
        var payload = new DurableActionPayload(PreparedFormat, JsonSerializer.Serialize(observed.Input,
            PostgreSqlExistingPairPreparationJsonContext.Default.PostgreSqlPreparedExistingPairInput));
        return new(ResourceAcquisitionPreparationStatus.Prepared, new(request.RequestId, request.Environment, request.Revision, login.Key,
            new([new(database.Key, payload), new(login.Key, payload)]))
        { Mode = request.Mode });
    }

    internal static PostgreSqlPreparedExistingPairInput? Decode(DurableActionPayload payload)
    {
        if (payload.Format != PreparedFormat) return null;
        try
        {
            var value = JsonSerializer.Deserialize(payload.Json, PostgreSqlExistingPairPreparationJsonContext.Default.PostgreSqlPreparedExistingPairInput);
            if (value is null || value.ProviderRevision < 1 || string.IsNullOrWhiteSpace(value.Implementation)) return null;
            _ = EnvironmentRecordId.Parse(value.Environment); _ = ProviderInstanceId.Parse(value.ProviderInstance);
            return PostgreSqlExistingPairContracts.ValidPair(value.Pair) ? value : null;
        }
        catch (Exception error) when (error is JsonException or ArgumentException) { return null; }
    }

    internal static bool Matches(DurableActionPayload payload, ExactProviderResolution provider)
    {
        var prepared = Decode(payload);
        return prepared is not null && prepared.Environment == provider.Environment.ToString() &&
            prepared.ProviderInstance == provider.Instance.ToString() && prepared.ProviderRevision == provider.Configuration.Value &&
            prepared.Implementation == provider.Implementation.Value;
    }
}

public sealed partial class PostgreSqlExistingPairVerifier
{
    internal async ValueTask<(ResourceAcquisitionPreparationStatus Status, PostgreSqlPreparedExistingPairInput? Input)> PreparePairAsync(
        EnvironmentRecordId environment, PersistedProviderAliasResolution selected, ManifestLocalId database, ManifestLocalId login,
        PostgreSqlExistingPairNames names, ResourceAcquisitionMode mode, CancellationToken cancellationToken)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var token = deadline.Token;
        byte[]? bytes = null;
        NpgsqlConnectionStringBuilder? builder = null;
        try
        {
            var configuration = (await providers.FindRevisionAsync<PostgreSqlProviderConfiguration>(environment,
                selected.Binding.InstanceId, selected.Binding.RevisionNumber, token))?.Configuration;
            if (configuration is null || configuration.ImplementationId != selected.ImplementationId)
                return (ResourceAcquisitionPreparationStatus.ProviderUnavailable, null);
            using var material = await secrets.ResolveAsync(new(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator),
                configuration.AdministratorPassword, token);
            if (material is null) return (ResourceAcquisitionPreparationStatus.SecretUnavailable, null);
            bytes = material.CopyBytes();
            builder = Builder(configuration, names.DatabaseName, configuration.AdministratorUserName, new UTF8Encoding(false, true).GetString(bytes));
            var input = new PostgreSqlExistingPairInput(database.Value, login.Value, names.DatabaseName, 0, names.LoginName, 0, names.Schema, 0, 0);
            var observed = await ObserveAsync(builder, input, token, requireManagedParity: mode == ResourceAcquisitionMode.Adopt);
            if (observed is null || mode == ResourceAcquisitionMode.Adopt && !observed.ManagedParity || observed.AdministratorTls != (configuration.TransportMode == PostgreSqlTransportMode.VerifyFull))
                return (ResourceAcquisitionPreparationStatus.Conflict, null);
            input = input with
            {
                DatabaseOid = observed.DatabaseOid,
                LoginOid = observed.LoginOid,
                SchemaOid = observed.SchemaOid,
                PublicSchemaOid = observed.PublicSchemaOid
            };
            return (ResourceAcquisitionPreparationStatus.Prepared, new(input, environment.ToString(), selected.Binding.InstanceId.ToString(),
                selected.Binding.RevisionNumber.Value, selected.ImplementationId));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (DecoderFallbackException) { return (ResourceAcquisitionPreparationStatus.SecretUnavailable, null); }
        catch (PostgresException error) when (error.SqlState.StartsWith("28", StringComparison.Ordinal) ||
            error.SqlState == PostgresErrorCodes.InvalidCatalogName || error.SqlState == PostgresErrorCodes.InsufficientPrivilege)
        { return (ResourceAcquisitionPreparationStatus.Conflict, null); }
        catch (Exception error) when (error is NpgsqlException or IOException or TimeoutException or OperationCanceledException)
        { return (ResourceAcquisitionPreparationStatus.Connectivity, null); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException)
        { return (ResourceAcquisitionPreparationStatus.ProviderUnavailable, null); }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            if (builder is not null) builder.Password = null;
        }
    }
}

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(PostgreSqlExistingPairNames))]
[JsonSerializable(typeof(PostgreSqlPreparedExistingPairInput))]
internal partial class PostgreSqlExistingPairPreparationJsonContext : JsonSerializerContext;
