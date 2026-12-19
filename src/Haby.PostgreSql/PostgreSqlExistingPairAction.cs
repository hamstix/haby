using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Haby.PostgreSql;

public interface IPostgreSqlExistingPairFaultHooks
{
    ValueTask AfterMarkerAsync(int confirmedMarkers, CancellationToken token) => ValueTask.CompletedTask;
    ValueTask AfterVerificationAsync(CancellationToken token) => ValueTask.CompletedTask;
    ValueTask AfterReuseVerificationAsync(CancellationToken token) => ValueTask.CompletedTask;
    ValueTask AfterAcceptanceAsync(CancellationToken token) => ValueTask.CompletedTask;
}
public sealed class NullPostgreSqlExistingPairFaultHooks : IPostgreSqlExistingPairFaultHooks;

/// <summary>Both import nodes coordinate one read-only verification and one atomic catalog acceptance.
/// An interrupted dispatched import reuses its exact open attempts; Provision remains non-replayable.</summary>
public sealed class PostgreSqlExistingPairAction(ResourceTypeId type, IDurableOperationJournal journal, IExternalOperationOutputs outputs,
    IResourceObservationAcceptance acceptance, PostgreSqlExistingPairVerifier verifier, IProviderConfigurationStore providers,
    IPostgreSqlExistingPairFaultHooks hooks, TimeProvider clock, ResourceAcquisitionMode mode) : IReadOnlyResourceObservationHandler
{
    public DurableActionExecutionKey Key => type == PostgreSqlDatabaseContract.Id ? PostgreSqlExistingPairContracts.DatabaseFor(mode) : PostgreSqlExistingPairContracts.LoginFor(mode);
    public bool RequiresExternalOutput => true;
    public ExternalOperationOutputIdentity OutputIdentity => type == PostgreSqlDatabaseContract.Id
        ? new(PostgreSqlDatabaseOutputContract.Contract, PostgreSqlDatabaseOutputContract.Key)
        : new(PostgreSqlApplicationConnectionContract.Contract, PostgreSqlApplicationConnectionContract.Key);
    public bool Supports(DurableOperationNode node) => node.Action == Key && PostgreSqlExistingPairContracts.Decode(node) is not null;

    public async ValueTask<DurableExecutionResult> ExecuteAsync(DurableOperation operation, CancellationToken cancellationToken)
    {
        var accepted = await outputs.FindAcceptedAsync(operation.Key, cancellationToken);
        if (accepted is null || PostgreSqlExistingPairAdmission.Prepare(accepted.Inputs) is not { } input ||
            PostgreSqlExistingPairContracts.Decode(accepted.Node) != input)
            return new(DurableExecutionOutcome.InputUnavailable, operation);
        if (await acceptance.FindAsync(operation.Key, cancellationToken) is not null) return await Observed(DurableExecutionOutcome.Succeeded, operation.Key);
        var group = accepted.ObservationGroup;
        var members = group is null ? [] : accepted.Nodes.Where(x => group.Operations.Contains(x.Id)).ToArray();
        if (group?.Mode != mode || members.Length != 2 || members.Any(x => PostgreSqlExistingPairContracts.Decode(x) != input))
            return new(DurableExecutionOutcome.InputUnavailable, operation);
        var attempts = new Dictionary<OperationId, Guid>();
        var markers = 0;
        foreach (var node in members)
        {
            var key = operation.Key with { OperationId = node.Id };
            var (attemptId, failure) = await ResourceObservationAttempt.PrepareAsync(journal, key, clock, cancellationToken);
            if (attemptId is not { } attempt)
                return failure!.Outcome == DurableExecutionOutcome.InputUnavailable && failure.Operation is null
                    ? failure with { Operation = operation }
                    : failure;
            attempts.Add(node.Id, attempt);
            await hooks.AfterMarkerAsync(++markers, cancellationToken);
        }
        var verified = await verifier.VerifyAsync(accepted, cancellationToken);
        if (verified.Status != PostgreSqlExistingPairVerificationStatus.Confirmed || verified.Observation is null)
        {
            if (verified.Status == PostgreSqlExistingPairVerificationStatus.Conflict)
            {
                await ConflictAsync(operation.Key, attempts);
                return await Observed(DurableExecutionOutcome.Failed, operation.Key);
            }
            return await Observed(verified.Status == PostgreSqlExistingPairVerificationStatus.Connectivity
                ? DurableExecutionOutcome.RetryableFailure : DurableExecutionOutcome.InputUnavailable, operation.Key);
        }
        await hooks.AfterVerificationAsync(cancellationToken);
        var configuration = (await providers.FindRevisionAsync<PostgreSqlProviderConfiguration>(accepted.Inputs.Environment,
            accepted.Provider.Instance, accepted.Provider.Configuration, cancellationToken))?.Configuration;
        if (configuration is null) return await Observed(DurableExecutionOutcome.InputUnavailable, operation.Key);
        var confirmations = members.Select(node => new ObservationOperationConfirmation(operation.Key with { OperationId = node.Id }, attempts[node.Id],
            node.Action == PostgreSqlExistingPairContracts.DatabaseFor(mode)
                ? PostgreSqlDatabaseOutputContract.Encode(new(input.Pair.DatabaseName, input.Pair.DatabaseOid, input.Pair.PublicSchemaOid))
                : PostgreSqlApplicationConnectionContract.Encode(new(configuration.Host, configuration.Port, input.Pair.DatabaseName, input.Pair.Schema,
                    input.Pair.LoginName, PostgreSqlExistingPairContracts.Reference(input))))).ToArray();
        var result = await acceptance.CompleteAsync(new(confirmations,
            [new(new(accepted.Inputs.Environment, accepted.Inputs.Revision.ApplicationRecordId, ManifestLocalId.Create(input.Pair.LoginResource)),
                new(input.Staged, PostgreSqlExistingPairContracts.Reference(input)))],
            PostgreSqlExistingPairOutputContract.Reservations(accepted.Inputs, input.Pair), PostgreSqlExistingPairEvidence.Encode(verified.Observation)),
            clock.GetUtcNow(), cancellationToken);
        if (result.IsSuccess)
        {
            await hooks.AfterAcceptanceAsync(cancellationToken);
            return await Observed(DurableExecutionOutcome.Succeeded, operation.Key);
        }
        if (result.Status == ResourceObservationAcceptanceStatus.Conflict)
        {
            await ConflictAsync(operation.Key, attempts);
            return await Observed(DurableExecutionOutcome.Failed, operation.Key);
        }
        return await Observed(result.Status == ResourceObservationAcceptanceStatus.StorageUnavailable
            ? DurableExecutionOutcome.RetryableFailure : DurableExecutionOutcome.InputUnavailable, operation.Key);
    }

    private async Task ConflictAsync(DurableOperationKey key, IReadOnlyDictionary<OperationId, Guid> attempts)
    {
        foreach (var attempt in attempts)
            await journal.TryFinalizeFailureAsync(key with { OperationId = attempt.Key }, attempt.Value, DurableOperationState.Failed,
                DurableOperationReason.Conflict, clock.GetUtcNow(), CancellationToken.None);
    }
    private async ValueTask<DurableExecutionResult> Observed(DurableExecutionOutcome outcome, DurableOperationKey key) =>
        new(outcome, await journal.FindAsync(key, CancellationToken.None));
}

