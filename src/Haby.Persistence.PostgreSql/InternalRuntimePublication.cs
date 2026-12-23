using System.Data;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

/// <summary>Friend-only metadata authorization. This is neither authentication nor delivery.</summary>
internal sealed class InternalRuntimePublication(IDbContextFactory<ManifestCatalogDbContext> contexts,
    InternalWorkloadConfiguration configuration, InternalDurableActions identities, TimeProvider clock,
    Action<RuntimePublicationReceipt>? afterCommit = null)
{
    internal static void ValidateBinding(RuntimeIdentityBindingRow row)
    {
        if (row.ConcurrencyToken == Guid.Empty || (row.Status switch
        {
            "Prepared" => row.RevokedAt is not null || row.RevokedBy is not null,
            "Revoked" => row.RevokedAt is null || string.IsNullOrWhiteSpace(row.RevokedBy) || row.RevokedBy.Length > 256 || row.RevokedAt.Value.Offset != TimeSpan.Zero,
            _ => true
        })) throw new InvalidDataException("Invalid runtime binding lifecycle.");
    }
    internal static RuntimeBindingState BindingState(RuntimeIdentityBindingRow row)
    {
        ValidateBinding(row);
        return new(row.Id, row.Status, row.ConcurrencyToken, row.RevokedBy, row.RevokedAt);
    }
    internal static RuntimePermissionState? PermissionState(RuntimeConfigurationPermissionRow? row)
    {
        if (row is null) return null;
        if (row.Status is not ("Published" or "Revoked") || row.ConcurrencyToken == Guid.Empty || row.Id == Guid.Empty)
            throw new InvalidDataException("Invalid runtime permission lifecycle.");
        return new(row.Id, row.BindingId, row.RevisionId, row.Status, row.ConcurrencyToken, row.CreatedBy, row.CreatedAt,
            row.ChangedBy, row.ChangedAt, row.LastRequest);
    }

    // Direct immutable evidence only. Historical completion/replay may read the
    // original publication even after it was revoked. New effects separately
    // establish its fresh current authority from the accepted transition.
    internal static async Task<InternalPreparedRuntime> RetainedRuntimeAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, ManagedWorkloadRow managed, RuntimeIdentityBindingRow binding, OwnedObjectRow identity,
        IReadOnlyList<WorkloadUpdatePublication> publications, IReadOnlyList<ManifestLocalId> selected, CancellationToken token)
    {
        if (selected.Count == 0 || selected.Count != publications.Count || selected.Distinct().Count() != selected.Count ||
            publications.Select(item => item.Revision).Distinct().Count() != publications.Count ||
            publications.Any(item => item.Binding != binding.Id) || binding.ManagedWorkloadId != managed.Id ||
            identity.ManagedWorkloadId != managed.Id || identity.DeploymentId != source.DeploymentId || identity.Role != binding.Role ||
            binding.EnvironmentId != source.EnvironmentRecordId || managed.EnvironmentId != source.EnvironmentRecordId ||
            managed.ApplicationId != source.ApplicationRecordId || managed.DeploymentId != source.DeploymentId ||
            managed.ProviderId != binding.ProviderId)
            throw new InvalidDataException("Retained runtime identity or recipient roster differs.");
        var ids = publications.Select(item => item.Revision).ToArray();
        var keys = publications.Select(item => item.Request).ToArray();
        var receipts = await db.RuntimePublicationReceipts.AsNoTracking().Where(row => keys.Contains(row.RequestKey)).ToArrayAsync(token);
        var documents = await db.ConfigurationDocuments.AsNoTracking().Where(row => ids.Contains(row.Id))
            .Select(row => new { row.Id, row.DeploymentId, row.Generation, row.Component, row.Document, row.Fingerprint }).ToArrayAsync(token);
        var recipients = await db.WorkloadConfigurationRecipients.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId &&
            row.Component == managed.Component && row.Workload == managed.Workload && ids.Contains(row.RevisionId)).Take(ids.Length + 1).ToArrayAsync(token);
        if (receipts.Length != publications.Count || documents.Length != publications.Count || recipients.Length != publications.Count)
            throw new InvalidDataException("Retained runtime publication coverage differs.");
        var mapping = new Dictionary<ManifestLocalId, ConfigurationDocumentRevisionId>();
        foreach (var publication in publications)
        {
            var row = receipts.Single(item => item.RequestKey == publication.Request);
            var receipt = ReadReceipt(row);
            var origin = receipt.Request.Origin ?? throw new InvalidDataException("Retained runtime publication origin unavailable.");
            var document = documents.Single(item => item.Id == publication.Revision);
            var recipient = recipients.Single(item => item.RevisionId == publication.Revision);
            if (receipt.Id != publication.Receipt || receipt.Outcome != RuntimePublicationOutcome.Published ||
                receipt.Request.Operation != RuntimePublicationOperation.PublishPermission || receipt.Request.Binding != binding.Id ||
                receipt.Request.Revision != publication.Revision || receipt.Binding.Id != binding.Id || receipt.Binding.Token != publication.BindingToken ||
                receipt.After is not { Status: "Published" } permission || permission.Id != publication.Permission ||
                permission.Binding != binding.Id || permission.Revision != publication.Revision || permission.LastRequest != publication.Request ||
                permission.Token != publication.PermissionToken || ResourcesReadyCheckpointCodec.Hash(row.Payload) != publication.ReceiptHash ||
                origin.Deployment != source.DeploymentId || origin.Generation > source.Generation || origin.Environment != binding.EnvironmentId ||
                origin.Application != source.ApplicationRecordId || origin.ManagedWorkload != managed.Id || origin.Component != managed.Component ||
                origin.Workload != managed.Workload || origin.IdentityGeneration != identity.Generation || origin.IdentityOperation != identity.OperationId ||
                document.DeploymentId != origin.Deployment || document.Generation != origin.Generation || document.Component != origin.Component ||
                document.Document != origin.Document || document.Fingerprint != origin.ArtifactFingerprint ||
                recipient.Generation != origin.Generation || recipient.Document != origin.Document || recipient.CheckpointId != origin.Checkpoint ||
                recipient.InputFingerprint != origin.Fingerprint || !mapping.TryAdd(ManifestLocalId.Create(origin.Document),
                    ConfigurationDocumentRevisionId.Parse(publication.Revision.ToString())))
                throw new InvalidDataException("Retained runtime publication proof differs.");
        }
        if (!mapping.Keys.ToHashSet().SetEquals(selected)) throw new InvalidDataException("Retained runtime document selection differs.");
        return new(binding.Id, binding.Audience, identity.Contract, identity.Payload, mapping) { RetainedPublications = publications };
    }
    internal async Task<RuntimePublicationRequest[]> PreparationRequestsAsync(DurablePlanCommit accepted, string actor, CancellationToken token, PublicationFailureTiming? timing = null)
    {
        try { return await PreparationRequestsCoreAsync(accepted, actor, token, timing); }
        catch (Exception error) when (error is Npgsql.NpgsqlException or DbUpdateException)
        { throw new IOException("Runtime publication storage unavailable."); }
    }

    private async Task<RuntimePublicationRequest[]> PreparationRequestsCoreAsync(DurablePlanCommit accepted, string actor, CancellationToken token, PublicationFailureTiming? timing = null)
    {
        timing?.Enter(PublicationTimingStage.Preflight);
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var source = await InternalGenerationAuthority.RequireStageAsync(db, accepted, token);
        timing?.Enter(PublicationTimingStage.Recipients);
        var recipients = await configuration.RequireRecipientsAsync(db, source, token);
        timing?.Enter(PublicationTimingStage.Origin);
        var result = new List<RuntimePublicationRequest>();
        foreach (var recipient in recipients.OrderBy(x => x.Workload.Component.Value, StringComparer.Ordinal)
            .ThenBy(x => x.Workload.Id.Value, StringComparer.Ordinal).ThenBy(x => x.Document.Value, StringComparer.Ordinal))
        {
            var managed = await db.ManagedWorkloads.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
                x.Component == recipient.Workload.Component.Value && x.Workload == recipient.Workload.Id.Value, token)
                ?? throw new InvalidDataException("Confirmed managed identity unavailable.");
            var binding = await db.RuntimeIdentityBindings.AsNoTracking().SingleOrDefaultAsync(x => x.ManagedWorkloadId == managed.Id, token)
                ?? throw new InvalidDataException("Confirmed runtime binding unavailable.");
            ValidateBinding(binding);
            await identities.RequireIdentityOriginAsync(db, binding, token);
            var origin = await OriginAsync(db, source, managed, recipient, binding, token);
            // The request is stable even after a revoke: never choose a fresh token on resume.
            var request = new RuntimePublicationRequest(InternalRuntimePublicationPreparation.Key(origin, Guid.Parse(recipient.Revision.ToString())),
                RuntimePublicationOperation.PublishPermission, binding.Id, Guid.Parse(recipient.Revision.ToString()), null, actor, origin);
            var original = await db.RuntimePublicationReceipts.AsNoTracking().SingleOrDefaultAsync(x => x.RequestKey == request.Key, token);
            if (original is not null)
                request = InternalRuntimePublicationPreparation.OriginalRequest(request, ReadReceipt(original).Request);
            if (binding.Status == "Revoked") throw new RuntimePublicationBlockedException(request);
            result.Add(request);
        }
        return result.ToArray();
    }

    private static async Task<RuntimePublicationOrigin> OriginAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ManagedWorkloadRow managed, WorkloadConfigurationRecipient recipient, RuntimeIdentityBindingRow binding, CancellationToken token)
    {
        if (binding.EnvironmentId != source.EnvironmentRecordId || managed.EnvironmentId != source.EnvironmentRecordId ||
            managed.ApplicationId != source.ApplicationRecordId || managed.ProviderId != binding.ProviderId)
            throw new InvalidDataException("Runtime publication owner mismatch.");
        var inventory = await db.OwnedObjects.AsNoTracking().SingleAsync(x => x.ManagedWorkloadId == managed.Id && x.Role == binding.Role, token);
        var proof = await DurableAggregateCompletion.ReadAsync(db, source, token, true)
            ?? throw new InvalidDataException("Runtime publication checkpoint unavailable.");
        return new(source.DeploymentId, source.Generation, source.PlanId, source.AcceptedAt, source.ActorId,
            source.EnvironmentRecordId, source.ApplicationRecordId, managed.Id, recipient.Workload.Component.Value,
            recipient.Workload.Id.Value, recipient.Document.Value, source.Fingerprint, proof.Id, inventory.Generation, inventory.OperationId, source.RevisionNumber, recipient.ArtifactFingerprint);
    }

    private async Task RequireNewPublicationAsync(ManifestCatalogDbContext db, RuntimePublicationRequest request,
        RuntimeIdentityBindingRow binding, ManagedWorkloadRow managed, CancellationToken token)
    {
        var origin = request.Origin!;
        var source = await InternalGenerationAuthority.RequireStageAsync(db, origin.Accepted, token);
        await InternalGenerationAuthority.RequireCurrentStageAsync(db, source, token);
        if (!await PostgreSqlReuseVerificationScopes.LockStagedReferenceAuthoritiesAsync(db, source, token))
            throw new InvalidDataException("Staged Reference authority no longer permits publication.");
        var recipients = await configuration.RequireRecipientsAsync(db, source, token); // ALL subjects, inside the acceptance transaction.
        foreach (var subject in recipients.Select(x => x.Workload).Distinct())
        {
            var owner = await db.ManagedWorkloads.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
                x.Component == subject.Component.Value && x.Workload == subject.Id.Value, token)
                ?? throw new InvalidDataException("Complete managed identity preparation required.");
            var identity = await db.RuntimeIdentityBindings.AsNoTracking().SingleOrDefaultAsync(x => x.ManagedWorkloadId == owner.Id, token)
                ?? throw new InvalidDataException("Complete runtime identity preparation required.");
            ValidateBinding(identity);
            await identities.RequireIdentityOriginAsync(db, identity, token);
        }
        var exact = recipients.SingleOrDefault(x => x.Workload.Component.Value == origin.Component && x.Workload.Id.Value == origin.Workload &&
            x.Document.Value == origin.Document && x.Revision.ToString() == request.Revision!.Value.ToString())
            ?? throw new InvalidDataException("Exact runtime publication recipient unavailable.");
        if (managed.DeploymentId != source.DeploymentId || managed.Component != origin.Component || managed.Workload != origin.Workload ||
            origin != await OriginAsync(db, source, managed, exact, binding, token))
            throw new InvalidDataException("Exact runtime publication origin mismatch.");
    }

    internal async Task<RuntimePublicationResult> ApplyAsync(RuntimePublicationRequest request, CancellationToken token)
    {
        try
        {
            RuntimePublicationCodec.Validate(request);
            Guid deployment;
            await using (var db = await contexts.CreateDbContextAsync(token))
                deployment = await (from binding in db.RuntimeIdentityBindings.AsNoTracking()
                                    join workload in db.ManagedWorkloads.AsNoTracking() on binding.ManagedWorkloadId equals workload.Id
                                    where binding.Id == request.Binding
                                    select workload.DeploymentId).SingleOrDefaultAsync(token);
            if (deployment == Guid.Empty) throw new InvalidDataException("Runtime binding unavailable.");
            return await SerializeDeploymentAsync(ApplicationDeploymentId.Parse(deployment.ToString()), () => new ValueTask<RuntimePublicationResult>(ApplyCoreAsync(request, token)), token);
        }
        catch (Exception error) when (error is Npgsql.NpgsqlException or DbUpdateException)
        { throw new IOException("Runtime publication storage unavailable."); }
    }

    internal ValueTask<T> SerializeDeploymentAsync<T>(ApplicationDeploymentId deployment, Func<ValueTask<T>> call, CancellationToken token) =>
        identities.SerializeDeploymentAsync(deployment, call, token);

    // Caller owns the process gate; this transaction retains request-key then owner lock order.
    internal async Task<RuntimePublicationResult> ApplyCoreAsync(RuntimePublicationRequest request, CancellationToken token, PublicationFailureTiming? timing = null)
    {
        try { return await ApplyTransactionAsync(request, token, timing); }
        catch (Exception error) when (error is Npgsql.NpgsqlException or DbUpdateException)
        { throw new IOException("Runtime publication storage unavailable."); }
    }

    private async Task<RuntimePublicationResult> ApplyTransactionAsync(RuntimePublicationRequest request, CancellationToken token, PublicationFailureTiming? timing)
    {
        timing?.Enter(PublicationTimingStage.RequestLock);
        RuntimePublicationCodec.Validate(request);
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        // An absent request has no row to lock. This localized PostgreSQL lock serializes
        // request identity first, including same-key/different-target races.
        var gate = "haby-runtime-publication/v1/" + request.Key;
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({gate}, 0))", token);
        var saved = await db.RuntimePublicationReceipts.AsNoTracking().SingleOrDefaultAsync(x => x.RequestKey == request.Key, token);
        RuntimePublicationReceipt? original = saved is null ? null : ReadReceipt(saved);
        if (original is not null && original.Request != request) throw new InvalidDataException("Conflicting runtime publication request.");
        var deployment = await (from b in db.RuntimeIdentityBindings.AsNoTracking()
                                join w in db.ManagedWorkloads.AsNoTracking() on b.ManagedWorkloadId equals w.Id
                                where b.Id == request.Binding
                                select w.DeploymentId).SingleOrDefaultAsync(token);
        if (deployment == Guid.Empty) throw new InvalidDataException("Runtime binding unavailable.");
        timing?.Enter(PublicationTimingStage.OwnerLock);
        await DurableAggregateCompletion.LockAsync(db, deployment, token);
        timing?.Enter(PublicationTimingStage.Write);
        var binding = await db.RuntimeIdentityBindings.SingleAsync(x => x.Id == request.Binding, token);
        var managed = await db.ManagedWorkloads.AsNoTracking().SingleAsync(x => x.Id == binding.ManagedWorkloadId, token);
        if (managed.DeploymentId != deployment) throw new InvalidDataException("Runtime binding owner mismatch.");
        var bindingState = BindingState(binding);
        var permission = request.Revision is { } revision ? await db.RuntimeConfigurationPermissions.SingleOrDefaultAsync(x =>
            x.BindingId == binding.Id && x.RevisionId == revision, token) : null;
        var before = PermissionState(permission);
        if (original is not null) return new(original, bindingState, before); // No fresh acceptance, precondition or mutation.

        if (request.Operation == RuntimePublicationOperation.PublishPermission)
            await RequireNewPublicationAsync(db, request, binding, managed, token);
        else if (request.Revision is { } revokedRevision && !await db.ConfigurationDocuments.AsNoTracking().AnyAsync(x =>
            x.Id == revokedRevision && x.DeploymentId == deployment && x.Component == managed.Component, token))
            throw new InvalidDataException("Runtime permission target unavailable.");

        var at = clock.GetUtcNow(); at = new(at.UtcTicks - at.UtcTicks % 10, TimeSpan.Zero);
        var expected = request.Operation == RuntimePublicationOperation.RevokeBinding ? binding.ConcurrencyToken : permission?.ConcurrencyToken;
        RuntimePublicationOutcome outcome;
        if (request.ExpectedToken != expected) outcome = RuntimePublicationOutcome.PreconditionFailed;
        else if (request.Operation == RuntimePublicationOperation.PublishPermission && binding.Status == "Revoked") outcome = RuntimePublicationOutcome.BindingRevoked;
        else if (request.Operation == RuntimePublicationOperation.RevokeBinding)
        {
            outcome = binding.Status == "Revoked" ? RuntimePublicationOutcome.Unchanged : RuntimePublicationOutcome.Revoked;
            if (outcome == RuntimePublicationOutcome.Revoked)
            {
                binding.Status = "Revoked"; binding.ConcurrencyToken = Guid.CreateVersion7(); binding.RevokedAt = at; binding.RevokedBy = request.Actor;
            }
        }
        else
        {
            var desired = request.Operation == RuntimePublicationOperation.PublishPermission ? "Published" : "Revoked";
            if (permission?.Status == desired || permission is null && desired == "Revoked") outcome = RuntimePublicationOutcome.Unchanged;
            else
            {
                outcome = desired == "Published" ? RuntimePublicationOutcome.Published : RuntimePublicationOutcome.Revoked;
                if (permission is null)
                {
                    permission = new()
                    {
                        Id = Guid.CreateVersion7(),
                        BindingId = binding.Id,
                        RevisionId = request.Revision!.Value,
                        Status = desired,
                        OriginPayload = RuntimePublicationCodec.Encode(request.Origin!),
                        CreatedBy = request.Actor,
                        CreatedAt = at,
                        ChangedBy = request.Actor,
                        ChangedAt = at,
                        LastRequest = request.Key
                    };
                    db.RuntimeConfigurationPermissions.Add(permission);
                }
                permission.Status = desired; permission.ConcurrencyToken = Guid.CreateVersion7();
                permission.ChangedBy = request.Actor; permission.ChangedAt = at; permission.LastRequest = request.Key;
            }
        }
        var receipt = new RuntimePublicationReceipt(Guid.CreateVersion7(), request, outcome, at, before, PermissionState(permission), BindingState(binding));
        db.RuntimePublicationReceipts.Add(new()
        {
            RequestKey = request.Key,
            Id = receipt.Id,
            BindingId = request.Binding,
            RevisionId = request.Revision,
            Payload = RuntimePublicationCodec.Encode(receipt)
        });
        await db.SaveChangesAsync(token);
        token.ThrowIfCancellationRequested();
        timing?.BeginCommit();
        await tx.CommitAsync(CancellationToken.None);
        timing?.ConfirmCommit();
        afterCommit?.Invoke(receipt);
        return new(receipt, BindingState(binding), PermissionState(permission));
    }

    internal async Task<RuntimePublicationResult?> ReadAsync(string requestKey, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        var row = await db.RuntimePublicationReceipts.AsNoTracking().SingleOrDefaultAsync(x => x.RequestKey == requestKey, token);
        if (row is null) return null;
        var receipt = ReadReceipt(row);
        var binding = await db.RuntimeIdentityBindings.AsNoTracking().SingleAsync(x => x.Id == row.BindingId, token);
        var permission = await db.RuntimeConfigurationPermissions.AsNoTracking().SingleOrDefaultAsync(x => x.BindingId == row.BindingId && x.RevisionId == row.RevisionId, token);
        return new(receipt, BindingState(binding), PermissionState(permission));
    }

    internal static RuntimePublicationReceipt ReadReceipt(RuntimePublicationReceiptRow row)
    {
        var receipt = RuntimePublicationCodec.Receipt(row.Payload);
        if (receipt.Id != row.Id || receipt.Request.Key != row.RequestKey || receipt.Request.Binding != row.BindingId || receipt.Request.Revision != row.RevisionId)
            throw new InvalidDataException("Runtime publication receipt integrity mismatch.");
        return receipt;
    }

    internal Task<RuntimeMetadataAuthority?> AuthorizeMetadataAsync(Guid bindingId, Guid revisionId, CancellationToken token) =>
        RuntimePublicationAuthorization.AuthorizeAsync(contexts, bindingId, revisionId, token);
}
