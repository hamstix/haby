using Haby.Domain;

namespace Haby.Application;

public enum ApplicationCredentialProvenance { Generated, Imported }
public sealed record ConfirmedApplicationCredential(ManagedResourceKey Owner, SecretRef Reference,
    ApplicationCredentialProvenance Provenance);
public sealed record ProtectedCredentialReference(Guid Id, SecretRef Reference);
/// <summary>Trusted verification access to private material for the committed owner.</summary>
public interface IProtectedApplicationCredentialIntake
{
    /// <summary>Private verification access; an unconfirmed reference grants no consumer delivery.</summary>
    ValueTask<SecretMaterial?> ResolveStagedAsync(ProtectedCredentialReference reference,
        ManagedResourceKey owner, CancellationToken cancellationToken);
}

/// <summary>Confirmed exact Resource credential, independently of how its material was acquired.</summary>
public interface IApplicationCredentialReader
{
    ValueTask<ConfirmedApplicationCredential?> FindAsync(ManagedResourceKey owner, SecretRef reference,
        CancellationToken cancellationToken);
}
