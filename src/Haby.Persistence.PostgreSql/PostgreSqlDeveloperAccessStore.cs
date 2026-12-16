using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed class PostgreSqlDeveloperAccessStore(IDbContextFactory<ManifestCatalogDbContext> contexts, TimeProvider clock) : IDeveloperAccessStore
{
    public async ValueTask<DeveloperAccessCreated?> CreateAsync(EnvironmentId environment, string actor, DateTimeOffset expiresAt, CancellationToken token)
    {
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        var now = Precision(clock.GetUtcNow());
        expiresAt = Precision(expiresAt);
        if (expiresAt <= now) throw new ArgumentException("Expiry must be a future UTC instant.");
        await using var db = await contexts.CreateDbContextAsync(token);
        var owner = await db.Environments.AsNoTracking().SingleOrDefaultAsync(x => x.EnvironmentId == environment.Value, token);
        if (owner is null) return null;
        var id = Guid.CreateVersion7();
        var credential = DeveloperCredential.Create(id);
        var row = new DeveloperAccessRow
        {
            Id = id,
            EnvironmentRecordId = owner.Id,
            CredentialHash = OperatorCredential.Hash(credential),
            Actor = actor,
            CreatedAt = now,
            ExpiresAt = expiresAt
        };
        db.DeveloperAccess.Add(row);
        await db.SaveChangesAsync(token);
        return new(Metadata(row, environment), credential);
    }

    public async ValueTask<DeveloperAccessGrant?> RevokeAsync(Guid id, string actor, CancellationToken token)
    {
        PostgreSqlDurableDeploymentPlanner.ValidateActor(actor);
        await using var db = await contexts.CreateDbContextAsync(token);
        var now = Precision(clock.GetUtcNow());
        await db.DeveloperAccess.Where(x => x.Id == id && x.RevokedAt == null)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.RevokedAt, now).SetProperty(x => x.RevokedBy, actor), token);
        var entry = await Entry(db, id, token);
        return entry is null ? null : Metadata(entry.Row, EnvironmentId.Create(entry.Environment));
    }

    public async ValueTask<DeveloperAccessGrant?> AuthorizeAsync(string credential, EnvironmentId environment, CancellationToken token)
    {
        if (!DeveloperCredential.TryIdentify(credential, out var id)) return null;
        await using var db = await contexts.CreateDbContextAsync(token);
        var entry = await Entry(db, id, token);
        return entry is not null && entry.Environment == environment.Value && entry.Row.RevokedAt is null &&
            entry.Row.ExpiresAt > clock.GetUtcNow() && OperatorCredential.Verify(credential, entry.Row.CredentialHash)
            ? Metadata(entry.Row, environment)
            : null;
    }

    private static Task<EntryData?> Entry(ManifestCatalogDbContext db, Guid id, CancellationToken token) =>
        (from row in db.DeveloperAccess.AsNoTracking()
         join environment in db.Environments.AsNoTracking() on row.EnvironmentRecordId equals environment.Id
         where row.Id == id
         select new EntryData(row, environment.EnvironmentId)).SingleOrDefaultAsync(token);

    private sealed record EntryData(DeveloperAccessRow Row, string Environment);
    private static DeveloperAccessGrant Metadata(DeveloperAccessRow row, EnvironmentId key) =>
        new(row.Id, EnvironmentRecordId.Parse(row.EnvironmentRecordId.ToString()), key, row.Actor, row.CreatedAt, row.ExpiresAt, row.RevokedAt, row.RevokedBy);
    private static DateTimeOffset Precision(DateTimeOffset value) => new(value.UtcTicks - value.UtcTicks % 10, TimeSpan.Zero);
}
