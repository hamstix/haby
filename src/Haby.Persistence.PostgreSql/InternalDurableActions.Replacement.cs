using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    // Reconstruct progress from the journal, never from a missing Kubernetes object.
    // No transaction or catalog lock crosses the following live observation.
    internal async Task<IReadOnlyDictionary<ProviderInput.Workload, ReplacementProgress>> ReplacementProgressAsync(
        WorkloadSubmitInvocation submission, bool requireDependencies, CancellationToken token)
    {
        var roster = submission.Graph.Acquisitions.WorkloadAdoption;
        if (roster is not { RequiresReplacement: true }) throw new InvalidDataException("Replacement roster missing.");
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        if (!await submission.HasCurrentAuthorityAsync(db, typedCodecs, token))
            throw new InvalidDataException("Replacement authority changed.");
        var source = await submission.RequireSourceAsync(db, token);
        var intents = await db.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId &&
            row.Generation == source.Generation).ToListAsync(token);
        var result = new Dictionary<ProviderInput.Workload, ReplacementProgress>();
        var pendingTarget = false;
        var anyTarget = false;
        var pendingDependency = false;
        foreach (var member in roster.Members)
        {
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
            var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
            InternalActionContext? context = null;
            var missingDependency = false;
            var dependencies = member.Objects.Where(x => WorkloadAdoptionAction.IsDependency(x.Role))
                .OrderBy(x => x.Action).Select(x => x.Role);
            foreach (var role in dependencies.Concat(WorkloadAdoptionAction.Replaces(member)
                ? new[] { WorkloadAdoptionAction.Delete, "target" } : ["target"]))
            {
                var handler = await AdoptionSubmissionActionAsync(db, source, subject, role, token, submission.Inputs);
                var intent = intents.SingleOrDefault(x => x.Component == member.Component && x.LocalId == member.Workload &&
                    x.ActionContract == handler.Contract.Action && x.ActionMember == WorkloadAdoptionAction.Member(role));
                var primary = role is "target" or WorkloadAdoptionAction.Delete;
                if (intent is null)
                {
                    if (primary) pendingTarget = true;
                    else missingDependency = pendingDependency = true;
                    continue;
                }
                anyTarget |= primary;
                if (primary && (pendingTarget || missingDependency) ||
                    context is not null && context.ManagedIdentity != intent.ManagedIdentity)
                    throw new InvalidDataException("Replacement history is not an exact prefix.");
                var receipt = await ReadSubmitDependencyAsync(db, source, submission, subject, role,
                    new Dictionary<string, string>(receipts), token, null);
                var key = new DurableOperationKey(submission.Accepted.DeploymentId, submission.Accepted.Generation, OperationId.Create(intent.OperationId));
                context = submission.Confirmed(key)?.Action.Context ?? throw new InvalidDataException("Unconfirmed replacement history.");
                receipts.Add(role, receipt);
                intents.Remove(intent);
            }
            if (requireDependencies && missingDependency) throw new InvalidDataException("Replacement dependency unavailable.");
            if (context is not null) result.Add(subject, new(context, receipts));
        }
        if (anyTarget && pendingDependency) throw new InvalidDataException("Incomplete replacement dependencies.");
        if (intents.Count != 0) throw new InvalidDataException("Unexpected replacement action.");
        return result;
    }
}
