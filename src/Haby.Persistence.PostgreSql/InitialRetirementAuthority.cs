using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static class InitialRetirementAuthority
{
    internal static async Task<InitialRetirementInventory> CaptureAsync(ManifestCatalogDbContext db,
        DurablePlanningInputs inputs, DurableOperationGraph graph, ApplicationDeploymentRow? owner,
        IReadOnlyDictionary<ProviderInput.Workload, IReadOnlyList<ManifestLocalId>> selected, CancellationToken token)
    {
        var environment = Guid.Parse(inputs.Environment.ToString());
        var application = Guid.Parse(inputs.Revision.ApplicationRecordId.ToString());
        // These are contradictions to the accepted initial origin, not evidence inferred from empty tables.
        if (await db.ManagedWorkloads.AnyAsync(x => x.EnvironmentId == environment && x.ApplicationId == application, token) ||
            await db.ActionIntents.AnyAsync(x => x.SubjectKind == "Workload" && db.ApplicationDeployments.Any(g =>
                g.Id == x.DeploymentId && g.EnvironmentRecordId == environment && g.ApplicationRecordId == application), token))
            throw new InvalidDataException("Prior Workload ownership is not an initial retirement shape.");
        var prior = owner is null ? null : await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, token);
        if (owner is null ? graph.Baseline is not null : prior is null || owner.AppliedGeneration != owner.DesiredGeneration ||
            owner.EnvironmentRecordId != environment || owner.ApplicationRecordId != application ||
            graph.Baseline?.Generation != prior.Generation || graph.Baseline.Deployment.ToString() != owner.Id.ToString() ||
            graph.Baseline.Fingerprint != prior.Fingerprint)
            throw new InvalidDataException("Retirement baseline mismatch.");
        return new(new(2, prior is null ? "Initial" : "ResourceBaseline", prior, Targets(inputs, selected), [], []));
    }

    internal static InitialRetirementTarget[] Targets(DurablePlanningInputs inputs,
        IReadOnlyDictionary<ProviderInput.Workload, IReadOnlyList<ManifestLocalId>> selected) => selected.Select(pair =>
        {
            var exact = inputs.Providers.Entries[pair.Key];
            return new InitialRetirementTarget("Workload/" + pair.Key.Component.Value + "/" + pair.Key.Id.Value,
                inputs.Configuration!.Manifest.Spec.Components[pair.Key.Component].Workloads[pair.Key.Id].Type.Value,
                Guid.Parse(exact.Instance.ToString()), exact.Configuration.Value,
                ResourcesReadyCheckpointCodec.Hash(InternalPlacementInput.Decode(exact.Placement ?? throw new InvalidDataException("Exact Placement required.")).Declaration.Payload),
                pair.Value.Select(x => x.Value).Order(StringComparer.Ordinal).ToArray(), pair.Value.Count > 0);
        }).OrderBy(x => x.Subject, StringComparer.Ordinal).ToArray();

    internal static async Task ValidateAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        CancellationToken token)
    {
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        var inventory = graph.Retirement?.Document ?? throw new InvalidDataException("Frozen retirement authority required.");
        var initialGeneration = source.Generation == 1;
        if (!initialGeneration && inventory.Shape == "Initial" && InternalResourceStage.IsEmpty(source.Inputs(), graph))
        {
            var plan = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == source.PlanId, token);
            initialGeneration = plan is not null && await UnusedWorkloadReplacement.IsAcceptedAsync(db, source, plan, token);
        }
        if (inventory.ObsoleteObjects.Length != 0 || inventory.ObsoletePublications.Length != 0 ||
            inventory.ResourceOnly?.Generation != graph.Baseline?.Generation ||
            inventory.Shape == "Initial" && (!initialGeneration || !(InternalResourceStage.IsEmpty(source.Inputs(), graph) || InternalResourceStage.IsInitialWithResources(source.Inputs(), graph))) ||
            inventory.ResourceOnly is { } anchor && (source.Generation != anchor.Generation + 1 ||
                graph.Baseline?.Fingerprint != anchor.Fingerprint || graph.Baseline.Deployment.ToString() != source.DeploymentId.ToString()))
            throw new InvalidDataException("Unsupported or nonempty retirement inventory.");
        if (inventory.ResourceOnly is { } prior)
        {
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == source.DeploymentId, token);
            if (owner.EnvironmentRecordId != source.EnvironmentRecordId || owner.ApplicationRecordId != source.ApplicationRecordId)
                throw new InvalidDataException("Retirement owner differs.");
            if (owner.AppliedGeneration > source.Generation)
            {
                // Only a historical proof reader can reach this branch. It also checks the complete
                // original request, stage and terminal evidence, and cannot start another observation.
                _ = await AppliedMemberFacts.ReadRosterAsync(db, source, token);
            }
            else if (owner.AppliedGeneration == source.Generation)
            {
                // Publication sealed membership after the baseline check. Never reopen the superseded source.
                var current = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
                if (current is null || current.Source.Fingerprint != source.Fingerprint || current.Source.GraphJson != source.GraphJson)
                    throw new InvalidDataException("Current retirement completion provenance mismatch.");
            }
            else if (owner.AppliedGeneration != prior.Generation ||
                await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, token) != prior)
                throw new InvalidDataException("Retirement baseline provenance mismatch.");
        }
        var inputs = source.Inputs();
        var declared = inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>()
            .Select(x => "Workload/" + x.Component.Value + "/" + x.Id.Value).Order(StringComparer.Ordinal);
        if (!declared.SequenceEqual(inventory.Targets.Select(x => x.Subject))) throw new InvalidDataException("Retirement target coverage mismatch.");
    }

    internal static bool Same(InitialRetirementInventory left, InitialRetirementInventory right) => left.Fingerprint == right.Fingerprint;
}
