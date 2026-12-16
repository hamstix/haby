using Haby.Domain;

namespace Haby.Application;

/// <summary>Exact storage scope established by Haby after the ordinary authorization checks.</summary>
public abstract record SecretProtectionContext(Guid Installation)
{
    public sealed record Permanent(Guid Installation, SecretDefinition Definition, SecretRef Reference)
        : SecretProtectionContext(Installation);

    public sealed record PlanCandidate(Guid Installation, DeploymentPlanId Plan, Guid Group,
        ManagedResourceKey Owner, ManifestLocalId InputSlot, SecretRef Reference)
        : SecretProtectionContext(Installation)
    {
        public SecretPurpose Purpose => SecretPurpose.ApplicationLogin;
    }

    public sealed record InstallationCheck(Guid Installation) : SecretProtectionContext(Installation);
}

/// <summary>Owned opaque bytes. The recipient clears the buffer after use, including Plaintext mode.</summary>
public sealed record ProtectedPayload(string FormatId, int FormatVersion, byte[] Bytes)
{
    public override string ToString() => nameof(ProtectedPayload);
}

/// <summary>Trusted installation-wide protection. Encrypted implementations authenticate the complete scope and format.</summary>
public interface ISecretProtector
{
    string FormatId { get; }
    int FormatVersion { get; }
    ValueTask<ProtectedPayload> ProtectAsync(SecretProtectionContext context, SecretMaterial material, CancellationToken token);
    ValueTask<SecretMaterial> UnprotectAsync(SecretProtectionContext context, ProtectedPayload payload, CancellationToken token);
}
