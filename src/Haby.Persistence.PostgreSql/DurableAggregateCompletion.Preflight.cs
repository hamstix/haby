using System.Data;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

using GroupProofs = System.Collections.Generic.Dictionary<(System.Guid Deployment, long Generation, string Group), Haby.Persistence.PostgreSql.ResourceObservationReceiptIntegrity.VerifiedDirectGroup>;

namespace Haby.Persistence.PostgreSql;

internal static partial class DurableAggregateCompletion
{
    internal enum EvidencePurpose { Aggregate, Publication, InternalResourceStage }
    internal sealed record PendingResult(DurableOperationKey Key, Guid AttemptId, ExternalOperationOutput? Output)
    {
        internal bool Recovery { get; init; }
    }
    internal sealed record ValidatedCandidate(PendingResult Request, long AttemptNumber, DateTimeOffset? DispatchedAt);
    internal sealed record PreparedCandidate(long Generation, string Operation, Guid AttemptId, long AttemptNumber,
        string? Contract, string? Key, string? Fingerprint);
    internal sealed record PreparedCredential(long Generation, string Operation, string Fingerprint,
        GeneratedCredentialInput Input, GeneratedCredentialOutput Output);
    internal sealed record ReadinessSource(DeploymentGenerationRow Row, DurablePlanningInputs Inputs, DurableOperationGraph Graph, IReadOnlyList<DurableOperationNode> Nodes,
        ResourceAcquisitionRequest? ReplacedReference = null);
    // An invocation-local proof of the continuity check, not a durable authorization.
    internal sealed record SnapshotContinuity(ManifestCatalogDbContext Catalog, Guid Transaction, Guid Deployment,
        long Generation, string Fingerprint, string GraphJson)
    {
        internal bool Matches(ManifestCatalogDbContext db, DeploymentGenerationRow row) =>
            ReferenceEquals(Catalog, db) && db.Database.CurrentTransaction?.TransactionId == Transaction &&
            row.DeploymentId == Deployment && row.Generation == Generation &&
            row.Fingerprint == Fingerprint && row.GraphJson == GraphJson;
    }

    internal sealed record ReadinessMetadata(Guid Deployment, long Generation, string Fingerprint,
        IReadOnlyList<ReadinessSource> Sources, IReadOnlyDictionary<string, Guid> Management, IReadOnlyList<PreparedCredential> Credentials, EvidencePurpose Purpose, bool Complete, ValidatedCandidate? Candidate, SnapshotContinuity? Continuity = null,
        IReadOnlyList<ResourceReadyResult>? DirectResults = null);
    internal sealed record ReadinessPreparation(Guid Deployment, long Generation, string Fingerprint,
        IReadOnlyDictionary<long, string> Sources, IReadOnlyDictionary<string, Guid> Management, IReadOnlyList<PreparedCredential> Credentials, PreparedCandidate? Candidate);

    // This first pass is deliberately complete before touching any credential table or
    // material. Only the bounded accepted graph and its direct original sources enter it.
    internal static Task<ReadinessMetadata?> InspectMetadataAsync(ManifestCatalogDbContext db, Guid deployment,
        long generation, IEnumerable<IExternalOperationOutputContract> registrations,
        IEnumerable<IProviderConfigurationCodec> codecs, CancellationToken token,
        DurableActionAdmission? admission = null, PendingResult? pending = null, bool internalResourceStage = false, bool completedRead = false, bool referenceHistory = false, bool joinFrozen = false, bool snapshotProviderInputs = false, bool captureContinuity = false, GroupProofs? groupProofs = null, Action<ResourceContinuity.DirectOutputFacts>? captureDirectFacts = null,
        InternalDurableActions.OriginPurpose? origin = null) =>
        InspectMetadataCoreAsync(db, deployment, generation, registrations, codecs, token, admission, pending, internalResourceStage ? EvidencePurpose.InternalResourceStage : EvidencePurpose.Aggregate, completedRead, referenceHistory, joinFrozen, snapshotProviderInputs, captureContinuity, groupProofs, captureDirectFacts, origin: origin);

    internal static Task<ReadinessMetadata?> InspectSubmitMetadataAsync(ManifestCatalogDbContext db, VerifiedEmptyStage empty,
        IEnumerable<IExternalOperationOutputContract> registrations, IEnumerable<IProviderConfigurationCodec> codecs,
        DurableActionAdmission admission, CancellationToken token) =>
        InspectMetadataCoreAsync(db, empty.Source.DeploymentId, empty.Source.Generation, registrations, codecs, token, admission, null,
            EvidencePurpose.InternalResourceStage, submitEmpty: empty);

    // Invocation-local result of actual stage verification. Only the producer can
    // create it. Passing it to an immediate nested reader does not authorize effects.
    internal sealed class VerifiedEmptyStage
    {
        private readonly ManifestCatalogDbContext catalog;
        private readonly IDbContextTransaction? transaction;
        private readonly bool completedRead;
        private readonly bool ownerLocked;
        private VerifiedEmptyStage(ManifestCatalogDbContext db, DeploymentGenerationRow source, ResourcesReadyCheckpoint proof, bool completedRead, bool ownerLocked)
        {
            catalog = db; transaction = db.Database.CurrentTransaction; Source = source; Proof = proof; this.completedRead = completedRead; this.ownerLocked = ownerLocked;
        }
        internal DeploymentGenerationRow Source { get; }
        internal ResourcesReadyCheckpoint Proof { get; }
        internal bool Matches(ManifestCatalogDbContext db, DeploymentGenerationRow source, bool historical) =>
            ReferenceEquals(catalog, db) && ReferenceEquals(Source, source) && historical == completedRead && transaction is not null &&
            ReferenceEquals(transaction, db.Database.CurrentTransaction) && (ownerLocked || transaction.GetDbTransaction().IsolationLevel == IsolationLevel.RepeatableRead);

        internal static async Task<VerifiedEmptyStage?> ReadAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
            DurableActionAdmission admission, CancellationToken token, bool completedRead)
        {
            if (!IsOrdinaryEmpty(source)) return null;
            source = completedRead ? await InternalGenerationAuthority.RequireStageReadAsync(db, source, token) : await InternalGenerationAuthority.RequireStageAsync(db, source, token);
            return await CaptureAsync(db, source, admission, token, completedRead, ownerLocked: false);
        }

        // The reservation owns the actual deployment lock and stage read. Only its
        // immediate nested submitted-state reader receives this result, before writes.
        internal static async Task<(DeploymentGenerationRow Source, VerifiedEmptyStage? Empty)> ReadLockedAsync(ManifestCatalogDbContext db,
            DurablePlanCommit accepted, DurableActionAdmission admission, CancellationToken token)
        {
            if (db.Database.CurrentTransaction is null) throw new InvalidDataException("Wait reservation requires the owner transaction.");
            await LockAsync(db, Guid.Parse(accepted.DeploymentId.ToString()), token);
            var source = await InternalGenerationAuthority.RequireStageReadAsync(db, accepted, token);
            var empty = IsOrdinaryEmpty(source) ? await CaptureAsync(db, source, admission, token, completedRead: true, ownerLocked: true) : null;
            return (source, empty);
        }

