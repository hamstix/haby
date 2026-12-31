using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;

namespace Haby.Kubernetes;

// Only the selected active origin is copied. The approved generation supplies
// the complete roster. Neither payload can authorize an effect on its own.
internal sealed record RemovalIntent(int Version, Guid Deployment, long Generation, string Operation, Guid Marker,
    string Component, string Workload, Guid Managed, Guid Provider, long Configuration, string ObservationHash,
    WorkloadRemovalFact Origin);
internal sealed record RemovalReceipt(int Version, string IntentHash, ConfirmationSource Source);

[JsonSerializable(typeof(RemovalIntent))]
[JsonSerializable(typeof(RemovalReceipt))]
internal partial class RemovalJson : JsonSerializerContext;

internal static class RemovalJournal
{
    internal static WorkloadDeletionStage Stage(WorkloadDeletion step)
    {
        if (step.Origin.Retired || step.Owner.Facts.Where(item => item.Role == step.Origin.Role).ToArray() is not [var selected] ||
            selected != step.Origin) throw new InvalidDataException("Release deletion origin unavailable.");
        var deployment = KubernetesWorkloadPlanDescriber.RemovalDeployment(step.Owner);
        return KubernetesWorkloadPlanDescriber.RemovalTarget(deployment, selected).Kind switch
        {
            "Ingress" => WorkloadDeletionStage.Route,
            "Service" => WorkloadDeletionStage.Network,
            "Deployment" => WorkloadDeletionStage.Controller,
            "ServiceAccount" => WorkloadDeletionStage.RuntimeIdentity,
            _ => throw new InvalidDataException("Unknown release deletion stage.")
        };
    }

    internal static string Prepare(WorkloadDeletion step, DurableOperationKey key, Guid marker)
    {
        var owner = step.Owner;
        var origin = step.Origin;
        if (marker == Guid.Empty || owner.ManagedIdentity == Guid.Empty || owner.Provider == Guid.Empty || owner.Configuration < 1 ||
            origin.Retired || origin.Role == "primary-action" || origin.Attempt == Guid.Empty || origin.Observation == Guid.Empty ||
            origin.OriginGeneration < 1 || origin.OriginGeneration >= key.Generation.Value ||
            !InitialRetirementInventory.Hash(origin.ReceiptHash) || key.OperationId.Value != step.Operation)
            throw new InvalidDataException("Release deletion origin unavailable.");
        _ = Stage(step);
        _ = RemovalSnapshot.Read(owner.Observation, owner.ManagedIdentity, owner.Confirmation.Identity);
        return JsonSerializer.Serialize(new RemovalIntent(1, Guid.Parse(key.DeploymentId.ToString()), key.Generation.Value,
            step.Operation, marker, owner.Component, owner.Workload, owner.ManagedIdentity, owner.Provider, owner.Configuration,
            ResourcesReadyCheckpointCodec.Hash(owner.Observation.Json), origin), RemovalJson.Default.RemovalIntent);
    }

    internal static string Receipt(string intent, bool observed) =>
        JsonSerializer.Serialize(new RemovalReceipt(1, ResourcesReadyCheckpointCodec.Hash(intent),
            observed ? ConfirmationSource.Observation : ConfirmationSource.Response), RemovalJson.Default.RemovalReceipt);

    internal static bool Matches(WorkloadDeletion step, DurableOperationKey key, Guid marker,
        string intent, string receipt, bool observed)
    {
        try { return Prepare(step, key, marker) == intent && Receipt(intent, observed) == receipt; }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException)
        { return false; }
    }
}
