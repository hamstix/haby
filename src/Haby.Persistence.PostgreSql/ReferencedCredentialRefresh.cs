using System.Security.Cryptography;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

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
            var original = generation == applied.Generation ? applied : await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(row =>
                row.DeploymentId == applied.DeploymentId && row.Generation == generation, token);
            if (original is null) return null;
            var originalInputs = original.Inputs();
            var originalMembers = originalInputs.Acquisitions.Resources.Where(member => member.GroupId == group).ToArray();
            if (!originalMembers.SequenceEqual(chosen) || managed.Any(row => !ResourceContinuity.HasAcquisitionAuthority(row, originalInputs))) return null;
            var prepared = await db.DirectPlanImportGroups.AsNoTracking().SingleOrDefaultAsync(row => row.Plan == original.PlanId && row.Group == group, token);
            if (prepared is null || prepared.CredentiallessFormat is not null || prepared.CredentialResource != owner.Resource.Value ||
                ResourceObservationInputsCodec.DecodePrepared(prepared.Input, out var slot) is not { } frozen ||
                !frozen.Equals(new ResourceObservationInputs(originalMembers.Select(member => new ResourceObservationMemberInput(member.Resource, member.Input!, member.Credential)))))
                return null;
            var stage = await PostgreSqlDurableDeploymentPlanner.ReadRequestCredentialAsync(db, intake.Id, token);
            if (stage is null || stage.Request != group || stage.Environment != applied.EnvironmentRecordId || stage.Application != applied.ApplicationRecordId ||
                stage.Resource != owner.Resource.Value || stage.Secret != Guid.Parse(intake.Reference.SecretId.ToString()) ||
                stage.Version != Guid.Parse(intake.Reference.SecretVersionId.ToString()) || stage.InputSlot != selection.Slot ||
                slot is not null && slot != selection.Slot ||
                stage.ConfirmedReceipt is null || stage.CandidatePlan != original.PlanId ||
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
        var original = management.SourceGeneration == applied.Generation ? applied :
            await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == applied.DeploymentId &&
                row.Generation == management.SourceGeneration, token);
        var inputs = original.Inputs();
        if (!ResourceContinuity.HasAcquisitionAuthority(management, inputs) ||
            inputs.Acquisitions.Resource(resource) is not { Credential: { } intake, GroupId: { } group }) return null;
        var graph = DurableOperationGraphCodec.Decode(original.GraphJson);
        if (graph.Nodes.Where(node => node.ResourceId == resource).ToArray() is not [var producer]) return null;
        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(applied.DeploymentId.ToString()),
            DeploymentGeneration.Create(original.Generation), producer.Id);
        var receipt = await ResourceObservationReceiptIntegrity.ReadAsync(db, key, token);
        if (receipt is null || !await db.ProtectedCredentialOwners.AsNoTracking().AnyAsync(row => row.Stage == intake.Id &&
                row.Request == group && row.Environment == management.Environment && row.Application == management.Application &&
                row.Resource == management.Resource, token)) return null;
        var previous = applied.Inputs().Configuration!.ConnectionFor(resource)?.Replacement?.Candidate.Reference ?? intake.Reference;
        var owner = new ManagedResourceKey(inputs.Environment, inputs.Revision.ApplicationRecordId, resource);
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
            row.Version.ToString() == reference.Reference.SecretVersionId.ToString() && row.ConfirmedReceipt == null, token);
    }

    internal static async Task<bool> PromoteAsync(ManifestCatalogDbContext db, Guid plan, DurablePlanningInputs inputs,
        FrozenResourceConnection connection, DateTimeOffset at, CancellationToken token)
    {
        if (connection.Replacement is not { } replacement || !await IsCandidateAsync(db, plan, inputs, connection, token)) return false;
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
            return true;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(row.Material);
            if (permanent is not null) CryptographicOperations.ZeroMemory(permanent);
        }
    }

    internal static async Task<bool> ConfirmAsync(ManifestCatalogDbContext db, Guid plan, ManagedResourceKey owner,
        ProtectedCredentialReference credential, CancellationToken token)
    {
        var applied = await (from commit in db.DeploymentPlanCommits.AsNoTracking()
                             join generation in db.DeploymentGenerations.AsNoTracking()
                                 on new { commit.DeploymentId, commit.Generation, commit.PlanId }
                                 equals new { generation.DeploymentId, generation.Generation, generation.PlanId }
                             where commit.PlanId == plan
                             select generation).SingleOrDefaultAsync(token);
        if (applied is null || applied.EnvironmentRecordId.ToString() != owner.EnvironmentRecordId.ToString() ||
            applied.ApplicationRecordId.ToString() != owner.ApplicationRecordId.ToString()) return false;
        var inputs = applied.Inputs();
        var graph = DurableOperationGraphCodec.Decode(applied.GraphJson);
        var connection = inputs.Configuration!.ConnectionFor(owner.ResourceLocalId);
        if (connection?.Replacement is not { } proof || proof.Candidate != credential ||
            DurableOperationGraphCodec.Fingerprint(inputs, graph) != applied.Fingerprint ||
            graph.ReusedResources.SingleOrDefault(item => item.Resource == owner.ResourceLocalId) is not { } reuse ||
            reuse.ManagementId != proof.Association) return false;
        // The original receipt remains authoritative for association and producer identity.
        var receipt = await db.ResourceObservationReceipts.AsNoTracking().SingleOrDefaultAsync(row => row.Id == proof.Receipt &&
            row.Deployment == applied.DeploymentId && row.Generation == reuse.SourceGeneration, token);
        if (receipt is null) return false;
        var document = ResourceObservationReceiptIntegrity.Decode(receipt.Document);
        if (!document.Associations.Any(item => item.Management == proof.Association && item.Resource == owner.ResourceLocalId.Value)) return false;
        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(receipt.Deployment.ToString()), DeploymentGeneration.Create(receipt.Generation),
            OperationId.Create(document.Operations[0].Operation));
        return await ResourceObservationReceiptIntegrity.ReadAsync(db, key, token) is not null;
    }
}
