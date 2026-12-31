using Haby.Application;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Haby.Persistence.PostgreSql;

internal static partial class DurableAggregateCompletion
{
    // Caller owns the transaction. All completion writers lock the aggregate BEFORE
    // changing operations. No Provider I/O, SecretStore call or second connection here.
    internal static Task LockAsync(ManifestCatalogDbContext context, Guid deployment, CancellationToken token) =>
        context.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM application_deployments WHERE id = {deployment} FOR UPDATE", token);

    // Confirmed operation/output/attempt writes precede this savepoint. Only the
    // checkpoint and Applied transition may roll back independently of that evidence.
    // The standalone legacy database assignment requires TryAdvanceAsync to commit its Applied proof atomically.
    internal static async Task<bool> TryAdvanceConfirmedAsync(ManifestCatalogDbContext context, Guid deployment,
        long generation, CancellationToken token, IEnumerable<IExternalOperationOutputContract>? contracts = null,
        IEnumerable<IProviderConfigurationCodec>? codecs = null, ReadinessPreparation? prepared = null, ResourceReuseValidationResult? verification = null)
    {
        var transaction = context.Database.CurrentTransaction ?? throw new InvalidOperationException("Completion requires a transaction.");
        const string savepoint = "haby_resources_ready";
        var original = context.ChangeTracker.Entries<GenerationStageCheckpointRow>().Select(x => x.Entity).ToHashSet();
        await transaction.CreateSavepointAsync(savepoint, token);
        bool advanced;
        try
        {
            var internalStage = await context.DeploymentGenerations.AsNoTracking().Where(x => x.DeploymentId == deployment && x.Generation == generation).Select(x => x.InternalEffects).SingleAsync(token);
            advanced = await TryAdvanceAsync(context, deployment, generation, token, contracts, codecs: codecs, prepared: prepared, internalResourceStage: internalStage, verification: verification) is not null;
        }
        catch (Exception error) when (error is PostgresException or DbUpdateException { InnerException: PostgresException })
        {
            // Only a server-reported database error can be recovered this way. A
            // connection, cancellation, rollback or commit failure remains explicit.
            advanced = false;
        }
        if (!advanced)
        {
            await transaction.RollbackToSavepointAsync(savepoint, token);
            // SaveChanges may have accepted the inserted receipt before a later
            // ExecuteUpdate failed; rollback does not restore EF's tracked state.
            foreach (var entry in context.ChangeTracker.Entries<GenerationStageCheckpointRow>().Where(x => !original.Contains(x.Entity)).ToArray())
                entry.State = EntityState.Detached;
        }
        await transaction.ReleaseSavepointAsync(savepoint, token);
        return advanced;
    }

    internal sealed record AdvancedResourceStage(DeploymentGenerationRow Source, ApplicationDeploymentRow Owner,
        DurablePlanningInputs Inputs, DurableOperationGraph Graph, ResourcesReadyCheckpoint Proof);

