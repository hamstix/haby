using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    private async Task<InternalActionContext> AdoptionContextAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurableOperationGraph graph, InternalActionContext context, IInternalActionHandler handler, CancellationToken token, bool historical = false)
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

        // Every selected existing object across the generation is confirmed by its own
        // immutable journal receipt before any dependency or Pod-template effect.
        var receipts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var target in adoption.Members)
        {
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(target.Component), ManifestLocalId.Create(target.Workload));
            foreach (var item in target.Objects.Where(x => x.Action == AdoptionObjectAction.Adopt))
            {
                var (_, proof) = await RequireAdoptionReceiptAsync(db, source, subject, item.Role, adoption.Source, token, historical);
                if (context.Subject == subject) receipts.Add(item.Role, proof);
            }
        }
        if (role == "target")
            foreach (var dependency in member.Objects.Where(x => x.Action == AdoptionObjectAction.Create))
                receipts.Add(dependency.Role, (await RequireAdoptionReceiptAsync(db, source, (ProviderInput.Workload)context.Subject, dependency.Role, adoption.Source, token, historical)).Receipt);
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
        ProviderInput.Workload subject, string role, AdoptionConfigurationSource sourceMode, CancellationToken token, bool historical = false)
    {
        var handler = await AdoptionSubmissionActionAsync(db, source, subject, sourceMode, role, token);
        var contract = handler.Contract.Action;
        var rows = await db.ActionIntents.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId &&
            x.Generation == source.Generation && x.Component == subject.Component.Value && x.LocalId == subject.Id.Value &&
            x.ActionContract == contract).Take(2).ToArrayAsync(token);
        if (rows is not [var row]) throw new InvalidDataException("Adoption predecessor receipt unavailable.");
        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()), DeploymentGeneration.Create(source.Generation),
            OperationId.Create(row.OperationId));
        var loaded = historical ? await LoadReadAsync(db, key, token) : await LoadAsync(db, key, token);
        if (loaded.Operation.State != nameof(DurableOperationState.Succeeded))
            throw new InvalidDataException("Adoption predecessor has not confirmed.");
        return (loaded, (await TerminalAsync(db, loaded, token)).Receipt!);
    }
}
