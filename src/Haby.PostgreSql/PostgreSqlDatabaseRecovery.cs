using Haby.Application;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Haby.PostgreSql;

/// <summary>Read-only observation of one uncertain PostgreSQL Create.</summary>
public sealed class PostgreSqlDatabaseRecovery(IPostgreSqlDatabaseCreateTarget target) : IProvisionRecoveryHandler
{
    private readonly PostgreSqlDurableCreateInputResolver resolver = new();
    public DurableActionExecutionKey Key => PostgreSqlDatabaseCreateAction.RegistrationKey;
    public bool RequiresStandaloneOperation => true;
    public bool AllowsStandaloneOutputlessAcceptance => true;

    public async ValueTask<ProvisionObservation> InspectAsync(ProvisionRecoveryTarget request, CancellationToken token)
    {
        if (request.Accepted.Nodes is not [var only] || only.Id != request.Operation.Key.OperationId ||
            only.Dependencies.Count != 0 || only.OutputReferences.Count != 0)
            return new(ProvisionObservationState.Unknown);
        var shape = await resolver.ResolveAsync(request.Operation.Key, request.Operation, token);
        return shape.Input is { } input ? await ObserveDatabaseAsync(input, token) : new(ProvisionObservationState.Unknown);
    }

    private async ValueTask<ProvisionObservation> ObserveDatabaseAsync(PostgreSqlDatabaseCreateInput input,
        CancellationToken token)
    {
        try
        {
            var absence = await target.CheckDatabaseAbsentAsync(input, token);
            if (absence == PostgreSqlDatabaseAbsenceOutcome.Absent)
                return new(ProvisionObservationState.Absent, input.DatabaseName);
            if (absence != PostgreSqlDatabaseAbsenceOutcome.Present) return new(ProvisionObservationState.Unknown);
            var exact = await target.ReadDatabaseEvidenceAsync(input, token);
            // Catalog identity and current access establish compatibility, never the origin of CREATE.
            return exact is not null && exact.DatabaseName == input.DatabaseName
                ? new(ProvisionObservationState.Exists, $"{exact.DatabaseName}/{exact.DatabaseOid}/{exact.PublicSchemaOid}")
                : new(ProvisionObservationState.Unknown);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new(ProvisionObservationState.Unknown); }
    }


}

public static class PostgreSqlDatabaseRecoveryServiceCollectionExtensions
{
    public static IServiceCollection AddPostgreSqlDatabaseRecovery(this IServiceCollection services)
    {
        services.AddPostgreSqlDatabaseCreateTarget();
        services.TryAddSingleton<PostgreSqlDatabaseRecovery>();
        services.AddSingleton<IProvisionRecoveryHandler>(provider => provider.GetRequiredService<PostgreSqlDatabaseRecovery>());
        return services;
    }
}
