using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed record RetirementRecipient(string Subject, RecipientObservation Observation);
internal sealed record RetirementStart(int Version, Guid Deployment, long Generation, string Inventory,
    ReadyProof Ready, string Request, RetirementRecipient[] Recipients);
internal sealed record RetirementCatalog(ManagedObjectStateRow[] Objects, RuntimePublicationReceipt[] Revocations,
    string? StartHash);
internal sealed record ObjectTransitionSnapshot(int Version, Guid Deployment, long Generation, string InputFingerprint,
    ManagedObjectStateRow[] Objects);
internal sealed record WorkloadRetirementInputs(string Fingerprint, long? PriorApplied, int MemberCount,
    WorkloadUpdatePublication[] ObsoletePublications, WorkloadReferenceRetirement[] ReferenceRetirements, int RetainedWorkloads = 0);

/// <summary>Immutable update completion evidence. No current-rights inference from historical proof.</summary>
internal static partial class UpdateRetirementCompletion
{
    internal static WorkloadRetirementInputs Inputs(DeploymentGenerationRow source)
    {
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        if (graph.WorkloadUpdate is { } update)
        {
            var workload = update.Document;
            var retained = workload.Members.Count(x => x.RetainsDeployment);
            return new(update.Fingerprint, workload.Applied?.Generation, workload.Members.Length + (workload.SupersededIncomplete?.InitialMembers.Length ?? 0) - retained, workload.ObsoletePublications,
                workload.ReferenceRetirements ?? [], retained);
        }
        throw new InvalidDataException("Frozen Workload transition inventory required.");
    }
    internal static WorkloadUpdateMember[] InactiveRetainedWorkloads(DeploymentGenerationRow source) =>
        DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document.Members
            .Where(member => member.RetainsDeployment && member.Maintenance is { StopReference: null, EffectiveReplicas: 0 }).ToArray() ?? [];
    internal static string AppliedReason(DeploymentGenerationRow source) => InactiveRetainedWorkloads(source).Length == 0 ? "applied" : "applied-with-inactive-workload";
    internal const string Started = "RetirementStarted";
    private const string ObjectTransitions = "ObjectTransitions";
    internal static string Key(DeploymentGenerationRow source, Guid permission) =>
        "retire-" + source.DeploymentId.ToString("N") + "-" + source.Generation + "-" + permission.ToString("N");

