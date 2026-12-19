using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlDurableDeploymentPlanner
{
    internal sealed record RequestCredential(Guid Id, Guid Request, Guid Environment, Guid Application, string Resource,
        Guid Secret, Guid Version, Guid? ConfirmedReceipt, Guid? CandidatePlan, string? InputSlot);
    internal static Task<RequestCredential?> ReadRequestCredentialAsync(ManifestCatalogDbContext db, Guid id, CancellationToken token) =>
        db.ProtectedApplicationCredentials.AsNoTracking().Where(x => x.Id == id).Select(x => new RequestCredential(x.Id, x.Request,
            x.Environment, x.Application, x.Resource, x.Secret, x.Version, x.ConfirmedReceipt, x.CandidatePlan, x.InputSlot)).SingleOrDefaultAsync(token);
}
