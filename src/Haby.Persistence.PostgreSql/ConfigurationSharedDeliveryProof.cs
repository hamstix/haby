using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlExternalOperationOutputs
{
    internal async Task<bool> ConfirmStoredSharedDeliveryAsync(ManifestCatalogDbContext db,
        ConfigurationDeliveryArtifact artifact, ConfigurationSharedCredentialUse use, ConfigurationSharedUseRow saved, CancellationToken token)
    {
        if (use.Export is not null)
            return await ConfirmSharedDeliveryAsync(db, artifact, use, token) == saved.Association;
        var target = artifact.Revision.Metadata.Target;
        var pin = use.Pin;
        var scope = use.Scope;
        var mode = pin.ProducerAction.Admission.Mode;
        if (pin.Component != target.Component || scope.Environment != artifact.Environment || scope.Use != SharedCredentialUse.ApplicationDelivery) return false;
        var deployment = Guid.Parse(target.Deployment.ToString());
        var managed = await db.ResourceManagement.AsNoTracking().SingleOrDefaultAsync(row => row.Id == saved.Association &&
            row.Environment == saved.Environment && row.Application == saved.Application && row.Deployment == deployment &&
            row.Resource == saved.Resource, token);
        if (managed is null || managed.SourceGeneration > target.Generation.Value ||
            managed.Origin != ResourceAcquisitionIntent.Origin(mode) || managed.Authority != ResourceAcquisitionIntent.Authority(mode) ||
            !await ResourceObservationReceiptIntegrity.IsActiveAsync(db, managed.Id, token)) return false;
        if (await db.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == deployment &&
            (row.AppliedGeneration == managed.SourceGeneration || row.DesiredGeneration == managed.SourceGeneration), token))
            return await ConfirmSharedDeliveryAsync(db, artifact, use, token) == saved.Association;
        var admitted = await DirectResourceAdmission.ReadAsync(db, managed, token);
        var node = admitted.OwnNodes.SingleOrDefault(item => item.Id == pin.Producer);
        if (node is null || node.Action != pin.ProducerAction || admitted.Inputs.Owned.Declaration.Type != pin.Resource ||
            admitted.Inputs.Owned.Provider.Instance != scope.Provider) return false;
        var accepted = admitted.Operation(node);
        var key = new DurableOperationKey(target.Deployment, DeploymentGeneration.Create(managed.SourceGeneration), node.Id);
        var receipt = mode == ResourceAcquisitionMode.Provision ? null : await ResourceObservationReceiptIntegrity.ReadDirectAsync(db, admitted, node, token);
        return await ConfirmAcceptedOutputAsync(db, key, use.Attempt, use.Output, accepted, receipt, null, token,
            associationResource: pin.ResourceLocalId);
    }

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
        AcceptedOperation accepted;
        ResourceObservationReceipt? directReceipt = null;
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == deploymentId, token);
        if (owner is null || owner.EnvironmentRecordId.ToString() != artifact.Environment.ToString() ||
            owner.ApplicationRecordId.ToString() != artifact.Revision.Metadata.Revision.ApplicationRecordId.ToString()) return null;
        if (reuse is not null && owner.AppliedGeneration > attempt.Generation && owner.DesiredGeneration != attempt.Generation)
        {
            var state = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
            var managed = await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(row => row.Id == reuse.ManagementId &&
                row.Environment == owner.EnvironmentRecordId && row.Application == owner.ApplicationRecordId && row.Deployment == deploymentId &&
                row.Resource == pin.ResourceLocalId.Value && row.SourceGeneration == reuse.SourceGeneration, token);
            var expected = state?.Proof.Resources.SingleOrDefault(item => item.ManagementId == reuse.ManagementId && item.Resource == pin.ResourceLocalId.Value);
            if (managed is null || expected is null) return null;
            var admitted = await DirectResourceAdmission.ReadAsync(db, managed, token);
            var terminal = await admitted.ReadTerminalAsync(db, expected, token);
            var node = admitted.OwnNodes.SingleOrDefault(item => item.Id == pin.Producer);
            if (terminal is null || terminal.EvidenceFingerprint != reuse.EvidenceFingerprint || node is null ||
                node.Action != pin.ProducerAction || admitted.Inputs.Owned.Declaration.Type != pin.Resource || admitted.Inputs.Owned.Provider.Instance != scope.Provider) return null;
            accepted = admitted.Operation(node);
            directReceipt = terminal.Observation;
            if (!await ConfirmAcceptedOutputAsync(db, key, use.Attempt, use.Output, accepted, directReceipt, null, token,
                associationResource: pin.ResourceLocalId)) return null;
        }
        else
        {
            var snapshot = await AcceptedAsync(db, key, token);
            if (snapshot is null || snapshot.Inputs.Environment != artifact.Environment ||
                snapshot.Inputs.Revision.ApplicationRecordId != artifact.Revision.Metadata.Revision.ApplicationRecordId ||
                snapshot.Node.ResourceId != pin.ResourceLocalId || snapshot.Node.Action != pin.ProducerAction ||
                !snapshot.Spec.Resources.TryGetValue(pin.ResourceLocalId, out var resource) || resource.Type != pin.Resource ||
                snapshot.Provider.Instance != scope.Provider ||
                !await ConfirmAsync(db, key, use.Attempt, use.Output, token, validateAccepted: false, associationResource: pin.ResourceLocalId)) return null;
            accepted = snapshot.Project(db.ResourceProjection);
        }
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
        var receipt = directReceipt ?? await ResourceObservationReceiptIntegrity.ReadAsync(db, key, token);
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
