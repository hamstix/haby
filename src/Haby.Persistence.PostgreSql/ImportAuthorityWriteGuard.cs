using Haby.Application;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class ManifestCatalogDbContext
{
    private readonly HashSet<(Guid Transaction, Guid Environment, Guid Application)> _importGates = [];
    internal void RecordImportGate(Guid transaction, Guid environment, Guid application) => _importGates.Add((transaction, environment, application));
    internal bool HoldsImportGate(Guid environment, Guid application) => Database.CurrentTransaction is { } transaction &&
        _importGates.Contains((transaction.TransactionId, environment, application));

    private async Task ValidateImportAuthorityWritesAsync(bool asynchronous, CancellationToken token)
    {
        if (ChangeTracker.Entries<ProtectedCredentialOwnerRow>().Any(x => x.State is EntityState.Modified or EntityState.Deleted) ||
            ChangeTracker.Entries<ResourceManagementHeadRow>().Any(x => x.State is EntityState.Modified or EntityState.Deleted))
            throw new InvalidOperationException("Current import authority requires guarded compare-and-swap.");
        foreach (var owner in ChangeTracker.Entries<ProtectedCredentialOwnerRow>().Where(x => x.State == EntityState.Added).Select(x => x.Entity))
        {
            if (!HoldsImportGate(owner.Environment, owner.Application)) throw new InvalidOperationException("Credential ownership requires its import gate.");
            var stageQuery = ProtectedApplicationCredentials.AsNoTracking().Where(x => x.Id == owner.Stage &&
                x.Request == owner.Request && x.Environment == owner.Environment && x.Application == owner.Application &&
                x.Resource == owner.Resource && x.ConfirmedReceipt == null).Select(x => x.CandidatePlan);
            var candidatePlan = asynchronous ? await stageQuery.SingleOrDefaultAsync(token) : stageQuery.SingleOrDefault();
            var accepted = candidatePlan is null ? null : ChangeTracker.Entries<DeploymentPlanCommitRow>()
                .SingleOrDefault(x => x.State == EntityState.Added && x.Entity.ChangeSetId == null && x.Entity.PlanId == candidatePlan)?.Entity;
            var generation = accepted is null ? null : ChangeTracker.Entries<DeploymentGenerationRow>().SingleOrDefault(x =>
                x.State == EntityState.Added && x.Entity.ChangeSetId == null && x.Entity.PlanId == accepted.PlanId &&
                x.Entity.DeploymentId == accepted.DeploymentId && x.Entity.Generation == accepted.Generation &&
                x.Entity.EnvironmentRecordId == owner.Environment && x.Entity.ApplicationRecordId == owner.Application)?.Entity;
            if (generation is not null && generation.Inputs().Acquisitions.Resources.Any(x =>
                x.Mode == ResourceAcquisitionMode.ImportUseAndRetain && x.Resource.Value == owner.Resource &&
                x.ImportGroupId == owner.Request && x.Credential?.Id == owner.Stage)) continue;
            throw new InvalidOperationException("Credential ownership requires its exact newly accepted private Plan candidate.");
        }
        foreach (var head in ChangeTracker.Entries<ResourceManagementHeadRow>().Where(x => x.State == EntityState.Added).Select(x => x.Entity))
        {
            var history = ChangeTracker.Entries<ResourceManagementRow>().SingleOrDefault(x => x.State == EntityState.Added && x.Entity.Id == head.Management)?.Entity;
            var accepted = history is null ? null : ChangeTracker.Entries<DeploymentPlanCommitRow>().SingleOrDefault(x => x.State == EntityState.Added &&
                x.Entity.DeploymentId == history.Deployment && x.Entity.Generation == history.SourceGeneration)?.Entity;
            if (history is null || accepted is null || history.Environment != head.Environment || history.Application != head.Application ||
                history.Resource != head.Resource || history.Origin == ResourceOrigin.Imported && !HoldsImportGate(head.Environment, head.Application))
                throw new InvalidOperationException("Current Resource management requires its exact newly accepted history.");
        }
    }
}
