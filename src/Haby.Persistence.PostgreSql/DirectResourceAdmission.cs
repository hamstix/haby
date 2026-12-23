using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Haby.Persistence.PostgreSql;

// The original bounded admission and current direct terminal facts are distinct.
// Neither alone is authority to reuse a Resource.
internal sealed record DirectResourceAdmission(ResourceManagementRow Management, ResourceAdmissionFact Fact,
    ResourceOperationInputs Inputs, DurableOperationNode[] OwnNodes, DurableOperationNode[] ScopedNodes)
{
    internal AcceptedOperation Operation(DurableOperationNode node)
    {
        if (!OwnNodes.Contains(node)) throw new InvalidDataException("Operation does not belong to this Resource admission.");
        var group = Fact.ObservationGroup is { } saved
            ? new ResourceObservationGroup(saved.Id, (ResourceAcquisitionMode)saved.Mode, saved.Operations.Select(OperationId.Create).ToArray())
            : null;
        return new(Inputs, node, ScopedNodes, group)
        {
            IsInitial = Fact.IsInitial,
            IsStandalone = Fact.StandaloneOperations.Contains(node.Id.Value, StringComparer.Ordinal)
        };
    }

    internal async Task<AcceptedOperation[]> ReadGroupAsync(ManifestCatalogDbContext db, CancellationToken token)
    {
        var group = Fact.ObservationGroup ?? throw new InvalidDataException("Resource observation group unavailable.");
        var members = new List<AcceptedOperation>();
        foreach (var node in ScopedNodes.Where(node => group.Operations.Contains(node.Id.Value, StringComparer.Ordinal)))
        {
            var admitted = this;
            if (node.ResourceId != Inputs.Resource)
            {
                var edge = Fact.Scope.Single(item => item.Resource == node.ResourceId.Value && item.Nodes.Contains(node.Id.Value, StringComparer.Ordinal));
                var peer = await db.ResourceManagement.AsNoTracking().SingleAsync(row => row.Id == edge.Management, token);
                admitted = await ReadAsync(db, peer, token);
            }
            var accepted = admitted.Operation(admitted.OwnNodes.Single(item => item.Id == node.Id));
            if (accepted.ObservationGroup is not { } exact || exact.Id != group.Id || (int)exact.Mode != group.Mode ||
                !exact.Operations.Select(operation => operation.Value).ToHashSet(StringComparer.Ordinal).SetEquals(group.Operations))
                throw new InvalidDataException("Resource observation member differs.");
            members.Add(accepted);
        }
        if (members.Count != group.Operations.Length || !members.Select(member => member.Node.Id.Value).ToHashSet(StringComparer.Ordinal).SetEquals(group.Operations))
            throw new InvalidDataException("Resource observation group is incomplete.");
        return members.ToArray();
    }

    private static DecodedResourceAdmissionFact RequireFact(ResourceManagementRow management)
    {
        var decoded = ResourceAdmissionFactCodec.Decode(management.AdmissionJson);
        RequireAssociation(management, decoded);
        return decoded;
    }

    private static void RequireAssociation(ResourceManagementRow management, DecodedResourceAdmissionFact decoded)
    {
        var (fact, member, _, _) = decoded;
        if (fact.Management != management.Id || fact.Deployment != management.Deployment || fact.Generation != management.SourceGeneration ||
            fact.Environment != management.Environment || fact.Application != management.Application ||
            member.Acquisition.Resource.Value != management.Resource ||
            ResourceAcquisitionIntent.Origin(member.Acquisition.Mode) != management.Origin ||
            ResourceAcquisitionIntent.Authority(member.Acquisition.Mode) != management.Authority)
            throw new InvalidDataException("Resource admission association differs.");
    }

    internal static async Task<DirectResourceAdmission> ReadAsync(ManifestCatalogDbContext db, ResourceManagementRow management, CancellationToken token,
        bool asynchronous = true)
    {
        var fact = RequireFact(management);
        var ids = fact.Fact.Scope.Select(edge => edge.Management).ToArray();
        var related = ids.Length == 0 ? [] : await db.ResourceManagement.AsNoTracking().Where(row => ids.Contains(row.Id))
            .Take(ids.Length + 1).ReceiptArrayAsync(asynchronous, token);
        return ReadScoped(management, fact, related.Select(row => (Row: row, Fact: RequireFact(row))).ToArray());
    }

    internal static async Task<IReadOnlyDictionary<Guid, DirectResourceAdmission>> ReadBatchAsync(ManifestCatalogDbContext db,
        ResourceManagementRow[] management, CancellationToken token)
    {
        var facts = management.ToDictionary(row => row.Id, row => (Row: row, Fact: RequireFact(row)));
        var ids = facts.Values.SelectMany(item => item.Fact.Fact.Scope.Select(edge => edge.Management)).Distinct().ToArray();
        var related = ids.Length == 0 ? [] : await db.ResourceManagement.AsNoTracking().Where(row => ids.Contains(row.Id))
            .Take(ids.Length + 1).ToArrayAsync(token);
        if (related.Length != ids.Length) throw new InvalidDataException("Resource admission scope is unavailable.");
        var index = related.ToDictionary(row => row.Id, row =>
        {
            if (!facts.TryGetValue(row.Id, out var selected)) return (Row: row, Fact: RequireFact(row));
            if (row.AdmissionJson != selected.Row.AdmissionJson)
                throw new InvalidDataException("Resource admission association differs.");
            RequireAssociation(row, selected.Fact);
            return (Row: row, Fact: selected.Fact);
        });
        return facts.ToDictionary(item => item.Key, item => ReadScoped(item.Value.Row, item.Value.Fact,
            item.Value.Fact.Fact.Scope.Select(edge => index[edge.Management]).ToArray()));
    }

    private static DirectResourceAdmission ReadScoped(ResourceManagementRow management, DecodedResourceAdmissionFact decoded,
        (ResourceManagementRow Row, DecodedResourceAdmissionFact Fact)[] related)
    {
        var (fact, owner, ownNodes, reusedMembers) = decoded;
        if (related.Length != fact.Scope.Length) throw new InvalidDataException("Resource admission scope is unavailable.");
        var members = new Dictionary<ManifestLocalId, ResourceOperationMember> { [owner.Acquisition.Resource] = owner };
        var nodes = ownNodes.ToList();
        foreach (var edge in fact.Scope)
        {
            var (row, peerDecoded) = related.Single(item => item.Row.Id == edge.Management);
            if (row.Environment != management.Environment || row.Application != management.Application ||
                row.Deployment != management.Deployment || row.Resource != edge.Resource || row.SourceGeneration != edge.SourceGeneration)
                throw new InvalidDataException("Resource admission scope ownership differs.");
            var peer = peerDecoded.Fact;
            ResourceOperationMember member;
            if (edge.ReusedMember is not null)
            {
                member = reusedMembers[edge.Management];
                var original = peerDecoded.Owner;
                if (member.Provider.Environment != owner.Provider.Environment || member.Declaration.Type != original.Declaration.Type ||
                    !ResourceContinuity.SameProviderScope(original.Provider, member.Provider) ||
                    ResourceAcquisitionIntent.Origin(member.Acquisition.Mode) != row.Origin ||
                    ResourceAcquisitionIntent.Authority(member.Acquisition.Mode) != row.Authority)
                    throw new InvalidDataException("Reused admission dependency differs.");
            }
            else
            {
                if (peer.Plan != fact.Plan || peer.Fingerprint != fact.Fingerprint || peer.Revision != fact.Revision ||
                    peer.LogicalApplication != fact.LogicalApplication || !peer.Nodes.Select(item => item.Id).SequenceEqual(edge.Nodes))
                    throw new InvalidDataException("Direct admission dependency differs.");
                if (fact.ObservationGroup is { } ownGroup && peer.Nodes.Any(node => ownGroup.Operations.Contains(node.Id, StringComparer.Ordinal)) &&
                    (peer.ObservationGroup is not { } peerGroup || peerGroup.Id != ownGroup.Id || peerGroup.Mode != ownGroup.Mode ||
                        !peerGroup.Operations.SequenceEqual(ownGroup.Operations)))
                    throw new InvalidDataException("Direct observation group differs between admitted members.");
                member = peerDecoded.Owner;
                nodes.AddRange(peerDecoded.OwnNodes);
            }
            members.Add(member.Acquisition.Resource, ResourceOperationProjection.ScopeMember(owner.Provider, member));
        }
        var inputs = new ResourceOperationInputs(Haby.Domain.ApplicationId.Create(fact.LogicalApplication),
            ManifestRevisionRef.Create(ApplicationRecordId.Parse(fact.Application.ToString()), ManifestRevisionNumber.Create(fact.Revision)),
            owner.Acquisition.Resource, members.ToImmutableDictionary());
        return new(management, fact, inputs, ownNodes, nodes.OrderBy(node => node.Id.Value, StringComparer.Ordinal).ToArray());
    }

    internal async Task<DurableResourceProviderContext?> ReadProviderAsync(ManifestCatalogDbContext db,
        IEnumerable<IProviderConfigurationCodec> codecs, CancellationToken token)
    {
        var pin = Inputs.Owned.Provider;
        var key = (Guid.Parse(pin.Instance.ToString()), pin.Configuration.Value);
        var configurations = await ResourceProviderDispatch.CaptureSelectionAsync(db, pin.Environment, [key], codecs, token);
        if (!configurations.TryGetValue(key, out var configuration) || configuration.ImplementationId != pin.Implementation.Value)
            return null;
        return new(new(configuration.ProviderKindId, configuration.ShapeId, configuration.ImplementationId), configuration);
    }

    private static IQueryable<DeploymentGenerationRow> AppliedSource(ManifestCatalogDbContext db, ApplicationDeploymentRow owner) =>
        db.DeploymentGenerations.AsNoTracking().Where(row => row.DeploymentId == owner.Id && row.Generation == owner.AppliedGeneration &&
            row.EnvironmentRecordId == owner.EnvironmentRecordId && row.ApplicationRecordId == owner.ApplicationRecordId &&
            row.Presence == nameof(DesiredPresence.Present));

    private static async Task<bool> IsAcceptedAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurablePlanningInputs inputs, DurableOperationGraph graph, CancellationToken token)
    {
        var accepted = await (from plan in db.DurablePlans.AsNoTracking()
                              join commit in db.DeploymentPlanCommits.AsNoTracking() on plan.Id equals commit.PlanId
                              where plan.Id == source.PlanId && commit.DeploymentId == source.DeploymentId && commit.Generation == source.Generation
                              select new { Plan = plan, Commit = commit }).SingleOrDefaultAsync(token);
        return accepted is not null && PostgreSqlDurableDesiredStateCommitter.MatchesDirectReceipt(accepted.Plan, accepted.Commit, source) &&
            DurableOperationGraphCodec.Fingerprint(inputs, graph) == source.Fingerprint;
    }

    // The exact current owner pointer and current ResourcesReady stage supply
    // membership. Callers must still prove each directly referenced result.
    internal static async Task<AppliedResourceState?> ReadAppliedStateAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, CancellationToken token)
    {
        if (owner.AppliedGeneration is null) return null;
        var source = await AppliedSource(db, owner).SingleOrDefaultAsync(token);
        if (source is null) return null;
        var inputs = source.Inputs();
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        if (!await IsAcceptedAsync(db, source, inputs, graph, token)) return null;
        (GenerationStageCheckpointRow Row, ResourcesReadyCheckpoint Proof)? stored;
        if (graph.IncompleteSupersession is { } pending)
            stored = await ReadIncompleteCheckpointAsync(db, source.DeploymentId, graph.WorkloadUpdate!.Document.ReplacedDesiredGeneration!.Value, pending, token);
        else stored = await DurableAggregateCompletion.ReadStoredCheckpointAsync(db, source, token);
        if (stored is not { } ready) return null;
        AppliedMemberFacts.AppliedRoster? roster = null;
        if (source.InternalEffects && inputs.Providers.Entries.Keys.Any(input => input is ProviderInput.Workload))
        {
            try { roster = await AppliedMemberFacts.ReadRosterAsync(db, source, token); }
            catch (InvalidDataException) { return null; }
        }
        return ReadCompletedState(source, inputs, graph, ready, roster);
    }

    internal static async Task<WorkloadAppliedBaseline?> ReadResourceOnlyBaselineAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, CancellationToken token)
    {
        if (owner.AppliedGeneration is not > 0) return null;
        var source = await AppliedSource(db, owner).SingleOrDefaultAsync(row => !row.InternalEffects &&
            row.GraphJson.Length <= 2097152 && row.ConfigurationJson.Length <= 2097152 && row.ProviderInputsJson.Length <= 2097152, token);
        if (source is null) return null;
        var inputs = source.Inputs();
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        if (graph.Retirement is not null || graph.WorkloadUpdate is not null ||
            inputs.Providers.Entries.Keys.Any(input => input is ProviderInput.Workload) ||
            !await IsAcceptedAsync(db, source, inputs, graph, token) ||
            await db.AppliedMemberFacts.AsNoTracking().AnyAsync(row => row.DeploymentId == owner.Id && row.Generation == source.Generation, token)) return null;
        // Reconstruct every result against its direct dependencies. A stored Ready header alone is insufficient.
        var proof = await DurableAggregateCompletion.ReadAsync(db, source, token, decodedSource: (inputs, graph));
        return proof is null ? null : new(source.Generation, source.PlanId, source.Fingerprint, proof.Id,
            ResourcesReadyCheckpointCodec.Hash(ResourcesReadyCheckpointCodec.Encode(proof)), WorkloadAppliedBaselineKind.ResourceOnly, source.RevisionNumber);
    }

    // Current accepted corrective work is transition evidence, not an Applied
    // completion. The original checkpoint is directly bound by the accepted plan.
    internal static async Task<PendingCorrectionResourceState?> ReadPendingCorrectionAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, DurableOperationGraph graph, CancellationToken token)
    {
        if (graph.WorkloadUpdate?.Document is not { SupersededIncomplete: { } pending } transition) return null;
        var expectedDesired = transition.ReplacedDesiredGeneration!.Value;
        var lastApplied = transition.Applied?.Generation;
        var deployment = transition.Deployment;
        if (owner.DesiredGeneration != expectedDesired + 1 || owner.AppliedGeneration != lastApplied || owner.AppliedGeneration >= owner.DesiredGeneration ||
            deployment != owner.Id || graph.Baseline?.Generation != expectedDesired ||
            graph.Baseline.Deployment.ToString() != owner.Id.ToString() ||
            graph.Baseline.Fingerprint != pending.Fingerprint || graph.Nodes.Count != 0 ||
            graph.RetainedResources.Count != 0 || graph.ReusedResources.Any(item => item.Reintroduced)) return null;
        var source = await (from current in db.ApplicationDeployments.AsNoTracking()
                            join generation in db.DeploymentGenerations.AsNoTracking() on current.Id equals generation.DeploymentId
                            where current.Id == owner.Id && current.DesiredGeneration == owner.DesiredGeneration &&
                                current.AppliedGeneration == owner.AppliedGeneration && current.EnvironmentRecordId == owner.EnvironmentRecordId &&
                                current.ApplicationRecordId == owner.ApplicationRecordId && generation.Generation == current.DesiredGeneration &&
                                generation.EnvironmentRecordId == current.EnvironmentRecordId && generation.ApplicationRecordId == current.ApplicationRecordId &&
                                generation.Presence == nameof(DesiredPresence.Present)
                            select generation).SingleOrDefaultAsync(token);
        if (source is null || !source.InternalEffects || source.GraphJson != DurableOperationGraphCodec.Encode(graph)) return null;
        var accepted = await (from plan in db.DurablePlans.AsNoTracking()
                              join commit in db.DeploymentPlanCommits.AsNoTracking() on plan.Id equals commit.PlanId
                              where plan.Id == source.PlanId && commit.DeploymentId == source.DeploymentId && commit.Generation == source.Generation
                              select new { Plan = plan, Commit = commit }).SingleOrDefaultAsync(token);
        var inputs = source.Inputs();
        if (accepted is null || !PostgreSqlDurableDesiredStateCommitter.MatchesDirectReceipt(accepted.Plan, accepted.Commit, source) ||
            DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint ||
            !inputs.Providers.Declaration.Spec.Resources.Keys.ToHashSet().SetEquals(graph.ReusedResources.Select(item => item.Resource))) return null;
        var ready = await ReadIncompleteCheckpointAsync(db, owner.Id, expectedDesired, pending, token);
        if (ready is not { } exact || exact.Proof.Resources.Count != graph.ReusedResources.Count ||
            graph.ReusedResources.Any(reuse => !exact.Proof.Resources.Any(resource => resource.ManagementId == reuse.ManagementId &&
                resource.Resource == reuse.Resource.Value && resource.SourceGeneration == reuse.SourceGeneration &&
                !resource.Retained && !resource.Reintroduced))) return null;
        return new(source, exact.Proof);
    }
    private static AppliedResourceState? ReadCompletedState(DeploymentGenerationRow source, DurablePlanningInputs inputs, DurableOperationGraph graph,
        (GenerationStageCheckpointRow Row, ResourcesReadyCheckpoint Proof) ready, AppliedMemberFacts.AppliedRoster? roster)
    {
        InitialCompletionProof? completion = null;
        if (source.InternalEffects && inputs.Providers.Entries.Keys.Any(input => input is ProviderInput.Workload))
        {
            if (roster is null) return null;
            var anchor = roster.Anchor;
            if (Encoding.UTF8.GetByteCount(anchor.EvidenceJson) > 2_097_152) return null;
            completion = JsonSerializer.Deserialize(anchor.EvidenceJson, InitialCompletionMetadata.Default.InitialCompletionProof);
            var (inventory, priorApplied) = graph.Retirement is { } initial
                ? (initial.Fingerprint, initial.Document.ResourceOnly?.Generation)
                : graph.WorkloadUpdate is { } update ? (update.Fingerprint, update.Document.Applied?.Generation)
                : (null, null);
            if (inventory is null || completion is not { Version: 1 } || completion.Id != anchor.Id ||
                completion.Deployment != source.DeploymentId || completion.Generation != source.Generation ||
                completion.Plan != source.PlanId || completion.InputFingerprint != source.Fingerprint ||
                completion.InventoryHash != inventory || completion.PriorApplied != priorApplied || completion.At != anchor.ConfirmedAt ||
                completion.ResourcesReady != ready.Proof.Id || completion.ResourcesHash != ready.Row.EvidenceFingerprint) return null;
        }
        if (graph.HasIncompleteSupersession && (completion is null || roster is null ||
            !inputs.Providers.Declaration.Spec.Resources.Keys.ToHashSet().SetEquals(graph.ReusedResources.Select(item => item.Resource)) ||
            ready.Proof.Resources.Count != graph.ReusedResources.Count || graph.ReusedResources.Any(reuse =>
                !ready.Proof.Resources.Any(resource => resource.ManagementId == reuse.ManagementId && resource.Resource == reuse.Resource.Value &&
                    resource.SourceGeneration == reuse.SourceGeneration && !resource.Retained)))) return null;
        return new(source, ready.Proof, inputs, graph) { Completion = completion, Roster = roster };
    }

    // Preview already resolved the exact current heads in its single read snapshot.
    // Read their protected completion and selected facts in bounded sets, never old sources.
    internal static async Task<IReadOnlyDictionary<Guid, AppliedResourceState>> ReadAppliedStatesAsync(ManifestCatalogDbContext db,
        (DeploymentGenerationRow Source, DurablePlanningInputs Inputs, DurableOperationGraph Graph)[] sources, CancellationToken token)
    {
        var ids = sources.Select(item => item.Source.DeploymentId).ToArray();
        if (ids.Distinct().Count() != ids.Length) throw new InvalidDataException("Ambiguous selected Applied source.");
        if (ids.Length == 0) return new Dictionary<Guid, AppliedResourceState>();
        var current = from owner in db.ApplicationDeployments.AsNoTracking()
                      join source in db.DeploymentGenerations.AsNoTracking() on owner.Id equals source.DeploymentId
                      where ids.Contains(owner.Id) && source.Generation == owner.AppliedGeneration &&
                          source.ApplicationRecordId == owner.ApplicationRecordId && source.EnvironmentRecordId == owner.EnvironmentRecordId &&
                          source.Presence == nameof(DesiredPresence.Present)
                      select source;
        var accepted = await (from source in current
                              join plan in db.DurablePlans.AsNoTracking() on source.PlanId equals plan.Id
                              join commit in db.DeploymentPlanCommits.AsNoTracking() on plan.Id equals commit.PlanId
                              select new { source.DeploymentId, source.Generation, Plan = plan, Commit = commit }).ToArrayAsync(token);
        var checkpoints = await (from source in current
                                 join row in db.GenerationStageCheckpoints.AsNoTracking() on
                                     new { source.DeploymentId, source.Generation } equals new { row.DeploymentId, row.Generation }
                                 where row.Stage == ResourcesReadyCheckpoint.Stage || row.Stage == InitialRetirementCompletion.Stage
                                 select row).ToArrayAsync(token);
        var members = await (from source in current
                             join row in db.AppliedMemberFacts.AsNoTracking() on
                                 new { source.DeploymentId, source.Generation } equals new { row.DeploymentId, row.Generation }
                             select row).ToArrayAsync(token);
        var managed = await db.ManagedWorkloads.AsNoTracking().Where(row => ids.Contains(row.DeploymentId)).ToArrayAsync(token);
        var correctiveIds = sources.Select(item => item.Graph.IncompleteSupersession?.Checkpoint)
            .OfType<Guid>().Distinct().ToArray();
        var correctiveCheckpoints = correctiveIds.Length == 0 ? [] : await db.GenerationStageCheckpoints.AsNoTracking()
            .Where(row => correctiveIds.Contains(row.Id)).ToArrayAsync(token);
        var result = new Dictionary<Guid, AppliedResourceState>();
        foreach (var (source, inputs, graph) in sources)
        {
            var linked = accepted.SingleOrDefault(item => item.DeploymentId == source.DeploymentId && item.Generation == source.Generation);
            if (linked is null || !PostgreSqlDurableDesiredStateCommitter.MatchesDirectReceipt(linked.Plan, linked.Commit, source) ||
                DurableOperationGraphCodec.Encode(graph) != source.GraphJson || DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint)
                throw new InvalidDataException("Selected Applied source differs.");
            var rows = checkpoints.Where(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation).ToArray();
            try
            {
                var ready = graph.IncompleteSupersession is { } pending
                        ? ReadIncompleteCheckpoint(correctiveCheckpoints.SingleOrDefault(row => row.Id == pending.Checkpoint), source.DeploymentId,
                            graph.WorkloadUpdate!.Document.ReplacedDesiredGeneration!.Value, pending)
                        : DurableAggregateCompletion.ReadStoredCheckpoint(source, rows.Where(row => row.Stage == ResourcesReadyCheckpoint.Stage).ToArray());
                if (ready is null) throw new InvalidDataException("Selected Applied Resource completion unavailable.");
                AppliedMemberFacts.AppliedRoster? roster = null;
                if (source.InternalEffects && inputs.Providers.Entries.Keys.Any(input => input is ProviderInput.Workload))
                {
                    var anchor = rows.SingleOrDefault(row => row.Stage == InitialRetirementCompletion.Stage)
                        ?? throw new InvalidDataException("Selected Applied completion unavailable.");
                    roster = AppliedMemberFacts.ReadRoster(source, inputs, anchor, members.Where(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation).ToArray(),
                        managed.Where(row => row.DeploymentId == source.DeploymentId).ToArray());
                }
                var state = ReadCompletedState(source, inputs, graph, ready.Value, roster)
                    ?? throw new InvalidDataException("Selected Applied completion differs.");
                result.Add(source.DeploymentId, state);
            }
            catch (InvalidDataException) when (graph.HasIncompleteSupersession)
            {
                // Advisory preview has no affirmative completion proof for this correction.
            }
        }
        return result;
    }

    internal static async Task<(GenerationStageCheckpointRow Row, ResourcesReadyCheckpoint Proof)?> ReadIncompleteCheckpointAsync(ManifestCatalogDbContext db,
        Guid deployment, long expectedDesired, WorkloadIncompleteSupersession pending, CancellationToken token)
    {
        var row = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(item => item.Id == pending.Checkpoint, token);
        return ReadIncompleteCheckpoint(row, deployment, expectedDesired, pending);
    }

    private static (GenerationStageCheckpointRow Row, ResourcesReadyCheckpoint Proof)? ReadIncompleteCheckpoint(
        GenerationStageCheckpointRow? row, Guid deployment, long expectedDesired, WorkloadIncompleteSupersession pending)
    {
        if (row is null || row.DeploymentId != deployment || row.Generation != pending.CheckpointGeneration || row.Generation > expectedDesired ||
            row.Stage != ResourcesReadyCheckpoint.Stage || row.FormatVersion != ResourcesReadyCheckpoint.FormatVersion ||
            row.InputFingerprint != pending.CheckpointFingerprint || row.EvidenceFingerprint != pending.CheckpointHash ||
            System.Text.Encoding.UTF8.GetByteCount(row.EvidenceJson) > 2097152 || ResourcesReadyCheckpointCodec.Hash(row.EvidenceJson) != pending.CheckpointHash) return null;
        var proof = ResourcesReadyCheckpointCodec.Decode(row.EvidenceJson);
        return proof.Id == pending.Checkpoint && proof.DeploymentId == deployment && proof.Generation == row.Generation &&
            proof.InputFingerprint == pending.CheckpointFingerprint && proof.ConfirmedAt == row.ConfirmedAt && ResourcesReadyCheckpointCodec.Encode(proof) == row.EvidenceJson
            ? (row, proof) : null;
    }

    internal sealed record TerminalRows(DurableOperationRow[] Operations, DurableOperationAttemptRow[] Attempts, OperationOutputRow[] Outputs);

    // Exact composite selections, owned by the caller's single consistent decision.
    // The optional bound preserves the runtime over-cardinality refusal; Preview
    // keeps all selected rows to distinguish individual unavailable members.
    internal static async Task<IReadOnlyDictionary<Guid, TerminalRows>> ReadTerminalRowsAsync(ManifestCatalogDbContext db,
        IReadOnlyDictionary<Guid, DirectResourceAdmission> admissions, IReadOnlyDictionary<Guid, ResourceReadyResult> expected,
        CancellationToken token, int? maximumOutputs = null)
    {
        if (admissions.Count != expected.Count || admissions.Any(pair => !expected.TryGetValue(pair.Key, out var result) ||
            !pair.Value.MatchesExpected(result))) throw new InvalidDataException("Resource terminal selection differs.");
        if (admissions.Count == 0) return new Dictionary<Guid, TerminalRows>();
        var keys = admissions.Values.SelectMany(admitted => admitted.OwnNodes.Select(node =>
            (admitted.Fact.Deployment, admitted.Fact.Generation, Operation: node.Id.Value))).ToArray();
        if (keys.Distinct().Count() != keys.Length) throw new InvalidDataException("Resource terminal selection is duplicated.");
        var deployments = keys.Select(key => key.Deployment).ToArray();
        var generations = keys.Select(key => key.Generation).ToArray();
        var operations = keys.Select(key => key.Operation).ToArray();
        var attempts = expected.Values.SelectMany(item => item.Operations.Select(operation => operation.AttemptId)).ToArray();
        if (attempts.Distinct().Count() != attempts.Length) throw new InvalidDataException("Resource terminal attempts are duplicated.");
        var operationRows = await db.DurableOperations.FromSqlInterpolated($"""
            SELECT operation.* FROM unnest({deployments}, {generations}, {operations}) AS accepted(deployment_id, generation, operation_id)
            JOIN durable_create_operations operation ON operation.deployment_id = accepted.deployment_id AND operation.generation = accepted.generation AND operation.operation_id = accepted.operation_id
            """).AsNoTracking().ToArrayAsync(token);
        var attemptRows = await db.DurableOperationAttempts.AsNoTracking().Where(row => attempts.Contains(row.AttemptId)).ToArrayAsync(token);
        IQueryable<OperationOutputRow> outputQuery = db.OperationOutputs.FromSqlInterpolated($"""
            SELECT output.* FROM unnest({deployments}, {generations}, {operations}) AS accepted(deployment_id, generation, operation_id)
            JOIN operation_outputs output ON output.deployment_id = accepted.deployment_id AND output.generation = accepted.generation AND output.operation_id = accepted.operation_id
            """).AsNoTracking().OrderBy(row => row.OperationId).ThenBy(row => row.Contract).ThenBy(row => row.Key);
        if (maximumOutputs is { } limit) outputQuery = outputQuery.Take(limit + 1);
        var outputRows = await outputQuery.ToArrayAsync(token);
        var operationIndex = operationRows.ToLookup(row => (row.DeploymentId, row.Generation, row.OperationId));
        var attemptIndex = attemptRows.ToLookup(row => (row.DeploymentId, row.Generation, row.OperationId));
        var outputIndex = outputRows.ToLookup(row => (row.DeploymentId, row.Generation, row.OperationId));
        return admissions.ToDictionary(pair => pair.Key, pair =>
        {
            var owned = pair.Value.OwnNodes.Select(node => (pair.Value.Fact.Deployment, pair.Value.Fact.Generation, node.Id.Value)).ToArray();
            return new TerminalRows(owned.SelectMany(key => operationIndex[key]).ToArray(), owned.SelectMany(key => attemptIndex[key]).ToArray(),
                owned.SelectMany(key => outputIndex[key]).ToArray());
        });
    }

    // Minted only from complete actual terminal validation. Receipt verification
    // may consume these members in the same repeatable-read decision.
    internal sealed class VerifiedTerminalSelection
    {
        private sealed record Member(DirectResourceAdmission Admission, ResourceReadyResult Expected, OperationOutputRow[] Outputs, string Fingerprint);
        private readonly ManifestCatalogDbContext catalog;
        private readonly IDbContextTransaction? transaction;
        private readonly IReadOnlyDictionary<Guid, Member> members;

        private VerifiedTerminalSelection(ManifestCatalogDbContext catalog, IReadOnlyDictionary<Guid, Member> members)
        {
            this.catalog = catalog;
            transaction = catalog.Database.CurrentTransaction;
            this.members = members;
        }

        internal static VerifiedTerminalSelection? Verify(ManifestCatalogDbContext db, IReadOnlyDictionary<Guid, DirectResourceAdmission> admissions,
            IReadOnlyDictionary<Guid, ResourceReadyResult> expected, IReadOnlyDictionary<Guid, TerminalRows> rows)
        {
            var members = new Dictionary<Guid, Member>();
            foreach (var pair in admissions)
            {
                var result = expected[pair.Key];
                var terminal = rows[pair.Key];
                var fingerprint = pair.Value.ValidateTerminalFacts(result, terminal.Operations, terminal.Attempts, terminal.Outputs);
                if (fingerprint is null) return null;
                members.Add(pair.Key, new(pair.Value, result, terminal.Outputs, fingerprint));
            }
            return new(db, members);
        }

        internal Task<DirectResourceTerminal?> ReadAsync(ManifestCatalogDbContext db, DirectResourceAdmission admitted,
            ResourceReadyResult expected, CancellationToken token, ResourceObservationReceiptIntegrity.VerifiedDirectGroup? group)
        {
            if (!ReferenceEquals(catalog, db) || !ReferenceEquals(transaction, db.Database.CurrentTransaction) ||
                !members.TryGetValue(admitted.Management.Id, out var member) || !ReferenceEquals(member.Admission, admitted) ||
                !ReferenceEquals(member.Expected, expected)) return Task.FromResult<DirectResourceTerminal?>(null);
            return admitted.CompleteTerminalAsync(db, expected, member.Outputs, member.Fingerprint, token, group);
        }

        internal bool TryGroupMembers(ManifestCatalogDbContext db, DirectResourceAdmission owner, ResourceObservationGroup group,
            IReadOnlyDictionary<string, Guid> associations, out ResourceObservationReceiptIntegrity.ExactMember[]? complete)
        {
            complete = null;
            // Other snapshots and positively partial selections require their own
            // existing complete receipt read, not an inferred missing member.
            if (!ReferenceEquals(catalog, db) || !ReferenceEquals(transaction, db.Database.CurrentTransaction)) return false;
            if (transaction is null || transaction.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.RepeatableRead ||
                associations.Values.Any(id => !members.ContainsKey(id))) return true;
            var source = owner.Fact;
            var selected = new List<ResourceObservationReceiptIntegrity.ExactMember>();
            foreach (var association in associations)
            {
                var member = members[association.Value];
                var fact = member.Admission.Fact;
                if (member.Admission.Management.Resource != association.Key ||
                    !ResourceObservationReceiptIntegrity.MatchesDirectGroup(source, group, associations, member.Admission)) return false;
                foreach (var node in member.Admission.OwnNodes)
                {
                    // ValidateTerminalFacts proved the exact successful attempt and
                    // non-null dispatch for every non-generated producer.
                    if (!group.Operations.Contains(node.Id) || GeneratedCredentialContracts.IsProducer(node) ||
                        member.Outputs.Where(row => row.OperationId == node.Id.Value).ToArray() is not [var output]) return false;
                    var operation = member.Expected.Operations.Single(row => row.OperationId == node.Id.Value);
                    selected.Add(new()
                    {
                        Deployment = fact.Deployment,
                        Generation = fact.Generation,
                        Operation = node.Id.Value,
                        Attempt = operation.AttemptId,
                        Contract = output.Contract,
                        Key = output.Key,
                        Payload = output.Payload
                    });
                }
            }
            if (selected.Count != group.Operations.Count || !selected.Select(item => item.Operation).ToHashSet(StringComparer.Ordinal)
                .SetEquals(group.Operations.Select(operation => operation.Value))) return false;
            complete = selected.ToArray();
            return true;
        }
    }

    internal async Task<DirectResourceTerminal?> ReadTerminalAsync(ManifestCatalogDbContext db,
        ResourceReadyResult expected, CancellationToken token, ResourceObservationReceiptIntegrity.VerifiedDirectGroup? group = null)
    {
        if (!MatchesExpected(expected)) return null;
        var ids = OwnNodes.Select(node => node.Id.Value).ToArray();
        var operations = await db.DurableOperations.AsNoTracking().Where(row => row.DeploymentId == Fact.Deployment &&
            row.Generation == Fact.Generation && ids.Contains(row.OperationId)).ToArrayAsync(token);
        var attempts = expected.Operations.Select(operation => operation.AttemptId).ToArray();
        var attemptRows = await db.DurableOperationAttempts.AsNoTracking().Where(row => row.DeploymentId == Fact.Deployment &&
            row.Generation == Fact.Generation && attempts.Contains(row.AttemptId)).ToArrayAsync(token);
        var outputs = await db.OperationOutputs.AsNoTracking().Where(row => row.DeploymentId == Fact.Deployment &&
            row.Generation == Fact.Generation && ids.Contains(row.OperationId)).OrderBy(row => row.OperationId).ThenBy(row => row.Contract)
            .ThenBy(row => row.Key).Take(expected.Operations.Sum(operation => operation.Outputs.Count) + 1).ToArrayAsync(token);
        return await ValidateTerminalAsync(db, expected, new(operations, attemptRows, outputs), token, group);
    }

    internal async Task<DirectResourceTerminal?> ValidateTerminalAsync(ManifestCatalogDbContext db, ResourceReadyResult expected,
        TerminalRows rows, CancellationToken token, ResourceObservationReceiptIntegrity.VerifiedDirectGroup? group)
    {
        var fingerprint = ValidateTerminalFacts(expected, rows.Operations, rows.Attempts, rows.Outputs);
        return fingerprint is null ? null : await CompleteTerminalAsync(db, expected, rows.Outputs, fingerprint, token, group);
    }

    private async Task<DirectResourceTerminal?> CompleteTerminalAsync(ManifestCatalogDbContext db, ResourceReadyResult expected,
        OperationOutputRow[] outputs, string fingerprint, CancellationToken token, ResourceObservationReceiptIntegrity.VerifiedDirectGroup? group)
    {
        if (Inputs.Owned.Acquisition.Mode != ResourceAcquisitionMode.Provision)
        {
            group ??= await ResourceObservationReceiptIntegrity.ReadDirectGroupAsync(db, this, OwnNodes[0], token);
            if (group is null || !group.Matches(this)) return null;
            foreach (var operation in expected.Operations)
            {
                var member = group.Receipt.Operations.SingleOrDefault(item => item.Key.OperationId.Value == operation.OperationId);
                var own = outputs.Where(row => row.OperationId == operation.OperationId).ToArray();
                if (member is null || member.Key.DeploymentId.ToString() != Fact.Deployment.ToString() || member.Key.Generation.Value != Fact.Generation ||
                    member.AttemptId != operation.AttemptId || own is not [var output] || member.Output.Contract != output.Contract ||
                    member.Output.Key != output.Key || member.Output.Payload != output.Payload) return null;
            }
        }
        else if (group is not null) return null;
        return new(expected, outputs, fingerprint, group);
    }

    // A retired Reference has no active ResourcesReady membership. Its protected
    // original observation receipt still proves the exact terminal producer, not
    // present consumption rights or authority to reuse the retired association.
    internal async Task<string?> ReadRetiredReferenceEvidenceAsync(ManifestCatalogDbContext db, CancellationToken token)
    {
        if (Management.Origin != ResourceOrigin.Referenced || Management.Authority != ResourceLifecycleAuthority.ConsumptionOnly ||
            OwnNodes.Length == 0 || OwnNodes.Any(node => node.Action.Admission.Mode != ResourceAcquisitionMode.Reference ||
                !node.RequiresExternalOutput || GeneratedCredentialContracts.IsProducer(node))) return null;
        var group = await ResourceObservationReceiptIntegrity.ReadDirectGroupAsync(db, this, OwnNodes[0], token);
        if (group is null || !group.Matches(this)) return null;
        var fields = ResourceContinuity.EvidenceIdentity(Fact.Fingerprint, Management);
        foreach (var node in OwnNodes)
        {
            var member = group.Receipt.Operations.SingleOrDefault(item => item.Key.OperationId == node.Id);
            if (member is null || member.Key.DeploymentId.ToString() != Fact.Deployment.ToString() || member.Key.Generation.Value != Fact.Generation ||
                node.RequiredOutput != new ExternalOperationOutputIdentity(member.Output.Contract, member.Output.Key)) return null;
            fields.AddRange([node.Id.Value, member.AttemptId.ToString(), member.Output.Contract, member.Output.Key, member.Output.Payload]);
        }
        return ResourceContinuity.EvidenceFingerprint(fields);
    }

    internal bool MatchesExpected(ResourceReadyResult expected) =>
        expected.ManagementId == Management.Id && expected.Resource == Management.Resource &&
        expected.SourceGeneration == Management.SourceGeneration && expected.SourceFingerprint == Fact.Fingerprint &&
        expected.Operations.Count == OwnNodes.Length && expected.Operations.Select(operation => operation.OperationId)
            .ToHashSet(StringComparer.Ordinal).SetEquals(OwnNodes.Select(node => node.Id.Value));
    internal string? ValidateTerminalFacts(ResourceReadyResult expected, DurableOperationRow[] operations,
        DurableOperationAttemptRow[] attemptRows, OperationOutputRow[] outputs)
    {
        if (!MatchesExpected(expected)) return null;
        if (operations.Length != OwnNodes.Length || attemptRows.Length != OwnNodes.Length ||
            outputs.Length != expected.Operations.Sum(operation => operation.Outputs.Count)) return null;
        if (operations.Any(row => row.DeploymentId != Fact.Deployment || row.Generation != Fact.Generation) ||
            attemptRows.Any(row => row.DeploymentId != Fact.Deployment || row.Generation != Fact.Generation) ||
            outputs.Any(row => row.DeploymentId != Fact.Deployment || row.Generation != Fact.Generation)) return null;
        var evidence = ResourceContinuity.EvidenceIdentity(Fact.Fingerprint, Management);
        foreach (var node in OwnNodes)
        {
            var saved = expected.Operations.Single(item => item.OperationId == node.Id.Value);
            var operation = operations.SingleOrDefault(row => row.OperationId == node.Id.Value);
            var attempt = attemptRows.SingleOrDefault(row => row.AttemptId == saved.AttemptId && row.OperationId == node.Id.Value);
            if (operation?.State != nameof(DurableOperationState.Succeeded) || operation.ReasonCode is not null ||
                operation.CurrentAttemptId != saved.AttemptId || operation.AttemptNumber != saved.AttemptNumber ||
                attempt?.Outcome != nameof(DurableAttemptOutcome.Succeeded) || attempt.AttemptNumber != saved.AttemptNumber ||
                attempt.FinishedAt is null || operation.FinalizedAt != attempt.FinishedAt || operation.DispatchedAt != attempt.DispatchedAt ||
                (GeneratedCredentialContracts.IsProducer(node) ? attempt.DispatchedAt is not null : attempt.DispatchedAt is null) ||
                saved.RecoveryDecisionId is not null) return null;
            var own = outputs.Where(row => row.OperationId == node.Id.Value).ToArray();
            if (own.Length != saved.Outputs.Count || GeneratedCredentialContracts.IsProducer(node) &&
                (own.Length != 1 || own[0].Contract != GeneratedCredentialContracts.OutputContract || own[0].Key != GeneratedCredentialContracts.Password) ||
                node.RequiresExternalOutput && (node.RequiredOutput is null ||
                own.Length != 1 || own[0].Contract != node.RequiredOutput.Contract || own[0].Key != node.RequiredOutput.Key) ||
                Fact.ConsumerOutputs.Where(reference => reference.Producer == node.Id.Value)
                    .Any(reference => !own.Any(row => row.Contract == reference.Contract && row.Key == reference.Key))) return null;
            evidence.Add(node.Id.Value); evidence.Add(saved.AttemptId.ToString());
            foreach (var output in own)
            {
                var reference = saved.Outputs.SingleOrDefault(item => item.Contract == output.Contract && item.Key == output.Key);
                if (reference is null || reference.Fingerprint != ResourcesReadyCheckpointCodec.Hash(output.Payload)) return null;
                if (GeneratedCredentialContracts.IsProducer(node))
                {
                    var credential = GeneratedCredentialOutputCodec.Decode(output.Contract, output.Payload);
                    if (credential is null || output.Key != GeneratedCredentialContracts.Password ||
                        reference.SecretId != Guid.Parse(credential.Reference.SecretId.ToString()) ||
                        reference.SecretVersionId != Guid.Parse(credential.Reference.SecretVersionId.ToString())) return null;
                }
                else if (reference.SecretId is not null || reference.SecretVersionId is not null) return null;
                evidence.Add(output.Contract); evidence.Add(output.Key); evidence.Add(output.Payload);
            }
        }
        return ResourceContinuity.EvidenceFingerprint(evidence);
    }
}

internal sealed record PendingCorrectionResourceState(DeploymentGenerationRow Source, ResourcesReadyCheckpoint Proof);

internal sealed record AppliedResourceState(DeploymentGenerationRow Source, ResourcesReadyCheckpoint Proof, DurablePlanningInputs Inputs, DurableOperationGraph Graph)
{
    internal InitialCompletionProof? Completion { get; init; }
    internal AppliedMemberFacts.AppliedRoster? Roster { get; init; }
}

internal sealed record DirectResourceTerminal(ResourceReadyResult Result, OperationOutputRow[] Outputs, string EvidenceFingerprint,
    ResourceObservationReceiptIntegrity.VerifiedDirectGroup? Group)
{
    internal ResourceObservationReceipt? Observation => Group?.Receipt;
}
