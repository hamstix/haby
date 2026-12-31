using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    // An exact target validation can pass a checked Service receipt to its nested
    // ServiceAccount check within the same catalog snapshot.
    private sealed record AdoptedPredecessors(ManifestCatalogDbContext Database, IDbContextTransaction Transaction,
        DeploymentGenerationRow Source, ProviderInput.Workload Subject,
        IReadOnlyDictionary<string, (Loaded Action, string Receipt)> Confirmed)
    {
        internal IReadOnlyDictionary<string, string>? ForAccount(ManifestCatalogDbContext db, DeploymentGenerationRow source,
            InternalActionContext context)
        {
            if (!ReferenceEquals(db, Database) || !ReferenceEquals(db.Database.CurrentTransaction, Transaction) ||
                Transaction.GetDbTransaction().IsolationLevel != System.Data.IsolationLevel.RepeatableRead ||
                context.Subject != Subject || source.DeploymentId != Source.DeploymentId || source.Generation != Source.Generation ||
                source.PlanId != Source.PlanId || source.Fingerprint != Source.Fingerprint ||
                source.GraphJson != Source.GraphJson || source.ConfigurationJson != Source.ConfigurationJson ||
                source.ProviderInputsJson != Source.ProviderInputsJson || Confirmed.Count != 1)
                return null;
            foreach (var role in new[] { "service" })
            {
                if (!Confirmed.TryGetValue(role, out var original) || string.IsNullOrEmpty(original.Receipt) ||
                    original.Action.Handler.AdoptionEffectRole != role || original.Action.Context.Subject != Subject ||
                    original.Action.Context.Key.DeploymentId != context.Key.DeploymentId ||
                    original.Action.Context.Key.Generation != context.Key.Generation ||
                    original.Action.Context.ManagedIdentity != context.ManagedIdentity || original.Action.Context.Adoption != context.Adoption ||
                    original.Action.Operation.State != nameof(DurableOperationState.Succeeded) ||
                    original.Action.Operation.CurrentAttemptId is null || original.Action.Intent.Marker == Guid.Empty)
                    return null;
            }
            return Confirmed.ToDictionary(pair => pair.Key, pair => pair.Value.Receipt, StringComparer.Ordinal);
        }
    }

    private async Task<InternalActionContext> AdoptionContextAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurableOperationGraph graph, InternalActionContext context, IInternalActionHandler handler, CancellationToken token, bool historical = false,
        AdoptedPredecessors? predecessors = null, Guid? adoptionCheckpoint = null,
        IReadOnlyDictionary<string, string>? refreshedConfirmationReceipts = null, WorkloadSubmitInvocation? submission = null,
        IReadOnlyDictionary<string, string>? verifiedDependencies = null, SubmitDependencySource? dependencySource = null)
    {
        var addition = context.Subject is ProviderInput.Workload added
            ? ReleaseDependencies.For(graph.WorkloadUpdate?.Document.Release, added) : null;
        if (addition is not null)
        {
            if (graph.Acquisitions.WorkloadAdoption is not null || graph.AdoptionProof.Count != 0)
                throw new InvalidDataException("Release acquisition cannot share an initial roster.");
            context = context with
            {
                Inputs = context.Inputs with
                {
                    Acquisitions = new ResourceAcquisitionIntent(context.Inputs.Acquisitions.Resources, addition.Local)
                }
            };
        }
        if ((addition?.Local ?? graph.Acquisitions.WorkloadDependencies) is not { } adoption)
        {
            if (context.CompanionUpdate is not null) return await CompanionDependencyContextAsync(db, source, context, token, submission);
            if (handler.AdoptionEffectRole is not null || context.ActionMember.Length != 0) throw new InvalidDataException("Adoption action outside adoption generation.");
            return context;
        }
        var (member, index) = adoption.RequireMember(context.Subject);
        if (addition is null && graph.AdoptionProof.Count != adoption.Members.Length)
            throw new InvalidDataException("Exact adoption proof unavailable.");
        var role = context.ActionMember.Length != 0 ? context.ActionMember : handler.AdoptionEffectRole ??
            (handler.EstablishesIdentity ? handler.AdoptionIdentityRole : null);
        if (role is null || context.ActionMember.Length != 0 && (!WorkloadAdoptionAction.ValidRole(role) ||
            WorkloadAdoptionAction.Member(role) != role || WorkloadAdoptionAction.Kind(role) != handler.AdoptionEffectRole) ||
            role == WorkloadAdoptionAction.Delete && !WorkloadAdoptionAction.Replaces(member) ||
            role is not ("target" or WorkloadAdoptionAction.Delete) && (!WorkloadAdoptionAction.IsDependency(role) || !member.Objects.Any(x => x.Role == role)))
            throw new InvalidDataException("Action is outside the frozen adoption inventory.");
        context = context with { Adoption = addition?.Proof ?? graph.AdoptionProof[index] };
        if (member.Objects.Any(x => x.Role == role && x.Action == AdoptionObjectAction.Adopt))
            return context;

        if (submission is not null)
        {
            var submitReceipts = verifiedDependencies ?? await SubmitDependencyReceiptsAsync(db, source, submission,
                (ProviderInput.Workload)context.Subject, role, token, dependencySource);
            return context with { AdoptionReceipts = submitReceipts };
        }
        if (refreshedConfirmationReceipts is not null)
        {
            var required = role switch
            {
                "service-account" => new[] { "service" },
                "target" => new[] { "service", "service-account" },
                _ => throw new InvalidDataException("Rebound dependency role differs.")
            };
            if (adoption.Members.Length != 1 ||
                !IsDirectConfirmationRoster(member) || refreshedConfirmationReceipts.Count != required.Length ||
                required.Any(key => !refreshedConfirmationReceipts.TryGetValue(key, out var receipt) || string.IsNullOrEmpty(receipt)))
                throw new InvalidDataException("Rebound dependency roster differs.");
            return context with { AdoptionReceipts = refreshedConfirmationReceipts };
        }

        if (role == "service-account" && predecessors?.ForAccount(db, source, context) is { } validated)
            return context with { AdoptionReceipts = validated };

        var transaction = db.Database.CurrentTransaction;
        var canPass = historical && adoptionCheckpoint is not null && role == "target" && source.Generation == 1 &&
            adoption.Members.Length == 1 && IsDirectConfirmationRoster(member) &&
            transaction?.GetDbTransaction().IsolationLevel == System.Data.IsolationLevel.RepeatableRead;
        var confirmed = canPass ? new Dictionary<string, (Loaded Action, string Receipt)>(StringComparer.Ordinal) : null;

        // Every selected existing object across the generation is confirmed by its own
        // immutable journal receipt before any dependency or Pod-template effect.
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var target in addition?.Cohort ?? adoption.Members)
        {
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(target.Component), ManifestLocalId.Create(target.Workload));
            foreach (var item in target.Objects.Where(x => x.Action == AdoptionObjectAction.Adopt && WorkloadAdoptionAction.IsDependency(x.Role)))
            {
                var original = await RequireAdoptionReceiptAsync(db, source, subject, item.Role, token, historical,
                    terminalCheckpoint: canPass ? adoptionCheckpoint : null);
                if (context.Subject == subject)
                {
                    receipts.Add(item.Role, original.Receipt);
                    confirmed?.Add(item.Role, original);
                }
            }
        }
        if (role is "target" or WorkloadAdoptionAction.Delete)
            foreach (var dependency in member.Objects.Where(x => x.Action == AdoptionObjectAction.Create && WorkloadAdoptionAction.IsDependency(x.Role)))
            {
                var subject = (ProviderInput.Workload)context.Subject;
                var handoff = confirmed is not null && dependency.Role == "service-account"
                    ? new AdoptedPredecessors(db, transaction!, source, subject, confirmed)
                    : null;
                var original = await RequireAdoptionReceiptAsync(db, source, subject, dependency.Role,
                    token, historical, handoff, terminalCheckpoint: historical && handoff is not null ? adoptionCheckpoint : null);
                receipts.Add(dependency.Role, original.Receipt);
            }
        if (role == "target" && WorkloadAdoptionAction.Replaces(member))
        {
            var (removal, receipt) = await RequireAdoptionReceiptAsync(db, source,
                (ProviderInput.Workload)context.Subject, WorkloadAdoptionAction.Delete, token, historical);
            if (historical)
            {
                if (removal.Handler.AdoptionEffectRole != WorkloadAdoptionAction.Delete || removal.Context.Subject != context.Subject ||
                    removal.Context.ManagedIdentity != context.ManagedIdentity || removal.Context.Key.DeploymentId != context.Key.DeploymentId ||
                    removal.Context.Key.Generation != context.Key.Generation || string.IsNullOrWhiteSpace(receipt))
                    throw new InvalidDataException("Replacement deletion proof unavailable.");
                context = context with { ReplacementDeleteOperation = removal.Context.Key.OperationId };
            }
            receipts.Add(WorkloadAdoptionAction.Delete, receipt);
        }
        return context with { AdoptionReceipts = receipts };
    }

    private async Task<InternalActionContext> RetainedDeploymentDependenciesAsync(ManifestCatalogDbContext db,
        InternalActionContext current, CancellationToken token, WorkloadSubmitInvocation? submission)
    {
        if (current.Update is not { } update) return current;
        if (update.Original.ConfirmedFact is not null)
        {
            if (current.RetainedAdoption is null || update.CurrentCompanions is not null) return current;
            var deployment = Guid.Parse(current.Key.DeploymentId.ToString());
            var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment &&
                row.Generation == current.Key.Generation.Value, token);
            var baselineGeneration = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document.BaselineGeneration
                ?? throw new InvalidDataException("Applied legacy dependency baseline unavailable.");
            var applied = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Generation == baselineGeneration, token);
            return current with
            {
                AdoptionReceipts = await ReadLegacyDependencyReceiptsAsync(db, current,
                await AppliedMemberFacts.ReadAsync(db, applied, token), token)
            };
        }
        if (update.Original.Inputs.Acquisitions.WorkloadDependencies is null)
        {
            var nested = await RetainedDeploymentDependenciesAsync(db, update.Original, token, submission);
            return current with { Update = update with { Original = nested } };
        }
        var id = Guid.Parse(current.Key.DeploymentId.ToString());
        var baseline = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == id &&
            x.Generation == update.Original.Key.Generation.Value, token);
        var graph = DurableOperationGraphCodec.Decode(baseline.GraphJson);
        var handler = await AdoptionSubmissionActionAsync(db, baseline, (ProviderInput.Workload)current.Subject, "target", token);
        var dependencySource = submission is null ? null : await ReadSubmitDependencySourceAsync(db, baseline, graph, token);
        var original = await AdoptionContextAsync(db, baseline, graph, update.Original, handler, token, historical: true,
            submission: submission, dependencySource: dependencySource);
        return current with { Update = update with { Original = original } };
    }

    internal static async Task<IReadOnlyDictionary<string, string>> ReadLegacyDependencyReceiptsAsync(ManifestCatalogDbContext db,
        InternalActionContext current, IReadOnlyList<AppliedMemberFactRow> roster, CancellationToken token)
    {
        var deployment = Guid.Parse(current.Key.DeploymentId.ToString());
        var selection = current.RetainedAdoption ?? throw new InvalidDataException("Legacy dependency selection unavailable.");
        var expected = selection.Objects.Where(item => item.Role is not ("deployment" or "service-account")).Select(item => "adopted-" + item.Role).ToHashSet(StringComparer.Ordinal);
        if (expected.Any(role => WorkloadAdoptionAction.Member(role[8..]).Length != 0))
            throw new InvalidDataException("Legacy dependency selection unavailable.");
        var facts = roster.Where(fact => fact.ManagedWorkloadId == current.ManagedIdentity &&
            fact.Role.StartsWith("adopted-", StringComparison.Ordinal)).ToArray();
        if (facts.Any(fact => fact.Retired) || !expected.SetEquals(facts.Select(fact => fact.Role)))
            throw new InvalidDataException("Exact legacy dependency roster differs.");
        var owned = await db.OwnedObjects.AsNoTracking().Where(row => row.ManagedWorkloadId == current.ManagedIdentity && row.Role.StartsWith("adopted-")).Take(17).ToArrayAsync(token);
        var progress = await db.ManagedObjectStates.AsNoTracking().Where(row => row.ManagedWorkloadId == current.ManagedIdentity && row.Role.StartsWith("adopted-")).Take(17).ToArrayAsync(token);
        var objects = owned.Select(row => new WorkloadUpdateObject(row.ManagedWorkloadId, row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId)).ToDictionary(row => row.Role);
        foreach (var row in progress)
            objects[row.Role] = new(row.ManagedWorkloadId, row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId);
        if (owned.Any(row => row.DeploymentId != deployment) || progress.Any(row => row.DeploymentId != deployment) || !expected.SetEquals(objects.Keys))
            throw new InvalidDataException("Current legacy dependency roster differs.");
        var actions = await AppliedMemberFacts.ReadActionsAsync(db, facts, token);
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var fact in facts)
        {
            var saved = objects[fact.Role];
            var action = actions[(fact.ManagedWorkloadId, fact.Role)];
            if (saved.OriginGeneration != fact.FactGeneration || saved.OriginOperation != fact.OperationId ||
                saved.Contract != fact.OutputContract || saved.Format != fact.ObjectFormat || saved.Payload != action.Output.Payload ||
                action.Intent.ActionMember != "" || Subject(action.Intent) != current.Subject ||
                action.Intent.ProviderId.ToString() != current.Provider.Instance.ToString() || action.Intent.ConfigurationRevision != current.Provider.Configuration.Value)
                throw new InvalidDataException("Legacy dependency terminal fact differs.");
            receipts.Add(fact.Role[8..], action.Output.Payload);
        }
        return receipts;
    }

    private async Task<(Loaded Action, string Receipt)> RequireAdoptionReceiptAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ProviderInput.Workload subject, string role, CancellationToken token, bool historical = false, AdoptedPredecessors? predecessors = null, Guid? terminalCheckpoint = null)
    {
        var handler = await AdoptionSubmissionActionAsync(db, source, subject, role, token);
        var contract = handler.Contract.Action;
        var member = WorkloadAdoptionAction.Member(role);
        var rows = await db.ActionIntents.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId &&
            x.Generation == source.Generation && x.Component == subject.Component.Value && x.LocalId == subject.Id.Value &&
            x.ActionContract == contract && x.ActionMember == member).Take(2).ToArrayAsync(token);
        if (rows is not [var row]) throw new InvalidDataException("Adoption predecessor receipt unavailable.");
        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()), DeploymentGeneration.Create(source.Generation),
            OperationId.Create(row.OperationId));
        var canReadTerminal = !handler.UpdatesObject && !handler.RequiresRuntimePublication &&
            (role == "service" && !handler.EstablishesIdentity && !handler.RequiresInstallationIdentity && !handler.RequiresPreparedConfiguration ||
                role == "service-account" && historical && predecessors is not null);
        var loaded = canReadTerminal && terminalCheckpoint is { } checkpoint
            ? await LoadTerminalAdoptedActionAsync(db, source, subject, handler, key, row, checkpoint, token, historical, predecessors)
            : historical ? await LoadReadAsync(db, key, token) : await LoadAsync(db, key, token, predecessors: predecessors);
        if (loaded.Operation.State != nameof(DurableOperationState.Succeeded))
            throw new InvalidDataException("Adoption predecessor has not confirmed.");
        var receipt = (await TerminalAsync(db, loaded, token)).Receipt!;
        if (historical) db.WaitReadinessReceipts?.RememberDependency(db, key);
        return (loaded, receipt);
    }

    // The target already validated the exact source and checkpoint. It still validates
    // Resource evidence in this same RepeatableRead step. Check each predecessor's
    // own contract, managed identity, attempt and typed receipt against that snapshot.
    private async Task<Loaded> LoadTerminalAdoptedActionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ProviderInput.Workload subject, IInternalActionHandler handler, DurableOperationKey key, DurableActionIntentRow intent,
        Guid checkpoint, CancellationToken token, bool historical, AdoptedPredecessors? predecessors)
    {
        RequireActionIntent(intent, source, checkpoint);
        if (Subject(intent) != subject)
            throw new InvalidDataException("Adoption predecessor subject mismatch.");
        var selected = await ContextAsync(db, source, key, subject, intent.ActionContract, intent.Marker, intent.ManagedIdentity,
            token, completedRead: historical, joinFrozen: !historical && DeploymentExecutionScope.Current?.ResourceHistory is not null,
            predecessors: predecessors, actionMember: intent.ActionMember);
        if (!ReferenceEquals(handler, selected.Handler))
            throw new InvalidDataException("Adoption predecessor handler mismatch.");
        var managed = await ManagedAsync(db, source, subject, selected.Context, selected.Handler, false, token);
        if (managed.Id != intent.ManagedIdentity)
            throw new InvalidDataException("Superseded Workload identity requires an explicitly initialized fresh catalog.");
        if (handler.RequiresPreparedConfiguration && selected.Configuration is null)
            await (configurationPreparation ?? throw new InvalidDataException("Configuration authority required.")).RequireCompleteAsync(db, source, token, historical);
        RequireActionContract(intent, selected.Context, selected.Handler);
        return new(intent, await ReadActionStateAsync(db, key, token), selected.Context, selected.Handler);
    }
}
