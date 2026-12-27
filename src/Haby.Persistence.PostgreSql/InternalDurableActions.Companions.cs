using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    private static async Task RequireCompanionOriginAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, InternalActionContext context, CancellationToken token)
    {
        var update = context.CompanionUpdate ?? throw new InvalidDataException("Exact companion update unavailable.");
        if (update.Previous is not { } origin)
        {
            if (update.Transition != WorkloadCompanionTransition.Acquire) throw new InvalidDataException("Exact prior companion receipt unavailable.");
            return;
        }
        await RequireExactCompanionOriginAsync(db, source, context, update.Member, origin, token);
    }

    private static async Task RequireExactCompanionOriginAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, InternalActionContext context, string member, WorkloadUpdateObject origin, CancellationToken token)
    {
        var baselineGeneration = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document.BaselineGeneration
            ?? throw new InvalidDataException("Applied companion baseline required.");
        var baseline = await db.DeploymentGenerations.AsNoTracking().SingleAsync(item => item.DeploymentId == source.DeploymentId && item.Generation == baselineGeneration, token);
        var fact = (await AppliedMemberFacts.ReadAsync(db, baseline, token)).SingleOrDefault(item => item.ManagedWorkloadId == origin.ManagedIdentity && item.Role == origin.Role);
        if (fact is null || origin.Role != "adopted-" + member || fact.FactGeneration != origin.OriginGeneration || fact.OperationId != origin.OriginOperation ||
            fact.OutputContract != origin.Contract || fact.ObjectFormat != origin.Format || fact.Retired != origin.Retired)
            throw new InvalidDataException("Exact prior companion fact unavailable.");
        var action = await AppliedMemberFacts.ReadActionAsync(db, fact, token);
        var row = action.Intent;
        if (origin.OriginGeneration >= source.Generation || row.ActionMember != member || Subject(row) != context.Subject ||
            row.ProviderId.ToString() != context.Provider.Instance.ToString() || row.ConfigurationRevision != context.Provider.Configuration.Value || action.Output.Payload != origin.Payload)
            throw new InvalidDataException("Exact prior companion receipt unavailable.");
    }

    private static async Task RequireCurrentCompanionOriginAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, InternalActionContext context, CancellationToken token, bool observation = false)
    {
        await RequireCompanionOriginAsync(db, source, context, token);
        if (!observation) await RequireRetainedPublicationAuthorityAsync(db, source, token);
        var update = context.CompanionUpdate!;
        var role = "adopted-" + update.Member;
        var current = await db.ManagedObjectStates.AsNoTracking().SingleOrDefaultAsync(row => row.ManagedWorkloadId == context.ManagedIdentity && row.Role == role, token);
        if (update.Previous is not { } origin)
        {
            if (current is not null || await db.OwnedObjects.AnyAsync(row => row.ManagedWorkloadId == context.ManagedIdentity && row.Role == role, token))
                throw new InvalidDataException("Companion acquisition has an existing owner.");
            return;
        }
        if (current is not null)
        {
            if (current.DeploymentId != source.DeploymentId || current.Generation != origin.OriginGeneration || current.OperationId != origin.OriginOperation ||
                current.Contract != origin.Contract || current.Format != origin.Format || current.Payload != origin.Payload)
                throw new InvalidDataException("Current companion transition changed.");
            return;
        }
        var original = await db.OwnedObjects.AsNoTracking().SingleOrDefaultAsync(row => row.ManagedWorkloadId == context.ManagedIdentity && row.Role == origin.Role, token);
        if (original is null || original.DeploymentId != source.DeploymentId || original.Generation != origin.OriginGeneration || original.OperationId != origin.OriginOperation ||
            original.Contract != origin.Contract || original.Format != origin.Format || original.Payload != origin.Payload)
            throw new InvalidDataException("Original companion identity changed.");
    }

    private async Task<InternalActionContext> CompanionDependencyContextAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        InternalActionContext context, CancellationToken token, WorkloadSubmitInvocation? submission)
    {
        if (context.CompanionUpdate?.Dependencies is not { Length: > 0 } dependencies) return context;
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var dependency in dependencies)
        {
            if (dependency.Previous is { } prior)
            {
                await RequireExactCompanionOriginAsync(db, source, context, dependency.Member, prior, token);
                receipts.Add(dependency.Member, prior.Payload);
                continue;
            }
            var subject = (ProviderInput.Workload)context.Subject;
            var handler = await AdoptionSubmissionActionAsync(db, source, subject, dependency.Member, token);
            var intent = await db.ActionIntents.AsNoTracking().SingleAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation &&
                row.Component == subject.Component.Value && row.LocalId == subject.Id.Value && row.ActionContract == handler.Contract.Action && row.ActionMember == dependency.Member, token);
            var key = new DurableOperationKey(context.Key.DeploymentId, context.Key.Generation, OperationId.Create(intent.OperationId));
            var state = await ReadActionStateAsync(db, key, token);
            if (state.State != nameof(DurableOperationState.Succeeded)) throw new InvalidDataException("Named companion dependency unconfirmed.");
            var loaded = submission is null ? await LoadReadAsync(db, key, token) : await LoadSubmitIntentAsync(db, submission, source, key, intent, state, token);
            receipts.Add(dependency.Member, (await TerminalAsync(db, loaded, token)).Receipt!);
        }
        return context with { AdoptionReceipts = receipts };
    }

    private async Task<bool> CompanionsConfirmedAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token,
        WorkloadSubmitInvocation? submission = null) => await ReadConfirmedCompanionsAsync(db, source, token, submission) is not null;

    private async Task<List<(Loaded Action, string Receipt)>?> ReadConfirmedCompanionsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        CancellationToken token, WorkloadSubmitInvocation? submission = null)
    {
        var confirmed = new List<(Loaded Action, string Receipt)>();
        var members = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document.Members ?? [];
        foreach (var member in members)
            foreach (var companion in member.CompanionUpdates ?? [])
            {
                var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
                var handler = await AdoptionSubmissionActionAsync(db, source, subject, companion.Member, token);
                var intent = await db.ActionIntents.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation &&
                    row.Component == member.Component && row.LocalId == member.Workload && row.ActionContract == handler.Contract.Action && row.ActionMember == companion.Member, token);
                if (intent is null) return null;
                var key = new DurableOperationKey(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()), DeploymentGeneration.Create(source.Generation), OperationId.Create(intent.OperationId));
                var state = await ReadActionStateAsync(db, key, token);
                if (state.State != nameof(DurableOperationState.Succeeded)) return null;
                var loaded = submission is null ? await LoadReadAsync(db, key, token) : await LoadSubmitIntentAsync(db, submission, source, key, intent, state, token);
                confirmed.Add((loaded, (await TerminalAsync(db, loaded, token)).Receipt!));
            }
        return confirmed;
    }
    private async Task<bool> ObserveConfirmedCompanionsAsync(DeploymentGenerationRow source, int maximumCalls, int readTimeout, CancellationToken token)
    {
        if (DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document.Members.Any(member => member.CompanionUpdates is { Length: > 0 }) != true)
            return true;
        List<(Loaded Action, string Receipt)>? companions;
        await using (var db = await contexts.CreateDbContextAsync(token))
        {
            var current = await InternalGenerationAuthority.RequireStageReadAsync(db, source, token);
            await RequireRetainedPublicationAuthorityAsync(db, current, token);
            companions = await ReadConfirmedCompanionsAsync(db, current, token);
            if (companions is not null)
            {
                var scopes = new Dictionary<Guid, WorkloadCompanionScope>();
                for (var index = 0; index < companions.Count; index++)
                {
                    var (action, receipt) = companions[index];
                    if (!scopes.TryGetValue(action.Context.ManagedIdentity, out var scope))
                    {
                        scope = (await WithServiceScopeAsync(db, action, token, current, complete: true)).Context.CompanionScope!;
                        scopes.Add(action.Context.ManagedIdentity, scope);
                    }
                    companions[index] = (action with { Context = action.Context with { CompanionScope = scope } }, receipt);
                }
            }
        }
        if (companions is null) return false;
        var remaining = maximumCalls;
        foreach (var (action, receipt) in companions)
        {
            var calls = action.Handler.CompanionObservationCalls(action.Context);
            if (calls < 1 || calls > remaining) return false;
            remaining -= calls;
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
            budget.CancelAfter(TimeSpan.FromMilliseconds(readTimeout));
            var observed = await action.Handler.ObserveAsync(action.Context, action.Intent.Payload, budget.Token);
            if (observed.Outcome != InternalActionOutcome.Confirmed || observed.Receipt is null ||
                !action.Handler.ValidateReceipt(action.Context, action.Intent.Payload, observed.Receipt, true) ||
                action.Handler.ObjectConfirmation(action.Context, action.Intent.Payload, observed.Receipt)?.Identity !=
                    action.Handler.ObjectConfirmation(action.Context, action.Intent.Payload, receipt)?.Identity) return false;
        }
        return true;
    }
}
