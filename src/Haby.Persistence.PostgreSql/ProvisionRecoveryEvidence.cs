using Haby.Application;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static class ProvisionRecoveryEvidence
{
    // Historical durable audit rows from the migrated format have no observation stamp.
    internal const string LegacyAssignmentReason = "OperatorAcceptedExistingDatabase";
    internal static async Task<ProvisionRecoveryDecisionRow?> ReadAcceptedAsync(ManifestCatalogDbContext catalog,
        DurableOperationRow operation, DurableOperationAttemptRow attempt, DurableOperationGraph? graph, DurableOperationNode node,
        IReadOnlyList<OperationOutputRow> outputs, CancellationToken token)
    {
        if (node.Action.Admission.Mode != ResourceAcquisitionMode.Provision ||
            operation.State != nameof(DurableOperationState.Succeeded) || operation.ReasonCode is not null ||
            attempt.Outcome != nameof(DurableAttemptOutcome.Uncertain) || operation.CurrentAttemptId != attempt.AttemptId ||
            operation.AttemptNumber != attempt.AttemptNumber || operation.DispatchedAt is null || operation.DispatchedAt != attempt.DispatchedAt ||
            operation.FinalizedAt is null || operation.FinalizedAt != attempt.FinishedAt ||
            attempt.DeploymentId != operation.DeploymentId || attempt.Generation != operation.Generation || attempt.OperationId != operation.OperationId)
            return null;
        var decision = await catalog.ProvisionRecoveryDecisions.AsNoTracking().SingleOrDefaultAsync(row =>
            row.DeploymentId == operation.DeploymentId && row.Generation == operation.Generation &&
            row.OperationId == operation.OperationId && row.AttemptId == attempt.AttemptId, token);
        if (decision is null || decision.AttemptNumber != attempt.AttemptNumber || decision.AttemptOutcome != attempt.Outcome ||
            decision.OperationState != nameof(DurableOperationState.Succeeded)) return null;
        var legacy = decision.Reason == LegacyAssignmentReason;
        var accepted = decision.Reason == nameof(ProvisionRecoveryBasis.OperatorAccepted);
        if (legacy || accepted && decision.OutputFingerprint is null && node.RequiresExternalOutput)
            return decision.Acknowledged && outputs.Count == 0 && graph is not null && ProvisionRecovery.IsOutputlessPostgreSql(graph, node) ? decision : null;
        if (!(accepted && decision.Acknowledged || decision.Reason == nameof(ProvisionRecoveryBasis.ProviderConfirmed)) ||
            decision.ObservationId is null || decision.Target is null) return null;
        if (!node.RequiresExternalOutput)
            return decision.OutputFingerprint is null && outputs.Count == 0 ? decision : null;
        return node.RequiredOutput is { } identity && outputs is [var output] &&
            output.Contract == identity.Contract && output.Key == identity.Key &&
            ResourcesReadyCheckpointCodec.Hash(output.Payload) == decision.OutputFingerprint ? decision : null;
    }
}
