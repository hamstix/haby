using System.Security.Cryptography;
using System.Text;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

/// <summary>Private credential material for server-side verification of the committed owner.</summary>
public sealed class PostgreSqlProtectedApplicationCredentialIntake(IDbContextFactory<ManifestCatalogDbContext> contexts)
    : IProtectedApplicationCredentialIntake
{
    internal static bool Valid(byte[] bytes)
    {
        if (bytes.Length is < 1 or > 65536) return false;
        try
        {
            var chars = new UTF8Encoding(false, true).GetChars(bytes);
            try { return !chars.Contains('\0'); }
            finally { Array.Clear(chars); }
        }
        catch (DecoderFallbackException) { return false; }
    }

    public async ValueTask<SecretMaterial?> ResolveStagedAsync(ProtectedCredentialReference reference,
        ManagedResourceKey owner, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var environment = Guid.Parse(owner.EnvironmentRecordId.ToString());
        var application = Guid.Parse(owner.ApplicationRecordId.ToString());
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await AcquisitionMutationGate.LockAsync(db, environment, application, cancellationToken);
        if (!await db.ProtectedCredentialOwners.AsNoTracking().AnyAsync(x => x.Stage == reference.Id &&
            x.Environment == environment && x.Application == application && x.Resource == owner.ResourceLocalId.Value, cancellationToken)) return null;
        var row = await db.ProtectedApplicationCredentials.AsNoTracking().SingleOrDefaultAsync(x => x.Id == reference.Id &&
            x.Environment == environment && x.Application == application && x.Resource == owner.ResourceLocalId.Value, cancellationToken);
        if (row is null) return null;
        try { return Reference(row) == reference ? await ReadMaterialAsync(db, row, cancellationToken) : null; }
        finally { CryptographicOperations.ZeroMemory(row.Material); }
    }

    internal static async ValueTask<SecretMaterial?> ReadMaterialAsync(ManifestCatalogDbContext catalog,
        ProtectedApplicationCredentialRow row, CancellationToken token)
    {
        try
        {
            var protection = catalog.SecretProtection;
            var material = await protection.UnprotectAsync(protection.Candidate(row), row.ProtectionFormat, row.FormatVersion,
                row.Material, null, token);
            var clear = material.CopyBytes();
            try
            {
                if (Valid(clear)) return material;
                material.Dispose();
                return null;
            }
            finally { CryptographicOperations.ZeroMemory(clear); }
        }
        catch (InvalidDataException) { return null; }
    }

    internal static ProtectedCredentialReference Reference(ProtectedApplicationCredentialRow row) =>
        new(row.Id, new(SecretId.Parse(row.Secret.ToString()), SecretVersionId.Parse(row.Version.ToString())));
}
