using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    // A validated pair can travel only down the one read-only nested ServiceAccount
    // dependency Load in the exact target-admission transaction.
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
                source.PlanId != Source.PlanId || source.ChangeSetId != Source.ChangeSetId || source.Fingerprint != Source.Fingerprint ||
                source.GraphJson != Source.GraphJson || source.ConfigurationJson != Source.ConfigurationJson ||
                source.ProviderInputsJson != Source.ProviderInputsJson || Confirmed.Count != 2)
                return null;
            foreach (var role in new[] { "deployment", "service" })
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
        bool adoptionAdmission = false, AdoptedPredecessors? predecessors = null, Guid? adoptionCheckpoint = null, PostResponseConfirmation? confirmation = null,
        IReadOnlyDictionary<string, string>? refreshedConfirmationReceipts = null)
    {
        if (graph.Acquisitions.WorkloadAdoption is not { } adoption)
        {
            if (handler.AdoptionEffectRole is not null) throw new InvalidDataException("Adoption action outside adoption generation.");
            return context;
        }
        var (member, index) = adoption.RequireMember(context.Subject);
        if (graph.AdoptionProof.Count != adoption.Members.Length)
            throw new InvalidDataException("Exact adoption proof unavailable.");
        var role = handler.AdoptionEffectRole ??
            (handler.EstablishesIdentity && adoption.Source == AdoptionConfigurationSource.HabyDelivery ? handler.AdoptionIdentityRole : null);
        if (role is null || handler.AdoptionEffectSource is { } sourceMode && sourceMode != adoption.Source ||
            role != "target" && !member.Objects.Any(x => x.Role == role))
            throw new InvalidDataException("Action is outside the frozen adoption inventory.");
        context = context with { Adoption = graph.AdoptionProof[index] };
        if (member.Objects.Any(x => x.Role == role && x.Action == AdoptionObjectAction.Adopt))
            return context;

        if (refreshedConfirmationReceipts is not null)
        {
            var required = role switch
            {
                "service-account" => new[] { "deployment", "service" },
                "target" => new[] { "deployment", "service", "service-account" },
                _ => throw new InvalidDataException("Post-response dependency role differs.")
            };
            if (historical || adoption.Source != AdoptionConfigurationSource.PreviousSource || adoption.Members.Length != 1 ||
                !IsDirectConfirmationRoster(member) || refreshedConfirmationReceipts.Count != required.Length ||
                required.Any(key => !refreshedConfirmationReceipts.TryGetValue(key, out var receipt) || string.IsNullOrEmpty(receipt)))
                throw new InvalidDataException("Post-response dependency roster differs.");
            return context with { AdoptionReceipts = refreshedConfirmationReceipts };
        }

        if (!historical && role == "service-account" && predecessors?.ForAccount(db, source, context) is { } validated)
            return context with { AdoptionReceipts = validated };

        var transaction = db.Database.CurrentTransaction;
        var canPass = adoptionAdmission && adoptionCheckpoint is not null && !historical && role == "target" && source.Generation == 1 &&
            adoption.Source == AdoptionConfigurationSource.PreviousSource && adoption.Members.Length == 1 &&
            IsDirectConfirmationRoster(member) && transaction?.GetDbTransaction().IsolationLevel == System.Data.IsolationLevel.RepeatableRead &&
            DeploymentExecutionScope.Current is { } execution && execution.DeploymentId == source.DeploymentId &&
            execution.Generation == source.Generation && PostgreSqlWorkloadSubmission.IsDeploymentLoad(execution);
        var confirmed = canPass ? new Dictionary<string, (Loaded Action, string Receipt)>(StringComparer.Ordinal) : null;

        // Every selected existing object across the generation is confirmed by its own
        // immutable journal receipt before any dependency or Pod-template effect.
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var target in adoption.Members)
        {
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(target.Component), ManifestLocalId.Create(target.Workload));
            foreach (var item in target.Objects.Where(x => x.Action == AdoptionObjectAction.Adopt))
            {
                var original = await RequireAdoptionReceiptAsync(db, source, subject, item.Role, adoption.Source, token, historical,
                    terminalCheckpoint: canPass ? adoptionCheckpoint : null);
                if (canPass) confirmation?.Dependencies.Add(original);
                if (context.Subject == subject)
                {
                    receipts.Add(item.Role, original.Receipt);
                    confirmed?.Add(item.Role, original);
                }
            }
        }
        if (role == "target")
            foreach (var dependency in member.Objects.Where(x => x.Action == AdoptionObjectAction.Create))
            {
                var subject = (ProviderInput.Workload)context.Subject;
                var handoff = confirmed is not null && dependency.Role == "service-account"
                    ? new AdoptedPredecessors(db, transaction!, source, subject, confirmed)
                    : null;
                var original = await RequireAdoptionReceiptAsync(db, source, subject, dependency.Role,
                    adoption.Source, token, historical, handoff, confirmation: canPass ? confirmation : null);
                if (canPass) confirmation?.Dependencies.Add(original);
                receipts.Add(dependency.Role, original.Receipt);
            }
        return context with { AdoptionReceipts = receipts };
    }

    private async Task<InternalActionContext> RetainedDeploymentDependenciesAsync(ManifestCatalogDbContext db,
        InternalActionContext current, CancellationToken token)
    {
        if (current.Update is not { } update ||
            update.Original.Inputs.Acquisitions.WorkloadAdoption is not { Source: AdoptionConfigurationSource.PreviousSource } adoption)
            return current;
        var id = Guid.Parse(current.Key.DeploymentId.ToString());
        var baseline = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == id &&
            x.Generation == update.Original.Key.Generation.Value, token);
        var graph = DurableOperationGraphCodec.Decode(baseline.GraphJson);
        var handler = await AdoptionSubmissionActionAsync(db, baseline, (ProviderInput.Workload)current.Subject, adoption.Source, "target", token);
        var original = await AdoptionContextAsync(db, baseline, graph, update.Original, handler, token, historical: true);
        return current with { Update = update with { Original = original } };
    }

    private async Task<(Loaded Action, string Receipt)> RequireAdoptionReceiptAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ProviderInput.Workload subject, string role, AdoptionConfigurationSource sourceMode, CancellationToken token, bool historical = false, AdoptedPredecessors? predecessors = null, Guid? terminalCheckpoint = null, PostResponseConfirmation? confirmation = null)
    {
        var handler = await AdoptionSubmissionActionAsync(db, source, subject, sourceMode, role, token);
        var contract = handler.Contract.Action;
        var rows = await db.ActionIntents.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId &&
            x.Generation == source.Generation && x.Component == subject.Component.Value && x.LocalId == subject.Id.Value &&
            x.ActionContract == contract).Take(2).ToArrayAsync(token);
        if (rows is not [var row]) throw new InvalidDataException("Adoption predecessor receipt unavailable.");
        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()), DeploymentGeneration.Create(source.Generation),
            OperationId.Create(row.OperationId));
        var loaded = !historical && terminalCheckpoint is { } checkpoint &&
            role is ("deployment" or "service") && !handler.EstablishesIdentity && !handler.RequiresInstallationIdentity &&
            !handler.RequiresRuntimePublication && !handler.RequiresPreparedConfiguration && !handler.UpdatesObject &&
            handler.RetainsIdentityFromRole is null
            ? await LoadTerminalAdoptedActionAsync(db, source, subject, handler, key, row, checkpoint, token)
            : historical ? await LoadReadAsync(db, key, token) : await LoadAsync(db, key, token, predecessors: predecessors, confirmation: confirmation);
        if (loaded.Operation.State != nameof(DurableOperationState.Succeeded))
            throw new InvalidDataException("Adoption predecessor has not confirmed.");
        var receipt = (await TerminalAsync(db, loaded, token)).Receipt!;
        if (historical) db.WaitReadinessReceipts?.RememberDependency(db, key);
        return (loaded, receipt);
    }

    // The target Load already established this exact source and checkpoint and will
    // validate full current Resource metadata in the same read-only RR snapshot.
    // These are the predecessor-specific obligations; no historical read is implied.
    private async Task<Loaded> LoadTerminalAdoptedActionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        ProviderInput.Workload subject, IInternalActionHandler handler, DurableOperationKey key, DurableActionIntentRow intent,
        Guid checkpoint, CancellationToken token)
    {
        RequireActionIntent(intent, source, checkpoint);
        if (Subject(intent) != subject)
            throw new InvalidDataException("Adoption predecessor subject mismatch.");
        var selected = await ContextAsync(db, source, key, subject, intent.ActionContract, intent.Marker, intent.ManagedIdentity,
            token, joinFrozen: DeploymentExecutionScope.Current?.ResourceHistory is not null);
        if (!ReferenceEquals(handler, selected.Handler))
            throw new InvalidDataException("Adoption predecessor handler mismatch.");
        await RefuseUnboundHistoryAsync(db, source.DeploymentId, token);
        var managed = await ManagedAsync(db, source, subject, selected.Context, selected.Handler, false, token);
        if (managed.Id != intent.ManagedIdentity)
            throw new InvalidDataException("Superseded Workload identity requires an explicitly initialized fresh catalog.");
        RequireActionContract(intent, selected.Context, selected.Handler);
        return new(intent, await ReadActionStateAsync(db, key, token), selected.Context, selected.Handler);
    }
}