    internal static async Task<AdvancedResourceStage?> TryAdvanceAsync(ManifestCatalogDbContext context, Guid deployment,
        long generation, CancellationToken token, IEnumerable<IExternalOperationOutputContract>? contracts = null,
        DurableActionAdmission? admission = null, IEnumerable<IProviderConfigurationCodec>? codecs = null, ReadinessPreparation? prepared = null, bool internalResourceStage = false, ResourceReuseValidationResult? verification = null)
    {
        await LockAsync(context, deployment, token);
        var owner = await context.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(r => r.Id == deployment, token);
        var source = await context.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(r => r.DeploymentId == deployment && r.Generation == generation, token);
        if (owner is null || source is null || owner.DesiredGeneration < generation || source.InternalEffects != internalResourceStage) return null;
        try
        {
            var inputs = source.Inputs();
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            var emptyWorkloads = internalResourceStage && InternalResourceStage.IsEmpty(inputs, graph);
            var emptyStage = emptyWorkloads || !internalResourceStage && DurableActionAdmission.IsResourceFreeStage(inputs, graph);
            if (emptyWorkloads) _ = await InternalGenerationAuthority.RequireStageAsync(context, source, token);
            if (source.Presence != nameof(DesiredPresence.Present) || inputs.Configuration is not { } configuration ||
                !internalResourceStage && configuration.Manifest.Spec.Components.Values.Any(c => c.Workloads.Count != 0) ||
                !ResourceReadinessCoverage.IsComplete(configuration.Manifest.Spec.Resources.Keys.Select(x => x.Value),
                    graph.Nodes.Select(x => x.ResourceId.Value), graph.ReusedResources.Select(x => x.Resource.Value)) ||
                graph.Nodes.Count + graph.ReusedResources.Count == 0 && !emptyStage &&
                    !(internalResourceStage && InternalResourceStage.RetainedOnly(inputs, graph))) return null;
            var stored = await ReadAsync(context, source, token, internalResourceStage);
            if (stored is not null) return internalResourceStage || owner.AppliedGeneration >= generation
                ? new(source, owner, inputs, graph, stored) : null;
            if (!await PostgreSqlReuseVerificationScopes.BeforeAsync(context, deployment, generation, null,
                PostgreSqlReuseVerificationScopes.Transition.Aggregate, token, verification: verification)) return null;
            if (emptyStage && await context.ActionIntents.AsNoTracking().AnyAsync(x => x.DeploymentId == deployment && x.Generation == generation, token)) return null;
            // Applied is never an authority for backfilling evidence.
            if (!await PostgreSqlDeploymentExecutionAdmission.AllowsMutationAsync(context, deployment, generation, token)) return null;
            if (owner.DesiredGeneration != generation || owner.AppliedGeneration >= generation ||
                graph.Baseline?.Generation != owner.AppliedGeneration) return null;
            if (prepared is null && graph.Baseline is not null) return null;
            if (prepared is not null && await InspectMetadataAsync(context, deployment, generation, contracts ?? [], codecs ?? [], token, admission, internalResourceStage: internalResourceStage) is null) return null;
            // The exact locked ordinary reuse decision already verifies the terminal result.
            // No current Resource producer can exist in this internal, reuse-only stage.
            var directResults = internalResourceStage && prepared is not null && graph.WorkloadUpdate is not null &&
                ResourceContinuity.IsOrdinaryResourceUpdate(graph) && !graph.HasIncompleteSupersession &&
                graph.Baseline is { ConfirmedImportGeneration: null } && graph.RetainedResources.Count == 0 &&
                graph.ReusedResources.All(reuse => !reuse.Reintroduced) && configuration.Connections.All(connection => connection.Replacement is null)
                ? new List<ResourceReadyResult>() : null;
            if (graph.Baseline is not null && (!emptyStage || graph.RetainedResources.Count != 0))
            {
                if (admission is null) return null;
                await ResourceContinuity.LockAsync(context, deployment, token);
                if (!await ResourceContinuity.ValidateAsync(context, deployment, graph, token) ||
                    !await ResourceContinuity.ValidateOutputsAsync(context, deployment, graph, contracts ?? [], codecs ?? [],
                        admission, internalResourceStage ? InternalResourceStage.Project(inputs) : inputs, token, creationGeneration: graph.Nodes.Count > 0 ? generation : null,
                        validatedResults: directResults)) return null;
            }
            if (!await ResourceContinuity.ValidateCurrentAdmissionsAsync(context, source, inputs, graph, token)) return null;
            if (directResults is not null && (directResults.Count != graph.ReusedResources.Count ||
                !directResults.Select(result => result.Resource).ToHashSet(StringComparer.Ordinal).SetEquals(graph.ReusedResources.Select(reuse => reuse.Resource.Value)))) return null;
            var results = directResults is not null ? directResults.OrderBy(result => result.Resource, StringComparer.Ordinal).ToArray() :
                await BuildResultsAsync(context, source, graph, contracts?.ToArray() ?? [], codecs?.ToArray() ?? [], token, checkCredential: prepared is not null);
            if (results is null || (prepared is null
                ? !results.SelectMany(x => x.Operations).All(x => x.RecoveryDecisionId is not null)
                : !MatchesPreparation(prepared, deployment, generation, source.Fingerprint, results))) return null;
            var at = DateTimeOffset.UtcNow;
            at = at.AddTicks(-(at.Ticks % TimeSpan.TicksPerMicrosecond));
            var proof = new ResourcesReadyCheckpoint(Guid.CreateVersion7(), deployment, generation, source.Fingerprint, at, results);
            var json = ResourcesReadyCheckpointCodec.Encode(proof);
            context.GenerationStageCheckpoints.Add(new()
            {
                Id = proof.Id,
                DeploymentId = deployment,
                Generation = generation,
                Stage = ResourcesReadyCheckpoint.Stage,
                FormatVersion = ResourcesReadyCheckpoint.FormatVersion,
                InputFingerprint = source.Fingerprint,
                EvidenceJson = json,
                EvidenceFingerprint = ResourcesReadyCheckpointCodec.Hash(json),
                ConfirmedAt = at
            });
            await context.SaveChangesAsync(token);
            if (internalResourceStage) return new(source, owner, inputs, graph, proof);
            if (configuration.Manifest.Spec.Exports.Count > 0)
                await ApplicationExportDependencies.LockAsync(context, inputs.Environment, token);
            var applied = await context.ApplicationDeployments.Where(r => r.Id == deployment && r.DesiredGeneration == generation && r.AppliedGeneration == owner.AppliedGeneration)
                .ExecuteUpdateAsync(s => s.SetProperty(r => r.AppliedGeneration, generation)
                    .SetProperty(r => r.ConcurrencyToken, r => r.ConcurrencyToken + 1), token) == 1;
            if (!applied) return null;
            await PostgreSqlDeploymentExecutionAdmission.ReleaseAsync(context, deployment, generation, at, token);
            owner.AppliedGeneration = generation;
            return new(source, owner, inputs, graph, proof);
        }
        catch (InvalidDataException) { return null; }
    }

