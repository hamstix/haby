using Haby.Domain;

namespace Haby.Application;

public enum SharedCredentialUse { SystemAccess, ApplicationDelivery }

/// <summary>Exact immutable scope. A SecretRef alone never authorizes a use.</summary>
public sealed record SharedCredentialScope(EnvironmentRecordId Environment, ProviderInstanceId Provider,
    ProviderConfigurationRevisionNumber Revision, string Slot, SharedCredentialUse Use, SecretRef Reference);
/// <summary>Exact named delivery capabilities of one exported Resource. Selection order carries no authority.</summary>
public sealed class SharedApplicationDelivery : IEquatable<SharedApplicationDelivery>
{
    public SharedApplicationDelivery(IEnumerable<SharedCredentialScope> scopes)
    {
        var ordered = scopes.OrderBy(x => x.Slot, StringComparer.Ordinal).ToArray();
        if (ordered.Length == 0 || ordered.Length > 256 || ordered.Select(x => x.Slot).Distinct(StringComparer.Ordinal).Count() != ordered.Length ||
            ordered.Any(x => x.Environment != ordered[0].Environment || x.Provider != ordered[0].Provider || x.Revision != ordered[0].Revision ||
                x.Use != SharedCredentialUse.ApplicationDelivery || x.Slot.Length is < 1 or > 128 || string.IsNullOrWhiteSpace(x.Slot) || x.Slot.Any(char.IsControl)))
            throw new ArgumentException("Invalid shared ApplicationDelivery selection.", nameof(scopes));
        Scopes = Array.AsReadOnly(ordered);
    }

    public IReadOnlyList<SharedCredentialScope> Scopes { get; }
    public EnvironmentRecordId Environment => Scopes[0].Environment;
    public ProviderInstanceId Provider => Scopes[0].Provider;
    public ProviderConfigurationRevisionNumber Revision => Scopes[0].Revision;
    public bool Contains(SharedCredentialScope scope) => Scopes.Contains(scope);
    public bool Allows(IEnumerable<string> slots) => slots.All(slot => Scopes.Any(scope => scope.Slot == slot));
    public bool Equals(SharedApplicationDelivery? other) => other is not null && Scopes.SequenceEqual(other.Scopes);
    public override bool Equals(object? obj) => obj is SharedApplicationDelivery other && Equals(other);
    public override int GetHashCode()
    {
        var hash = new HashCode();
        foreach (var scope in Scopes) hash.Add(scope);
        return hash.ToHashCode();
    }
}

public sealed record SharedCredentialBinding(SharedCredentialScope Scope, string IssuedBy, DateTimeOffset IssuedAt,
    string? RevokedBy, DateTimeOffset? RevokedAt)
{
    public IReadOnlyList<SharedCredentialDependency> Dependencies { get; init; } = [];
}
/// <summary>Only immutable relations from actually created documents; no material or unmaterialized projections.</summary>
public sealed record SharedCredentialDependency(ConfigurationDocumentRevisionId Document, ConfigurationDocumentTarget Target,
    ApplicationRecordId Application, ManifestLocalId Resource, Guid Association, string Projection,
    ConfigurationFormatterId Formatter, ManifestLocalId FormatterImplementation, bool ActiveAssociation);
public enum SharedCredentialRevocationOutcome { Revoked, AlreadyRevoked, NotFound, InvalidRequest }

/// <summary>Trusted operator administration. No material, verifier or reactivation operation.</summary>
public interface ISharedCredentialAdministration
{
    ValueTask<IReadOnlyList<SharedCredentialBinding>> InspectAsync(EnvironmentRecordId environment,
        ProviderInstanceId provider, ProviderConfigurationRevisionNumber revision, CancellationToken token);
    ValueTask<SharedCredentialRevocationOutcome> RevokeAsync(SharedCredentialScope scope, string actor, CancellationToken token);
}

/// <summary>Adapter-only SystemAccess. Application delivery uses its separate document/association authorization pipeline.</summary>
public interface ISharedCredentialSystemAccess
{
    ValueTask<SecretMaterial?> ResolveAsync(SharedCredentialScope scope, int maximumBytes, CancellationToken token);
}
