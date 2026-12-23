using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Npgsql;

namespace Haby.Persistence.PostgreSql;

/// <summary>Atomic, compare-and-transition decisions in the ordinary durable journal.</summary>
public sealed class PostgreSqlProvisionRecoveryJournal(IDbContextFactory<ManifestCatalogDbContext> contexts,
    IEnumerable<IExternalOperationOutputContract>? contracts = null, IEnumerable<IProviderConfigurationCodec>? codecs = null,
    IEnumerable<IDurableResourceReuseVerifier>? reuseVerifiers = null, Func<DurableActionRegistry>? registry = null) : IProvisionRecoveryJournal
{
    private static IQueryable<ProvisionRecoveryDecisionRow> DecisionQuery(ManifestCatalogDbContext catalog, DurableOperationKey key, Guid attemptId)
    {
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        return catalog.ProvisionRecoveryDecisions.AsNoTracking().Where(row => row.DeploymentId == deployment &&
            row.Generation == key.Generation.Value && row.OperationId == key.OperationId.Value && row.AttemptId == attemptId);
    }

    public async ValueTask<ProvisionRecoveryReceipt?> FindAsync(DurableOperationKey key, Guid attemptId, CancellationToken token)
    {
        await using var catalog = await contexts.CreateDbContextAsync(token);
        var saved = await DecisionQuery(catalog, key, attemptId).SingleOrDefaultAsync(token);
        return saved is null ? null : await CompletedReceiptAsync(catalog, key, saved, token);
    }

    public async ValueTask<ProvisionRecoveryResult> RecordAsync(ProvisionRecoveryRequest request, ProvisionRecoveryTarget target,
        ProvisionObservation observation, DateTimeOffset at, CancellationToken token)
    {
        var key = request.Key;
        if (target.Operation.Key != key || target.Attempt.AttemptId != request.AttemptId ||
            target.Operation.Environment != request.Environment || observation.Target is null) return Refused();
        at = at.ToUniversalTime().AddTicks(-(at.Ticks % TimeSpan.TicksPerMicrosecond));
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        var generation = key.Generation.Value;
        var operation = key.OperationId.Value;
        Func<DurableActionAdmission>? admission = registry is null ? null : () => new(registry());
        var outputContracts = contracts ?? [];
        var configurationCodecs = codecs ?? [];
        using var verification = await PostgreSqlReuseVerificationScopes.VerifyAsync(contexts, outputContracts, configurationCodecs,
            reuseVerifiers ?? [], admission, key.DeploymentId, key.Generation, token, key.OperationId, request.AttemptId);
        if (verification.Status != ResourceReuseValidationStatus.Confirmed) return Refused();

        try
        {
            await using var catalog = await contexts.CreateDbContextAsync(token);
            await using var transaction = await catalog.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
            await DurableAggregateCompletion.LockAsync(catalog, deployment, token);
            var original = await DecisionQuery(catalog, key, request.AttemptId).SingleOrDefaultAsync(token);
            if (original is not null)
                return await CompletedReceiptAsync(catalog, key, original, token) is { } receipt
                    ? ProvisionRecovery.Replayed(request, receipt) : Refused();
            var accepted = await PostgreSqlExternalOperationOutputs.AcceptedAsync(catalog, key, token);
            if (accepted is null || !Matches(target, accepted) ||
                !await catalog.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == deployment &&
                    row.EnvironmentRecordId == Guid.Parse(request.Environment.ToString()) && row.DesiredGeneration == generation, token) ||
                !await PostgreSqlDeploymentExecutionAdmission.AllowsMutationAsync(catalog, deployment, generation, token) ||
                !await PostgreSqlReuseVerificationScopes.BeforeAsync(catalog, deployment, generation, key.OperationId,
                    PostgreSqlReuseVerificationScopes.Transition.Completion, token, request.AttemptId, verification))
                return Refused();
            var current = await DurableOperationTransitions.Operation(catalog, key).AsNoTracking().SingleOrDefaultAsync(token);
            if (current is null || !SameAttempt(current, target.Attempt) ||
                !await HasAttemptAsync(catalog, current, target.Attempt, token)) return Refused();

            var retry = request.Basis == ProvisionRecoveryBasis.RetryAuthorized;
            var legacy = request.Basis == ProvisionRecoveryBasis.OperatorAccepted && observation.Output is null &&
                ProvisionRecovery.IsOutputlessPostgreSql(accepted.Graph, accepted.Node);
            if (!DecisionAllowed(request, observation, accepted.Node, legacy) ||
                !await CurrentAuthorityAsync(catalog, deployment, generation, accepted, token)) return Refused();
            if (!retry && !legacy)
            {
                var pending = new DurableAggregateCompletion.PendingResult(key, request.AttemptId, observation.Output) { Recovery = true };
                var evidence = await DurableAggregateCompletion.InspectPublicationAsync(catalog, pending, outputContracts, configurationCodecs, token);
                if (evidence?.Candidate is null || !await DurableAggregateCompletion.CheckCredentialMetadataAsync(catalog, evidence, token))
                    return Refused();
            }

            if (current.State == nameof(DurableOperationState.Dispatching) &&
                (DeploymentExecutionScope.Current is null ||
                 !await DurableOperationTransitions.RecoverAsync(catalog, key, at, token, verification)))
                return Refused();

            var writable = DurableOperationTransitions.Operation(catalog, key).Where(row =>
                row.State == nameof(DurableOperationState.NeedsAttention) &&
                row.ReasonCode == nameof(DurableOperationReason.UncertainAfterDispatch) &&
                row.CurrentAttemptId == request.AttemptId && row.AttemptNumber == target.Attempt.AttemptNumber &&
                row.DispatchedAt == target.Attempt.DispatchedAt && row.FinalizedAt != null);
            var changed = retry
                ? await writable.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.State, nameof(DurableOperationState.Pending))
                    .SetProperty(row => row.ReasonCode, (string?)null).SetProperty(row => row.DispatchedAt, (DateTimeOffset?)null)
                    .SetProperty(row => row.FinalizedAt, (DateTimeOffset?)null).SetProperty(row => row.UpdatedAt, at), token)
                : await writable.ExecuteUpdateAsync(setters => setters.SetProperty(row => row.State, nameof(DurableOperationState.Succeeded))
                    .SetProperty(row => row.ReasonCode, (string?)null).SetProperty(row => row.UpdatedAt, at), token);
            if (changed != 1) return Refused();

            var row = new ProvisionRecoveryDecisionRow
            {
                Id = Guid.CreateVersion7(),
                DeploymentId = deployment,
                Generation = generation,
                OperationId = operation,
                AttemptId = request.AttemptId,
                AttemptNumber = target.Attempt.AttemptNumber,
                AttemptOutcome = nameof(DurableAttemptOutcome.Uncertain),
                Reason = request.Basis.ToString(),
                ObservationId = request.ObservationId,
                Target = observation.Target,
                Acknowledged = request.Acknowledged,
                Note = request.Note,
                TechnicalActor = request.Actor,
                DecidedAt = at,
                OperationState = retry ? nameof(DurableOperationState.Pending) : nameof(DurableOperationState.Succeeded),
                OutputFingerprint = observation.Output is { } output ? ResourcesReadyCheckpointCodec.Hash(output.Payload) : null,
                AppliedGeneration = legacy ? generation : null
            };
            catalog.ProvisionRecoveryDecisions.Add(row);
            if (!retry && observation.Output is { } recovered)
                catalog.OperationOutputs.Add(new()
                {
                    DeploymentId = deployment,
                    Generation = generation,
                    OperationId = operation,
                    Contract = recovered.Contract,
                    Key = recovered.Key,
                    Payload = recovered.Payload
                });
            await catalog.SaveChangesAsync(token);
            if (legacy && await DurableAggregateCompletion.TryAdvanceAsync(catalog, deployment, generation, token) is null) return Refused();
            if (!legacy && !retry)
                await PostgreSqlReuseVerificationScopes.UpdatedAsync(catalog, key, token, verification: verification);
            token.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None);
            return new(ProvisionRecoveryStatus.Recorded, Receipt: ToReceipt(key, row));
        }
        catch (Exception error) when (error is DbUpdateException or NpgsqlException or IOException or InvalidOperationException)
        {
            // Reread only the immutable decision after a possible lost acknowledgement.
            if (await FindAsync(key, request.AttemptId, CancellationToken.None) is { } receipt)
                return ProvisionRecovery.Replayed(request, receipt);
            throw new InvalidOperationException("Recovery decision could not be persisted.");
        }
    }

    private static bool Matches(ProvisionRecoveryTarget target, AcceptedOperationSnapshot accepted) =>
        accepted.Node.Action == target.Accepted.Node.Action && accepted.Node.Input == target.Accepted.Node.Input &&
        accepted.Node.References == target.Accepted.Node.References && accepted.Inputs.Environment == target.Accepted.Inputs.Environment &&
        accepted.Inputs.Revision == target.Accepted.Inputs.Revision;

    private static bool SameAttempt(DurableOperationRow current, DurableOperationAttempt attempt) =>
        current.CurrentAttemptId == attempt.AttemptId && current.AttemptNumber == attempt.AttemptNumber &&
        current.DispatchedAt is not null && current.DispatchedAt == attempt.DispatchedAt && current.FinalizedAt == attempt.FinishedAt &&
        (current.State == nameof(DurableOperationState.Dispatching) && attempt.Outcome is null && attempt.FinishedAt is null ||
         current.State == nameof(DurableOperationState.NeedsAttention) && current.ReasonCode == nameof(DurableOperationReason.UncertainAfterDispatch) &&
         attempt.Outcome == DurableAttemptOutcome.Uncertain && attempt.FinishedAt is not null);

    private static Task<bool> HasAttemptAsync(ManifestCatalogDbContext catalog, DurableOperationRow current,
        DurableOperationAttempt attempt, CancellationToken token) =>
        catalog.DurableOperationAttempts.AsNoTracking().AnyAsync(row => row.DeploymentId == current.DeploymentId &&
            row.Generation == current.Generation && row.OperationId == current.OperationId && row.AttemptId == attempt.AttemptId &&
            row.AttemptNumber == attempt.AttemptNumber && row.DispatchedAt == attempt.DispatchedAt &&
            row.FinishedAt == attempt.FinishedAt && row.Outcome == (attempt.Outcome == null ? null : nameof(DurableAttemptOutcome.Uncertain)), token);

    private static bool DecisionAllowed(ProvisionRecoveryRequest request, ProvisionObservation observation, DurableOperationNode node, bool legacy) =>
        node.Action.Admission.Mode == ResourceAcquisitionMode.Provision && !GeneratedCredentialContracts.IsProducer(node) &&
        (request.Basis switch
        {
            ProvisionRecoveryBasis.RetryAuthorized => observation is { State: ProvisionObservationState.Absent, RetrySafe: true, Output: null },
            ProvisionRecoveryBasis.OperatorAccepted => observation.State == ProvisionObservationState.Exists && request.Acknowledged &&
                (!node.RequiresExternalOutput || observation.Output is not null || legacy),
            ProvisionRecoveryBasis.ProviderConfirmed => observation.State == ProvisionObservationState.Confirmed &&
                (!node.RequiresExternalOutput || observation.Output is not null),
            _ => false
        });

    private static async Task<bool> CurrentAuthorityAsync(ManifestCatalogDbContext catalog, Guid deployment, long generation,
        AcceptedOperationSnapshot accepted, CancellationToken token)
    {
        var management = await catalog.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(row =>
            row.Deployment == deployment && row.Resource == accepted.Node.ResourceId.Value, token);
        if (management is null || management.SourceGeneration != generation ||
            !ResourceContinuity.HasAcquisitionAuthority(management, accepted.Inputs)) return false;
        var instance = Guid.Parse(accepted.Provider.Instance.ToString());
        var environment = Guid.Parse(accepted.Inputs.Environment.ToString());
        var revision = accepted.Provider.Configuration.Value;
        var pin = await ResourceProviderDispatch.ReadPinnedProviderAsync(catalog, instance, environment, revision, token);
        var key = accepted.Node.Action.Admission;
        if (pin?.Revision is not { } exact || exact.ImplementationId != key.ImplementationId.Value ||
            exact.ConfigurationShapeId != key.ConfigurationContract.Value || pin.Owner.ProviderKindId != key.ProviderKind.Value)
            return false;
        return !await catalog.ProviderRevisionSecretRefs.AsNoTracking().AnyAsync(reference =>
            reference.ProviderInstanceId == instance && reference.RevisionNumber == revision &&
            (reference.EnvironmentRecordId != environment ||
             !catalog.SecretVersions.Any(version => version.Id == reference.SecretVersionId && version.SecretId == reference.SecretId &&
                catalog.SecretPayloads.Any(payload => payload.SecretVersionId == version.Id)) ||
             catalog.SharedCredentialBindings.Any(binding => binding.ProviderInstanceId == instance &&
                binding.RevisionNumber == revision && binding.Slot == reference.Slot && binding.Use == nameof(SharedCredentialUse.SystemAccess) &&
                catalog.SharedCredentialRevocations.Any(revocation => revocation.ProviderInstanceId == instance &&
                    revocation.RevisionNumber == revision && revocation.Slot == binding.Slot))), token);
    }

    private static async Task<ProvisionRecoveryReceipt?> CompletedReceiptAsync(ManifestCatalogDbContext catalog,
        DurableOperationKey key, ProvisionRecoveryDecisionRow row, CancellationToken token)
    {
        // Only a standalone outputless assignment records Applied in the decision transaction.
        // Its immutable decision is insufficient if the aggregate completion proof is unavailable.
        if (row.AppliedGeneration is { } applied && (applied != row.Generation ||
            !await DurableAggregateCompletion.HasProofAsync(catalog, row.DeploymentId, row.Generation, token))) return null;
        return ToReceipt(key, row);
    }

    private static ProvisionRecoveryReceipt ToReceipt(DurableOperationKey key, ProvisionRecoveryDecisionRow row) =>
        new(row.Id, key, row.AttemptId, row.Reason == ProvisionRecoveryEvidence.LegacyAssignmentReason
            ? ProvisionRecoveryBasis.OperatorAccepted : Enum.Parse<ProvisionRecoveryBasis>(row.Reason),
            row.ObservationId ?? string.Empty, row.Target, row.TechnicalActor, row.DecidedAt, row.AppliedGeneration);

    private static ProvisionRecoveryResult Refused() => new(ProvisionRecoveryStatus.Rejected);
}

public static class PostgreSqlProvisionRecoveryJournalServiceCollectionExtensions
{
    public static IServiceCollection AddPostgreSqlProvisionRecoveryJournal(this IServiceCollection services)
    {
        services.TryAddSingleton<IProvisionRecoveryJournal, PostgreSqlProvisionRecoveryJournal>();
        return services;
    }
}
