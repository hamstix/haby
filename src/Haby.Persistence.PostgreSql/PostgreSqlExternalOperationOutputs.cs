using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Haby.Persistence.PostgreSql;

/// <summary>Atomic external evidence, exact attempt closure and aggregate completion.</summary>
public sealed partial class PostgreSqlExternalOperationOutputs(IDbContextFactory<ManifestCatalogDbContext> contexts,
    IEnumerable<IExternalOperationOutputContract> contracts, IEnumerable<IProviderConfigurationCodec>? codecs = null,
    IEnumerable<IDurableResourceReuseVerifier>? reuseVerifiers = null, Func<DurableActionAdmission>? admissionFactory = null) : IExternalOperationOutputs, IConfigurationOutputEvidence
{
    public async ValueTask<AcceptedOperation?> FindAcceptedAsync(DurableOperationKey key, CancellationToken cancellationToken)
    {
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        return (await AcceptedAsync(context, key, cancellationToken))?.Project(context.ResourceProjection);
    }

    internal static async Task<AcceptedOperationSnapshot?> AcceptedAsync(ManifestCatalogDbContext context,
        DurableOperationKey key, CancellationToken token)
    {
        var accepted = await PostgreSqlGeneratedCredentialOperations.AcceptedAsync(context, key, token);
        if (accepted is null) return null;
        var generation = accepted.Value.Generation;
        var inputs = generation.Inputs();
        var graph = DurableOperationGraphCodec.Decode(generation.GraphJson);
        graph.ValidateReferences(inputs);
        var revision = await context.Revisions.AsNoTracking().SingleAsync(r =>
            r.ApplicationRecordId == generation.ApplicationRecordId && r.LocalRevisionNumber == generation.RevisionNumber, token);
        var snapshot = NormalizedSnapshotCodec.Decode(revision.Snapshot, revision.InputApiVersion,
            revision.NormalizedModelVersion, revision.ApplicationId, revision.SnapshotFormatVersion);
        if (!snapshot.Equals(inputs.Providers.Declaration)) return null;
        if (generation.InternalEffects)
        {
            _ = await InternalGenerationAuthority.RequireStageReadAsync(context, generation, token);
            inputs = InternalResourceStage.Project(inputs);
            graph = InternalResourceStage.Project(graph);
            return new(inputs, graph, accepted.Value.Node, inputs.Configuration!.Manifest.Spec);
        }
        return new(inputs, graph, accepted.Value.Node, snapshot.Spec);
    }

    public async ValueTask<bool> CompleteAsync(DurableOperationKey producer, Guid attempt, ExternalOperationOutput output,
        DateTimeOffset at, CancellationToken cancellationToken)
    {
        try
        {
            await using var context = await contexts.CreateDbContextAsync(cancellationToken);
            var accepted = await AcceptedAsync(context, producer, cancellationToken);
            if (accepted is null) return false;
            // Observations require their complete frozen group and truthful evidence.
            if (accepted.Node.Action.Admission.Mode != ResourceAcquisitionMode.Provision) return false;
            var deployment = Guid.Parse(producer.DeploymentId.ToString());
            var previous = await context.DurableOperations.AsNoTracking().SingleOrDefaultAsync(r => r.DeploymentId == deployment &&
                r.Generation == producer.Generation.Value && r.OperationId == producer.OperationId.Value, cancellationToken);
            if (previous?.State == nameof(DurableOperationState.Succeeded))
                return await ConfirmPublicationAsync(context, producer, attempt, output, cancellationToken);
            using var verification = await PostgreSqlReuseVerificationScopes.VerifyAsync(contexts, contracts, codecs ?? [], reuseVerifiers ?? [],
                admissionFactory, producer.DeploymentId, producer.Generation, cancellationToken, producer.OperationId, attempt);
            if (verification.Status != ResourceReuseValidationStatus.Confirmed) return false;
            var pending = new DurableAggregateCompletion.PendingResult(producer, attempt, output);
            var metadata = await DurableAggregateCompletion.InspectPublicationAsync(context, pending, contracts, codecs ?? [], cancellationToken);
            if (metadata?.Candidate is not { } candidate || !await DurableAggregateCompletion.CheckCredentialMetadataAsync(context, metadata, cancellationToken)) return false;
            // Own confirmed publication is metadata authority. Whole readiness may be
            // unavailable independently; its absence must not erase this valid result.
            var prepared = await DurableAggregateCompletion.PrepareAsync(context, deployment, producer.Generation.Value,
                contracts, codecs ?? [], cancellationToken, pending: pending);
            // Adapter validation may resolve other immutable catalog inputs. Release each read's
            // connection before taking the write transaction, including with a one-connection pool.
            await using var transaction = await context.Database.BeginTransactionAsync(cancellationToken);
            await DurableAggregateCompletion.LockAsync(context, deployment, cancellationToken);
            if (await context.DurableOperations.AnyAsync(r => r.DeploymentId == deployment && r.Generation == producer.Generation.Value &&
                r.OperationId == producer.OperationId.Value && r.State == nameof(DurableOperationState.Succeeded), cancellationToken))
                return await ConfirmPublicationAsync(context, producer, attempt, output, cancellationToken);
            var locked = await DurableAggregateCompletion.InspectPublicationAsync(context, pending, contracts, codecs ?? [], cancellationToken);
            if (locked is null || !DurableAggregateCompletion.SamePublication(metadata, locked) ||
                !await DurableAggregateCompletion.CheckCredentialMetadataAsync(context, locked, cancellationToken)) return false;
            var generation = producer.Generation.Value;
            var id = producer.OperationId.Value;
            var dependencies = accepted.Node.Dependencies.Select(d => d.Value).ToArray();
            if (await context.DurableOperations.CountAsync(r => r.DeploymentId == deployment && r.Generation == generation &&
                dependencies.Contains(r.OperationId) && r.State == nameof(DurableOperationState.Succeeded), cancellationToken) != dependencies.Length)
                return false;
            if (!await context.DurableOperations.AsNoTracking().AnyAsync(r => r.DeploymentId == deployment && r.Generation == generation &&
                r.OperationId == id && r.State == nameof(DurableOperationState.Dispatching) && r.CurrentAttemptId == attempt &&
                r.AttemptNumber == candidate.AttemptNumber && r.DispatchedAt == candidate.DispatchedAt, cancellationToken) ||
                !await DurableOperationTransitions.ConfirmAsync(context, producer, attempt, at, false, cancellationToken, verification))
                return await ConfirmPublicationAsync(context, producer, attempt, output, cancellationToken);
            var existing = await OutputAsync(context, producer, output.Contract, output.Key, cancellationToken);
            if (existing is not null && existing.Payload != output.Payload) return false;
            if (existing is null) context.OperationOutputs.Add(new()
            {
                DeploymentId = deployment,
                Generation = generation,
                OperationId = id,
                Contract = output.Contract,
                Key = output.Key,
                Payload = output.Payload
            });
            await context.SaveChangesAsync(cancellationToken);
            _ = await DurableAggregateCompletion.TryAdvanceConfirmedAsync(context, deployment, generation, cancellationToken, contracts, codecs: codecs, prepared: prepared, verification: verification);
            cancellationToken.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None);
            return true;
        }
        catch (Exception e) when (e is DbUpdateException or NpgsqlException or IOException or InvalidOperationException or OperationCanceledException)
        {
            // A fresh read may confirm this exact publication, never infer an external result.
            await using var confirm = await contexts.CreateDbContextAsync(CancellationToken.None);
            return await ConfirmPublicationAsync(confirm, producer, attempt, output, CancellationToken.None);
        }
    }

    public async ValueTask<ExternalOperationOutput?> ConsumeAsync(DurableOperationKey consumer, OperationOutputRef selector,
        CancellationToken cancellationToken)
    {
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        ExternalOperationOutput output;
        AcceptedOperation producerAccepted;
        IExternalOperationOutputContract contract;
        await using (var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken))
        {
            var accepted = await AcceptedAsync(context, consumer, cancellationToken);
            if (accepted is null || !accepted.Node.OutputReferences.Contains(selector) ||
                !accepted.Node.Dependencies.Contains(selector.ProducerOperationId)) return null;
            var producer = consumer with { OperationId = selector.ProducerOperationId };
            var row = await OutputAsync(context, producer, selector.OutputContract, selector.OutputKey, cancellationToken);
            if (row is null) return null;
            output = new ExternalOperationOutput(row.Contract, row.Key, row.Payload);
            var operation = await context.DurableOperations.AsNoTracking().SingleOrDefaultAsync(r =>
                r.DeploymentId == row.DeploymentId && r.Generation == row.Generation && r.OperationId == row.OperationId, cancellationToken);
            if (operation?.CurrentAttemptId is not { } attempt || !await ConfirmAsync(context, producer, attempt, output, cancellationToken,
                validateAccepted: false, dependentOperation: true)) return null;
            producerAccepted = (await AcceptedAsync(context, producer, cancellationToken))!.Project(context.ResourceProjection);
            contract = contracts.Single(c => c.Producer == producerAccepted.Node.Action);
        }
        return await contract.ValidateAcceptedAsync(consumer with { OperationId = selector.ProducerOperationId }, producerAccepted, output, cancellationToken) ? output : null;
    }

    public async ValueTask<ExternalOperationOutput?> ReadAsync(DurableOperationKey producer, ManagedResourceKey owner,
        DurableActionExecutionKey action, string contract, string key, CancellationToken cancellationToken)
    {
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, cancellationToken);
        try
        {
            var requested = producer;
            var resolved = await ResourceContinuity.ResolveAsync(context, producer, owner.ResourceLocalId, cancellationToken);
            if (resolved is null) return null;
            producer = resolved;
            var deployment = Guid.Parse(producer.DeploymentId.ToString());
            var current = await context.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == deployment, cancellationToken);
            if (current is null || current.EnvironmentRecordId.ToString() != owner.EnvironmentRecordId.ToString() ||
                current.ApplicationRecordId.ToString() != owner.ApplicationRecordId.ToString()) return null;
            if (current.AppliedGeneration > producer.Generation.Value && current.DesiredGeneration != producer.Generation.Value)
            {
                var state = await DirectResourceAdmission.ReadAppliedStateAsync(context, current, cancellationToken);
                if (state is null) return null;
                var managed = await context.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(row => row.Deployment == deployment &&
                    row.Environment == current.EnvironmentRecordId && row.Application == current.ApplicationRecordId && row.Resource == owner.ResourceLocalId.Value &&
                    row.SourceGeneration == producer.Generation.Value, cancellationToken);
                if (managed is null) return null;
                var expected = state.Proof.Resources.SingleOrDefault(item => item.ManagementId == managed.Id && item.Resource == managed.Resource);
                if (expected is null) return null;
                ResourceReuse? returning = null;
                if (expected.Retained)
                {
                    // Only the exact admitted current release can render from a reservation.
                    // A replay of the original producer or a superseded request cannot do so.
                    if (current.DesiredGeneration != requested.Generation.Value ||
                        current.AppliedGeneration != requested.Generation.Value - 1 ||
                        DeploymentExecutionScope.Current is not { } scope || scope.DeploymentId != deployment ||
                        scope.Generation != requested.Generation.Value) return null;
                    var desired = await context.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
                        row.DeploymentId == deployment && row.Generation == requested.Generation.Value, cancellationToken);
                    var graph = DurableOperationGraphCodec.Decode(desired.GraphJson);
                    returning = graph.ReusedResources.SingleOrDefault(item => item.Resource == owner.ResourceLocalId &&
                        item.Reintroduced && item.ManagementId == managed.Id && item.SourceGeneration == managed.SourceGeneration);
                    if (returning is null || graph.WorkloadUpdate?.Document.Release is null ||
                        !InternalResourceStage.ProvisionedRelease(desired.Inputs(), graph)) return null;
                    var verified = await InternalGenerationAuthority.RequireStageAsync(context, desired, cancellationToken);
                    await InternalGenerationAuthority.RequireCurrentStageAsync(context, verified, cancellationToken, graph);
                    var ready = await DurableAggregateCompletion.ReadAsync(context, verified, cancellationToken, internalResourceStage: true);
                    if (ready is null || !ready.Resources.Any(item => item.ManagementId == managed.Id && item.Reintroduced &&
                        !item.Retained && item.Resource == managed.Resource && item.SourceGeneration == managed.SourceGeneration)) return null;
                }
                var admitted = await DirectResourceAdmission.ReadAsync(context, managed, cancellationToken);
                var node = admitted.OwnNodes.SingleOrDefault(item => item.Id == producer.OperationId);
                if (node is null || node.Action != action || admitted.Inputs.Owned.Declaration.Type != action.Admission.ResourceContract) return null;
                var terminal = await admitted.ReadTerminalAsync(context, expected, cancellationToken);
                if (returning is not null && terminal?.EvidenceFingerprint != returning.EvidenceFingerprint) return null;
                var saved = terminal?.Outputs.SingleOrDefault(row => row.OperationId == node.Id.Value && row.Contract == contract && row.Key == key);
                if (saved is null) return null;
                var confirmedOutput = new ExternalOperationOutput(saved.Contract, saved.Key, saved.Payload);
                var confirmedAttempt = expected.Operations.Single(item => item.OperationId == node.Id.Value).AttemptId;
                return await ConfirmAcceptedOutputAsync(context, producer, confirmedAttempt, confirmedOutput, admitted.Operation(node), terminal!.Observation, null,
                    cancellationToken, associationResource: owner.ResourceLocalId) ? confirmedOutput : null;
            }
            var accepted = await AcceptedAsync(context, producer, cancellationToken);
            if (accepted is null || accepted.Inputs.Environment != owner.EnvironmentRecordId ||
                accepted.Inputs.Revision.ApplicationRecordId != owner.ApplicationRecordId || accepted.Node.ResourceId != owner.ResourceLocalId ||
                accepted.Node.Action != action || !accepted.Spec.Resources.TryGetValue(owner.ResourceLocalId, out var resource) ||
                resource.Type != action.Admission.ResourceContract) return null;
            var row = await OutputAsync(context, producer, contract, key, cancellationToken);
            if (row is null) return null;
            var output = new ExternalOperationOutput(row.Contract, row.Key, row.Payload);
            var operation = await context.DurableOperations.AsNoTracking().SingleOrDefaultAsync(r =>
                r.DeploymentId == row.DeploymentId && r.Generation == row.Generation && r.OperationId == row.OperationId, cancellationToken);
            return operation?.CurrentAttemptId is { } attempt &&
                await ConfirmAsync(context, producer, attempt, output, cancellationToken, validateAccepted: false, associationResource: owner.ResourceLocalId) ? output : null;
        }
        catch (InvalidDataException) { return null; }
    }

    internal static async Task<bool> ConfirmPublicationAsync(ManifestCatalogDbContext context, DurableOperationKey key, Guid attempt,
        ExternalOperationOutput output, CancellationToken token)
    {
        var accepted = await AcceptedAsync(context, key, token);
        if (accepted is null || GeneratedCredentialContracts.IsProducer(accepted.Node) || !accepted.Node.RequiresExternalOutput ||
            accepted.Node.RequiredOutput != new ExternalOperationOutputIdentity(output.Contract, output.Key)) return false;
        if (accepted.Node.Action.Admission.Mode == ResourceAcquisitionMode.Reference &&
            !await ResourceObservationReceiptIntegrity.HasActiveAssociationAsync(context, key, token)) return false;
        var row = await OutputAsync(context, key, output.Contract, output.Key, token);
        if (row is null || row.Payload != output.Payload) return false;
        if (accepted.Node.Action.Admission.Mode != ResourceAcquisitionMode.Provision &&
            await ResourceObservationReceiptIntegrity.ReadAsync(context, key, token) is null) return false;
        return await context.DurableOperations.AnyAsync(r => r.DeploymentId == row.DeploymentId && r.Generation == row.Generation &&
            r.OperationId == row.OperationId && r.State == nameof(DurableOperationState.Succeeded) && r.CurrentAttemptId == attempt && r.ReasonCode == null &&
            context.DurableOperationAttempts.Any(a => a.AttemptId == attempt && a.DeploymentId == r.DeploymentId && a.Generation == r.Generation &&
                a.OperationId == r.OperationId && a.AttemptNumber == r.AttemptNumber && a.Outcome == nameof(DurableAttemptOutcome.Succeeded) &&
                a.DispatchedAt != null && a.DispatchedAt == r.DispatchedAt && a.FinishedAt != null && a.FinishedAt == r.FinalizedAt), token);
    }

    private async Task<bool> ConfirmAsync(ManifestCatalogDbContext context, DurableOperationKey key, Guid attempt,
        ExternalOperationOutput output, CancellationToken token, bool validateAccepted = true, ManifestLocalId? associationResource = null,
        bool dependentOperation = false)
    {
        var snapshot = await AcceptedAsync(context, key, token);
        if (snapshot is null) return false;
        var receipt = snapshot.Node.Action.Admission.Mode == ResourceAcquisitionMode.Provision ? null :
            await ResourceObservationReceiptIntegrity.ReadAsync(context, key, token);
        return await ConfirmAcceptedOutputAsync(context, key, attempt, output, snapshot.Project(context.ResourceProjection), receipt,
            snapshot.Graph, token, validateAccepted, associationResource, dependentOperation);
    }

    private async Task<bool> ConfirmAcceptedOutputAsync(ManifestCatalogDbContext context, DurableOperationKey key, Guid attempt,
        ExternalOperationOutput output, AcceptedOperation accepted, ResourceObservationReceipt? receipt, DurableOperationGraph? originalGraph,
        CancellationToken token, bool validateAccepted = false, ManifestLocalId? associationResource = null, bool dependentOperation = false)
    {
        var contract = contracts.SingleOrDefault(c => c.Producer == accepted.Node.Action);
        if (contract is null || accepted.Node.RequiredOutput != contract.Identity ||
            contract.Identity != new ExternalOperationOutputIdentity(output.Contract, output.Key) || !contract.Validate(accepted.Node, output) ||
            (validateAccepted && !await contract.ValidateAcceptedAsync(key, accepted, output, token))) return false;
        if (accepted.Node.Action.Admission.Mode == ResourceAcquisitionMode.Reference &&
            (receipt is null || !await ResourceObservationReceiptIntegrity.HasActiveAssociationAsync(context, receipt, token, associationResource))) return false;
        var row = await OutputAsync(context, key, output.Contract, output.Key, token);
        if (row is null || row.Payload != output.Payload) return false;
        if (accepted.Node.Action.Admission.Mode != ResourceAcquisitionMode.Provision &&
            (receipt is null || !ReferenceSharingAuthorizationCodec.Supports(accepted.Node, contract) || contract is not IResourceObservationOutputContract observation ||
                !observation.ValidateObservationEvidence(accepted, receipt.Evidence))) return false;
        var confirmed = await context.DurableOperations.AnyAsync(r => r.DeploymentId == row.DeploymentId && r.Generation == row.Generation &&
            r.OperationId == row.OperationId && r.State == nameof(DurableOperationState.Succeeded) && r.CurrentAttemptId == attempt &&
            context.DurableOperationAttempts.Any(a => a.AttemptId == attempt && a.DeploymentId == r.DeploymentId &&
                a.Generation == r.Generation && a.OperationId == r.OperationId && a.AttemptNumber == r.AttemptNumber &&
                a.Outcome == nameof(DurableAttemptOutcome.Succeeded) && a.FinishedAt != null && a.DispatchedAt != null), token);
        if (confirmed || accepted.Node.Action.Admission.Mode != ResourceAcquisitionMode.Provision) return confirmed;
        var operation = await DurableOperationTransitions.Operation(context, key).AsNoTracking().SingleOrDefaultAsync(token);
        var uncertain = await context.DurableOperationAttempts.AsNoTracking().SingleOrDefaultAsync(a => a.AttemptId == attempt &&
            a.Outcome == nameof(DurableAttemptOutcome.Uncertain), token);
        if (operation is null || uncertain is null) return false;
        var decision = await ProvisionRecoveryEvidence.ReadAcceptedAsync(context, operation, uncertain, originalGraph, accepted.Node, [row], token);
        // An operator's acceptance can satisfy a planned dependency without authorizing document delivery.
        return decision is not null && (dependentOperation || decision.Reason == nameof(ProvisionRecoveryBasis.ProviderConfirmed));
    }

    private static Task<OperationOutputRow?> OutputAsync(ManifestCatalogDbContext context, DurableOperationKey key,
        string contract, string outputKey, CancellationToken token)
    {
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        return context.OperationOutputs.AsNoTracking().SingleOrDefaultAsync(r => r.DeploymentId == deployment &&
            r.Generation == key.Generation.Value && r.OperationId == key.OperationId.Value && r.Contract == contract && r.Key == outputKey, token);
    }
}
