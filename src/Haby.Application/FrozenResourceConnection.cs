using Haby.Domain;

namespace Haby.Application;

/// <summary>Effective connection for one generation, bound to the exact original output evidence.</summary>
internal sealed record FrozenResourceConnection(ManifestLocalId Resource, string OriginalFingerprint, ExternalOperationOutput Effective)
{
    internal ImportedCredentialReplacementProof? Replacement { get; init; }

    internal ExternalOperationOutput? Apply(ExternalOperationOutput original) => original.Contract == Effective.Contract &&
        original.Key == Effective.Key && ApplicationExportSource.Fingerprint(original) == OriginalFingerprint ? Effective : null;
}

/// <summary>Authority for a new immutable exact reference, separate from the original import receipt.</summary>
internal sealed record ImportedCredentialReplacementProof(Guid Association, Guid Receipt, SecretRef Previous,
    ProtectedCredentialReference Candidate);
