using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static partial class DurableAggregateCompletion
{
    private static DeploymentExecutionScope? ExecutionHistoryScope(DeploymentGenerationRow source, DurablePlanningInputs inputs,
        DurableOperationGraph graph, bool internalResourceStage, bool referenceHistory)
    {
        var scope = DeploymentExecutionScope.Current;
        if (scope is null || scope.DeploymentId != source.DeploymentId || scope.Generation != source.Generation ||
            source.Generation != 1 || !internalResourceStage || !source.InternalEffects || referenceHistory ||
            inputs.Acquisitions.WorkloadDependencies is null ||
            !InternalResourceStage.IsInitialAcquisition(inputs, graph) ||
            !graph.Nodes.Any(node => node.Action.Admission.Mode == ResourceAcquisitionMode.Reference) ||
            graph.Nodes.Any(node => node.Action.Admission.Mode == ResourceAcquisitionMode.Provision || !node.RequiresExternalOutput || node.RequiredOutput is null ||
                GeneratedCredentialContracts.IsProducer(node)))
            return null;
        return scope;
    }

    private static async Task<bool> HasCurrentHistoryDependenciesAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurablePlanningInputs inputs, DurableOperationGraph graph, ResourcesReadyCheckpoint proof, CancellationToken token)
    {
        var resources = proof.Resources.Select(resource => resource.Resource).ToArray();
        var managed = await db.CurrentResourceManagement.AsNoTracking().Where(row => row.Deployment == source.DeploymentId &&
            resources.Contains(row.Resource)).ToArrayAsync(token);
        if (managed.Length != resources.Length) return false;
        foreach (var resource in proof.Resources)
        {
            var head = managed.SingleOrDefault(row => row.Resource == resource.Resource);
            if (head is null || head.Id != resource.ManagementId || head.SourceGeneration != source.Generation ||
                !ResourceContinuity.HasAcquisitionAuthority(head, inputs)) return false;
        }

        var expected = proof.Resources.SelectMany(resource => resource.Operations).ToDictionary(operation => operation.OperationId, StringComparer.Ordinal);
        var ids = expected.Keys.ToArray();
        var state = await db.DurableOperations.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId &&
            row.Generation == source.Generation && ids.Contains(row.OperationId))
            .Select(row => new
            {
                row.OperationId,
                row.AttemptNumber,
                Count = db.OperationOutputs.Count(output => output.DeploymentId == row.DeploymentId &&
                    output.Generation == row.Generation && output.OperationId == row.OperationId)
            }).ToArrayAsync(token);
        if (state.Length != ids.Length || state.Any(row => row.Count != 1 || expected[row.OperationId].AttemptNumber != row.AttemptNumber))
            return false;

        var deployment = ApplicationDeploymentId.Parse(source.DeploymentId.ToString());
        var generation = DeploymentGeneration.Create(source.Generation);
        foreach (var group in graph.ObservationGroups)
        {
            // The reader verifies the complete frozen group, including current protected credential metadata
            // and claims/reservations, the exact terminal attempt, and every original output payload hash.
            var receipt = await ResourceObservationReceiptIntegrity.ReadAsync(db, new(deployment, generation, group.Operations[0]), token, knownSource: source);
            if (receipt is null || receipt.Operations.Count != group.Operations.Count) return false;
            foreach (var result in receipt.Operations)
            {
                if (!expected.Remove(result.Key.OperationId.Value, out var operation) || operation.AttemptId != result.AttemptId ||
                    operation.Outputs is not [var output] || output.Contract != result.Output.Contract || output.Key != result.Output.Key ||
                    output.Fingerprint != ResourcesReadyCheckpointCodec.Hash(result.Output.Payload)) return false;
            }
        }
        return expected.Count == 0;
    }
}
