using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Haby.Persistence.PostgreSql;

internal sealed class PostgreSqlApplicationParameterAssignmentStore(IDbContextFactory<ManifestCatalogDbContext> contexts)
    : IApplicationParameterAssignmentStore
{
    public async ValueTask<ApplicationParameterAssignmentState?> FindAsync(EnvironmentRecordId environment, ApplicationRecordId application,
        CancellationToken token)
    {
        await using var catalog = await contexts.CreateDbContextAsync(token);
        var row = await Query(catalog, environment, application).AsNoTracking().SingleOrDefaultAsync(token);
        return row is null ? null : Rehydrate(row, application);
    }

    public async ValueTask<ApplicationParameterWriteResult> ChangeAsync(EnvironmentRecordId environment, ApplicationRecordId application,
        ApplicationParameterMutation mutation, AssignmentPrecondition precondition, AssignmentAudit audit, CancellationToken token)
    {
        if (audit.CheckedRevision is not { } revision || revision.ApplicationRecordId != application)
            throw new ArgumentException("The assignment audit requires an exact revision for the Application.", nameof(audit));
        try
        {
            await using var catalog = await contexts.CreateDbContextAsync(token);
            await using var transaction = await catalog.Database.BeginTransactionAsync(token);
            await LockAsync(catalog, environment, application, shared: false, token);
            var row = await Query(catalog, environment, application).SingleOrDefaultAsync(token);
            var current = row is null ? null : Rehydrate(row, application);
            var matches = precondition switch
            {
                AssignmentPrecondition.ExpectedAbsence => current is null,
                AssignmentPrecondition.ExpectedConcurrencyToken expected => current is not null && current.Token == expected.Token,
                _ => false
            };
            if (!matches) return new(ApplicationParameterStatus.Conflict);

            var values = mutation.ApplyTo(current?.Values ?? ImmutableDictionary<ApplicationParameterKey, ConfigurationValue>.Empty);
            if (row is null && values.Count == 0) return new(ApplicationParameterStatus.Unchanged);
            var snapshot = ApplicationParameterAssignmentCodec.Encode(values);
            if (snapshot is null) return new(ApplicationParameterStatus.InputTooLarge);

            var unchanged = row?.Snapshot == snapshot;
            ApplicationParameterWriteResult result;
            if (unchanged)
            {
                catalog.Entry(row!).Property(item => item.Token).IsModified = true;
                result = new(ApplicationParameterStatus.Unchanged, current!.Token, current.Audit);
            }
            else
            {
                var version = AssignmentToken.New();
                var utc = audit.ChangedAtUtc.ToUniversalTime();
                utc = utc.AddTicks(-(utc.Ticks % 10));
                if (row is null)
                {
                    row = new()
                    {
                        ApplicationRecordId = Guid.Parse(application.ToString()),
                        EnvironmentRecordId = Guid.Parse(environment.ToString()),
                        Snapshot = snapshot,
                        ActorId = audit.TechnicalActorId
                    };
                    catalog.ApplicationParameterAssignments.Add(row);
                }
                row.Token = version.Value;
                row.Snapshot = snapshot;
                row.ActorId = audit.TechnicalActorId;
                row.ChangedAtUtc = utc;
                row.CheckedRevisionNumber = revision.RevisionNumber.Value;
                result = new(current is null ? ApplicationParameterStatus.Created : ApplicationParameterStatus.Updated,
                    version, audit with { ChangedAtUtc = utc });
            }

            await catalog.SaveChangesAsync(token);
            token.ThrowIfCancellationRequested();
            await transaction.CommitAsync(CancellationToken.None);
            return result;
        }
        catch (DbUpdateConcurrencyException) { return new(ApplicationParameterStatus.Conflict); }
        catch (DbUpdateException error) when (error.InnerException is PostgresException
        { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_application_parameter_assignments" })
        { return new(ApplicationParameterStatus.Conflict); }
    }

    internal static async Task<ApplicationParameterAssignmentState?> ReadForPlanningAsync(ManifestCatalogDbContext catalog,
        EnvironmentRecordId environment, ApplicationRecordId application, CancellationToken token)
    {
        await LockAsync(catalog, environment, application, shared: true, token);
        var row = await Query(catalog, environment, application).AsNoTracking().SingleOrDefaultAsync(token);
        return row is null ? null : Rehydrate(row, application);
    }

    private static Task LockAsync(ManifestCatalogDbContext catalog, EnvironmentRecordId environment, ApplicationRecordId application,
        bool shared, CancellationToken token)
    {
        var key = $"haby-parameters:{environment}:{application}";
        return shared
            ? catalog.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock_shared(hashtextextended({key}, 0))", token)
            : catalog.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({key}, 0))", token);
    }

    private static IQueryable<ApplicationParameterAssignmentRow> Query(ManifestCatalogDbContext catalog,
        EnvironmentRecordId environment, ApplicationRecordId application)
    {
        var scopeId = Guid.Parse(environment.ToString());
        var appId = Guid.Parse(application.ToString());
        return catalog.ApplicationParameterAssignments.Where(row => row.EnvironmentRecordId == scopeId && row.ApplicationRecordId == appId);
    }

    internal static ApplicationParameterAssignmentState Rehydrate(ApplicationParameterAssignmentRow row, ApplicationRecordId application)
    {
        try
        {
            if (row.ActorId.Length is 0 or > 256 || row.ActorId.Any(char.IsControl) || row.ChangedAtUtc.Offset != TimeSpan.Zero)
                throw new InvalidDataException();
            var revision = ManifestRevisionRef.Create(application, ManifestRevisionNumber.Create(row.CheckedRevisionNumber));
            return new(ApplicationParameterAssignmentCodec.Decode(Encoding.UTF8.GetBytes(row.Snapshot)),
                AssignmentToken.Parse(row.Token.ToString()), new(row.ActorId, row.ChangedAtUtc, revision));
        }
        catch (Exception error) when (error is JsonException or ArgumentException or FormatException or InvalidDataException or InvalidOperationException or ConfigurationDocumentLimitException)
        { throw new InvalidDataException("Stored Application parameter assignments are invalid."); }
    }
}
