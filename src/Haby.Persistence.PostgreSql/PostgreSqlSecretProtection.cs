using System.Security.Cryptography;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

/// <summary>One trusted format selection for a PostgreSQL catalog.</summary>
public sealed class PostgreSqlSecretProtection
{
    internal const int MaximumOpaqueBytes = 2 * SecretAdministration.MaxBytes;
    private static readonly byte[] Check = "Haby installation key check v1"u8.ToArray();
    internal static PostgreSqlSecretProtection Plaintext { get; } = new(null);
    private readonly ISecretProtector? _protector;
    private readonly SemaphoreSlim _binding = new(1, 1);
    private sealed record InstallationBinding(Guid Id);
    private volatile InstallationBinding? _installation;

    internal PostgreSqlSecretProtection(ISecretProtector? protector)
    {
        if (protector is not null && (protector.FormatId is not { Length: >= 1 and <= 32 } ||
            !protector.FormatId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.') ||
            protector.FormatId.Equals(PlaintextProtectionFormat.Name, StringComparison.OrdinalIgnoreCase) || protector.FormatVersion < 1))
            throw new InvalidOperationException("Invalid encrypted secret protector registration.");
        _protector = protector;
        Format = protector?.FormatId ?? PlaintextProtectionFormat.Name;
        Version = protector?.FormatVersion ?? PlaintextProtectionFormat.Version;
    }

    internal bool Encrypted => _protector is not null;
    internal string Format { get; }
    internal int Version { get; }
    internal string Backend => Encrypted ? "PostgreSqlProtected" : "PostgreSqlPlaintext";
    private string Mode => Encrypted ? "MasterKey" : "Plaintext";

    internal bool Matches(string? format, int version) => format == Format && version == Version;

    internal async Task BindAsync(ManifestCatalogDbContext catalog, bool initialize, bool fresh, CancellationToken token)
    {
        // Static Plaintext services are deliberately limited to the format enforced by SQL.
        if (ReferenceEquals(this, Plaintext)) return;
        await _binding.WaitAsync(token);
        try
        {
            var saved = await catalog.SecretProtectionPolicies.AsNoTracking().SingleOrDefaultAsync(token);
            if (saved is null && initialize)
            {
                await using var tx = await catalog.Database.BeginTransactionAsync(token);
                await catalog.Database.ExecuteSqlRawAsync("LOCK TABLE secret_protection_policy IN SHARE ROW EXCLUSIVE MODE", token);
                saved = await catalog.SecretProtectionPolicies.AsNoTracking().SingleOrDefaultAsync(token);
                if (saved is null)
                {
                    if (Encrypted)
                    {
                        if (!fresh) throw new InvalidOperationException("MasterKey requires a newly initialized catalog.");
                        await catalog.Database.ExecuteSqlRawAsync("LOCK TABLE secrets, secret_versions, secret_payloads, protected_application_credentials IN SHARE ROW EXCLUSIVE MODE", token);
                        if (await catalog.Secrets.AnyAsync(token) || await catalog.ProtectedApplicationCredentials.AnyAsync(token))
                            throw new InvalidOperationException("MasterKey requires a newly initialized catalog.");
                    }
                    saved = new() { Singleton = 1, Installation = Guid.CreateVersion7(), Mode = Mode, Format = Format, Version = Version };
                    if (Encrypted)
                    {
                        using var material = new SecretMaterial(Check);
                        saved.KeyCheck = await ProtectAsync(new SecretProtectionContext.InstallationCheck(saved.Installation), material, token);
                    }
                    catalog.SecretProtectionPolicies.Add(saved);
                    await catalog.SaveChangesAsync(token);
                }
                await VerifyAsync(saved, token);
                token.ThrowIfCancellationRequested();
                await tx.CommitAsync(CancellationToken.None);
            }
            else if (saved is not null) await VerifyAsync(saved, token);
            else if (Encrypted) throw new InvalidOperationException("Secret protection policy is not initialized.");
            // Legacy Plaintext-only catalog helpers can create the additive schema before Host startup.
            if (saved is not null) _installation ??= new(saved.Installation);
        }
        finally { _binding.Release(); }
    }