    internal static async Task<InitialCompletionProof> RequireProofAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token)
    {
        var inventory = Inputs(source);
        var row = await db.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.DeploymentId == source.DeploymentId &&
            x.Generation == source.Generation && x.Stage == InitialRetirementCompletion.Stage, token);
        if (row.FormatVersion != 2 || row.InputFingerprint != source.Fingerprint || row.EvidenceJson.Length > 2097152 ||
            row.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(row.EvidenceJson)) throw new InvalidDataException("Update completion corrupt.");
        var proof = JsonSerializer.Deserialize(row.EvidenceJson, InitialCompletionMetadata.Default.InitialCompletionProof)
            ?? throw new InvalidDataException("Update completion missing.");
        if (proof.Version != 1 || proof.Id != row.Id || proof.Deployment != source.DeploymentId || proof.Generation != source.Generation ||
            proof.Plan != source.PlanId || proof.InputFingerprint != source.Fingerprint ||
            proof.InventoryHash != inventory.Fingerprint || proof.PriorApplied != inventory.PriorApplied ||
            proof.At != row.ConfirmedAt || proof.FreshReady.Submitted != proof.Submitted ||
            proof.Recipients is null || !proof.Recipients.Select(x => x.Subject).SequenceEqual(InitialRetirementCompletion.CompletionTargets(source).Select(x => x.Subject)) ||
            proof.Recipients.Any(x => !x.Observation.Absent || x.Observation.Evidence is null))
            throw new InvalidDataException("Update completion origin mismatch.");
        if (inventory.ReferenceRetirements.Length > 0)
        {
            var closed = inventory.ReferenceRetirements.Select(item => item.Association).ToArray();
            var associations = await db.ResourceManagement.AsNoTracking().Where(item => closed.Contains(item.Id)).ToArrayAsync(token);
            var applied = await db.ApplicationDeployments.AsNoTracking().Where(owner => owner.Id == source.DeploymentId)
                .Select(owner => owner.AppliedGeneration).SingleAsync(token);
            if (applied is null || associations.Length != closed.Length) throw new InvalidDataException("Completed Reference retirement unavailable.");
            foreach (var retirement in inventory.ReferenceRetirements)
            {
                var association = associations.Single(item => item.Id == retirement.Association);
                if (association.Deployment != source.DeploymentId || association.Environment != source.EnvironmentRecordId ||
                    association.Application != source.ApplicationRecordId || association.RetirementGeneration != source.Generation ||
                    association.RetirementCheckpoint != proof.Id || association.RetirementCheckpointHash != row.EvidenceFingerprint ||
                    await ReferenceRetirementAuthority.CompletedRetirementAsync(db, association, applied.Value, token) != retirement)
                    throw new InvalidDataException("Completed Reference retirement association differs.");
            }
        }
        await InitialRetirementCompletion.RequireCheckpointsAsync(db, source, proof, token);
        var samples = await InitialRetirementCompletion.RequireFreshSamplesAsync(db, source, proof.FreshReady, proof.Request, token);
        if (InitialRetirementCompletion.SamplesHash(samples) != proof.FreshSamplesHash ||
            await InitialRetirementCompletion.CatalogHashAsync(db, source, proof.Publications, token) != proof.CatalogHash)
            throw new InvalidDataException("Update completion prerequisites changed.");
        var request = await db.ObservationRecords.AsNoTracking().SingleAsync(x => x.DeploymentId == source.DeploymentId &&
            x.Generation == source.Generation && x.Kind == "Request" && x.Request == proof.Request, token);
        var input = JsonSerializer.Deserialize(request.InputJson, RolloutMetadata.Default.RolloutRequest);
        var result = request.Payload is null ? null : RolloutJson.Decode(request.Payload, inventory.RetainedWorkloads, inventory.MemberCount);
        if (input?.Action != "Observe" || input.Actor != proof.Actor || request.FinishedAt is null || result is not { Ready: true, Applied: true } ||
            result.CompletionReason != AppliedReason(source) || result.Retirement != proof.Id || result.Submitted != proof.Submitted || result.SavedReady != proof.SavedReady || result.AppliedGeneration != source.Generation)
            throw new InvalidDataException("Update completion request mismatch.");
        return proof;
    }

    internal static async Task<string> CatalogHashAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token)
    {
        if (DurableOperationGraphCodec.Decode(source.GraphJson).HasIncompleteSupersession) return await CorrectiveCatalogHashAsync(db, source, token);
        var inventory = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate!;
        var objects = await ReadOrdinaryObjectsAsync(db, source, token);
        return await CatalogHashCoreAsync(db, source, inventory, objects, token);
    }

    private static async Task<ManagedObjectStateRow[]> ReadOrdinaryObjectsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token)
    {
        var saved = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
            x.Generation == source.Generation && x.Stage == ObjectTransitions, token);
        if (saved is null) throw new InvalidDataException("Object-transition checkpoint unavailable.");
        if (saved.FormatVersion != 1 || saved.InputFingerprint != source.Fingerprint || saved.EvidenceJson.Length > 2097152 ||
            saved.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(saved.EvidenceJson)) throw new InvalidDataException("Object-transition checkpoint corrupt.");
        var snapshot = JsonSerializer.Deserialize(saved.EvidenceJson, UpdateCompletionMetadata.Default.ObjectTransitionSnapshot);
        if (snapshot is not { Version: 1 } || snapshot.Deployment != source.DeploymentId || snapshot.Generation != source.Generation || snapshot.InputFingerprint != source.Fingerprint || snapshot.Objects is null)
            throw new InvalidDataException("Object-transition checkpoint origin mismatch.");
        await ValidateObjectsAsync(db, source, snapshot.Objects, token);
        return snapshot.Objects;
    }

    // Called with the owner row locked in the same transaction as completion.
    // Freeze actual projection rows before publishing the completed proof.
    internal static async Task CaptureObjectsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, DateTimeOffset at, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is null || !await db.ApplicationDeployments.AsNoTracking().AnyAsync(x =>
            x.Id == source.DeploymentId && x.DesiredGeneration == source.Generation, token))
            throw new InvalidDataException("Current locked object-transition owner required.");
        if (await db.GenerationStageCheckpoints.AnyAsync(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation && x.Stage == ObjectTransitions, token)) return;
        var objects = await CurrentObjectsAsync(db, source, token);
        await ValidateObjectsAsync(db, source, objects, token);
        var json = JsonSerializer.Serialize(new ObjectTransitionSnapshot(1, source.DeploymentId, source.Generation, source.Fingerprint, objects),
            UpdateCompletionMetadata.Default.ObjectTransitionSnapshot);
        if (System.Text.Encoding.UTF8.GetByteCount(json) > 2097152) throw new InvalidDataException("Object-transition checkpoint exceeds bound.");
        db.GenerationStageCheckpoints.Add(new()
        {
            Id = Guid.CreateVersion7(),
            DeploymentId = source.DeploymentId,
            Generation = source.Generation,
            Stage = ObjectTransitions,
            FormatVersion = 1,
            InputFingerprint = source.Fingerprint,
            EvidenceJson = json,
            EvidenceFingerprint = ResourcesReadyCheckpointCodec.Hash(json),
            ConfirmedAt = at
        });
        await db.SaveChangesAsync(token);
    }

    private static async Task<ManagedObjectStateRow[]> CurrentObjectsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token)
    {
        if (await db.ManagedObjectStates.Where(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation)
            .SumAsync(x => (long)x.Payload.Length, token) > 2097152) throw new InvalidDataException("Current-object evidence exceeds bound.");
        return await db.ManagedObjectStates.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation)
            .OrderBy(x => x.ManagedWorkloadId).ThenBy(x => x.Role).Take(513).ToArrayAsync(token);
    }

    private static async Task ValidateObjectsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, ManagedObjectStateRow[] objects, CancellationToken token)
    {
        var inventory = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate!;
        var companions = inventory.Document.Members.SelectMany(member => (member.CompanionUpdates ?? []).Select(item => (member.ManagedIdentity, Update: item))).ToArray();
        var companionKeys = companions.Select(item => (item.ManagedIdentity, Role: "adopted-" + item.Update.Member)).ToHashSet();
        var deploymentObjects = objects.Where(item => !companionKeys.Contains((item.ManagedWorkloadId, item.Role))).ToArray();
        if (objects.Length != inventory.Document.Members.Count(x => !x.RetainsDeployment) + companions.Length ||
            companions.Any(item => !objects.Any(row => row.ManagedWorkloadId == item.ManagedIdentity && row.Role == "adopted-" + item.Update.Member &&
                row.OriginGeneration == (item.Update.Previous?.OriginGeneration ?? source.Generation) && row.OriginOperation == (item.Update.Previous?.OriginOperation ?? row.OperationId))) ||
            deploymentObjects.Any(x => !inventory.Document.Members.Any(m => !m.RetainsDeployment && m.ManagedIdentity == x.ManagedWorkloadId &&
            x.OriginGeneration == (m.OriginGeneration ?? inventory.Document.BaselineGeneration) && x.OriginOperation == m.Operation)) ||
            objects.Select(x => (x.ManagedWorkloadId, x.Role)).Distinct().Count() != objects.Length ||
            objects.Any(x => x.DeploymentId != source.DeploymentId || x.Generation != source.Generation || x.Payload.Length > 1048576 || x.Format <= 0))
            throw new InvalidDataException("Complete update current-object evidence required.");
        var keys = objects.Select(obj => (obj.Generation, obj.OperationId)).Distinct().ToArray();
        var actions = await AppliedMemberFacts.ReadSelectedActionsAsync(db, source.DeploymentId, keys, token);
        foreach (var obj in objects)
        {
            var action = actions[(obj.Generation, obj.OperationId)];
            if (string.IsNullOrWhiteSpace(obj.Role) || obj.Payload != action.Output.Payload || obj.Contract != action.Output.Contract ||
                action.Intent.ManagedIdentity != obj.ManagedWorkloadId || action.Intent.InputFingerprint != source.Fingerprint)
                throw new InvalidDataException("Current-object receipt mismatch.");
        }
    }

    private static async Task<string> CatalogHashCoreAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        WorkloadUpdateInventory inventory, ManagedObjectStateRow[] objects, CancellationToken token)
    {
        var evidence = await RetirementEvidenceAsync(db, source, Inputs(source), token);
        return ResourcesReadyCheckpointCodec.Hash(JsonSerializer.Serialize(new RetirementCatalog(objects, evidence.Revocations, evidence.StartHash),
            UpdateCompletionMetadata.Default.RetirementCatalog));
    }

    private static async Task<(RuntimePublicationReceipt[] Revocations, string? StartHash)> RetirementEvidenceAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, WorkloadRetirementInputs inventory, CancellationToken token)
    {
        var start = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
            x.Generation == source.Generation && x.Stage == Started, token);
        if (inventory.ObsoletePublications.Length > 0 && start is null || inventory.ObsoletePublications.Length == 0 && start is not null)
            throw new InvalidDataException("Retirement-start evidence mismatch.");
        if (start is not null)
        {
            var value = JsonSerializer.Deserialize(start.EvidenceJson, UpdateCompletionMetadata.Default.RetirementStart);
            if (start.FormatVersion != 1 || start.InputFingerprint != source.Fingerprint || start.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(start.EvidenceJson) ||
                value is not { Version: 1 } || value.Deployment != source.DeploymentId || value.Generation != source.Generation || value.Inventory != inventory.Fingerprint ||
                value.Recipients.Length != inventory.MemberCount || value.Recipients.Any(x => !x.Observation.Absent || x.Observation.Evidence is null) ||
                !value.Recipients.Select(x => x.Subject).SequenceEqual(InitialRetirementCompletion.CompletionTargets(source).Select(x => x.Subject)))
                throw new InvalidDataException("Retirement-start origin mismatch.");
            await InitialRetirementCompletion.RequireFreshSamplesAsync(db, source, value.Ready, value.Request, token);
        }
        var receipts = new List<RuntimePublicationReceipt>();
        foreach (var obsolete in inventory.ObsoletePublications.OrderBy(x => x.Permission))
        {
            var row = await db.RuntimePublicationReceipts.AsNoTracking().SingleAsync(x => x.RequestKey == Key(source, obsolete.Permission), token);
            var receipt = InternalRuntimePublication.ReadReceipt(row);
            var original = InternalRuntimePublication.ReadReceipt(await db.RuntimePublicationReceipts.AsNoTracking().SingleAsync(x => x.RequestKey == obsolete.Request, token));
            if (receipt.Request.Operation != RuntimePublicationOperation.RevokePermission || receipt.Request.Binding != obsolete.Binding || receipt.Request.Revision != obsolete.Revision ||
                receipt.Request.ExpectedToken != obsolete.PermissionToken || receipt.Outcome != RuntimePublicationOutcome.Revoked || receipt.Before != original.After ||
                receipt.After is not { Status: "Revoked" } || receipt.After.Id != obsolete.Permission || receipt.Binding.Token != obsolete.BindingToken ||
                original.Id != obsolete.Receipt || original.After?.Token != obsolete.PermissionToken ||
                obsolete.ReceiptHash != ResourcesReadyCheckpointCodec.Hash(RuntimePublicationCodec.Encode(original)))
                throw new InvalidDataException("Exact obsolete revocation proof mismatch.");
            receipts.Add(receipt);
        }
        return (receipts.ToArray(), start?.EvidenceFingerprint);
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(RetirementStart))]
[JsonSerializable(typeof(RetirementCatalog))]
[JsonSerializable(typeof(ObjectTransitionSnapshot))]
[JsonSerializable(typeof(CorrectiveObjectTransitionSnapshot))]
[JsonSerializable(typeof(CorrectiveRetirementCatalog))]
internal partial class UpdateCompletionMetadata : JsonSerializerContext;