        // Both closures own the deployment lock. Rebind after the sample write or
        // reuse check, then share only with the immediate submitted-action read.
        internal static async Task<VerifiedEmptyStage?> ReadUpdateClosureAsync(ManifestCatalogDbContext db,
            DeploymentGenerationRow source, DurableActionAdmission admission, CancellationToken token)
        {
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            if (graph.WorkloadUpdate?.Document is not
                {
                    Applied: not null, ReplacedDesiredGeneration: null,
                    ObsoletePublications.Length: 0, ReferenceRetirements: null or [], ReferenceReintroductions: null
                } ||
                !IsOrdinaryEmpty(source.Inputs(), graph)) return null;
            if (db.Database.CurrentTransaction is null) throw new InvalidDataException("Update closure requires the owner transaction.");
            var exact = await InternalGenerationAuthority.RequireStageReadAsync(db, source, token);
            return await CaptureAsync(db, exact, admission, token, completedRead: true, ownerLocked: true)
                ?? throw new InvalidDataException("Empty Resource-stage authority unavailable.");
        }

        internal static async Task<(DeploymentGenerationRow Source, DurablePlanningInputs Inputs, DurableOperationGraph Graph, VerifiedEmptyStage? Empty)>
            ReadSubmitAsync(ManifestCatalogDbContext db,
            DurablePlanCommit accepted, DurableActionAdmission admission, CancellationToken token)
        {
            if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.RepeatableRead)
                throw new InvalidDataException("Submit intake requires a consistent snapshot.");
            var source = await InternalGenerationAuthority.RequireStageAsync(db, accepted, token);
            var inputs = source.Inputs();
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            var empty = IsOrdinaryEmpty(inputs, graph) ? await CaptureAsync(db, source, admission, token, completedRead: false,
                ownerLocked: false, allowMissing: true) : null;
            return (source, inputs, graph, empty);
        }

        internal DeploymentGenerationRow BindSubmitSource(ManifestCatalogDbContext db, DeploymentGenerationRow row)
        {
            if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.RepeatableRead ||
                !Matches(db, Source, historical: false) || row.DeploymentId != Source.DeploymentId || row.Generation != Source.Generation ||
                row.StateFormat != Source.StateFormat || row.SnapshotFormatVersion != Source.SnapshotFormatVersion || row.InternalEffects != Source.InternalEffects ||
                row.Presence != Source.Presence || row.PlanId != Source.PlanId || row.ApplicationRecordId != Source.ApplicationRecordId ||
                row.EnvironmentRecordId != Source.EnvironmentRecordId || row.EnvironmentKey != Source.EnvironmentKey || row.RevisionNumber != Source.RevisionNumber ||
                row.Fingerprint != Source.Fingerprint || row.GraphJson != Source.GraphJson || row.ConfigurationJson != Source.ConfigurationJson ||
                row.ProviderInputsJson != Source.ProviderInputsJson || row.AcceptedAt != Source.AcceptedAt || row.ActorId != Source.ActorId)
                throw new InvalidDataException("Submit intake source differs from the verified empty stage.");
            return Source;
        }

        private static bool IsOrdinaryEmpty(DeploymentGenerationRow source) =>
            IsOrdinaryEmpty(source.Inputs(), DurableOperationGraphCodec.Decode(source.GraphJson));

        internal static bool IsOrdinaryEmpty(DurablePlanningInputs inputs, DurableOperationGraph graph) =>
            graph.WorkloadUpdate is not null && !graph.HasIncompleteSupersession &&
            graph.WorkloadUpdate.Document.ReferenceRetirements is null &&
            InternalResourceStage.IsEmpty(inputs, graph) && inputs.Acquisitions.Resources.Count == 0;

        private static async Task<VerifiedEmptyStage?> CaptureAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
            DurableActionAdmission admission, CancellationToken token, bool completedRead, bool ownerLocked, bool allowMissing = false)
        {
            if (await db.CurrentResourceManagement.AsNoTracking().AnyAsync(row => row.Deployment == source.DeploymentId, token)) return null;
            var checkpoint = await ReadStoredCheckpointAsync(db, source, token);
            if (checkpoint is null && allowMissing) return null;
            var stored = checkpoint ?? throw new InvalidDataException("Resource-stage proof unavailable.");
            if (!admission.Supports(DurableOperationGraphCodec.Decode(source.GraphJson)) || stored.Proof.Resources.Count != 0 || ResourcesReadyCheckpointCodec.Encode(stored.Proof) != stored.Row.EvidenceJson)
                throw new InvalidDataException("Empty Resource-stage proof differs from the accepted generation.");
            return new(db, source, stored.Proof, completedRead, ownerLocked);
        }
    }

    // Configuration preparation needs a fully verified stage and exact Resource proof.
    internal static async Task<(DeploymentGenerationRow Source, ResourcesReadyCheckpoint Proof)> RequireConfigurationEvidenceAsync(
        ManifestCatalogDbContext db, DeploymentGenerationRow source, IEnumerable<IExternalOperationOutputContract> registrations,
        IEnumerable<IProviderConfigurationCodec> codecs, DurableActionAdmission admission, CancellationToken token, bool completedRead,
        VerifiedEmptyStage? verified = null)
    {
        if (verified?.Matches(db, source, completedRead) == true) return (verified.Source, verified.Proof);
        var empty = await VerifiedEmptyStage.ReadAsync(db, source, admission, token, completedRead);
        if (empty is not null) return (empty.Source, empty.Proof);
        var snapshot = db.Database.CurrentTransaction;
        source = completedRead ? await InternalGenerationAuthority.RequireStageReadAsync(db, source, token) : await InternalGenerationAuthority.RequireStageAsync(db, source, token);
        var inputs = source.Inputs();
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        var proof = await ReadAsync(db, source, token, internalResourceStage: true, completedRead: completedRead, decodedSource: (inputs, graph))
            ?? throw new InvalidDataException("Resource-stage proof unavailable.");
        // The ordinary checkpoint read above does not write or leave the snapshot.
        // Its exact stage authority covers this one root, never the live metadata checks.
        var sameSnapshot = snapshot is not null && ReferenceEquals(snapshot, db.Database.CurrentTransaction) &&
            snapshot.GetDbTransaction().IsolationLevel == IsolationLevel.RepeatableRead &&
            graph.WorkloadUpdate?.Document is { Applied: not null, ObsoletePublications.Length: 0 } &&
            ResourceContinuity.IsOrdinaryResourceUpdate(graph);
        var metadata = await InspectMetadataCoreAsync(db, source.DeploymentId, source.Generation, registrations, codecs, token, admission,
            null, EvidencePurpose.InternalResourceStage, completedRead, configurationRoot: sameSnapshot ? source : null);
        if (metadata is null || !await CheckCredentialMetadataAsync(db, metadata, token))
            throw new InvalidDataException("Current Resource evidence metadata unavailable.");
        return (source, proof);
    }

    internal static Task<ReadinessMetadata?> InspectPublicationAsync(ManifestCatalogDbContext db, PendingResult pending,
        IEnumerable<IExternalOperationOutputContract> registrations, IEnumerable<IProviderConfigurationCodec> codecs,
        CancellationToken token) => InspectMetadataCoreAsync(db, Guid.Parse(pending.Key.DeploymentId.ToString()),
            pending.Key.Generation.Value, registrations, codecs, token, null, pending, EvidencePurpose.Publication);

    private static async Task<ReadinessMetadata?> InspectMetadataCoreAsync(ManifestCatalogDbContext db, Guid deployment,
        long generation, IEnumerable<IExternalOperationOutputContract> registrations,
        IEnumerable<IProviderConfigurationCodec> codecs, CancellationToken token,
        DurableActionAdmission? admission, PendingResult? pending, EvidencePurpose purpose, bool completedRead = false, bool referenceHistory = false, bool joinFrozen = false, bool snapshotProviderInputs = false, bool captureContinuity = false, GroupProofs? groupProofs = null, Action<ResourceContinuity.DirectOutputFacts>? captureDirectFacts = null,
        VerifiedEmptyStage? submitEmpty = null, DeploymentGenerationRow? configurationRoot = null,
        InternalDurableActions.OriginPurpose? origin = null)
    {
        try
        {
            var root = configurationRoot ?? await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == generation, token);
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == deployment, token);
            if (root is null || owner is null || root.InternalEffects != (purpose == EvidencePurpose.InternalResourceStage) &&
                !(root.InternalEffects && purpose == EvidencePurpose.Publication && InternalResourceStage.HasResourceOperations(root.Inputs(), DurableOperationGraphCodec.Decode(root.GraphJson)))) return null;
            if (submitEmpty is not null)
                root = submitEmpty.BindSubmitSource(db, root);
            var target = DurableOperationGraphCodec.Decode(root.GraphJson);
            if (pending is not null && (pending.Key.DeploymentId.ToString() != deployment.ToString() || pending.Key.Generation.Value != generation ||
                target.Nodes.All(x => x.Id != pending.Key.OperationId))) return null;
            HashSet<OperationId>? closure = null;
            if (purpose == EvidencePurpose.Publication)
            {
                if (pending is null) return null;
                closure = [];
                var waiting = new Stack<OperationId>(); waiting.Push(pending.Key.OperationId);
                while (waiting.TryPop(out var id))
                {
                    if (!closure.Add(id)) continue;
                    var node = target.Nodes.SingleOrDefault(x => x.Id == id);
                    if (node is null) return null;
                    foreach (var dependency in node.Dependencies.Concat(node.OutputReferences.Select(x => x.ProducerOperationId))) waiting.Push(dependency);
                }
            }
            var resourceIds = (closure is null
                ? target.Nodes.Select(x => x.ResourceId.Value).Concat(target.ReusedResources.Select(x => x.Resource.Value)).Concat(target.RetainedResources.Select(x => x.Resource.Value))
                : target.Nodes.Where(x => closure.Contains(x.Id)).Select(x => x.ResourceId.Value)).Distinct(StringComparer.Ordinal).ToArray();
            var currentManagement = resourceIds.Length == 0 ? [] : await db.CurrentResourceManagement.AsNoTracking().Where(x => x.Deployment == deployment && resourceIds.Contains(x.Resource)).ToArrayAsync(token);
            var sourceGenerations = target.ReusedResources.Concat(target.RetainedResources).Select(x => x.SourceGeneration).Append(generation).Distinct().ToArray();
            var historical = referenceHistory ? await db.ResourceManagement.AsNoTracking().Where(x => x.Deployment == deployment &&
                resourceIds.Contains(x.Resource) && sourceGenerations.Contains(x.SourceGeneration) && x.Origin == ResourceOrigin.Referenced).ToArrayAsync(token) : [];
            var managed = currentManagement.Where(x => !historical.Any(h => h.Resource == x.Resource)).Concat(historical.Where(x =>
                x.SourceGeneration == (target.ReusedResources.Concat(target.RetainedResources).SingleOrDefault(r => r.Resource.Value == x.Resource)?.SourceGeneration ?? generation))).ToArray();
            var identities = new Dictionary<string, Guid>(StringComparer.Ordinal);
            foreach (var resource in resourceIds)
            {
                var reuse = closure is null ? target.ReusedResources.Concat(target.RetainedResources).SingleOrDefault(x => x.Resource.Value == resource) : null;
                var identity = managed.SingleOrDefault(x => x.Resource == resource);
                if (identity is null || identity.Environment != owner.EnvironmentRecordId || identity.Application != owner.ApplicationRecordId ||
                    identity.SourceGeneration != (reuse?.SourceGeneration ?? generation) || reuse is not null && identity.Id != reuse.ManagementId) return null;
                identities.Add(resource, identity.Id);
            }
            SnapshotContinuity? continuity = null;
            if (closure is null && target.Baseline is not null &&
                (!InternalResourceStage.IsEmpty(root.Inputs(), target) || InternalResourceStage.FinalReferenceRetirement(target)) &&
                (root.InternalEffects || !DurableActionAdmission.IsExportConfigurationOnly(root.Inputs(), target)))
            {
                if (!await ResourceContinuity.ValidateAsync(db, deployment, target, token, referenceHistory, groupProofs: groupProofs)) return null;
                if (captureContinuity && purpose == EvidencePurpose.InternalResourceStage && completedRead && !referenceHistory &&
                    target.WorkloadUpdate is not null && !target.HasIncompleteSupersession &&
                    db.Database.CurrentTransaction is { } snapshot && snapshot.GetDbTransaction().IsolationLevel == IsolationLevel.RepeatableRead)
                    continuity = new(db, snapshot.TransactionId, deployment, generation, root.Fingerprint, root.GraphJson);
            }
            List<ResourceReadyResult>? directResults = null;
            var directCredentials = new List<PreparedCredential>();
            // The producer can confirm its own result without aggregate admission.
            // Only a separate, fully admitted stage can join it to the prior Resource seal.
            if (purpose == EvidencePurpose.InternalResourceStage && pending is not null &&
                InternalResourceStage.FirstWorkloadProvision(root.Inputs(), target)) return null;
            if (purpose != EvidencePurpose.Publication && pending is null && !referenceHistory && admission is not null &&
                (ResourceContinuity.IsOrdinaryResourceUpdate(target) ||
                    root.InternalEffects && target.Nodes.Count > 0 && InternalResourceStage.ProvisionedRelease(root.Inputs(), target) ||
                    ResourceContinuity.IsCompletedReferenceRetirement(target) && target.WorkloadUpdate!.Document is { } retirement &&
                    owner.DesiredGeneration == generation && retirement.TargetGeneration == generation &&
                    (owner.AppliedGeneration == retirement.BaselineGeneration || owner.AppliedGeneration == generation) ||
                 target.HasIncompleteSupersession && owner.DesiredGeneration == generation &&
                    (owner.AppliedGeneration is null || owner.AppliedGeneration < generation)))
            {
                var targetInputs = root.Inputs();
                var reservations = (await db.ProviderResourceReservations.AsNoTracking().Where(row => row.EnvironmentRecordId == root.EnvironmentRecordId &&
                    row.ApplicationRecordId == root.ApplicationRecordId).ToArrayAsync(token)).Select(row =>
                    new ProviderResourceReservation(ProviderInstanceId.Parse(row.ProviderInstanceId.ToString()), targetInputs.Environment,
                        targetInputs.Revision.ApplicationRecordId, ManifestLocalId.Create(row.ResourceLocalId), row.Namespace, row.Value)).ToArray();
                var results = new List<ResourceReadyResult>();
                var direct = await ResourceContinuity.ValidateOrdinaryResourceOutputsAsync(db, deployment, target, registrations.ToArray(),
                    codecs, admission, targetInputs, reservations, false, token, directCredentials, results, groupProofs: groupProofs, captureFacts: captureDirectFacts,
                    origin: purpose == EvidencePurpose.InternalResourceStage && completedRead ? origin : null);
                if (!direct) return null;
                directResults = results;
            }
            var generations = closure is null && directResults is null
                ? target.ReusedResources.Concat(target.RetainedResources).Select(x => x.SourceGeneration).Append(generation).Distinct().ToArray()
                : [generation];
            if (generations.Any(x => x > generation)) return null;
            var sources = new List<ReadinessSource>();
            var contracts = registrations.ToArray();
            var typedCodecs = codecs.ToArray();
            foreach (var number in generations)
            {
                var row = number == generation ? root : await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == number, token);
                if (row is null || row.ApplicationRecordId != owner.ApplicationRecordId || row.EnvironmentRecordId != owner.EnvironmentRecordId || row.Presence != nameof(DesiredPresence.Present)) return null;
                var inputs = row.Inputs();
                if (managed.Where(x => x.SourceGeneration == number).Any(x => !ResourceContinuity.HasAcquisitionAuthority(x, inputs))) return null;
                var graph = DurableOperationGraphCodec.Decode(row.GraphJson);
                graph.ValidateReferences(inputs);
                if (inputs.Configuration is not { } configuration || row.InternalEffects && purpose != EvidencePurpose.InternalResourceStage && purpose != EvidencePurpose.Publication || !row.InternalEffects && configuration.Manifest.Spec.Components.Values.Any(x => x.Workloads.Count != 0) ||
                    !ResourceReadinessCoverage.IsComplete(configuration.Manifest.Spec.Resources.Keys.Select(x => x.Value),
                        graph.Nodes.Select(x => x.ResourceId.Value), graph.ReusedResources.Select(x => x.Resource.Value)) ||
                    graph.Nodes.Count + graph.ReusedResources.Count == 0 &&
                        !(row.InternalEffects ? InternalResourceStage.IsEmpty(inputs, graph) || InternalResourceStage.RetainedOnly(inputs, graph) :
                            DurableActionAdmission.IsResourceFreeStage(inputs, graph)))
                    return null;
                var sourceRead = completedRead || number != generation && (target.WorkloadUpdate is not null);
                var verifiedSubmit = submitEmpty?.Matches(db, row, historical: false) == true;
                if (submitEmpty is not null && !verifiedSubmit) return null;
                var verified = ReferenceEquals(row, configurationRoot) ? row :
                    !row.InternalEffects || verifiedSubmit ? null : referenceHistory ? await InternalGenerationAuthority.RequireAuthenticationStageAsync(db, row, token) : sourceRead ? await InternalGenerationAuthority.RequireStageReadAsync(db, row, token, groupProofs) : await InternalGenerationAuthority.RequireStageAsync(db, row, token);
                if (DurableOperationGraphCodec.Fingerprint(inputs, graph) != row.Fingerprint || admission is not null && !admission.Supports(graph)) return null;
                // The current stage already checked its joined revision and full manifest.
                // With no Resource nodes there is no provider contract to validate again.
                if (verified is not null && number == generation && !referenceHistory && pending is null &&
                    purpose == EvidencePurpose.InternalResourceStage && admission is not null && groupProofs is null &&
                    VerifiedEmptyStage.IsOrdinaryEmpty(inputs, graph))
                {
                    if (verified.ApplicationRecordId != row.ApplicationRecordId || verified.RevisionNumber != row.RevisionNumber) return null;
                    sources.Add(new(row, inputs, graph, graph.Nodes));
                    continue;
                }
                var revision = await db.Revisions.AsNoTracking().SingleOrDefaultAsync(x => x.ApplicationRecordId == row.ApplicationRecordId && x.LocalRevisionNumber == row.RevisionNumber, token);
                if (revision is null) return null;
                var spec = NormalizedSnapshotCodec.Decode(revision.Snapshot, revision.InputApiVersion, revision.NormalizedModelVersion, revision.ApplicationId, revision.SnapshotFormatVersion);
                var confirmedImportSource = false;
                var sourceReuses = target.ReusedResources.Where(x => x.SourceGeneration == number).ToArray();
                if (closure is null && number != generation && sourceReuses.Length > 0 && graph.Baseline is not null &&
                    !row.InternalEffects && graph.ObservationGroups.Count == 2)
                {
                    confirmedImportSource = target.Baseline?.ConfirmedImportGeneration == number;
                    if (!confirmedImportSource)
                    {
                        // A subsequent ordinary generation uses its actual Applied baseline.
                        // The original incomplete producer still needs its exact earlier accepted replacement.
                        confirmedImportSource = true;
                        foreach (var reuse in sourceReuses)
                        {
                            var identity = managed.Single(x => x.Id == reuse.ManagementId);
                            if (await ResourceContinuity.AcceptedReplacementReuseAsync(db, row, identity, token) != reuse)
                            {
                                confirmedImportSource = false;
                                break;
                            }
                        }
                    }
                }
                var selected = closure is null ? graph.Nodes : graph.Nodes.Where(x => closure.Contains(x.Id)).ToArray();
                ReadinessSource? confirmed = null;
                if (confirmedImportSource)
                {
                    // Current continuity has proved these members and their accepted replacement.
                    confirmed = SelectConfirmedImport(row, inputs, graph, sourceReuses);
                    if (confirmed is null) return null;
                    selected = confirmed.Nodes;
                }
                if (closure is null && number != generation && !confirmedImportSource)
                {
                    // A reuse proof binds this generation's exact still-selected Resources.
                    // An independent Reference group for an unselected peer is never part of that proof.
                    var selectedResources = managed.Where(item => item.SourceGeneration == number)
                        .Select(item => item.Resource).ToHashSet(StringComparer.Ordinal);
                    var unusedReferences = graph.ObservationGroups.Where(group => group.Mode == ResourceAcquisitionMode.Reference &&
                        group.Operations.All(id => graph.Nodes.Any(node => node.Id == id && !selectedResources.Contains(node.ResourceId.Value))))
                        .SelectMany(group => group.Operations).ToHashSet();
                    if (unusedReferences.Count != 0 && !selected.Any(node => !unusedReferences.Contains(node.Id) &&
                        (node.Dependencies.Any(unusedReferences.Contains) || node.OutputReferences.Any(output => unusedReferences.Contains(output.ProducerOperationId)))))
                        selected = selected.Where(node => !unusedReferences.Contains(node.Id)).ToArray();
                }
                foreach (var node in selected)
                {
                    if (!spec.Spec.Resources.TryGetValue(node.ResourceId, out var resource) || resource.Type != node.Action.Admission.ResourceContract || resource.ProviderRef != inputs.Providers.Resource(node.ResourceId).Alias) return null;
                    var matches = contracts.Where(x => x.Producer == node.Action).ToArray();
                    if (GeneratedCredentialContracts.IsProducer(node))
                    {
                        if (matches.Length != 0 || GeneratedCredentialInputCodec.Decode(node.Input) is not { } input ||
                            input.Owner.EnvironmentRecordId != inputs.Environment || input.Owner.ApplicationRecordId != inputs.Revision.ApplicationRecordId || input.Owner.ResourceLocalId != node.ResourceId) return null;
                    }
                    else if (node.RequiresExternalOutput
                        ? matches is not [var validator] || node.RequiredOutput != validator.Identity
                        : matches.Length != 0 || node.RequiredOutput is not null) return null;
                }
                if (admission is not null && !verifiedSubmit && !await ValidateSourceGraphAsync(db, row, inputs, graph, typedCodecs, admission, token, completedRead, referenceHistory, joinFrozen)) return null;
                sources.Add(confirmed ?? new(row, inputs, graph, selected));
            }
            var evidence = await ReadCurrentEvidenceAsync(db, deployment, generation, sources, contracts, typedCodecs, token,
                pending, purpose, closure is not null, referenceHistory, snapshotProviderInputs);
            if (evidence is null) return null;
            return new(deployment, generation, root.Fingerprint, sources.AsReadOnly(),
                new System.Collections.ObjectModel.ReadOnlyDictionary<string, Guid>(identities), evidence.Credentials.Concat(directCredentials).ToArray(),
                purpose, evidence.Complete, evidence.Candidate, continuity, directResults);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or System.Text.Json.JsonException) { return null; }
    }

    private sealed record CurrentEvidence(IReadOnlyList<PreparedCredential> Credentials, bool Complete, ValidatedCandidate? Candidate);

    private static async Task<CurrentEvidence?> ReadCurrentEvidenceAsync(ManifestCatalogDbContext db, Guid deployment, long generation,
        IReadOnlyList<ReadinessSource> sources, IExternalOperationOutputContract[] contracts, IProviderConfigurationCodec[] typedCodecs,
        CancellationToken token, PendingResult? pending, EvidencePurpose purpose, bool boundedOperationSelection, bool referenceHistory,
        bool snapshotProviderInputs, ResourcesReadyCheckpoint? boundProof = null)
    {
        var expected = boundProof?.Resources.SelectMany(resource => resource.Operations.Select(operation =>
            (Key: (resource.SourceGeneration, operation.OperationId), Operation: operation))).ToDictionary(item => item.Key, item => item.Operation);
        // All registration identities and accepted source contexts above precede
        // even generated-slot metadata reads. Typed result validation is metadata-only.
        var credentials = new List<PreparedCredential>();
        ValidatedCandidate? validatedCandidate = null;
        var complete = true;
        foreach (var source in sources)
        {
            // Receipt membership is a partition of the validated frozen graph.
            // Keep the full positive proof inside this source and snapshot only.
            Dictionary<DurableOperationKey, ResourceObservationReceipt>? observations =
                purpose == EvidencePurpose.InternalResourceStage && !referenceHistory &&
                source.Row.Generation == generation &&
                source.Inputs.Acquisitions.WorkloadDependencies is not null &&
                InternalResourceStage.IsInitialObservedAcquisition(source.Inputs, source.Graph) &&
                db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel == IsolationLevel.RepeatableRead
                ? new() : null;
            var capturedInputs = snapshotProviderInputs && purpose == EvidencePurpose.InternalResourceStage &&
                source.Row.Generation == generation &&
                source.Inputs.Acquisitions.WorkloadDependencies is not null &&
                InternalResourceStage.IsInitialObservedAcquisition(source.Inputs, source.Graph)
                ? await CaptureProviderValidationInputsAsync(db, source.Row, source.Inputs, token) : null;
            var ids = source.Nodes.Select(x => x.Id.Value).ToArray();
            var bounded = boundedOperationSelection || source.Row.InternalEffects || source.Nodes.Count != source.Graph.Nodes.Count;
            if (bounded && ids.Length == 0) continue;
            var operationsQuery = db.DurableOperations.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == source.Row.Generation);
            if (bounded) operationsQuery = operationsQuery.Where(x => ids.Contains(x.OperationId));
            var operations = await operationsQuery.OrderBy(x => x.OperationId).Take(source.Nodes.Count + 1).ToArrayAsync(token);
            var attemptIds = operations.Where(x => x.CurrentAttemptId is not null).Select(x => x.CurrentAttemptId!.Value).ToArray();
            var attempts = await db.DurableOperationAttempts.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == source.Row.Generation && attemptIds.Contains(x.AttemptId)).ToArrayAsync(token);
            var outputsQuery = db.OperationOutputs.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == source.Row.Generation);
            if (bounded) outputsQuery = outputsQuery.Where(x => ids.Contains(x.OperationId));
            var outputs = await outputsQuery.OrderBy(x => x.OperationId).ThenBy(x => x.Contract).ThenBy(x => x.Key).Take(source.Nodes.Count + 1).ToArrayAsync(token);
            if (operations.Length != source.Nodes.Count || outputs.Any(x => source.Nodes.All(node => node.Id.Value != x.OperationId))) return null;
            foreach (var node in source.Nodes)
            {
                var operation = operations.SingleOrDefault(x => x.OperationId == node.Id.Value);
                if (operation is null) return null;
                var candidate = pending is not null && pending.Key.Generation.Value == source.Row.Generation && pending.Key.OperationId == node.Id ? pending : null;
                var rows = outputs.Where(x => x.OperationId == node.Id.Value).ToArray();
                if (expected is not null && (!expected.TryGetValue((source.Row.Generation, node.Id.Value), out var bound) ||
                    bound.AttemptId != operation.CurrentAttemptId || bound.AttemptNumber != operation.AttemptNumber ||
                    bound.Outputs.Count != rows.Length || bound.Outputs.Any(saved => !rows.Any(output => output.Contract == saved.Contract &&
                        output.Key == saved.Key && ResourcesReadyCheckpointCodec.Hash(output.Payload) == saved.Fingerprint)))) return null;
                if (candidate is not null)
                {
                    if (operation.CurrentAttemptId != candidate.AttemptId) return null;
                    var current = attempts.SingleOrDefault(x => x.AttemptId == candidate.AttemptId && x.OperationId == node.Id.Value && x.AttemptNumber == operation.AttemptNumber);
                    if (current is null) return null;
                    if (operation.State != nameof(DurableOperationState.Succeeded))
                    {
                        var local = GeneratedCredentialContracts.IsProducer(node);
                        if (candidate.Recovery && operation.State == nameof(DurableOperationState.NeedsAttention))
                        {
                            if (local || operation.ReasonCode != nameof(DurableOperationReason.UncertainAfterDispatch) ||
                                current.Outcome != nameof(DurableAttemptOutcome.Uncertain) ||
                                current.FinishedAt is null || operation.FinalizedAt != current.FinishedAt ||
                                current.DispatchedAt is null || operation.DispatchedAt != current.DispatchedAt) return null;
                        }
                        else if (operation.State != (local ? nameof(DurableOperationState.Preparing) : nameof(DurableOperationState.Dispatching)) ||
                            current.FinishedAt is not null || current.Outcome is not null || operation.FinalizedAt is not null || operation.ReasonCode is not null ||
                            operation.DispatchedAt != current.DispatchedAt || (local ? current.DispatchedAt is not null : current.DispatchedAt is null)) return null;
                    }
                    validatedCandidate = new(candidate, current.AttemptNumber, current.DispatchedAt);
                    if (candidate.Output is { } proposed)
                    {
                        if (rows.Length != 0 && (rows.Length != 1 || rows[0].Contract != proposed.Contract || rows[0].Key != proposed.Key || rows[0].Payload != proposed.Payload)) return null;
                        rows = [new OperationOutputRow { DeploymentId = deployment, Generation = source.Row.Generation, OperationId = node.Id.Value, Contract = proposed.Contract, Key = proposed.Key, Payload = proposed.Payload }];
                    }
                    else if (node.RequiresExternalOutput || GeneratedCredentialContracts.IsProducer(node) || rows.Length != 0) return null;
                }
                if (operation.State != nameof(DurableOperationState.Succeeded) && candidate is null)
                {
                    if (purpose == EvidencePurpose.Publication || source.Row.Generation != generation || rows.Length != 0) return null;
                    complete = false;
                    continue;
                }
                if (operation.State == nameof(DurableOperationState.Succeeded))
                {
                    if (node.Action.Admission.Mode != ResourceAcquisitionMode.Provision)
                    {
                        var key = new DurableOperationKey(Haby.Domain.ApplicationDeploymentId.Parse(deployment.ToString()),
                            Haby.Domain.DeploymentGeneration.Create(source.Row.Generation), node.Id);
                        var receipt = observations?.GetValueOrDefault(key);
                        if (receipt is null)
                        {
                            receipt = await ResourceObservationReceiptIntegrity.ReadAsync(db, key, token, knownSource: source.Row,
                            frozenSource: boundProof is null ? null : source);
                            if (receipt is null) return null;
                            if (observations is not null)
                                foreach (var member in receipt.Operations)
                                    observations.Add(member.Key, receipt);
                        }
                        if (node.Action.Admission.Mode == ResourceAcquisitionMode.Reference && !referenceHistory &&
                            !(observations is null
                                ? await ResourceObservationReceiptIntegrity.HasActiveAssociationAsync(db, key, token, knownSource: source.Row)
                                : await ResourceObservationReceiptIntegrity.HasActiveAssociationAsync(db, receipt, token)) ||
                            contracts.Single(x => x.Producer == node.Action) is not IResourceObservationOutputContract observation || !observation.ValidateObservationEvidence(
                            db.ProjectOperation(source.Inputs, source.Graph, node), receipt.Evidence)) return null;
                    }
                    var attempt = attempts.SingleOrDefault(x => x.AttemptId == operation.CurrentAttemptId && x.OperationId == node.Id.Value && x.AttemptNumber == operation.AttemptNumber);
                    if (attempt?.Outcome == nameof(DurableAttemptOutcome.Uncertain))
                    {
                        var recovered = await ProvisionRecoveryEvidence.ReadAcceptedAsync(db, operation, attempt, source.Graph, node, rows, token);
                        if (recovered is null || expected is not null && expected[(source.Row.Generation, node.Id.Value)].RecoveryDecisionId != recovered.Id) return null;
                        if (rows.Length == 0 && node.RequiresExternalOutput) continue;
                    }
                    else if (attempt?.Outcome != nameof(DurableAttemptOutcome.Succeeded) || attempt.FinishedAt is null || operation.FinalizedAt != attempt.FinishedAt ||
                        operation.DispatchedAt != attempt.DispatchedAt || operation.ReasonCode is not null ||
                        (GeneratedCredentialContracts.IsProducer(node) ? attempt.DispatchedAt is not null : attempt.DispatchedAt is null)) return null;
                }
                if (GeneratedCredentialContracts.IsProducer(node))
                {
                    if (rows is not [var output] || output.Contract != GeneratedCredentialContracts.OutputContract || output.Key != GeneratedCredentialContracts.Password ||
                        GeneratedCredentialOutputCodec.Decode(output.Contract, output.Payload) is not { } reference) return null;
                    credentials.Add(new(source.Row.Generation, node.Id.Value, ResourcesReadyCheckpointCodec.Hash(output.Payload), GeneratedCredentialInputCodec.Decode(node.Input)!, reference));
                }
                else if (node.RequiresExternalOutput)
                {
                    var validator = contracts.Single(x => x.Producer == node.Action);
                    if (rows is not [var output] || node.RequiredOutput != new ExternalOperationOutputIdentity(output.Contract, output.Key) ||
                        !validator.Validate(node, new(output.Contract, output.Key, output.Payload)) ||
                        !await ValidateTypedOutputAsync(db, source.Row, source.Inputs, source.Graph, node, output, validator, typedCodecs, token, publication: purpose == EvidencePurpose.Publication, capturedInputs: capturedInputs)) return null;
                }
                else if (rows.Length != 0) return null;
            }
        }
        if (pending is not null && validatedCandidate is null) return null;
        return new(credentials.AsReadOnly(), complete, validatedCandidate);
    }

    internal static async Task<bool> RecheckSubmitResourcesAsync(ManifestCatalogDbContext db, DeploymentGenerationRow bound, ReadinessMetadata frozen,
        ResourcesReadyCheckpoint proof, IExternalOperationOutputContract[] contracts, IProviderConfigurationCodec[] codecs,
        DurableActionAdmission admission, CancellationToken token)
    {
        var names = frozen.Management.Keys.ToArray();
        var managed = names.Length == 0 ? [] : await db.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == frozen.Deployment && names.Contains(row.Resource)).ToArrayAsync(token);
        if (managed.Length != names.Length || managed.Any(row => frozen.Management.GetValueOrDefault(row.Resource) != row.Id ||
            !(frozen.Sources.Any(source => source.Row.Generation == row.SourceGeneration && ResourceContinuity.HasAcquisitionAuthority(row, source.Inputs)) ||
                frozen.DirectResults?.Any(result => result.ManagementId == row.Id && result.Resource == row.Resource && result.SourceGeneration == row.SourceGeneration) == true))) return false;
        // The invocation has already recaptured this exact target under its owner lock in
        // the same transaction. Compare it with the original frozen source alongside any
        // distinct Resource source facts; never recapture the same accepted target again.
        if (bound.DeploymentId != frozen.Deployment || bound.Generation != frozen.Generation ||
            !frozen.Sources.Any(item => item.Row.Generation == bound.Generation)) return false;
        if (frozen.DirectResults is { } original)
        {
            var graph = DurableOperationGraphCodec.Decode(bound.GraphJson);
            var inputs = bound.Inputs();
            var provisioned = bound.InternalEffects && graph.Nodes.Count > 0 && InternalResourceStage.ProvisionedRelease(inputs, graph);
            if ((!provisioned && !ResourceContinuity.IsOrdinaryResourceUpdate(graph) && !ResourceContinuity.IsCompletedReferenceRetirement(graph) && !graph.HasIncompleteSupersession) || bound.Fingerprint != frozen.Fingerprint ||
                frozen.Sources.Count != 1 || frozen.Sources[0].Row.GraphJson != bound.GraphJson) return false;
            var reservations = (await db.ProviderResourceReservations.AsNoTracking().Where(row => row.EnvironmentRecordId == bound.EnvironmentRecordId &&
                row.ApplicationRecordId == bound.ApplicationRecordId).ToArrayAsync(token)).Select(row =>
                new ProviderResourceReservation(ProviderInstanceId.Parse(row.ProviderInstanceId.ToString()), inputs.Environment,
                    inputs.Revision.ApplicationRecordId, ManifestLocalId.Create(row.ResourceLocalId), row.Namespace, row.Value)).ToArray();
            var results = new List<ResourceReadyResult>();
            var credentials = new List<PreparedCredential>();
            if (await ResourceContinuity.ValidateOrdinaryResourceOutputsAsync(db, bound.DeploymentId, graph, contracts, codecs, admission,
                inputs, reservations, false, token, credentials, results) != true) return false;
            if (provisioned)
            {
                var current = proof.Resources.Where(item => item.SourceGeneration == bound.Generation).ToArray();
                var expected = graph.Nodes.Select(node => node.ResourceId.Value).ToHashSet(StringComparer.Ordinal);
                if (current.Length != expected.Count || !expected.SetEquals(current.Select(item => item.Resource)) ||
                    current.Any(item => item.SourceFingerprint != bound.Fingerprint || item.Retained || item.Reintroduced ||
                        frozen.Management.GetValueOrDefault(item.Resource) != item.ManagementId) ||
                    !SameResults(original, results) ||
                    !SameResults(proof.Resources.Where(item => item.SourceGeneration != bound.Generation).ToArray(), results)) return false;
                var created = await ReadCurrentEvidenceAsync(db, frozen.Deployment, frozen.Generation, frozen.Sources, contracts,
                    codecs.ToArray(), token, null, EvidencePurpose.InternalResourceStage, boundedOperationSelection: true,
                    referenceHistory: false, snapshotProviderInputs: true, boundProof: proof);
                return created is { Complete: true } && created.Credentials.Concat(credentials).SequenceEqual(frozen.Credentials) &&
                    await CheckCredentialMetadataAsync(db, frozen, token);
            }
            return SameResults(original, results) && SameResults(proof.Resources, results) &&
                credentials.SequenceEqual(frozen.Credentials) && await CheckCredentialMetadataAsync(db, frozen, token);
        }
        var numbers = frozen.Sources.Where(item => item.Row.Generation != bound.Generation).Select(item => item.Row.Generation).ToArray();
        var sources = numbers.Length == 0 ? [bound] : (await db.DeploymentGenerations.AsNoTracking()
            .Where(row => row.DeploymentId == frozen.Deployment && numbers.Contains(row.Generation)).ToArrayAsync(token)).Append(bound).ToArray();
        if (sources.Length != frozen.Sources.Count || frozen.Sources.Any(item => sources.SingleOrDefault(row => row.Generation == item.Row.Generation) is not { } current ||
            current.PlanId != item.Row.PlanId || current.Fingerprint != item.Row.Fingerprint || current.GraphJson != item.Row.GraphJson ||
            current.ConfigurationJson != item.Row.ConfigurationJson || current.ProviderInputsJson != item.Row.ProviderInputsJson ||
            current.EnvironmentRecordId != item.Row.EnvironmentRecordId || current.ApplicationRecordId != item.Row.ApplicationRecordId)) return false;
        var evidence = await ReadCurrentEvidenceAsync(db, frozen.Deployment, frozen.Generation, frozen.Sources, contracts, codecs, token,
            null, EvidencePurpose.InternalResourceStage, boundedOperationSelection: true, referenceHistory: false,
            snapshotProviderInputs: true, boundProof: proof);
        return evidence is { Complete: true } && evidence.Credentials.SequenceEqual(frozen.Credentials) &&
            await CheckCredentialMetadataAsync(db, frozen, token);
    }

    private static bool SameResults(IReadOnlyList<ResourceReadyResult> left, IReadOnlyList<ResourceReadyResult> right) =>
        left.Count == right.Count && left.All(item => right.SingleOrDefault(other => other.ManagementId == item.ManagementId) is { } match &&
            item.Resource == match.Resource && item.SourceGeneration == match.SourceGeneration && item.SourceFingerprint == match.SourceFingerprint &&
            item.Retained == match.Retained && item.Reintroduced == match.Reintroduced && item.Operations.Count == match.Operations.Count &&
            item.Operations.Zip(match.Operations).All(pair => pair.First.OperationId == pair.Second.OperationId &&
                pair.First.AttemptId == pair.Second.AttemptId && pair.First.AttemptNumber == pair.Second.AttemptNumber &&
                pair.First.RecoveryDecisionId == pair.Second.RecoveryDecisionId && pair.First.Outputs.SequenceEqual(pair.Second.Outputs)));

    internal static bool SamePublication(ReadinessMetadata before, ReadinessMetadata locked) =>
        before.Purpose == EvidencePurpose.Publication && locked.Purpose == EvidencePurpose.Publication &&
        before.Deployment == locked.Deployment && before.Generation == locked.Generation && before.Fingerprint == locked.Fingerprint &&
        before.Candidate == locked.Candidate && before.Management.Count == locked.Management.Count &&
        before.Management.All(x => locked.Management.GetValueOrDefault(x.Key) == x.Value) &&
        before.Credentials.Count == locked.Credentials.Count && before.Credentials.All(locked.Credentials.Contains);

    private static async Task<bool> ValidateSourceGraphAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurablePlanningInputs inputs, DurableOperationGraph graph, IProviderConfigurationCodec[] codecs,
        DurableActionAdmission admission, CancellationToken token, bool completedRead = false, bool referenceHistory = false, bool joinFrozen = false)
    {
        if (!source.InternalEffects && DurableActionAdmission.IsResourceFreeStage(inputs, graph)) return true;
        if (source.InternalEffects && (InternalResourceStage.IsEmpty(inputs, graph) || InternalResourceStage.RetainedOnly(inputs, graph)))
        {
            _ = referenceHistory ? await InternalGenerationAuthority.RequireAuthenticationStageAsync(db, source, token) : completedRead ? await InternalGenerationAuthority.RequireStageReadAsync(db, source, token) : await InternalGenerationAuthority.RequireStageAsync(db, source, token);
            return true;
        }
        if (source.InternalEffects)
        {
            inputs = InternalResourceStage.Project(inputs);
            graph = new(graph.Nodes, graph.ReusedResources, graph.Baseline, graph.RetainedResources)
            { Acquisitions = graph.Acquisitions, ObservationGroups = graph.ObservationGroups };
        }
        return await ResourceProviderDispatch.ValidateCreationAsync(db, inputs, graph, codecs, admission, token, joinFrozen);
    }
    internal static ReadinessSource? SelectConfirmedImport(DeploymentGenerationRow row, DurablePlanningInputs inputs,
        DurableOperationGraph graph, ResourceReuse[] reused)
    {
        var resources = reused.Select(x => x.Resource).ToHashSet();
        var selected = graph.Nodes.Where(node => resources.Contains(node.ResourceId)).ToArray();
        var ids = selected.Select(node => node.Id).ToHashSet();
        var groups = graph.ObservationGroups.Where(group => group.Operations.Any(ids.Contains)).ToArray();
        if (graph.ObservationGroups.Count != 2 || ids.Count == 0 || !resources.SetEquals(selected.Select(node => node.ResourceId)) ||
            !groups.SelectMany(group => group.Operations).ToHashSet().SetEquals(ids) ||
            groups.Any(group => group.Mode != ResourceAcquisitionMode.Reference)) return null;
        if (groups.Length == 2) return new(row, inputs, graph, selected);

        // Only the other whole, independent Reference group was replaced.
        // Reused credentials without local nodes are still required.
        var other = graph.ObservationGroups.Single(group => group.Id != groups[0].Id);
        if (other.Mode != ResourceAcquisitionMode.Reference || graph.Nodes.Any(node =>
            node.Dependencies.Any(id => ids.Contains(id) != ids.Contains(node.Id)) ||
            node.OutputReferences.Any(output => ids.Contains(output.ProducerOperationId) != ids.Contains(node.Id)))) return null;
        var replaced = graph.Nodes.Where(node => other.Operations.Contains(node.Id)).Select(node => node.ResourceId).ToHashSet();
        var request = inputs.Acquisitions.Resources.SingleOrDefault(item =>
            item.Mode == ResourceAcquisitionMode.Reference && item.Credential is not null && replaced.Contains(item.Resource));
        return new(row, inputs, graph, selected, request);
    }

    internal static Task<bool> CheckCredentialMetadataAsync(ManifestCatalogDbContext db, ReadinessMetadata metadata, CancellationToken token) =>
        CheckCredentialMetadataAsync(db, metadata, null, token);

    // Only the reuse dispatch scope can supply exact pending current-stage proof.
    internal static async Task<bool> CheckCredentialMetadataAsync(ManifestCatalogDbContext db, ReadinessMetadata metadata,
        IReadOnlySet<Guid>? pendingCurrentStages, CancellationToken token, GroupProofs? groupProofs = null)
    {
        foreach (var credential in metadata.Credentials)
        {
            var slot = await PostgreSqlGeneratedCredentialSlots.ReadAsync(db, new(credential.Input.Owner, credential.Input.SlotId), credential.Input.GenerationProfile, token, validateMaterial: false);
            if (slot?.Outcome != GeneratedCredentialOutcome.Existing || slot.Reference != credential.Output.Reference) return false;
        }
        if (metadata.Purpose != EvidencePurpose.Publication)
            foreach (var source in metadata.Sources)
                foreach (var request in source.Inputs.Acquisitions.Resources.Where(x => x.Credential is not null))
                {
                    if (source.Row.Generation < metadata.Generation && ReferenceEquals(request, source.ReplacedReference)) continue;
                    if (source.Row.Generation == metadata.Generation && pendingCurrentStages?.Contains(request.Credential!.Id) == true) continue;
                    var owner = new ManagedResourceKey(source.Inputs.Environment, source.Inputs.Revision.ApplicationRecordId, request.Resource);
                    var group = groupProofs?.Values.SingleOrDefault(proof => proof.CoversCredentialOwner(owner));
                    if (group is not null && !group.SharesCredentialSnapshot(db) ||
                        !await PostgreSqlApplicationCredentialReader.ConfirmImportedAsync(db, owner, request.Credential!.Reference, token, group)) return false;
                }
        return true;
    }

    internal static async Task<bool> CheckAuthenticationOriginCredentialMetadataAsync(ManifestCatalogDbContext db, ReadinessMetadata metadata, CancellationToken token)
    {
        if (metadata.Purpose != EvidencePurpose.InternalResourceStage) throw new InvalidOperationException("Authentication origin metadata purpose mismatch.");
        foreach (var credential in metadata.Credentials)
        {
            var slot = await PostgreSqlGeneratedCredentialSlots.ReadAuthenticationOriginMetadataAsync(db,
                new(credential.Input.Owner, credential.Input.SlotId), credential.Input.GenerationProfile, token);
            if (slot?.Outcome != GeneratedCredentialOutcome.Existing || slot.Reference != credential.Output.Reference) return false;
        }
        return true;
    }

    internal static async Task<ReadinessPreparation?> PrepareAsync(ManifestCatalogDbContext db, ReadinessMetadata? metadata, CancellationToken token)
    {
        if (metadata is null || !metadata.Complete) return null;
        if (metadata.Purpose is not (EvidencePurpose.Aggregate or EvidencePurpose.InternalResourceStage)) throw new InvalidOperationException("Own publication metadata is not aggregate readiness authority.");
        if (!await CheckCredentialMetadataAsync(db, metadata, token)) return null;
        if (db.Database.CurrentTransaction is not null) throw new InvalidOperationException("Material preflight must precede the completion transaction.");
        foreach (var credential in metadata.Credentials)
        {
            var slot = await PostgreSqlGeneratedCredentialSlots.ReadAsync(db, new(credential.Input.Owner, credential.Input.SlotId), credential.Input.GenerationProfile, token);
            if (slot?.Outcome != GeneratedCredentialOutcome.Existing || slot.Reference != credential.Output.Reference) return null;
        }
        return new(metadata.Deployment, metadata.Generation, metadata.Fingerprint,
            new System.Collections.ObjectModel.ReadOnlyDictionary<long, string>(metadata.Sources.Select(item => (Generation: item.Row.Generation, Fingerprint: item.Row.Fingerprint))
                .Concat((metadata.DirectResults ?? []).Select(item => (Generation: item.SourceGeneration, Fingerprint: item.SourceFingerprint)))
                .Distinct().ToDictionary(item => item.Generation, item => item.Fingerprint)), metadata.Management, metadata.Credentials,
            metadata.Candidate is not { } candidate ? null : new(candidate.Request.Key.Generation.Value, candidate.Request.Key.OperationId.Value,
                candidate.Request.AttemptId, candidate.AttemptNumber, candidate.Request.Output?.Contract, candidate.Request.Output?.Key,
                candidate.Request.Output is null ? null : ResourcesReadyCheckpointCodec.Hash(candidate.Request.Output.Payload)));
    }

    internal static async Task<ReadinessPreparation?> PrepareAsync(ManifestCatalogDbContext db, Guid deployment, long generation,
        IEnumerable<IExternalOperationOutputContract> registrations, IEnumerable<IProviderConfigurationCodec> codecs,
        CancellationToken token, DurableActionAdmission? admission = null, PendingResult? pending = null)
    {
        var row = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == generation, token);
        // A validated historical receipt is intentionally independent of today's installation/material.
        if (row is not null && await ReadAsync(db, row, token, internalResourceStage: row.InternalEffects) is not null) return null;
        return await PrepareAsync(db, await InspectMetadataAsync(db, deployment, generation, registrations, codecs, token, admission, pending, internalResourceStage: row?.InternalEffects == true), token);
    }

    private static bool MatchesPreparation(ReadinessPreparation prepared, Guid deployment, long generation,
        string fingerprint, ResourceReadyResult[] results) =>
        prepared.Deployment == deployment && prepared.Generation == generation && prepared.Fingerprint == fingerprint && MatchesCandidate(prepared.Candidate, results) &&
        results.All(resource => prepared.Management.GetValueOrDefault(resource.Resource) == resource.ManagementId &&
            prepared.Sources.GetValueOrDefault(resource.SourceGeneration) == resource.SourceFingerprint &&
            resource.Operations.All(operation => operation.Outputs.Where(output => output.SecretId is not null).All(output =>
                prepared.Credentials.Any(credential => credential.Generation == resource.SourceGeneration && credential.Operation == operation.OperationId &&
                    credential.Fingerprint == output.Fingerprint && Guid.Parse(credential.Output.Reference.SecretId.ToString()) == output.SecretId &&
                    Guid.Parse(credential.Output.Reference.SecretVersionId.ToString()) == output.SecretVersionId))));
    private static bool MatchesCandidate(PreparedCandidate? candidate, ResourceReadyResult[] results)
    {
        if (candidate is null) return true;
        var operation = results.Where(x => x.SourceGeneration == candidate.Generation).SelectMany(x => x.Operations).SingleOrDefault(x => x.OperationId == candidate.Operation);
        if (operation is null || operation.AttemptId != candidate.AttemptId || operation.AttemptNumber != candidate.AttemptNumber) return false;
        return candidate.Contract is null ? operation.Outputs.Count == 0 : operation.Outputs is [var output] &&
            output.Contract == candidate.Contract && output.Key == candidate.Key && output.Fingerprint == candidate.Fingerprint;
    }

}