    private async Task VerifyAsync(SecretProtectionPolicyRow saved, CancellationToken token)
    {
        if (saved.Installation == Guid.Empty || saved.Mode != Mode || !Matches(saved.Format, saved.Version) ||
            (saved.KeyCheck is not null) != Encrypted || _installation is { Id: var existing } && existing != saved.Installation)
            throw new InvalidOperationException("Catalog secret protection policy does not match the Host.");
        if (saved.KeyCheck is not { } proof) return;
        try
        {
            using var check = await UnprotectAsync(new SecretProtectionContext.InstallationCheck(saved.Installation),
                saved.Format, saved.Version, proof, Check.Length, token);
            var decoded = check.CopyBytes();
            try
            {
                if (!CryptographicOperations.FixedTimeEquals(decoded, Check)) throw new InvalidDataException();
            }
            finally { CryptographicOperations.ZeroMemory(decoded); }
        }
        catch (InvalidDataException) { throw new InvalidOperationException("Catalog secret protection key verification failed."); }
    }

    internal async ValueTask<byte[]> AddVersionAsync(ManifestCatalogDbContext catalog, SecretDefinition definition,
        SecretVersionRow version, byte[] clear, CancellationToken token)
    {
        var reference = new SecretRef(SecretId.Parse(version.SecretId.ToString()), SecretVersionId.Parse(version.Id.ToString()));
        using var material = new SecretMaterial(clear);
        var payload = await ProtectAsync(Permanent(definition, reference), material, token);
        version.ProtectionFormat = Format;
        version.FormatVersion = Version;
        version.MaterialLength = Encrypted ? clear.Length : null;
        catalog.SecretVersions.Add(version);
        catalog.SecretPayloads.Add(new SecretPayloadRow { SecretVersionId = version.Id, Bytes = payload });
        return payload;
    }

    internal SecretProtectionContext Permanent(SecretDefinition definition, SecretRef reference) =>
        new SecretProtectionContext.Permanent(Installation(), definition, reference);

    internal SecretProtectionContext Candidate(ProtectedApplicationCredentialRow row)
    {
        if (!Encrypted) return new SecretProtectionContext.InstallationCheck(Guid.Empty);
        if (row.CandidatePlan is not { } plan || row.InputSlot is not { } slot)
            throw new InvalidDataException("Candidate secret protection scope is incomplete.");
        return new SecretProtectionContext.PlanCandidate(Installation(), DeploymentPlanId.Parse(plan.ToString()), row.Request,
            new(EnvironmentRecordId.Parse(row.Environment.ToString()), ApplicationRecordId.Parse(row.Application.ToString()), ManifestLocalId.Create(row.Resource)),
            ManifestLocalId.Create(slot), PostgreSqlProtectedApplicationCredentialIntake.Reference(row).Reference);
    }

    private Guid Installation() => _installation?.Id ?? (!Encrypted ? Guid.Empty :
        throw new InvalidOperationException("Secret protection policy is not initialized."));

    internal async ValueTask<byte[]> ProtectAsync(SecretProtectionContext scope, SecretMaterial material, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (_protector is null) return material.CopyBytes();
        ProtectedPayload payload;
        try { payload = await _protector.ProtectAsync(scope, material, token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { throw new InvalidOperationException("Secret protection failed."); }
        if (!Matches(payload.FormatId, payload.FormatVersion) || payload.Bytes.Length is < 1 or > MaximumOpaqueBytes)
        {
            CryptographicOperations.ZeroMemory(payload.Bytes);
            throw new InvalidDataException("Invalid protected secret payload.");
        }
        return payload.Bytes;
    }

    internal async ValueTask<SecretMaterial> UnprotectAsync(SecretProtectionContext scope, string format, int version,
        byte[] bytes, int? length, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!Matches(format, version) || Encrypted && (bytes.Length is < 1 or > MaximumOpaqueBytes))
            throw new InvalidDataException("Unsupported stored secret protection format.");
        if (_protector is null) return new SecretMaterial(bytes);
        SecretMaterial material;
        try { material = await _protector.UnprotectAsync(scope, new(format, version, bytes), token); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { throw new InvalidDataException("Protected secret authentication failed."); }
        var decodedLength = material.Length;
        if (decodedLength is >= 1 and <= SecretAdministration.MaxBytes && (length is null || length == decodedLength)) return material;
        material.Dispose();
        throw new InvalidDataException("Invalid protected secret material size.");
    }
}

internal sealed class SecretProtectionPolicyRow
{
    public int Singleton { get; set; }
    public Guid Installation { get; set; }
    public required string Mode { get; set; }
    public required string Format { get; set; }
    public int Version { get; set; }
    public byte[]? KeyCheck { get; set; }
}
