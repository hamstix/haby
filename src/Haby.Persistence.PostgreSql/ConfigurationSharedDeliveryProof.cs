using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlExternalOperationOutputs
{
    // Metadata only: deliberately never invokes adapter ValidateAcceptedAsync, Provider I/O or SecretStore.
    internal async Task<Guid?> ConfirmSharedDeliveryAsync(ManifestCatalogDbContext db,
        ConfigurationDeliveryArtifact artifact, ConfigurationSharedCredentialUse use, CancellationToken token)
    {
        var target = artifact.Revision.Metadata.Target;
        var pin = use.Pin;
        var scope = use.Scope;
        var mode = pin.ProducerAction.Admission.Mode;
        if (pin.Component != target.Component || scope.Environment != artifact.Environment || scope.Use != SharedCredentialUse.ApplicationDelivery ||
            mode is not (ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Adopt or ResourceAcquisitionMode.Provision)) return null;
        if (use.Export is { } export)
        {
            if (!export.Delivery.Contains(scope) || export.Attempt != use.Attempt || !export.Matches(use.Output) ||
                export.Revision.ApplicationRecordId == artifact.Revision.Metadata.Revision.ApplicationRecordId ||
                await FindExportAsync(db, artifact.Environment, new(export.Owner, export.Export, export.Contract), token) is not { } current ||
                !export.SameConnection(current) && (!export.SameProducer(current) ||
                    export.EffectivePayload is null && current.EffectivePayload is null)) return null;
            return export.Association;
        }
        var deploymentId = Guid.Parse(target.Deployment.ToString());
        var attempt = await db.DurableOperationAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.AttemptId == use.Attempt &&
            x.DeploymentId == deploymentId && x.OperationId == pin.Producer.Value, token);
        if (attempt is null) return null;
        var targetSource = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x =>
            x.DeploymentId == deploymentId && x.Generation == target.Generation.Value, token);
        if (targetSource is null) return null;
        var targetInputs = targetSource.Inputs();
        var graph = DurableOperationGraphCodec.Decode(targetSource.GraphJson);
        var reuse = graph.ReusedResources.SingleOrDefault(x => x.Resource == pin.ResourceLocalId);
        // The saved target and original attempt select this Resource's source. Peer activity
        // is irrelevant to a previously materialized consumer; its own receipt/head is checked below.
        if (reuse is null ? attempt.Generation != target.Generation.Value ||
            !graph.Nodes.Any(x => x.Id == pin.Producer && x.ResourceId == pin.ResourceLocalId) :
            attempt.Generation != reuse.SourceGeneration) return null;
        var key = new DurableOperationKey(target.Deployment, DeploymentGeneration.Create(attempt.Generation), pin.Producer);
        var accepted = await AcceptedAsync(db, key, token);
        if (accepted is null || accepted.Inputs.Environment != artifact.Environment ||
            accepted.Inputs.Revision.ApplicationRecordId != artifact.Revision.Metadata.Revision.ApplicationRecordId ||
            accepted.Node.ResourceId != pin.ResourceLocalId || accepted.Node.Action != pin.ProducerAction ||
            !accepted.Spec.Resources.TryGetValue(pin.ResourceLocalId, out var resource) || resource.Type != pin.Resource ||
            accepted.Provider.Instance != scope.Provider ||
            !await ConfirmAsync(db, key, use.Attempt, use.Output, token, validateAccepted: false, associationResource: pin.ResourceLocalId)) return null;
        var targetProvider = targetInputs.Providers.Resource(pin.ResourceLocalId);
        if (!ResourceContinuity.SameProviderScope(accepted.Provider, targetProvider) || targetProvider.Instance != scope.Provider ||
            targetProvider.Configuration != scope.Revision || accepted.Provider.Configuration != scope.Revision &&
            targetInputs.Configuration!.ConnectionFor(pin.ResourceLocalId)?.Apply(use.Output) is null) return null;
        var environment = Guid.Parse(artifact.Environment.ToString());
        var application = Guid.Parse(artifact.Revision.Metadata.Revision.ApplicationRecordId.ToString());
        var associations = db.ResourceManagement.AsNoTracking().Where(x => x.Environment == environment &&
            x.Application == application && x.Resource == pin.ResourceLocalId.Value && x.Deployment == deploymentId &&
            x.SourceGeneration == key.Generation.Value);
        if (mode == ResourceAcquisitionMode.Provision)
        {
            // Provision publishes its output and attempt atomically rather than writing an observation receipt.
            var provisioned = await associations.Where(x => x.Origin == ResourceOrigin.Provisioned &&
                x.Authority == ResourceLifecycleAuthority.Provisioned).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(token);
            return provisioned is { } id && (reuse is null || reuse.ManagementId == id) &&
                await ResourceObservationReceiptIntegrity.IsActiveAsync(db, id, token) ? id : null;
        }
        var receipt = await ResourceObservationReceiptIntegrity.ReadAsync(db, key, token);
        if (receipt is null) return null;
        var saved = await db.ResourceObservationReceipts.AsNoTracking().SingleAsync(x => x.Id == receipt.Id, token);
        var association = ResourceObservationReceiptIntegrity.Decode(saved.Document).Associations.SingleOrDefault(x => x.Resource == pin.ResourceLocalId.Value);
        if (association is null || reuse is not null && association.Management != reuse.ManagementId) return null;
        var origin = ResourceAcquisitionIntent.Origin(mode);
        var authority = ResourceAcquisitionIntent.Authority(mode);
        return (mode == ResourceAcquisitionMode.Reference ||
                await ResourceObservationReceiptIntegrity.IsActiveAsync(db, association.Management, token)) &&
            await associations.AnyAsync(x => x.Id == association.Management && x.Origin == origin && x.Authority == authority,
                token) ? association.Management : null;
    }
}
