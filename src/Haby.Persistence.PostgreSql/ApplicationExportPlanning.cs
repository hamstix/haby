using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlExternalOperationOutputs
{
    internal async Task<ApplicationExportSource?> FindExportAsync(ManifestCatalogDbContext db, EnvironmentRecordId environment,
        NormalizedApplicationExportTarget target, CancellationToken token, bool requireCurrentUse = true)
    {
        var scope = Guid.Parse(environment.ToString());
        var owner = await (from application in db.Applications.AsNoTracking()
                           join deployment in db.ApplicationDeployments.AsNoTracking() on application.Id equals deployment.ApplicationRecordId
                           where application.ApplicationId == target.ApplicationId.Value && deployment.EnvironmentRecordId == scope
                           select deployment).SingleOrDefaultAsync(token);
        if (owner?.AppliedGeneration is not { } applied) return null;
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(
            row => row.DeploymentId == owner.Id && row.Generation == applied, token);
        if (source is null || source.EnvironmentRecordId != scope || source.ApplicationRecordId != owner.ApplicationRecordId ||
            source.Presence != nameof(DesiredPresence.Present)) return null;

        var inputs = source.Inputs();
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        graph.ValidateReferences(inputs);
        var spec = inputs.Providers.Declaration.Spec;
        if (DurableOperationGraphCodec.Fingerprint(inputs, graph) != source.Fingerprint ||
            !spec.Exports.TryGetValue(target.ExportRef, out var export) || export.Contract != target.Contract ||
            !spec.Resources.ContainsKey(export.ResourceRef)) return null;

        var association = await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(row =>
            row.Environment == scope && row.Application == owner.ApplicationRecordId && row.Deployment == owner.Id &&
            row.Resource == export.ResourceRef.Value &&
            (row.Authority == ResourceLifecycleAuthority.UseAndRetain || row.Authority == ResourceLifecycleAuthority.Provisioned), token);
        if (association is null || association.SourceGeneration > applied ||
            (association.SourceGeneration < applied && !graph.ReusedResources.Any(x =>
                x.Resource == export.ResourceRef && x.SourceGeneration == association.SourceGeneration && x.ManagementId == association.Id)))
            return null;

        var origin = association.SourceGeneration == applied ? source : await db.DeploymentGenerations.AsNoTracking().SingleAsync(
            row => row.DeploymentId == owner.Id && row.Generation == association.SourceGeneration, token);
        var producers = DurableOperationGraphCodec.Decode(origin.GraphJson).Nodes.Where(node => node.ResourceId == export.ResourceRef &&
            node.RequiredOutput?.Contract == target.Contract.Value).ToArray();
        if (producers is not [var producer] || producer.RequiredOutput is not { } identity) return null;
        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(owner.Id.ToString()), DeploymentGeneration.Create(origin.Generation), producer.Id);
        var outputRow = await OutputAsync(db, key, identity.Contract, identity.Key, token);
        var operation = await DurableOperationTransitions.Operation(db, key).AsNoTracking().SingleOrDefaultAsync(token);
        if (outputRow is null || operation?.CurrentAttemptId is not { } attempt) return null;
        var output = new ExternalOperationOutput(outputRow.Contract, outputRow.Key, outputRow.Payload);
        var accepted = await AcceptedAsync(db, key, token);
        if (accepted is null || accepted.Inputs.Environment != environment ||
            accepted.Inputs.Revision.ApplicationRecordId != inputs.Revision.ApplicationRecordId ||
            !ResourceContinuity.HasAcquisitionAuthority(association, accepted.Inputs) ||
            !await ConfirmAsync(db, key, attempt, output, token, validateAccepted: false, associationResource: export.ResourceRef)) return null;

        var contract = contracts.SingleOrDefault(x => x.Producer == producer.Action);
        var pin = inputs.Providers.Resource(export.ResourceRef);
        var projected = inputs.Configuration!.ConnectionFor(export.ResourceRef);
        var effective = projected is null ? output : projected.Apply(output);
        if (effective is null || projected?.Replacement is not null || !ResourceContinuity.SameProviderScope(accepted.Provider, pin)) return null;
        var historical = accepted.Project(db.ResourceProjection);
        var delivery = projected is null ? contract?.ExportApplicationDelivery(historical, output, export.AccessProfile) :
            contract?.ExportRefreshedApplicationDelivery(historical, output, effective, pin, export.AccessProfile);
        if (delivery is null || delivery.Environment != environment || delivery.Provider != pin.Instance ||
            delivery.Revision != pin.Configuration || delivery.Use != SharedCredentialUse.ApplicationDelivery ||
            requireCurrentUse && !await PostgreSqlConfigurationApplicationAuthorization.HasUseAsync(db, delivery, token))
            return null;

        var binding = new ApplicationExportSource(target.ApplicationId, target.ExportRef, target.Contract,
            export.AccessProfile, inputs.Revision, DeploymentGeneration.Create(applied), key, export.ResourceRef, producer.Action,
            identity.Key, attempt, association.Id, delivery, ApplicationExportSource.Fingerprint(output))
        { EffectivePayload = projected?.Effective.Payload };
        if (owner.DesiredGeneration != applied)
        {
            var pending = await db.DeploymentGenerations.AsNoTracking().SingleAsync(
                row => row.DeploymentId == owner.Id && row.Generation == owner.DesiredGeneration, token);
            if (pending.EnvironmentRecordId != scope || pending.ApplicationRecordId != owner.ApplicationRecordId ||
                pending.Presence != nameof(DesiredPresence.Present) ||
                !RetainsExport(pending.Inputs(), DurableOperationGraphCodec.Decode(pending.GraphJson), inputs, binding)) return null;
        }
        return binding;
    }

    internal static bool RetainsExport(DurablePlanningInputs proposed, DurableOperationGraph graph, DurablePlanningInputs applied,
        ApplicationExportSource source)
    {
        var spec = proposed.Providers.Declaration.Spec;
        var previous = applied.Providers.Declaration.Spec;
        if (!spec.Exports.TryGetValue(source.Export, out var export) || export.ResourceRef != source.Resource ||
            export.Contract != source.Contract || export.AccessProfile != source.AccessProfile ||
            !spec.Resources.TryGetValue(source.Resource, out var resource) ||
            !previous.Resources.TryGetValue(source.Resource, out var prior) ||
            resource.Type != prior.Type || resource.ProviderRef != prior.ProviderRef || resource.DeletionPolicy != prior.DeletionPolicy ||
            !resource.Properties.Equals(prior.Properties)) return false;
        var proposedProvider = proposed.Providers.Resource(source.Resource);
        var currentProvider = applied.Providers.Resource(source.Resource);
        if (proposedProvider != currentProvider && (!ResourceContinuity.SameProviderScope(currentProvider, proposedProvider) ||
            proposed.Configuration!.ConnectionFor(source.Resource) is not { Replacement: null } refreshed ||
            refreshed.OriginalFingerprint != source.OutputFingerprint || refreshed.Effective.Contract != source.Contract.Value ||
            refreshed.Effective.Key != source.OutputKey)) return false;
        return graph.ReusedResources.Any(reuse => reuse.Resource == source.Resource && reuse.ManagementId == source.Association &&
            reuse.SourceGeneration == source.Producer.Generation.Value);
    }
}


public sealed partial class PostgreSqlDurableDeploymentPlanner
{
    internal async Task<IReadOnlyList<ApplicationExportSource>?> CaptureExportsAsync(ManifestCatalogDbContext db,
        EnvironmentRecordId environment, NormalizedApplicationManifest consumer, CancellationToken token)
    {
        var sources = new List<ApplicationExportSource>();
        foreach (var target in ApplicationExportSource.Targets(consumer))
        {
            if (target.ApplicationId == consumer.ApplicationId || exportOutputs is null ||
                await exportOutputs.FindExportAsync(db, environment, target, token) is not { } source)
                return null;
            sources.Add(source);
        }
        if (sources.Count > 0)
        {
            var accepted = await ApplicationExportDependencies.ReadAsync(db, environment, token);
            if (ApplicationExportDependencies.ClosesCycle(consumer.ApplicationId, sources.Select(source => source.Owner),
                accepted.Select(use => (use.Consumer, use.Export.Owner)))) return null;
        }
        return sources.OrderBy(x => x.Owner.Value, StringComparer.Ordinal).ThenBy(x => x.Export.Value, StringComparer.Ordinal)
            .ThenBy(x => x.Contract.Value, StringComparer.Ordinal).ToArray();
    }
}
