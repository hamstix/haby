using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed record ReferencedCredentialPromotionFact(int Version, Guid Plan, Guid Deployment, long Generation,
    string Fingerprint, Guid Environment, Guid Application, string Resource, Guid Association, Guid Receipt,
    Guid Stage, Guid Secret, Guid SecretVersion, Guid PreviousSecret, Guid PreviousVersion);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, AllowDuplicateProperties = false,
    RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(ReferencedCredentialPromotionFact))]
internal partial class ReferencedCredentialPromotionJsonContext : JsonSerializerContext;

internal static class ReferencedCredentialRefresh
{
    internal const string CandidateSlot = "imported-login-replacement";

    internal sealed record Binding(ManifestLocalId Resource, Guid Group, ReferencedCredentialReplacementProof Proof);

    internal static async Task<ManifestLocalId?> ResolveSelectionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow applied,
        InstalledCredentialSelection selection, PrepareResourceAcquisition preparation, CancellationToken token)
    {
        try
        {
            var current = applied.Inputs();
            var selected = selection.Members.ToHashSet();
            if (selected.Count == 0 || selected.Count != selection.Members.Count) return null;
            var chosen = current.Acquisitions.Resources.Where(member => selected.Contains(member.Resource)).ToArray();
            if (chosen.Length != selected.Count || chosen.Any(member => member.Mode != ResourceAcquisitionMode.Reference || member.GroupId is null) ||
                chosen.Select(member => member.GroupId).Distinct().ToArray() is not [Guid group] ||
                current.Acquisitions.Resources.Count(member => member.GroupId == group) != chosen.Length ||
                chosen.Where(member => member.Credential is not null).ToArray() is not [var owner] || owner.Credential is not { } intake)
                return null;

            var resources = selected.Select(member => member.Value).ToArray();
            var managed = await db.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == applied.DeploymentId &&
                row.Environment == applied.EnvironmentRecordId && row.Application == applied.ApplicationRecordId && resources.Contains(row.Resource) &&
                row.Origin == ResourceOrigin.Referenced && row.Authority == ResourceLifecycleAuthority.ConsumptionOnly).ToArrayAsync(token);
            if (managed.Length != selected.Count || managed.Select(row => row.Resource).Distinct().Count() != selected.Count ||
                managed.Select(row => row.SourceGeneration).Distinct().ToArray() is not [var generation] || generation > applied.Generation)
                return null;
            var admissions = await DirectResourceAdmission.ReadBatchAsync(db, managed, token);
            var originalMembers = admissions.Values.Select(member => member.Inputs.Owned.Acquisition)
                .OrderBy(member => member.Resource.Value, StringComparer.Ordinal).ToArray();
            if (!originalMembers.SequenceEqual(chosen.OrderBy(member => member.Resource.Value, StringComparer.Ordinal)) ||
                admissions.Values.Select(member => member.Fact.Plan).Distinct().ToArray() is not [var originalPlan]) return null;
            var prepared = await db.DirectPlanImportGroups.AsNoTracking().SingleOrDefaultAsync(row => row.Plan == originalPlan && row.Group == group, token);
            if (prepared is null || prepared.CredentiallessFormat is not null || prepared.CredentialResource != owner.Resource.Value ||
                ResourceObservationInputsCodec.DecodePrepared(prepared.Input, out var slot) is not { } frozen ||
                !frozen.Equals(new ResourceObservationInputs(originalMembers.Select(member => new ResourceObservationMemberInput(member.Resource, member.Input!, member.Credential)))))
                return null;
            var stage = await PostgreSqlDurableDeploymentPlanner.ReadRequestCredentialAsync(db, intake.Id, token);
            if (stage is null || stage.Request != group || stage.Environment != applied.EnvironmentRecordId || stage.Application != applied.ApplicationRecordId ||
                stage.Resource != owner.Resource.Value || stage.Secret != Guid.Parse(intake.Reference.SecretId.ToString()) ||
                stage.Version != Guid.Parse(intake.Reference.SecretVersionId.ToString()) || stage.InputSlot != selection.Slot ||
                slot != selection.Slot ||
                stage.ConfirmedReceipt is null || stage.CandidatePlan != originalPlan ||
                !preparation.MatchesPreparedInput(selection.Input, selection.Slot, frozen.Resources.ToDictionary(member => member.Resource, member => member.Input)))
                return null;
            // The ordinary locked BindAsync verifies the same original association, receipt and current credential before any candidate is persisted.
            return owner.Resource;
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        { return null; }
    }
    internal static async Task<Binding?> BindAsync(ManifestCatalogDbContext db, DeploymentGenerationRow applied,
        ManifestLocalId resource, ProtectedCredentialReference candidate, CancellationToken token)
    {
        var management = await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(row =>
            row.Deployment == applied.DeploymentId && row.Environment == applied.EnvironmentRecordId &&
            row.Application == applied.ApplicationRecordId && row.Resource == resource.Value &&
            row.Origin == ResourceOrigin.Referenced && row.Authority == ResourceLifecycleAuthority.ConsumptionOnly, token);
        if (management is null || management.SourceGeneration > applied.Generation) return null;
        var original = await DirectResourceAdmission.ReadAsync(db, management, token);
        if (original.Inputs.Owned.Acquisition is not { Credential: { } intake, GroupId: { } group } ||
            original.OwnNodes is not [var producer]) return null;
        var receipt = await ResourceObservationReceiptIntegrity.ReadDirectAsync(db, original, producer, token);
        if (receipt is null || !await db.ProtectedCredentialOwners.AsNoTracking().AnyAsync(row => row.Stage == intake.Id &&
                row.Request == group && row.Environment == management.Environment && row.Application == management.Application &&
                row.Resource == management.Resource, token)) return null;
        var previous = applied.Inputs().Configuration!.ConnectionFor(resource)?.Replacement?.Candidate.Reference ?? intake.Reference;
        var owner = new ManagedResourceKey(original.Inputs.Environment, original.Inputs.Revision.ApplicationRecordId, resource);
        if (candidate.Reference == previous || !await PostgreSqlApplicationCredentialReader.ConfirmImportedAsync(db, owner, previous, token)) return null;
        return new(resource, group, new(management.Id, receipt.Id, previous, candidate));
    }

    internal static async Task<FrozenResourceConnection?> FindNewAsync(ManifestCatalogDbContext db, DurablePlanningInputs inputs,
        DurableOperationGraph graph, CancellationToken token)
    {
        var selected = inputs.Configuration!.Connections.Where(item => item.Replacement is not null).ToArray();
        if (selected.Length == 0) return null;
        if (graph.Baseline is not { } baseline) throw new InvalidDataException("Credential replacement baseline is unavailable.");
        var deployment = Guid.Parse(baseline.Deployment.ToString());
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == deployment &&
            row.Generation == baseline.Generation && row.Fingerprint == baseline.Fingerprint, token) ?? throw new InvalidDataException();
        var before = source.Inputs().Configuration!;
        var changed = selected.Where(item => item.Replacement != before.ConnectionFor(item.Resource)?.Replacement).ToArray();
        if (changed.Length > 1) throw new InvalidDataException("Credential replacement selection is ambiguous.");
        return changed.SingleOrDefault();
    }

    internal static async Task<bool> IsCandidateAsync(ManifestCatalogDbContext db, Guid plan,
        DurablePlanningInputs inputs, FrozenResourceConnection connection, CancellationToken token)
    {
        if (connection.Replacement is not { } replacement) return false;
        var reference = replacement.Candidate;
        var environment = Guid.Parse(inputs.Environment.ToString());
        var application = Guid.Parse(inputs.Revision.ApplicationRecordId.ToString());
        return await db.ProtectedApplicationCredentials.AsNoTracking().AnyAsync(row => row.Id == reference.Id &&
            row.CandidatePlan == plan && row.InputSlot == CandidateSlot && row.Environment == environment && row.Application == application &&
            row.Resource == connection.Resource.Value && row.Secret.ToString() == reference.Reference.SecretId.ToString() &&
            row.Version.ToString() == reference.Reference.SecretVersionId.ToString() && row.ConfirmedReceipt == null && row.PromotionJson == null, token);
    }

    internal static async Task<bool> PromoteAsync(ManifestCatalogDbContext db, DeploymentPlanCommitRow commit, string fingerprint,
        DurablePlanningInputs inputs, FrozenResourceConnection connection, CancellationToken token)
    {
        if (connection.Replacement is not { } replacement || !await IsCandidateAsync(db, commit.PlanId, inputs, connection, token)) return false;
        var at = commit.CommittedAt;
        var row = await db.ProtectedApplicationCredentials.AsNoTracking().SingleAsync(item => item.Id == replacement.Candidate.Id, token);
        byte[]? permanent = null;
        try
        {
            using var material = await PostgreSqlProtectedApplicationCredentialIntake.ReadMaterialAsync(db, row, token);
            if (material is null || await db.Secrets.AnyAsync(item => item.Id == row.Secret, token)) return false;
            var owner = new ManagedResourceKey(inputs.Environment, inputs.Revision.ApplicationRecordId, connection.Resource);
            var definition = new SecretDefinition(new SecretOwner.Resource(owner), SecretPurpose.ApplicationLogin);
            var secret = SecretRowMapping.Create(definition, row.Secret, db.SecretProtection.Backend);
            secret.CreatedAt = at;
            db.Secrets.Add(secret);
            var version = new SecretVersionRow
            {
                Id = row.Version,
                SecretId = row.Secret,
                Number = 1,
                CreatedAt = at,
                ProtectionFormat = db.SecretProtection.Format
            };
            var clear = material.CopyBytes();
            try { permanent = await db.SecretProtection.AddVersionAsync(db, definition, version, clear, token); }
            finally { CryptographicOperations.ZeroMemory(clear); }
            await db.SaveChangesAsync(token);
            secret.CurrentVersionId = row.Version;
            await db.SaveChangesAsync(token);
            var fact = new ReferencedCredentialPromotionFact(1, commit.PlanId, commit.DeploymentId, commit.Generation, fingerprint,
                row.Environment, row.Application, row.Resource, replacement.Association, replacement.Receipt,
                row.Id, row.Secret, row.Version, Guid.Parse(replacement.Previous.SecretId.ToString()), Guid.Parse(replacement.Previous.SecretVersionId.ToString()));
            var json = JsonSerializer.Serialize(fact, ReferencedCredentialPromotionJsonContext.Default.ReferencedCredentialPromotionFact);
            return await db.ProtectedApplicationCredentials.Where(item => item.Id == row.Id && item.CandidatePlan == commit.PlanId &&
                item.InputSlot == CandidateSlot && item.ConfirmedReceipt == null && item.PromotionJson == null)
                .ExecuteUpdateAsync(set => set.SetProperty(item => item.PromotionJson, json), token) == 1;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(row.Material);
            if (permanent is not null) CryptographicOperations.ZeroMemory(permanent);
        }
    }

    internal static async Task<bool> ConfirmAsync(ManifestCatalogDbContext db, Guid plan, ManagedResourceKey owner,
        ProtectedCredentialReference credential, string? promotionJson, CancellationToken token)
    {
        if (promotionJson is null || Encoding.UTF8.GetByteCount(promotionJson) > 4096) return false;
        ReferencedCredentialPromotionFact? fact;
        try { fact = JsonSerializer.Deserialize(promotionJson, ReferencedCredentialPromotionJsonContext.Default.ReferencedCredentialPromotionFact); }
        catch (JsonException) { return false; }
        if (fact is not { Version: 1 } || JsonSerializer.Serialize(fact, ReferencedCredentialPromotionJsonContext.Default.ReferencedCredentialPromotionFact) != promotionJson ||
            fact.Plan != plan || fact.Generation <= 0 || fact.Fingerprint.Length != 67 || fact.Stage != credential.Id ||
            fact.Environment != Guid.Parse(owner.EnvironmentRecordId.ToString()) || fact.Application != Guid.Parse(owner.ApplicationRecordId.ToString()) ||
            fact.Resource != owner.ResourceLocalId.Value || fact.Secret != Guid.Parse(credential.Reference.SecretId.ToString()) ||
            fact.SecretVersion != Guid.Parse(credential.Reference.SecretVersionId.ToString()) || fact.PreviousSecret == fact.Secret ||
            fact.Association == Guid.Empty || fact.Receipt == Guid.Empty || fact.Deployment == Guid.Empty ||
            fact.PreviousSecret == Guid.Empty || fact.PreviousVersion == Guid.Empty) return false;
        var association = await db.ResourceManagement.AsNoTracking().SingleOrDefaultAsync(row => row.Id == fact.Association &&
            row.Deployment == fact.Deployment && row.Environment == fact.Environment && row.Application == fact.Application &&
            row.Resource == fact.Resource && row.SourceGeneration < fact.Generation && row.Origin == ResourceOrigin.Referenced &&
            row.Authority == ResourceLifecycleAuthority.ConsumptionOnly, token);
        if (association is null) return false;
        var original = await DirectResourceAdmission.ReadAsync(db, association, token);
        if (original.OwnNodes is not [var producer] || original.Inputs.Owned.Acquisition.Credential is null ||
            await ResourceObservationReceiptIntegrity.ReadDirectAsync(db, original, producer, token) is not { } receipt || receipt.Id != fact.Receipt)
            return false;
        var secret = await db.Secrets.AsNoTracking().Where(row => row.Id == fact.Secret && row.CurrentVersionId == fact.SecretVersion &&
            db.SecretVersions.Any(version => version.Id == fact.SecretVersion && version.SecretId == fact.Secret &&
                version.ProtectionFormat == db.SecretProtection.Format && version.FormatVersion == db.SecretProtection.Version)).SingleOrDefaultAsync(token);
        var definition = new SecretDefinition(new SecretOwner.Resource(owner), SecretPurpose.ApplicationLogin);
        return secret is not null && SecretRowMapping.Matches(definition, secret, db.SecretProtection.Backend);
    }
}
