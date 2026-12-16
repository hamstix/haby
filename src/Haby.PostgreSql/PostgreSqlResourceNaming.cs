using Haby.Application;
using Haby.Domain;

namespace Haby.PostgreSql;

/// <summary>PostgreSQL interpretation of frozen naming policies.</summary>
public static class PostgreSqlResourceNaming
{
    // Existing identities are not generated names. Admission and evidence still verify
    // their exact owner, role attributes and acquisition mode before publication.
    internal static bool ValidExistingRoleName(string? value) => value is not null && value != "postgres" &&
        !value.StartsWith("pg_", StringComparison.Ordinal) &&
        System.Text.RegularExpressions.Regex.IsMatch(value, @"\A[a-z][a-z0-9_]{0,62}\z",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant | System.Text.RegularExpressions.RegexOptions.NonBacktracking);
    internal static bool ValidRoleName(string? value) => value is not null && !value.StartsWith("pg_", StringComparison.Ordinal) &&
        System.Text.RegularExpressions.Regex.IsMatch(value,
            @"\A(?:haby_a_[a-f0-9]{48}|[a-z][a-z0-9_]{0,23}haby_a_[a-f0-9]{32})\z");
    internal const string DatabaseReservationNamespace = "postgresql.database";

    internal static ProviderResourceReservation ProvisionName(ResourceOperationInputs inputs)
    {
        var policy = inputs.Owned.Provider.ResourceNaming().Policy;
        var owner = new ManagedResourceKey(inputs.Environment, inputs.Revision.ApplicationRecordId, inputs.Resource);
        return inputs.Owned.Declaration.Type == Haby.Manifest.PostgreSqlDatabaseContract.Id
            ? Claim(inputs, DatabaseReservationNamespace, Database(PostgreSqlDatabaseCreateValidation.Name(inputs.Owned.Declaration) ?? "", policy))
            : Claim(inputs, PostgreSqlApplicationLoginAction.RoleReservationNamespace, Role(owner, policy));
    }

    internal static ProviderResourceReservation Claim(ResourceOperationInputs inputs, string scope, string? name) =>
        name is null ? throw new InvalidDataException("A planned Resource name is unavailable.") :
            new(inputs.Owned.Provider.Instance, inputs.Environment, inputs.Revision.ApplicationRecordId, inputs.Resource, scope, name);

    public static bool SameNames(NormalizedResource resource, ResourceNamingPolicy original, ResourceNamingPolicy proposed)
    {
        if (!Supports(original) || !Supports(proposed)) return false;
        if (resource.Type == Haby.Manifest.PostgreSqlDatabaseContract.Id)
        {
            var declared = PostgreSqlDatabaseCreateValidation.Name(resource);
            return declared is not null && Database(declared, original) == Database(declared, proposed);
        }
        // A generated name always embeds the complete prefix. Equal policies give equal names;
        // changing exact/prefixed mode changes both marker encoding and owner hash budget.
        return original == proposed;
    }
    public const string Algorithm = "postgresql.owner-sha256/v1";
    public static bool Supports(ResourceNamingPolicy policy)
    {
        try { policy.Validate(); }
        catch (InvalidDataException) { return false; }
        return policy.Mode == "exact" || policy.Prefix is { Length: <= 24 } prefix &&
            !prefix.StartsWith("pg_", StringComparison.Ordinal) &&
            System.Text.RegularExpressions.Regex.IsMatch(prefix, @"\A[a-z][a-z0-9_]*\z");
    }
    public static string? Database(string declared, ResourceNamingPolicy policy)
    {
        if (!Supports(policy)) return null;
        if (!PostgreSqlDatabaseGateway.SafeDatabase.IsMatch(declared)) return null;
        var result = (policy.Prefix ?? "") + declared;
        return PostgreSqlDatabaseGateway.SafeDatabase.IsMatch(result) ? result : null;
    }
    // Exact retains 192 hash bits. Prefixed reserves 128 bits and seven marker bytes,
    // leaving at most 24 ASCII bytes for the complete distinguishing prefix.
    public static string? Role(ManagedResourceKey owner, ResourceNamingPolicy policy)
    {
        if (!Supports(policy)) return null;
        var exact = PostgreSqlPairResourceAdmission.RoleName(owner);
        return policy.Mode == "exact" ? exact : policy.Prefix + exact[..39];
    }
}
