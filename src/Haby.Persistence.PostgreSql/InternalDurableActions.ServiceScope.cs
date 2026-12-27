using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    // At dispatch the Applied roster is still authoritative, but earlier actions of
    // this same transition can already have replaced individual physical receipts.
    // Read only exact terminal actions, never recurse into companion preparation.
    private async Task<Loaded> WithServiceScopeAsync(ManifestCatalogDbContext db, Loaded loaded, CancellationToken token,
        DeploymentGenerationRow? source = null, bool complete = false, bool replay = false)
    {
        var context = loaded.Context;
        if (context.CompanionUpdate is not { } current) return loaded;
        var id = loaded.Intent.DeploymentId;
        var generation = loaded.Intent.Generation;
        source ??= await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == id && row.Generation == generation, token);
        var transition = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document
            ?? throw new InvalidDataException("Companion transition unavailable.");
        var managed = context.ManagedIdentity;
        var member = transition.Members.Single(item => item.ManagedIdentity == managed);
        var changes = member.CompanionUpdates ?? throw new InvalidDataException("Companion changes unavailable.");
        var position = Array.FindIndex(changes, item => item.Member == current.Member);
        if (context.Subject is not ProviderInput.Workload subject || subject.Component.Value != member.Component || subject.Id.Value != member.Workload ||
            !member.RetainsDeployment || position < 0 || !WorkloadCompanionUpdate.Same(current, changes[position]) ||
            transition.Applied is not { } prior || generation != transition.TargetGeneration || id != transition.Deployment)
            throw new InvalidDataException("Companion selection scope differs.");
        var applied = await db.ApplicationDeployments.AsNoTracking().Where(row => row.Id == id && row.DesiredGeneration == generation)
            .Select(row => row.AppliedGeneration).SingleAsync(token);
        if (applied != prior.Generation && !(complete && applied == generation)) throw new InvalidDataException("Companion baseline changed.");
        var baseline = applied == generation ? source :
            await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == id && row.Generation == prior.Generation, token);
        var roster = await AppliedMemberFacts.ReadRosterAsync(db, baseline, token);
        var primary = roster.Facts.Single(item => item.ManagedWorkloadId == managed && item.Role == AppliedMemberFacts.PrimaryRole);
        if (applied != generation && (baseline.PlanId != prior.Plan || baseline.Fingerprint != prior.Fingerprint ||
            roster.Anchor.Id != prior.Completion || roster.Anchor.EvidenceFingerprint != prior.CompletionHash) ||
            primary.OperationId != member.Operation || primary.FactGeneration != (member.OriginGeneration ?? prior.Generation) ||
            primary.AttemptId != member.Attempt || primary.ConfirmationId != member.Observation)
            throw new InvalidDataException("Applied companion origin changed.");

        const string prefix = "adopted-service:";
        var facts = roster.Facts.Where(item => item.ManagedWorkloadId == managed && item.Role.StartsWith(prefix, StringComparison.Ordinal)).ToArray();
        var boundary = complete ? changes.Length : position;
        if (replay)
        {
            // A successful member can be replayed while later siblings are still pending.
            // Admit only a contiguous prefix and validate each Service terminal below.
            var operations = changes.Select(item => "effect-" + WorkloadAdoptionAction.Request(subject, item.Member)).ToArray();
            var done = await db.DurableOperations.AsNoTracking().Where(row => row.DeploymentId == id && row.Generation == generation &&
                operations.Contains(row.OperationId) && row.State == nameof(DurableOperationState.Succeeded))
                .Select(row => row.OperationId).ToArrayAsync(token);
            boundary = operations.TakeWhile(done.Contains).Count();
            if (boundary <= position || boundary != done.Length) throw new InvalidDataException("Companion prefix differs.");
        }
        var earlier = changes.Take(boundary).Where(item => WorkloadAdoptionAction.Kind(item.Member) == "service" && applied != generation)
            .ToDictionary(item => "effect-" + WorkloadAdoptionAction.Request(subject, item.Member), StringComparer.Ordinal);
        var keys = facts.Select(item => (item.FactGeneration, item.OperationId)).Concat(earlier.Keys.Select(operation => (generation, operation))).ToArray();
        var actions = await AppliedMemberFacts.ReadSelectedActionsAsync(db, id, keys, token);
        var expected = new Dictionary<string, WorkloadUpdateObject>(StringComparer.Ordinal);
        foreach (var fact in facts)
        {
            var action = actions[(fact.FactGeneration, fact.OperationId)];
            AppliedMemberFacts.RequireFact(fact, action);
            var intent = action.Intent;
            RequireActionIntentShape(intent);
            if (Subject(intent) != subject || intent.ActionMember != fact.Role[8..] || intent.ProviderId != loaded.Intent.ProviderId ||
                intent.ConfigurationRevision != loaded.Intent.ConfigurationRevision || intent.PlacementId != loaded.Intent.PlacementId ||
                intent.Generation == baseline.Generation && intent.InputFingerprint != baseline.Fingerprint)
                throw new InvalidDataException("Applied Service origin differs.");
            expected.Add(fact.Role, new(managed, fact.Role, fact.OutputContract, fact.ObjectFormat, action.Output.Payload,
                fact.FactGeneration, fact.OperationId)
            { Retired = fact.Retired });
        }
        foreach (var (operation, change) in earlier)
        {
            var action = actions[(generation, operation)];
            var intent = action.Intent;
            RequireActionIntent(intent, source, loaded.Intent.CheckpointId);
            var role = "adopted-" + change.Member;
            if (intent.ManagedIdentity != managed || Subject(intent) != subject || intent.ActionMember != change.Member ||
                expected.GetValueOrDefault(role) != change.Previous || change.Dependencies is not null)
                throw new InvalidDataException("Earlier Service transition differs.");
            var handler = handlers.Single(item => item.Contract == new InternalActionContract(intent.SubjectContract, intent.ProviderKind,
                intent.ConfigurationContract, intent.Implementation, intent.ActionContract, intent.InputFormat, intent.OutputContract));
            var sibling = context with
            {
                Key = new(context.Key.DeploymentId, context.Key.Generation, OperationId.Create(operation)),
                ActionMember = change.Member,
                Marker = intent.Marker,
                CompanionUpdate = change,
                AdoptionReceipts = null
            };
            RequireActionContract(intent, sibling, handler);
            var check = handler.ObjectConfirmation(sibling, intent.Payload, action.Output.Payload);
            if (handler.AdoptionEffectRole != "service" || check is null || check.Role != role || check.Contract != action.Output.Contract ||
                check.Payload != action.Output.Payload) throw new InvalidDataException("Earlier Service receipt differs.");
            expected[role] = new(managed, role, check.Contract, check.Format, check.Payload, generation, operation)
            { Retired = change.Transition == WorkloadCompanionTransition.Retire };
        }
        var original = await db.OwnedObjects.AsNoTracking().Where(row => row.ManagedWorkloadId == managed && row.Role.StartsWith(prefix)).Take(1025).ToArrayAsync(token);
        var states = await db.ManagedObjectStates.AsNoTracking().Where(row => row.ManagedWorkloadId == managed && row.Role.StartsWith(prefix)).Take(1025).ToArrayAsync(token);
        var physical = original.ToDictionary(row => row.Role, row => new WorkloadUpdateObject(managed, row.Role, row.Contract, row.Format,
            row.Payload, row.Generation, row.OperationId), StringComparer.Ordinal);
        if (original.Length > 1024 || states.Length > 1024 || original.Any(row => row.DeploymentId != id) || states.Any(row => row.DeploymentId != id) ||
            !physical.Values.ToHashSet().SetEquals(transition.RetainedObjects.Where(item => item.ManagedIdentity == managed && item.Role.StartsWith(prefix, StringComparison.Ordinal))))
            throw new InvalidDataException("Original Service inventory differs.");
        foreach (var row in states)
            physical[row.Role] = new(managed, row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId);
        if (physical.Count != expected.Count || expected.Values.Any(item => physical.GetValueOrDefault(item.Role) != item with { Retired = false }))
            throw new InvalidDataException("Current Service inventory differs.");
        return loaded with { Context = context with { CompanionScope = new(expected.Values.Where(item => !item.Retired).ToArray(), changes[boundary..]) } };
    }
}
