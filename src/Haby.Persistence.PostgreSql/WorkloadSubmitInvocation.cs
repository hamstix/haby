using System.Data;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

/// <summary>Exact immutable catalog inputs for one Workload Submit. External observations
/// establish a cutoff for this invocation. Current action and delivery authority are separate.</summary>
internal sealed class WorkloadSubmitInvocation(DurablePlanCommit accepted, DeploymentGenerationRow source,
    DurablePlanningInputs inputs, DurableOperationGraph graph, ResourcesReadyCheckpoint resourceProof,
    DurableAggregateCompletion.ReadinessMetadata resources, IExternalOperationOutputContract[] outputs, DurableActionAdmission admission)
{
    internal sealed record ConfirmedAction(InternalDurableActions.Loaded Action, string Receipt);
    private readonly Dictionary<DurableOperationKey, ConfirmedAction> confirmed = [];
    private RetainedWorkloadObservation? retainedObservation;

    internal ConfirmedAction? Confirmed(DurableOperationKey key) => confirmed.GetValueOrDefault(key);

    internal void Remember(InternalDurableActions.Loaded action, string receipt)
    {
        if (action.Operation.State != nameof(DurableOperationState.Succeeded) || action.Operation.CurrentAttemptId is null)
            throw new InvalidDataException("Only terminal Workload Submit evidence can be retained.");
        confirmed.Add(action.Context.Key, new(action, receipt));
    }

    internal DurablePlanCommit Accepted => accepted;
    internal DeploymentGenerationRow Source => source;
    internal DurablePlanningInputs Inputs => inputs;
    internal DurableOperationGraph Graph => graph;
    internal ResourcesReadyCheckpoint ResourceProof => resourceProof;
    internal DurableAggregateCompletion.ReadinessMetadata Resources => resources;

    internal async Task<DeploymentGenerationRow> RequireSourceAsync(ManifestCatalogDbContext db, CancellationToken token)
    {
        var bound = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(row =>
            row.DeploymentId == source.DeploymentId && row.Generation == source.Generation, token);
        if (bound is null || !bound.InternalEffects || bound.PlanId != source.PlanId || bound.ActorId != source.ActorId ||
            bound.AcceptedAt != source.AcceptedAt || bound.EnvironmentRecordId != source.EnvironmentRecordId ||
            bound.ApplicationRecordId != source.ApplicationRecordId || bound.RevisionNumber != source.RevisionNumber ||
            bound.Fingerprint != source.Fingerprint || bound.GraphJson != source.GraphJson ||
            bound.ConfigurationJson != source.ConfigurationJson || bound.ProviderInputsJson != source.ProviderInputsJson)
            throw new InvalidDataException("Workload Submit accepted input changed.");
        return bound;
    }

    // Unlike ordinary internal operations, a release cannot rely on the absence
    // of an active execution. Both dispatch and recovery need its exact owner.
    internal static async Task RequireReleaseExecutionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurableOperationGraph graph, CancellationToken token)
    {
        if (graph.WorkloadUpdate?.Document is not { Release: not null } update) return;
        if (db.Database.CurrentTransaction is null || DeploymentExecutionScope.Current is not { Id: var execution } ||
            execution == Guid.Empty || update.Deployment != source.DeploymentId || update.TargetGeneration != source.Generation ||
            !await PostgreSqlDeploymentExecutionAdmission.AllowsMutationAsync(db, source.DeploymentId, source.Generation, token) ||
            !await db.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == source.DeploymentId &&
                row.DesiredGeneration == source.Generation && row.AppliedGeneration == update.BaselineGeneration, token))
            throw new InvalidDataException("A current release execution is required.");
    }

    internal bool Binds(DurableOperationKey key) => key.DeploymentId == accepted.DeploymentId && key.Generation == accepted.Generation;

    internal async Task<bool> HasCurrentAuthorityAsync(ManifestCatalogDbContext db, IProviderConfigurationCodec[] codecs, CancellationToken token)
    {
        if (db.Database.CurrentTransaction is null) return false;
        await DurableAggregateCompletion.LockAsync(db, source.DeploymentId, token);
        var bound = await RequireSourceAsync(db, token);
        await InternalGenerationAuthority.RequireCurrentStageAsync(db, bound, token, Graph);
        if (RetainedWorkloadObservation.Required(Graph))
        {
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == bound.DeploymentId, token);
            await RetainedWorkloadObservation.RequireRuntimeMatchAsync(db, retainedObservation, owner, Inputs, Graph, token);
        }
        await ResourceContinuity.LockAsync(db, source.DeploymentId, token);
        if (!await PostgreSqlReuseVerificationScopes.LockStagedReferenceAuthoritiesAsync(db, bound, token, Inputs, Graph)) return false;
        if (await DurableAggregateCompletion.ReadExactResourceCheckpointAsync(db, resourceProof, token) is null) return false;
        return await DurableAggregateCompletion.RecheckSubmitResourcesAsync(db, bound, Resources, resourceProof, outputs, codecs, admission, token);
    }

    internal static async Task<(WorkloadSubmitInvocation? Invocation, ResourceReuseValidationStatus Status)> CaptureAsync(
        IDbContextFactory<ManifestCatalogDbContext> contexts, DurablePlanCommit accepted, DurableActionAdmission admission,
        IExternalOperationOutputContract[] outputs, IProviderConfigurationCodec[] codecs, IDurableResourceReuseVerifier[] verifiers,
        IInternalActionHandler[] handlers, CancellationToken token)
    {
        WorkloadSubmitInvocation invocation;
        bool validateProvisionMaterial;
        IReadOnlyList<PostgreSqlReuseVerificationScopes.Original> imported;
        await using (var db = await contexts.CreateDbContextAsync(token))
        await using (var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token))
        {
            var (source, inputs, graph, empty) = await DurableAggregateCompletion.VerifiedEmptyStage.ReadSubmitAsync(db, accepted, admission, token);
            if (empty is null && DurableAggregateCompletion.VerifiedEmptyStage.IsOrdinaryEmpty(inputs, graph))
                return (null, ResourceReuseValidationStatus.InputUnavailable);
            var proof = empty?.Proof ?? await DurableAggregateCompletion.ReadAsync(db, source, token, internalResourceStage: true, decodedSource: (inputs, graph));
            if (proof is null) return (null, ResourceReuseValidationStatus.InputUnavailable);
            DurableAggregateCompletion.ReadinessMetadata? metadata;
            validateProvisionMaterial = InternalResourceStage.IsInitialCreate(inputs, graph);
            if (validateProvisionMaterial || InternalResourceStage.IsEmpty(inputs, graph))
            {
                // Initial Provision and Workload-only stages have no reused observation groups.
                // Bind the ordinary confirmed Resource outputs without requiring a reuse baseline.
                metadata = empty is not null
                    ? await DurableAggregateCompletion.InspectSubmitMetadataAsync(db, empty, outputs, codecs, admission, token)
                    : await DurableAggregateCompletion.InspectMetadataAsync(db, source.DeploymentId, source.Generation,
                        outputs, codecs, token, admission, internalResourceStage: true);
                imported = [];
            }
            else
            {
                var capture = await PostgreSqlReuseVerificationScopes.ReadAsync(db, source.DeploymentId, source.Generation,
                    null, admission, outputs, codecs, token, validateMaterial: true, internalResourceStage: true);
                metadata = capture?.Metadata;
                imported = capture?.Originals ?? [];
            }
            if (metadata is not { Complete: true }) return (null, ResourceReuseValidationStatus.InputUnavailable);
            invocation = new(accepted, source, inputs, graph, proof, metadata with { Continuity = null }, outputs, admission);
        }
        if (validateProvisionMaterial)
        {
            await using var material = await contexts.CreateDbContextAsync(token);
            if (await DurableAggregateCompletion.PrepareAsync(material, invocation.Resources, token) is null)
                return (null, ResourceReuseValidationStatus.InputUnavailable);
        }
        var observations = await ObserveGroupsAsync(imported, verifiers, token);
        if (observations != ResourceReuseValidationStatus.Confirmed) return (null, observations);
        try
        {
            invocation.retainedObservation = await RetainedWorkloadObservation.ObserveAsync(contexts, invocation.Inputs, invocation.Graph, handlers,
                codecs, accepted: true, token);
        }
        catch (InvalidDataException) { return (null, ResourceReuseValidationStatus.InputUnavailable); }
        return (invocation, observations);
    }

    internal static async Task<ResourceReuseValidationStatus> ObserveGroupsAsync(
        IReadOnlyList<PostgreSqlReuseVerificationScopes.Original> imported, IDurableResourceReuseVerifier[] verifiers,
        CancellationToken token, (ProtectedCredentialReference Reference, SecretMaterial Material)? candidate = null)
    {
        foreach (var group in imported.GroupBy(original => original.Receipt.Id))
        {
            var origin = group.First();
            var receipt = origin.Receipt;
            var acceptedGroup = origin.Accepted.ObservationGroup;
            if (acceptedGroup is null || acceptedGroup.Mode == ResourceAcquisitionMode.Provision ||
                acceptedGroup.Operations.Count != receipt.Operations.Count ||
                !acceptedGroup.Operations.ToHashSet().SetEquals(receipt.Operations.Select(item => item.Key.OperationId)) ||
                receipt.Operations.Any(item => item.Key.DeploymentId != origin.Key.DeploymentId || item.Key.Generation != origin.Key.Generation) ||
                group.Any(member => member.Accepted.ObservationGroup is not { } exactGroup || exactGroup.Id != acceptedGroup.Id || exactGroup.Mode != acceptedGroup.Mode ||
                    !exactGroup.Operations.ToHashSet().SetEquals(acceptedGroup.Operations) || member.Receipt.Evidence != receipt.Evidence ||
                    member.Key.OperationId != member.Accepted.Node.Id || !receipt.Operations.Any(item => item.Key == member.Key) ||
                    !member.Receipt.Operations.SequenceEqual(receipt.Operations)))
                return ResourceReuseValidationStatus.InputUnavailable;
            var groupNodes = origin.Group.Select(member => member.Node).ToArray();
            if (groupNodes.Length != acceptedGroup.Operations.Count || !groupNodes.Select(node => node.Id).ToHashSet().SetEquals(acceptedGroup.Operations) ||
                verifiers.Where(verifier => groupNodes.All(node => verifier.Supports(node.Action.Admission))).ToArray() is not [var verifier] ||
                groupNodes.Any(node => verifiers.Count(candidate => candidate.Supports(node.Action.Admission)) != 1))
                return ResourceReuseValidationStatus.InputUnavailable;
            var members = origin.Group;
            ResourceReuseValidationStatus status;
            if (origin.Target is { } target)
            {
                if (!acceptedGroup.Operations.ToHashSet().SetEquals(group.Select(item => item.Key.OperationId)) ||
                    group.Any(item => item.Target is not { } exact || exact.Instance != target.Instance || exact.Alias != target.Alias ||
                        exact.Environment != target.Environment || exact.Configuration != target.Configuration || exact.Implementation != target.Implementation ||
                        item.Credential != origin.Credential || !verifier.SupportsProviderRevision(item.Accepted.Node.Action.Admission)))
                    return ResourceReuseValidationStatus.InputUnavailable;
                status = await verifier.VerifyProviderRevisionAsync(members, receipt, target, token, origin.Credential?.Reference,
                    candidate is { } material && material.Reference == origin.Credential ? material.Material : null);
            }
            else
            {
                if (group.Any(item => item.Target is not null)) return ResourceReuseValidationStatus.InputUnavailable;
                status = await verifier.VerifyGroupAsync(members, receipt, token);
            }
            if (status != ResourceReuseValidationStatus.Confirmed) return status;
        }
        return ResourceReuseValidationStatus.Confirmed;
    }
}