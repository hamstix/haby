using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Haby.Persistence.PostgreSql;

/// <summary>Protected audit query and atomic, compare-and-transition recovery commit.</summary>
public sealed partial class PostgreSqlDatabaseRecoveryJournal(IDbContextFactory<ManifestCatalogDbContext> contexts, IDurableOperationJournal operations,
    IEnumerable<IExternalOperationOutputContract>? contracts = null, IEnumerable<IProviderConfigurationCodec>? codecs = null,
    IEnumerable<IDurableResourceReuseVerifier>? reuseVerifiers = null, Func<DurableActionRegistry>? registry = null)
    : IPostgreSqlDatabaseRecoveryJournal, IProvisionRecoveryJournal
{
    public async ValueTask<PostgreSqlDatabaseRecoveryAudit?> FindDecisionAsync(DurableOperationKey key,
        Guid attemptId, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(key);
        await using var context = await contexts.CreateDbContextAsync(cancellationToken);
        var row = await DecisionQuery(context, key, attemptId).SingleOrDefaultAsync(cancellationToken);
        return row is null ? null : ToAudit(key, row);
    }

    public async ValueTask<PostgreSqlDatabaseAssignmentResult> TryAssignAsync(
        AssignExistingPostgreSqlDatabase command, DateTimeOffset at, CancellationToken token, string? observedTarget = null)
    {
        ArgumentNullException.ThrowIfNull(command);
        var key = command.Key;
        await using var catalog = await contexts.CreateDbContextAsync(token);
        var accepted = await PostgreSqlExternalOperationOutputs.AcceptedAsync(catalog, key, token);
        if (accepted is null || !ProvisionRecovery.IsOutputlessPostgreSql(accepted.Graph, accepted.Node) ||
            accepted.Inputs.Environment != command.Environment || !command.Acknowledged ||
            command.Reason != PostgreSqlRecoveryReason.OperatorAcceptedExistingDatabase ||
            !ProvisionRecovery.SafeText(command.Note, 512) || !ProvisionRecovery.SafeText(command.TechnicalActor, 256)) return Rejected();
        var existing = await DecisionQuery(catalog, key, command.ExpectedAttemptId).SingleOrDefaultAsync(token);
        if (existing is not null)
        {
            if (!await DurableAggregateCompletion.HasProofAsync(catalog, Guid.Parse(key.DeploymentId.ToString()), key.Generation.Value, token))
                return Rejected();
            return new(PostgreSqlDatabaseAssignmentOutcome.AlreadyAssigned, ToAudit(key, existing).Receipt);
        }
        if (observedTarget is null || !ProvisionRecovery.SafeText(observedTarget, 256)) return Rejected();
        var operation = await operations.FindAsync(key, token);
        if (operation is null || operation.AttemptId != command.ExpectedAttemptId ||
            (await operations.FindAttemptsAsync(key, token)).Where(attempt => attempt.AttemptId == command.ExpectedAttemptId).ToArray() is not [var attempt])
            return Rejected();
        var request = new ProvisionRecoveryRequest(key, command.Environment, command.ExpectedAttemptId,
            ResourcesReadyCheckpointCodec.Hash(observedTarget), ProvisionRecoveryBasis.OperatorAccepted, command.Acknowledged, command.Note, command.TechnicalActor);
        var result = await RecordAsync(request, new(operation, accepted.Project(catalog.ResourceProjection), attempt), new(ProvisionObservationState.Exists, observedTarget), at, token);
        return result.Receipt is not { } receipt ? Rejected() : new(
            result.Status == ProvisionRecoveryStatus.Recorded ? PostgreSqlDatabaseAssignmentOutcome.Assigned : PostgreSqlDatabaseAssignmentOutcome.AlreadyAssigned,
            new(receipt.Id, receipt.Key, receipt.AttemptId, PostgreSqlRecoveryReason.OperatorAcceptedExistingDatabase,
                receipt.Actor, receipt.DecidedAt, receipt.AppliedGeneration));
    }

    private static IQueryable<ProvisionRecoveryDecisionRow> DecisionQuery(
        ManifestCatalogDbContext context, DurableOperationKey key, Guid attemptId)
    {
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        return context.ProvisionRecoveryDecisions.AsNoTracking().Where(row =>
            row.DeploymentId == deployment && row.Generation == key.Generation.Value &&
            row.OperationId == key.OperationId.Value &&
            row.AttemptId == attemptId);
    }

    private static PostgreSqlDatabaseRecoveryAudit ToAudit(DurableOperationKey key,
        ProvisionRecoveryDecisionRow row) =>
        new(new PostgreSqlDatabaseRecoveryReceipt(row.Id, key, row.AttemptId,
                PostgreSqlRecoveryReason.OperatorAcceptedExistingDatabase, row.TechnicalActor, row.DecidedAt, row.AppliedGeneration),
            row.Acknowledged, row.Note);

    private static PostgreSqlDatabaseAssignmentResult Rejected() =>
        new(PostgreSqlDatabaseAssignmentOutcome.Rejected, null);
}

public static class PostgreSqlDatabaseRecoveryJournalServiceCollectionExtensions
{
    public static IServiceCollection AddPostgreSqlDatabaseRecoveryJournal(this IServiceCollection services)
    {
        services.TryAddSingleton<PostgreSqlDatabaseRecoveryJournal>();
        services.TryAddSingleton<IPostgreSqlDatabaseRecoveryJournal>(provider => provider.GetRequiredService<PostgreSqlDatabaseRecoveryJournal>());
        services.TryAddSingleton<IProvisionRecoveryJournal>(provider => provider.GetRequiredService<PostgreSqlDatabaseRecoveryJournal>());
        return services;
    }
}
