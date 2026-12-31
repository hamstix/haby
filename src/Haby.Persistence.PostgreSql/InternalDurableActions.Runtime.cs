using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    // Reconstruct immutable preparation from catalog-owned evidence; never accept caller UUIDs as authority.
    private async Task<(InternalActionContext Context, WorkloadConfigurationCompletion? Configuration)> RuntimeContextAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        InternalActionContext context, IInternalActionHandler handler, CancellationToken token, bool completedRead = false,
        DurableAggregateCompletion.VerifiedEmptyStage? verifiedStage = null)
    {
        if (!handler.RequiresRuntimePublication || handler.PreparationDocuments(context).Count == 0) return (context, null);
        var configuration = await (configurationPreparation ?? throw new InvalidDataException("Configuration authority unavailable."))
            .RequireCompletionEvidenceAsync(db, source, token, completedRead, verifiedStage);
        var subject = (ProviderInput.Workload)context.Subject;
        var selected = configuration.Recipients.Where(x => x.Workload == subject).ToArray();
        var managed = await db.ManagedWorkloads.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
            x.Component == subject.Component.Value && x.Workload == subject.Id.Value, token) ?? throw new InvalidDataException("Prepared managed Workload required.");
        var binding = await db.RuntimeIdentityBindings.AsNoTracking().SingleOrDefaultAsync(x => x.ManagedWorkloadId == managed.Id, token)
            ?? throw new InvalidDataException("Prepared runtime binding required.");
        InternalRuntimePublication.ValidateBinding(binding);
        if (completedRead) await RequireIdentityOriginCoreAsync(db, binding, OriginPurpose.HistoricalRead, token);
        else await RequireIdentityOriginAsync(db, binding, token);
        if (binding.EnvironmentId != source.EnvironmentRecordId || binding.ProviderId.ToString() != context.Provider.Instance.ToString() ||
            binding.ConfigurationRevision != context.Provider.Configuration.Value || binding.InstallationId != context.InstallationId)
            throw new InvalidDataException("Prepared binding scope mismatch.");
        var identity = await db.OwnedObjects.AsNoTracking().SingleAsync(x => x.ManagedWorkloadId == managed.Id && x.Role == binding.Role, token);
        var update = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document;
        var member = update?.Members.SingleOrDefault(item => item.ManagedIdentity == managed.Id);
        if (update?.Release is not null)
        {
            var addition = UsesCurrentIdentityAction(update, subject);
            if (addition != (member is null) || handler.ManagedTarget(context) is not { } target)
                throw new InvalidDataException("Release runtime membership differs.");
            BindManaged(source, subject, target, binding.ProviderId, managed, false, null, update);
        }
        else if (update is not null && member is null && update.SupersededIncomplete?.InitialMembers.Any(item =>
                item.Component == subject.Component.Value && item.Workload == subject.Id.Value && (item.ManagedIdentity is null || item.ManagedIdentity == managed.Id)) != true)
            throw new InvalidDataException("Exact runtime member authority unavailable.");
        if (member is { RetainsDelivery: true } || member is { RetainsDeployment: true } && completedRead && context.ConfirmedFact is not null)
        {
            if (selected.Length != 0) throw new InvalidDataException("Retained delivery also has new preparation.");
            var publications = update!.RetainedPublications.Where(item => item.Binding == binding.Id).ToArray();
            var retained = await InternalRuntimePublication.RetainedRuntimeAsync(db, source, managed, binding, identity,
                publications, handler.PreparationDocuments(context), token);
            return (context with { ManagedIdentity = managed.Id, Runtime = retained },
                verifiedStage?.Matches(db, source, completedRead) == true ||
                db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel == System.Data.IsolationLevel.RepeatableRead ? configuration : null);
        }
        var checkpoint = configuration.Proof;
        foreach (var recipient in selected)
        {
            var revision = Guid.Parse(recipient.Revision.ToString());
            var origin = new RuntimePublicationOrigin(source.DeploymentId, source.Generation, source.PlanId, source.AcceptedAt,
                source.ActorId, source.EnvironmentRecordId, source.ApplicationRecordId, managed.Id, subject.Component.Value, subject.Id.Value,
                recipient.Document.Value, source.Fingerprint, checkpoint.Id, identity.Generation, identity.OperationId, source.RevisionNumber, recipient.ArtifactFingerprint);
            var key = InternalRuntimePublicationPreparation.Key(origin, revision);
            var original = await db.RuntimePublicationReceipts.AsNoTracking().SingleOrDefaultAsync(x => x.RequestKey == key, token)
                ?? throw new InvalidDataException("Original publication receipt required.");
            var receipt = InternalRuntimePublication.ReadReceipt(original);
            if (receipt.Request.Operation != RuntimePublicationOperation.PublishPermission || receipt.Request.Binding != binding.Id || receipt.Request.Revision != revision ||
                receipt.Request.Origin != origin || receipt.Outcome != RuntimePublicationOutcome.Published || receipt.After is not { Status: "Published" })
                throw new InvalidDataException("Original publication proof mismatch.");
        }
        return (context with
        {
            ManagedIdentity = managed.Id,
            Runtime = new(binding.Id, binding.Audience, identity.Contract, identity.Payload,
            selected.ToDictionary(x => x.Document, x => x.Revision))
        }, verifiedStage?.Matches(db, source, completedRead) == true || db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel == System.Data.IsolationLevel.RepeatableRead ? configuration : null);
    }

    // Current authority for new effects and fresh public readiness reads, under the deployment lock.
    // Immutable history, replay and internal post-dispatch observation do not require current permission.
    private static async Task RequireCurrentRuntimeAsync(ManifestCatalogDbContext db, InternalActionContext context, CancellationToken token, bool observation = false)
    {
        var owner = Guid.Parse(context.Key.DeploymentId.ToString());
        if (!await db.ApplicationDeployments.AsNoTracking().AnyAsync(x => x.Id == owner && x.DesiredGeneration == context.Key.Generation.Value, token))
            throw new InvalidDataException("Superseded generation cannot authorize runtime effects or fresh readiness.");
        if (context.Update is not null && !observation)
        {
            var deployment = Guid.Parse(context.Key.DeploymentId.ToString());
            var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == deployment && x.Generation == context.Key.Generation.Value, token);
            await InternalGenerationAuthority.RequireCurrentStageAsync(db, source, token);
            if (context.Update.Correction is not null) await RequireCorrectiveProjectionAsync(db, source, context, token);
            else await RequireOrdinaryProjectionAsync(db, source, context, token);
        }
        await RequireRuntimePermissionsAsync(db, context, token);
    }

    // Used only after the caller has checked the exact current owner in this
    // decision. Every requested permission and original receipt is read fresh.
    private static async Task RequireRuntimePermissionsAsync(ManifestCatalogDbContext db, InternalActionContext context, CancellationToken token,
        DeploymentGenerationRow? maintenanceSource = null)
    {
        if (context.Runtime is not { } prepared) return;
        var binding = await db.RuntimeIdentityBindings.AsNoTracking().SingleAsync(x => x.Id == prepared.Binding, token);
        if (InternalRuntimePublication.BindingState(binding).Status != "Prepared") throw new InvalidDataException("Runtime binding revoked.");
        var documents = prepared.Documents.Select(pair => (Document: pair.Key.Value, Revision: Guid.Parse(pair.Value.ToString()))).ToArray();
        if (documents.Length == 0) return;
        var ids = documents.Select(item => item.Revision).Distinct().ToArray();
        if (ids.Length != documents.Length || ids.Length > ConfigurationApplicationLimits.MaxItems)
            throw new InvalidDataException("Exact runtime recipient inventory required.");
        var permissions = await db.RuntimeConfigurationPermissions.AsNoTracking().Where(row => row.BindingId == binding.Id && ids.Contains(row.RevisionId))
            .Take(ids.Length + 1).ToArrayAsync(token);
        if (permissions.Length != ids.Length || permissions.Select(row => row.RevisionId).Distinct().Count() != ids.Length ||
            permissions.Any(row => InternalRuntimePublication.PermissionState(row)?.Status != "Published"))
            throw new InvalidDataException("Required runtime permission unavailable.");
        var origins = permissions.ToDictionary(row => row.RevisionId, row => RuntimePublicationCodec.Origin(row.OriginPayload));
        var keys = permissions.SelectMany(row => new[] { row.LastRequest, InternalRuntimePublicationPreparation.Key(origins[row.RevisionId], row.RevisionId) }).Distinct(StringComparer.Ordinal).ToArray();
        var receipts = await db.RuntimePublicationReceipts.AsNoTracking().Where(row => keys.Contains(row.RequestKey)).Take(keys.Length + 1).ToArrayAsync(token);
        if (receipts.Length != keys.Length || receipts.Select(row => row.RequestKey).Distinct(StringComparer.Ordinal).Count() != keys.Length)
            throw new InvalidDataException("Current runtime publication receipts unavailable.");
        var exact = receipts.ToDictionary(row => row.RequestKey, InternalRuntimePublication.ReadReceipt, StringComparer.Ordinal);
        foreach (var row in permissions)
        {
            var id = row.RevisionId;
            var origin = origins[id];
            var receipt = exact[row.LastRequest];
            var original = exact[InternalRuntimePublicationPreparation.Key(origin, id)];
            var retained = prepared.RetainedPublications?.SingleOrDefault(item => item.Revision == id);
            var expectedOrigin = retained is null
                ? origin.Generation == context.Key.Generation.Value
                : origin.Generation < (maintenanceSource?.Generation ?? context.Key.Generation.Value) && retained.Permission == row.Id && retained.Binding == row.BindingId &&
                  retained.PermissionToken == row.ConcurrencyToken && retained.BindingToken == binding.ConcurrencyToken &&
                  retained.Receipt == original.Id && retained.Request == row.LastRequest &&
                  ResourcesReadyCheckpointCodec.Hash(receipts.Single(item => item.RequestKey == retained.Request).Payload) == retained.ReceiptHash;
            if (receipt.Outcome != RuntimePublicationOutcome.Published || receipt.After != InternalRuntimePublication.PermissionState(row) ||
                receipt.Request.Binding != binding.Id || receipt.Request.Revision != id || receipt.Request.Origin != origin || original.Request.Origin != origin ||
                origin.Deployment.ToString() != context.Key.DeploymentId.ToString() || !expectedOrigin ||
                origin.ManagedWorkload != context.ManagedIdentity || origin.Environment != binding.EnvironmentId ||
                context.Subject is not ProviderInput.Workload subject || origin.Component != subject.Component.Value || origin.Workload != subject.Id.Value ||
                !documents.Any(item => item.Document == origin.Document && item.Revision == id)) throw new InvalidDataException("Current runtime permission proof mismatch.");
        }
    }

    private static async Task AcceptObjectAsync(ManifestCatalogDbContext db, Loaded loaded, string receipt, CancellationToken token)
    {
        var value = loaded.Handler.ObjectConfirmation(loaded.Context, loaded.Intent.Payload, receipt);
        if (value is null) return;
        Bound(value.Contract, 128); Bound(value.Role, 128); Bound(value.Payload, 1048576);
        if (loaded.Context.CompanionUpdate is { } companion)
        {
            if (value.Role != "adopted-" + companion.Member || value.Format <= 0) throw new InvalidDataException("Confirmed companion role differs.");
            var old = companion.Previous;
            var current = await db.ManagedObjectStates.SingleOrDefaultAsync(row => row.ManagedWorkloadId == loaded.Intent.ManagedIdentity && row.Role == value.Role, token);
            if (current is null)
            {
                current = new ManagedObjectStateRow
                {
                    ManagedWorkloadId = loaded.Intent.ManagedIdentity,
                    Role = value.Role,
                    DeploymentId = loaded.Intent.DeploymentId,
                    OriginOperation = old?.OriginOperation ?? loaded.Intent.OperationId,
                    OperationId = loaded.Intent.OperationId,
                    Contract = value.Contract,
                    Payload = value.Payload
                };
                db.ManagedObjectStates.Add(current);
            }
            current.OriginGeneration = old?.OriginGeneration ?? loaded.Intent.Generation; current.OriginOperation = old?.OriginOperation ?? loaded.Intent.OperationId;
            current.Generation = loaded.Intent.Generation; current.OperationId = loaded.Intent.OperationId;
            current.Contract = value.Contract; current.Format = value.Format; current.Payload = value.Payload;
            return;
        }
        if (loaded.Handler.UpdatesObject)
        {
            var prior = loaded.Context.Update ?? throw new InvalidDataException("Original update authority required.");
            if (value.Format <= 0) throw new InvalidDataException("Current object transition conflict.");
            var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == loaded.Intent.DeploymentId && x.Generation == loaded.Intent.Generation, token);
            if (prior.Correction is not null) await RequireCorrectiveProjectionAsync(db, source, loaded.Context, token);
            else await RequireOrdinaryProjectionAsync(db, source, loaded.Context, token);
            var current = await db.ManagedObjectStates.SingleOrDefaultAsync(x => x.ManagedWorkloadId == loaded.Intent.ManagedIdentity && x.Role == value.Role, token);
            var namedCompanions = prior.CurrentCompanions is not null;
            if (current is null && await db.ManagedObjectStates.AnyAsync(x => x.ManagedWorkloadId == loaded.Intent.ManagedIdentity &&
                (!namedCompanions || !x.Role.StartsWith("adopted-")), token))
                throw new InvalidDataException("Confirmed object role cannot change.");
            if (current is not null)
            {
                current.OriginGeneration = prior.Original.Key.Generation.Value;
                current.OriginOperation = prior.Original.Key.OperationId.Value;
                current.Generation = loaded.Intent.Generation; current.OperationId = loaded.Intent.OperationId;
                current.Contract = value.Contract; current.Format = value.Format; current.Payload = value.Payload;
                return;
            }
            db.ManagedObjectStates.Add(new()
            {
                ManagedWorkloadId = loaded.Intent.ManagedIdentity,
                Role = value.Role,
                DeploymentId = loaded.Intent.DeploymentId,
                OriginGeneration = prior.Original.Key.Generation.Value,
                OriginOperation = prior.Original.Key.OperationId.Value,
                Generation = loaded.Intent.Generation,
                OperationId = loaded.Intent.OperationId,
                Contract = value.Contract,
                Format = value.Format,
                Payload = value.Payload
            });
            return;
        }
        if (value.Format <= 0 || await db.OwnedObjects.AnyAsync(x => x.ManagedWorkloadId == loaded.Intent.ManagedIdentity && x.Role == value.Role, token))
            throw new InvalidDataException("Owned object confirmation conflict.");
        db.OwnedObjects.Add(new()
        {
            ManagedWorkloadId = loaded.Intent.ManagedIdentity,
            Role = value.Role,
            Contract = value.Contract,
            Format = value.Format,
            Payload = value.Payload,
            DeploymentId = loaded.Intent.DeploymentId,
            Generation = loaded.Intent.Generation,
            OperationId = loaded.Intent.OperationId
        });
    }

    private static async Task RequireOrdinaryProjectionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        InternalActionContext context, CancellationToken token)
    {
        var update = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document ?? throw new InvalidDataException("Applied UPDATE baseline required.");
        var member = update.Members.Single(x => x.ManagedIdentity == context.ManagedIdentity && !x.RetainsDeployment);
        var baseline = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == update.BaselineGeneration, token);
        var roster = await AppliedMemberFacts.ReadRosterAsync(db, baseline, token);
        var facts = roster.Facts;
        var primary = facts.Single(row => row.ManagedWorkloadId == context.ManagedIdentity && row.Role == AppliedMemberFacts.PrimaryRole);
        if (primary.FactGeneration != (member.OriginGeneration ?? update.BaselineGeneration) || primary.OperationId != member.Operation ||
            primary.AttemptId != member.Attempt || primary.ConfirmationId != member.Observation)
            throw new InvalidDataException("Applied primary projection changed.");
        var named = member.CurrentCompanions is not null;
        if (named)
        {
            var originals = await db.OwnedObjects.AsNoTracking().Where(item => item.DeploymentId == source.DeploymentId).ToArrayAsync(token);
            var originalObjects = originals.Select(item => new WorkloadUpdateObject(item.ManagedWorkloadId, item.Role, item.Contract, item.Format, item.Payload, item.Generation, item.OperationId)).ToArray();
            var currentObjects = await PostgreSqlDurableDeploymentPlanner.CurrentCompanionObjectsAsync(db, baseline, roster, originalObjects, token);
            if (!PostgreSqlDurableDeploymentPlanner.LiveCompanions(currentObjects, context.ManagedIdentity).SequenceEqual(member.CurrentCompanions!))
                throw new InvalidDataException("Applied named companion projection changed.");
        }
        var physical = facts.Where(fact => fact.ManagedWorkloadId == context.ManagedIdentity && fact.Role != AppliedMemberFacts.PrimaryRole &&
            fact.FactGeneration == primary.FactGeneration && fact.OperationId == primary.OperationId).ToArray();
        var current = await db.ManagedObjectStates.AsNoTracking().Where(row => row.ManagedWorkloadId == context.ManagedIdentity &&
            (!named || !row.Role.StartsWith("adopted-"))).Take(2).ToArrayAsync(token);
        if (physical.Length > 1 || current.Length > 1 || physical.Length == 0 && current.Length != 0)
            throw new InvalidDataException("Applied baseline current-object projection changed.");
        if (physical is [var expected])
        {
            var action = await AppliedMemberFacts.ReadActionAsync(db, expected, token);
            if (current is [var state])
            {
                if (state.DeploymentId != source.DeploymentId || state.Role != expected.Role || state.Generation != expected.FactGeneration ||
                    state.OperationId != expected.OperationId || state.Contract != expected.OutputContract || state.Format != expected.ObjectFormat || state.Payload != action.Output.Payload)
                    throw new InvalidDataException("Applied baseline current-object projection changed.");
            }
            else if (!await db.OwnedObjects.AsNoTracking().AnyAsync(row => row.DeploymentId == source.DeploymentId && row.ManagedWorkloadId == context.ManagedIdentity &&
                row.Role == expected.Role && row.Generation == expected.FactGeneration && row.OperationId == expected.OperationId &&
                row.Contract == expected.OutputContract && row.Format == expected.ObjectFormat && row.Payload == action.Output.Payload, token))
                throw new InvalidDataException("Applied initial physical-object evidence unavailable.");
        }
    }

    private static async Task RequireCorrectiveProjectionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        InternalActionContext context, CancellationToken token)
    {
        var origin = context.Update?.Correction ?? throw new InvalidDataException("Corrective UPDATE origin required.");
        var graphInventory = DurableOperationGraphCodec.Decode(source.GraphJson);
        if (graphInventory.WorkloadUpdate is { } transition && transition.Document.SupersededIncomplete is not null)
        {
            var existingMember = transition.Document.Members.Single(item => item.ManagedIdentity == context.ManagedIdentity);
            var confirmed = existingMember.ConfirmedExisting ?? throw new InvalidDataException("Confirmed existing physical authority unavailable.");
            if (origin.InventoryFingerprint != transition.Fingerprint || origin.ExpectedDesired != transition.Document.ReplacedDesiredGeneration ||
                origin.ExpectedDesired + 1 != source.Generation || origin.ConfirmedIdentity != confirmed.Confirmation.Identity ||
                origin.Physical.Operation.Generation.Value != existingMember.OriginGeneration || origin.Physical.Operation.OperationId.Value != existingMember.Operation ||
                ResourcesReadyCheckpointCodec.Hash(origin.Physical.Intent) != confirmed.IntentHash || ResourcesReadyCheckpointCodec.Hash(origin.Physical.Receipt) != confirmed.ReceiptHash)
                throw new InvalidDataException("Confirmed existing physical authority differs.");
            var named = context.Update!.CurrentCompanions;
            if (named is not null)
            {
                var actual = await ReadConfirmedNamedUpdateCompanionsAsync(db, source, context, transition.Document, completedRead: false, token);
                if (!named.SequenceEqual(actual)) throw new InvalidDataException("Confirmed named companion projection changed.");
            }
            var current = await db.ManagedObjectStates.AsNoTracking().Where(row => row.ManagedWorkloadId == existingMember.ManagedIdentity &&
                (named == null || !row.Role.StartsWith("adopted-"))).Take(2).ToArrayAsync(token);
            if (transition.Document.SupersededIncomplete is not null && confirmed.PreviousGeneration is null)
            {
                if (confirmed.Role is null)
                {
                    if (current.Length != 0 || await db.OwnedObjects.AnyAsync(row => row.DeploymentId == source.DeploymentId &&
                        row.ManagedWorkloadId == existingMember.ManagedIdentity && row.Contract == confirmed.Contract, token))
                        throw new InvalidDataException("Unexpected confirmed initial physical inventory.");
                    return;
                }
                var owned = await db.OwnedObjects.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == source.DeploymentId && row.ManagedWorkloadId == existingMember.ManagedIdentity && row.Role == confirmed.Role, token);
                if (current.Length != 0 || owned is null || owned.Generation != existingMember.OriginGeneration || owned.OperationId != existingMember.Operation ||
                    owned.Contract != confirmed.Contract || owned.Format != confirmed.Format || owned.Payload != origin.Physical.Receipt)
                    throw new InvalidDataException("Confirmed initial physical projection changed.");
                return;
            }
            if (current is not [var state] || state.DeploymentId != source.DeploymentId || state.Role != confirmed.Role || state.Contract != confirmed.Contract || state.Format != confirmed.Format ||
                state.Generation != existingMember.OriginGeneration || state.OperationId != existingMember.Operation || state.OriginGeneration != confirmed.PreviousGeneration ||
                state.OriginOperation != confirmed.PreviousOperation || state.Payload != origin.Physical.Receipt)
                throw new InvalidDataException("Confirmed existing physical projection changed.");
            return;
        }
        throw new InvalidDataException("Accepted confirmed Workload transition required.");
    }
    private static async Task ValidateObjectAsync(ManifestCatalogDbContext db, Loaded loaded, string receipt, CancellationToken token)
    {
        var value = loaded.Handler.ObjectConfirmation(loaded.Context, loaded.Intent.Payload, receipt);
        if (value is null) return;
        if (loaded.Context.CompanionUpdate is { } companion)
        {
            var desired = await db.ApplicationDeployments.AsNoTracking().Where(row => row.Id == loaded.Intent.DeploymentId).Select(row => row.DesiredGeneration).SingleAsync(token);
            if (desired > loaded.Intent.Generation) return;
            var state = await db.ManagedObjectStates.AsNoTracking().SingleOrDefaultAsync(row => row.ManagedWorkloadId == loaded.Intent.ManagedIdentity && row.Role == value.Role, token);
            if (state is null || state.OriginGeneration != (companion.Previous?.OriginGeneration ?? loaded.Intent.Generation) || state.OriginOperation != (companion.Previous?.OriginOperation ?? loaded.Intent.OperationId) ||
                state.Generation != loaded.Intent.Generation || state.OperationId != loaded.Intent.OperationId || state.Contract != value.Contract || state.Format != value.Format || state.Payload != value.Payload)
                throw new InvalidDataException("Confirmed companion projection differs.");
            return;
        }
        if (loaded.Handler.UpdatesObject)
        {
            if (loaded.Context.ConfirmedFact is { } fact)
            {
                // The exact Applied reference was checked before constructing this context.
                // During a pending transition the live physical projection can already be newer.
                if (fact.Operation != loaded.Context.Key || fact.ManagedIdentity != loaded.Intent.ManagedIdentity ||
                    fact.Intent != loaded.Intent.Payload || fact.Receipt != receipt)
                    throw new InvalidDataException("Current confirmed object fact differs.");
                var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == loaded.Intent.DeploymentId, token);
                if (owner.AppliedGeneration != loaded.Intent.Generation) throw new InvalidDataException("Current Applied authority changed.");
                if (owner.DesiredGeneration == owner.AppliedGeneration)
                {
                    var physical = await db.ManagedObjectStates.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == loaded.Intent.ManagedIdentity && row.Role == value.Role, token);
                    if (physical.DeploymentId != loaded.Intent.DeploymentId || physical.Generation != loaded.Intent.Generation || physical.OperationId != loaded.Intent.OperationId ||
                        physical.Contract != value.Contract || physical.Format != value.Format || physical.Payload != value.Payload)
                        throw new InvalidDataException("Confirmed current object projection differs.");
                }
                return;
            }
            var prior = loaded.Context.Update ?? throw new InvalidDataException("Original update authority required.");
            var desired = await db.ApplicationDeployments.AsNoTracking().Where(x => x.Id == loaded.Intent.DeploymentId).Select(x => x.DesiredGeneration).SingleAsync(token);
            if (desired > loaded.Intent.Generation)
            {
                // TerminalAsync has already validated this generation's immutable
                // intent, original receipt, succeeded attempt and adapter confirmation.
                // A later accepted transition may replace only the latest projection.
                var historical = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == loaded.Intent.DeploymentId && x.Generation == loaded.Intent.Generation, token);
                _ = await InternalGenerationAuthority.RequireStageReadAsync(db, historical, token);
                return;
            }
            var state = await db.ManagedObjectStates.AsNoTracking().SingleOrDefaultAsync(x => x.ManagedWorkloadId == loaded.Intent.ManagedIdentity && x.Role == value.Role, token);
            if (state is null || state.OriginGeneration != prior.Original.Key.Generation.Value || state.OriginOperation != prior.Original.Key.OperationId.Value ||
                state.DeploymentId != loaded.Intent.DeploymentId || state.Generation != loaded.Intent.Generation || state.OperationId != loaded.Intent.OperationId ||
                state.Contract != value.Contract || state.Format != value.Format || state.Payload != value.Payload)
                throw new InvalidDataException("Confirmed current object transition mismatch.");
            return;
        }
        var saved = await db.OwnedObjects.AsNoTracking().SingleOrDefaultAsync(x => x.ManagedWorkloadId == loaded.Intent.ManagedIdentity && x.Role == value.Role, token);
        if (saved is null || saved.Contract != value.Contract || saved.Format != value.Format || saved.Payload != value.Payload ||
            saved.DeploymentId != loaded.Intent.DeploymentId || saved.Generation != loaded.Intent.Generation || saved.OperationId != loaded.Intent.OperationId)
            throw new InvalidDataException("Owned object proof mismatch.");
    }
}