public static class PostgreSqlExistingPairServices
{
    public static IServiceCollection AddPostgreSqlExistingPairAcquisition(this IServiceCollection services)
    {
        services.TryAddSingleton<PostgreSqlExistingPairVerifier>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IResourceAcquisitionPreparer, PostgreSqlExistingPairPreparer>());
        services.TryAddSingleton<PrepareResourceAcquisition>();
        services.TryAddSingleton<IPostgreSqlExistingPairFaultHooks, NullPostgreSqlExistingPairFaultHooks>();
        services.TryAddEnumerable(ServiceDescriptor.Singleton<IDurableResourceReuseVerifier, PostgreSqlExistingPairReuseVerifier>());
        foreach (var mode in new[] { ResourceAcquisitionMode.Reference, ResourceAcquisitionMode.Adopt })
            foreach (var type in new[] { PostgreSqlDatabaseContract.Id, PostgreSqlApplicationLoginContract.Id })
            {
                services.AddSingleton<IDurableActionAdmissionHandler>(new PostgreSqlExistingPairAdmission(type, mode));
                services.AddSingleton<IDurableActionHandler>(p => new PostgreSqlExistingPairAction(type, p.GetRequiredService<IDurableOperationJournal>(),
                    p.GetRequiredService<IExternalOperationOutputs>(), p.GetRequiredService<IResourceObservationAcceptance>(), p.GetRequiredService<PostgreSqlExistingPairVerifier>(),
                    p.GetRequiredService<IProviderConfigurationStore>(), p.GetRequiredService<IPostgreSqlExistingPairFaultHooks>(), p.GetRequiredService<TimeProvider>(), mode));
                services.AddSingleton<IExternalOperationOutputContract>(p => new PostgreSqlExistingPairOutputContract(type,
                    p.GetRequiredService<PostgreSqlProviderConfigurationCodec>(), p.GetRequiredService<IApplicationCredentialReader>(), mode));
            }
        return services;
    }
}
