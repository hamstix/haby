using System.Data;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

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
    internal sealed record ReadinessSource(DeploymentGenerationRow Row, DurablePlanningInputs Inputs, DurableOperationGraph Graph, IReadOnlyList<DurableOperationNode> Nodes);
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
        IReadOnlyList<ReadinessSource> Sources, IReadOnlyDictionary<string, Guid> Management, IReadOnlyList<PreparedCredential> Credentials, EvidencePurpose Purpose, bool Complete, ValidatedCandidate? Candidate, SnapshotContinuity? Continuity = null);
    internal sealed record ReadinessPreparation(Guid Deployment, long Generation, string Fingerprint,
        IReadOnlyDictionary<long, string> Sources, IReadOnlyDictionary<string, Guid> Management, IReadOnlyList<PreparedCredential> Credentials, PreparedCandidate? Candidate);

    // This first pass is deliberately complete before touching any credential table or
    // material. Only the bounded accepted graph and its direct original sources enter it.
    internal static Task<ReadinessMetadata?> InspectMetadataAsync(ManifestCatalogDbContext db, Guid deployment,
        long generation, IEnumerable<IExternalOperationOutputContract> registrations,
        IEnumerable<IProviderConfigurationCodec> codecs, CancellationToken token,
        DurableActionAdmission? admission = null, PendingResult? pending = null, bool internalResourceStage = false, bool completedRead = false, bool referenceHistory = false, bool joinFrozen = false, bool snapshotProviderInputs = false, bool captureContinuity = false) =>
        InspectMetadataCoreAsync(db, deployment, generation, registrations, codecs, token, admission, pending, internalResourceStage ? EvidencePurpose.InternalResourceStage : EvidencePurpose.Aggregate, completedRead, referenceHistory, joinFrozen, snapshotProviderInputs, captureContinuity);

    internal static Task<ReadinessMetadata?> InspectPublicationAsync(ManifestCatalogDbContext db, PendingResult pending,
        IEnumerable<IExternalOperationOutputContract> registrations, IEnumerable<IProviderConfigurationCodec> codecs,
        CancellationToken token) => InspectMetadataCoreAsync(db, Guid.Parse(pending.Key.DeploymentId.ToString()),
            pending.Key.Generation.Value, registrations, codecs, token, null, pending, EvidencePurpose.Publication);

    private static async Task<ReadinessMetadata?> InspectMetadataCoreAsync(ManifestCatalogDbContext db, Guid deployment,
        long generation, IEnumerable<IExternalOperationOutputContract> registrations,
        IEnumerable<IProviderConfigurationCodec> codecs, CancellationToken token,
        DurableActionAdmission? admission, PendingResult? pending, EvidencePurpose purpose, bool completedRead = false, bool referenceHistory = false, bool joinFrozen = false, bool snapshotProviderInputs = false, bool captureContinuity = false)
    {
        try
        {
            var root = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == generation, token);
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == deployment, token);
            if (root is null || owner is null || root.InternalEffects != (purpose == EvidencePurpose.InternalResourceStage) &&
                !(root.InternalEffects && purpose == EvidencePurpose.Publication && InternalResourceStage.HasResourceOperations(root.Inputs(), DurableOperationGraphCodec.Decode(root.GraphJson)))) return null;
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
            var currentManagement = await db.CurrentResourceManagement.AsNoTracking().Where(x => x.Deployment == deployment && resourceIds.Contains(x.Resource)).ToArrayAsync(token);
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
            if (closure is null && target.Baseline is not null && !InternalResourceStage.IsEmpty(root.Inputs(), target) &&
                (root.InternalEffects || !DurableActionAdmission.IsExportConfigurationOnly(root.Inputs(), target)))
            {
                if (!await ResourceContinuity.ValidateAsync(db, deployment, target, token, referenceHistory)) return null;
                if (captureContinuity && purpose == EvidencePurpose.InternalResourceStage && completedRead && !referenceHistory &&
                    target.WorkloadUpdate is not null && target.Correction is null &&
                    db.Database.CurrentTransaction is { } snapshot && snapshot.GetDbTransaction().IsolationLevel == IsolationLevel.RepeatableRead)
                    continuity = new(db, snapshot.TransactionId, deployment, generation, root.Fingerprint, root.GraphJson);
            }
            var generations = closure is null ? target.ReusedResources.Concat(target.RetainedResources).Select(x => x.SourceGeneration).Append(generation).Distinct().ToArray() : [generation];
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
                        !(row.InternalEffects ? InternalResourceStage.IsEmpty(inputs, graph) : DurableActionAdmission.IsResourceFreeStage(inputs, graph)))
                    return null;
                var sourceRead = completedRead || number != generation && (target.Correction is not null || target.WorkloadUpdate is not null);
                if (row.InternalEffects) _ = referenceHistory ? await InternalGenerationAuthority.RequireAuthenticationStageAsync(db, row, token) : sourceRead ? await InternalGenerationAuthority.RequireStageReadAsync(db, row, token) : await InternalGenerationAuthority.RequireStageAsync(db, row, token, joinFrozen);
                if (DurableOperationGraphCodec.Fingerprint(inputs, graph) != row.Fingerprint || admission is not null && !admission.Supports(graph)) return null;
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
                if (confirmedImportSource)
                {
                    // Current continuity has already proved these members and their original receipt.
                    var resources = sourceReuses.Select(x => x.Resource).ToHashSet();
                    selected = graph.Nodes.Where(x => resources.Contains(x.ResourceId)).ToArray();
                    var ids = selected.Select(x => x.Id).ToHashSet();
                    var groups = graph.ObservationGroups.Where(x => x.Operations.Any(ids.Contains)).ToArray();
                    if (ids.Count == 0 || !groups.SelectMany(x => x.Operations).ToHashSet().SetEquals(ids) ||
                        groups.Any(x => x.Mode != ResourceAcquisitionMode.Reference)) return null;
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
                if (admission is not null && !await ValidateSourceGraphAsync(db, row, inputs, graph, typedCodecs, admission, token, completedRead, referenceHistory, joinFrozen)) return null;
                sources.Add(new(row, inputs, graph, selected));
            }
            var evidence = await ReadCurrentEvidenceAsync(db, deployment, generation, sources, contracts, typedCodecs, token,
                pending, purpose, closure is not null, referenceHistory, snapshotProviderInputs);
            if (evidence is null) return null;
            return new(deployment, generation, root.Fingerprint, sources.AsReadOnly(),
                new System.Collections.ObjectModel.ReadOnlyDictionary<string, Guid>(identities), evidence.Credentials,
                purpose, evidence.Complete, evidence.Candidate, continuity);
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
            var operationsQuery = db.DurableOperations.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == source.Row.Generation);
            if (boundedOperationSelection || source.Row.InternalEffects || source.Nodes.Count != source.Graph.Nodes.Count) operationsQuery = operationsQuery.Where(x => ids.Contains(x.OperationId));
            var operations = await operationsQuery.OrderBy(x => x.OperationId).Take(source.Nodes.Count + 1).ToArrayAsync(token);
            var attemptIds = operations.Where(x => x.CurrentAttemptId is not null).Select(x => x.CurrentAttemptId!.Value).ToArray();
            var attempts = await db.DurableOperationAttempts.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == source.Row.Generation && attemptIds.Contains(x.AttemptId)).ToArrayAsync(token);
            var outputsQuery = db.OperationOutputs.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == source.Row.Generation);
            if (boundedOperationSelection || source.Row.InternalEffects || source.Nodes.Count != source.Graph.Nodes.Count) outputsQuery = outputsQuery.Where(x => ids.Contains(x.OperationId));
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

    internal static async Task<bool> RecheckSubmitResourcesAsync(ManifestCatalogDbContext db, ReadinessMetadata frozen,
        ResourcesReadyCheckpoint proof, IExternalOperationOutputContract[] contracts, IProviderConfigurationCodec[] codecs, CancellationToken token)
    {
        var names = frozen.Management.Keys.ToArray();
        var managed = await db.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == frozen.Deployment && names.Contains(row.Resource)).ToArrayAsync(token);
        if (managed.Length != names.Length || managed.Any(row => frozen.Management.GetValueOrDefault(row.Resource) != row.Id ||
            !frozen.Sources.Any(source => source.Row.Generation == row.SourceGeneration && ResourceContinuity.HasAcquisitionAuthority(row, source.Inputs)))) return false;
        var numbers = frozen.Sources.Select(item => item.Row.Generation).ToArray();
        var sources = await db.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == frozen.Deployment && numbers.Contains(row.Generation)).ToArrayAsync(token);
        if (sources.Length != numbers.Length || frozen.Sources.Any(item => sources.SingleOrDefault(row => row.Generation == item.Row.Generation) is not { } current ||
            current.PlanId != item.Row.PlanId || current.Fingerprint != item.Row.Fingerprint || current.GraphJson != item.Row.GraphJson ||
            current.ConfigurationJson != item.Row.ConfigurationJson || current.ProviderInputsJson != item.Row.ProviderInputsJson ||
            current.EnvironmentRecordId != item.Row.EnvironmentRecordId || current.ApplicationRecordId != item.Row.ApplicationRecordId)) return false;
        var evidence = await ReadCurrentEvidenceAsync(db, frozen.Deployment, frozen.Generation, frozen.Sources, contracts, codecs, token,
            null, EvidencePurpose.InternalResourceStage, boundedOperationSelection: true, referenceHistory: false,
            snapshotProviderInputs: true, boundProof: proof);
        return evidence is { Complete: true } && evidence.Credentials.SequenceEqual(frozen.Credentials) &&
            await CheckCredentialMetadataAsync(db, frozen, token);
    }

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
        if (source.InternalEffects && InternalResourceStage.IsEmpty(inputs, graph))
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
    internal static Task<bool> CheckCredentialMetadataAsync(ManifestCatalogDbContext db, ReadinessMetadata metadata, CancellationToken token) =>
        CheckCredentialMetadataAsync(db, metadata, null, token);

    // Only the reuse dispatch scope can supply exact pending current-stage proof.
    internal static async Task<bool> CheckCredentialMetadataAsync(ManifestCatalogDbContext db, ReadinessMetadata metadata,
        IReadOnlySet<Guid>? pendingCurrentStages, CancellationToken token)
    {
        foreach (var credential in metadata.Credentials)
        {
            var slot = await PostgreSqlGeneratedCredentialSlots.ReadAsync(db, new(credential.Input.Owner, credential.Input.SlotId), credential.Input.GenerationProfile, token, validateMaterial: false);
            if (slot?.Outcome != GeneratedCredentialOutcome.Existing || slot.Reference != credential.Output.Reference) return false;
        }
        if (metadata.Purpose != EvidencePurpose.Publication)
            foreach (var source in metadata.Sources)
                foreach (var request in source.Inputs.Acquisitions.Resources.Where(x => x.Credential is not null))
                    if (!(source.Row.Generation == metadata.Generation && pendingCurrentStages?.Contains(request.Credential!.Id) == true) &&
                        !await PostgreSqlApplicationCredentialReader.ConfirmImportedAsync(db, new(source.Inputs.Environment,
                        source.Inputs.Revision.ApplicationRecordId, request.Resource), request.Credential!.Reference, token)) return false;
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
            new System.Collections.ObjectModel.ReadOnlyDictionary<long, string>(metadata.Sources.ToDictionary(x => x.Row.Generation, x => x.Row.Fingerprint)), metadata.Management, metadata.Credentials,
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