    internal static async Task<GenerationStageCheckpointRow?> ReadExactResourceCheckpointAsync(ManifestCatalogDbContext db,
        ResourcesReadyCheckpoint proof, CancellationToken token)
    {
        var rows = await db.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Id == proof.Id).ToArrayAsync(token);
        var exact = rows.SingleOrDefault();
        return exact is not null && exact.DeploymentId == proof.DeploymentId && exact.Generation == proof.Generation &&
            exact.Stage == ResourcesReadyCheckpoint.Stage && exact.FormatVersion == ResourcesReadyCheckpoint.FormatVersion &&
            exact.InputFingerprint == proof.InputFingerprint && exact.ConfirmedAt == proof.ConfirmedAt &&
            exact.EvidenceFingerprint == ResourcesReadyCheckpointCodec.Hash(exact.EvidenceJson) &&
            exact.EvidenceJson == ResourcesReadyCheckpointCodec.Encode(proof) ? exact : null;
    }
    internal static async Task<ResourcesReadyCheckpoint?> ReadAsync(ManifestCatalogDbContext context, DeploymentGenerationRow source,
        CancellationToken token, bool internalResourceStage = false, bool completedRead = false, bool referenceHistory = false,
        bool useFrozenReceiptLocator = false, (DurablePlanningInputs Inputs, DurableOperationGraph Graph)? decodedSource = null)
    {
        if (source.InternalEffects && !internalResourceStage) throw new InvalidDataException("Internal generation is not publicly admitted.");
        var acceptedGraph = decodedSource?.Graph ?? DurableOperationGraphCodec.Decode(source.GraphJson);
        if (internalResourceStage && acceptedGraph.HasIncompleteSupersession)
        {
            var owner = await context.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == source.DeploymentId, token);
            if (completedRead && owner?.AppliedGeneration == source.Generation)
            {
                var current = await DirectResourceAdmission.ReadAppliedStateAsync(context, owner, token);
                if (current is null || current.Source.Fingerprint != source.Fingerprint || current.Source.GraphJson != source.GraphJson ||
                    !await ResourceContinuity.ValidateAsync(context, source.DeploymentId, acceptedGraph, token, referenceHistory))
                    throw new InvalidDataException("Corrective original Resource-stage evidence mismatch.");
                return current.Proof;
            }
            if (owner?.DesiredGeneration == source.Generation && (owner.AppliedGeneration is null || owner.AppliedGeneration < source.Generation))
            {
                var pending = await DirectResourceAdmission.ReadPendingCorrectionAsync(context, owner, acceptedGraph, token);
                if (pending is null || pending.Source.Fingerprint != source.Fingerprint || pending.Source.GraphJson != source.GraphJson ||
                    !await ResourceContinuity.VerifyPendingCorrectionResourcesAsync(context, owner, acceptedGraph, pending, token))
                    throw new InvalidDataException("Corrective current Resource-stage evidence mismatch.");
                return pending.Proof;
            }
            // Immutable catalog evidence carries no current effect authority.
            var incomplete = acceptedGraph.IncompleteSupersession!;
            return (await DirectResourceAdmission.ReadIncompleteCheckpointAsync(context, source.DeploymentId, acceptedGraph.WorkloadUpdate!.Document.ReplacedDesiredGeneration!.Value, incomplete, token))?.Proof
                ?? throw new InvalidDataException("Superseded original Resource-stage evidence mismatch.");
        }
        var stored = await ReadStoredCheckpointAsync(context, source, token);
        if (stored is null) return null;
        var (row, proof) = stored.Value;
        var inputs = decodedSource?.Inputs ?? source.Inputs();
        var graph = acceptedGraph;
        if (graph.Nodes.Count + graph.ReusedResources.Count == 0 &&
            !(internalResourceStage && InternalResourceStage.RetainedOnly(inputs, graph)))
        {
            if (internalResourceStage && InternalResourceStage.IsEmpty(inputs, graph))
                _ = completedRead ? await InternalGenerationAuthority.RequireStageReadAsync(context, source, token) : await InternalGenerationAuthority.RequireStageAsync(context, source, token);
            else if (internalResourceStage || !DurableActionAdmission.IsResourceFreeStage(inputs, graph))
                throw new InvalidDataException("Empty stage authority unavailable.");
        }
        if (!internalResourceStage && inputs.Configuration!.Manifest.Spec.Components.Values.Any(c => c.Workloads.Count != 0) ||
            !ResourceReadinessCoverage.IsComplete(inputs.Configuration!.Manifest.Spec.Resources.Keys.Select(x => x.Value),
                graph.Nodes.Select(x => x.ResourceId.Value), graph.ReusedResources.Select(x => x.Resource.Value)))
            throw new InvalidDataException("Resource checkpoint declaration mismatch.");
        var execution = ExecutionHistoryScope(source, inputs, graph, internalResourceStage, referenceHistory);
        if (execution?.ResourceHistory is { } history)
        {
            if (history.PlanId != source.PlanId || history.Evidence != row.EvidenceJson ||
                !await HasCurrentHistoryDependenciesAsync(context, source, inputs, graph, history.Proof, token))
                throw new InvalidDataException("Execution Resource history or its current dependencies differ.");
            return history.Proof;
        }

        // Historical reads do not resolve credentials or require continued secret availability.
        var expected = await BuildResultsAsync(context, source, graph, null, [], token, checkCredential: false,
            referenceHistory: referenceHistory, useFrozenReceiptLocator: useFrozenReceiptLocator);
        if (expected is null || ResourcesReadyCheckpointCodec.Encode(new ResourcesReadyCheckpoint(proof.Id, proof.DeploymentId, proof.Generation,
                proof.InputFingerprint, proof.ConfirmedAt, expected)) != row.EvidenceJson)
            throw new InvalidDataException("Resource checkpoint evidence mismatch.");
        if (execution is not null) execution.ResourceHistory = new(source.PlanId, row.EvidenceJson, proof);
        return proof;
    }

    internal static async Task<(GenerationStageCheckpointRow Row, ResourcesReadyCheckpoint Proof)?> ReadStoredCheckpointAsync(
        ManifestCatalogDbContext context, DeploymentGenerationRow source, CancellationToken token)
    {
        var rows = await context.GenerationStageCheckpoints.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation && x.Stage == ResourcesReadyCheckpoint.Stage).ToArrayAsync(token);
        return ReadStoredCheckpoint(source, rows);
    }

    internal static (GenerationStageCheckpointRow Row, ResourcesReadyCheckpoint Proof)? ReadStoredCheckpoint(
        DeploymentGenerationRow source, GenerationStageCheckpointRow[] rows)
    {
        if (rows.Length == 0) return null;
        if (rows is not [var row] || row.DeploymentId != source.DeploymentId || row.Generation != source.Generation || row.Stage != ResourcesReadyCheckpoint.Stage || row.FormatVersion != ResourcesReadyCheckpoint.FormatVersion ||
            row.InputFingerprint != source.Fingerprint || row.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(row.EvidenceJson))
            throw new InvalidDataException("Unsupported or conflicting generation checkpoint.");
        var proof = ResourcesReadyCheckpointCodec.Decode(row.EvidenceJson);
        if (proof.Id != row.Id || proof.DeploymentId != source.DeploymentId || proof.Generation != source.Generation ||
            proof.InputFingerprint != source.Fingerprint || proof.ConfirmedAt != row.ConfirmedAt)
            throw new InvalidDataException("Resource checkpoint identity mismatch.");
        return (row, proof);
    }

    internal static async Task<bool> HasProofAsync(ManifestCatalogDbContext db, Guid deployment, long generation, CancellationToken token, bool referenceHistory = false)
    {
        try
        {
            var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == generation, token);
            return source is not null && await ReadAsync(db, source, token, referenceHistory: referenceHistory) is not null;
        }
        catch (InvalidDataException) { return false; }
    }
}
