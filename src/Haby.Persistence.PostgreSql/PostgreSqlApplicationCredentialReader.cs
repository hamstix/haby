using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed class PostgreSqlApplicationCredentialReader(IDbContextFactory<ManifestCatalogDbContext> contexts)
    : IApplicationCredentialReader
{
    public async ValueTask<ConfirmedApplicationCredential?> FindAsync(ManagedResourceKey owner, SecretRef reference,
        CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var generated = await PostgreSqlGeneratedCredentialSlots.ReadAsync(db,
            new(owner, GeneratedCredentialSlot.ApplicationPassword), GeneratedCredentialSlot.RandomPasswordV1, cancellationToken, validateMaterial: false);
        if (generated?.Outcome == GeneratedCredentialOutcome.Existing && generated.Reference == reference)
            return new(owner, reference, ApplicationCredentialProvenance.Generated);
        return await ConfirmImportedAsync(db, owner, reference, cancellationToken)
            ? new(owner, reference, ApplicationCredentialProvenance.Imported) : null;
    }

    internal static async Task<bool> ConfirmImportedAsync(ManifestCatalogDbContext db, ManagedResourceKey owner,
        SecretRef reference, CancellationToken token, ResourceObservationReceiptIntegrity.VerifiedDirectGroup? verifiedGroup = null)
    {
        var environment = Guid.Parse(owner.EnvironmentRecordId.ToString());
        var application = Guid.Parse(owner.ApplicationRecordId.ToString());
        var secret = Guid.Parse(reference.SecretId.ToString());
        var version = Guid.Parse(reference.SecretVersionId.ToString());
        var proof = await db.ProtectedApplicationCredentials.AsNoTracking().Where(x => x.Environment == environment &&
            x.Application == application && x.Resource == owner.ResourceLocalId.Value && x.Secret == secret && x.Version == version)
            .Select(x => new { x.Id, x.ConfirmedReceipt, x.InputSlot, x.CandidatePlan, x.PromotionJson, x.ProtectionFormat, x.FormatVersion }).SingleOrDefaultAsync(token);
        if (proof is null) return false;
        var maximumOpaque = db.SecretProtection.Encrypted ? PostgreSqlSecretProtection.MaximumOpaqueBytes : SecretAdministration.MaxBytes;
        if (!await db.SecretPayloads.AsNoTracking().AnyAsync(x => x.SecretVersionId == version && x.Bytes.Length > 0 && x.Bytes.Length <= maximumOpaque, token))
            return false;
        if (proof.InputSlot == ReferencedCredentialRefresh.CandidateSlot)
            return proof.ConfirmedReceipt is null && proof.CandidatePlan is { } candidate &&
                proof.ProtectionFormat == db.SecretProtection.Format && proof.FormatVersion == db.SecretProtection.Version &&
                await ReferencedCredentialRefresh.ConfirmAsync(db, candidate, owner, new(proof.Id, reference), proof.PromotionJson, token);
        if (proof.PromotionJson is not null || proof.ConfirmedReceipt is not { } receiptId) return false;
        if (verifiedGroup is not null && verifiedGroup.SharesCredentialSnapshot(db))
            return verifiedGroup.ConfirmsCredential(owner, proof.Id, reference, receiptId);
        var receipt = await db.ResourceObservationReceipts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == receiptId, token);
        if (receipt is null) return false;
        var document = ResourceObservationReceiptIntegrity.Decode(receipt.Document);
        return await ResourceObservationReceiptIntegrity.ReadAsync(db, new(ApplicationDeploymentId.Parse(receipt.Deployment.ToString()),
            DeploymentGeneration.Create(receipt.Generation), OperationId.Create(document.Operations[0].Operation)), token) is not null;
    }
}
