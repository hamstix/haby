using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Kubernetes.Contracts;

namespace Haby.Kubernetes;

internal sealed record DeploymentImageUpdateDocument(int Version, string Classification, string PreviousImage,
    string TargetImage, string Uid, string PreviousIntent, string PreviousReceipt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveReplicaDelta? Replicas = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveMinReadySecondsDelta? MinReadySeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveRolloutSecondsDelta? RolloutSeconds = null);

internal static class DeploymentImageUpdate
{
    internal const string Format = "haby.kubernetes.deployment-image-update/v1";
    internal static DeploymentImageUpdateDocument Capture(InternalActionContext previous,
        DurablePlanningInputs target, string targetVersion, string intentJson, string receiptJson, int remaining = 256,
        bool correctiveSettings = false, CorrectiveDocumentDelta? document = null, CorrectiveSelectionDelta? selection = null)
    {
        try
        {
            if (remaining < 1) throw new InvalidDataException("Confirmed update history exceeds bound.");
            if (previous.Subject is not ProviderInput.Workload workload)
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            var old = InternalDeploymentAction.Resolve(previous);
            var next = InternalDeploymentAction.Resolve(target, targetVersion, workload);
            var intent = DeploymentIntents.Decode(intentJson);
            var receipt = DeploymentIntents.DecodeReceipt(receiptJson);
            if (document is null && selection is null && previous.Inputs.Acquisitions.WorkloadAdoption?.Source == AdoptionConfigurationSource.PreviousSource)
                return CaptureDeliveryTransition(previous, target, workload, old, next, intent, receipt, intentJson, receiptJson);
            if (selection is not null)
            {
                if (!correctiveSettings || document is not null || !CorrectiveSelectionDelta.IsValid(selection) ||
                    !selection.Matches(WorkloadUpdateInputs.CaptureSelectionDelta(previous.Inputs, target)))
                    throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            }
            else if (document is not null)
            {
                if (!correctiveSettings || old.ImageReference != next.ImageReference ||
                    document.Profile is null && !WorkloadUpdateInputs.MatchesDocumentTarget(target, document))
                    throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
                var actual = WorkloadUpdateInputs.CaptureDocumentDelta(previous.Inputs, target);
                if (document.Profile is not null ? actual != document :
                    actual is not null && actual with { PreviousFingerprint = document.PreviousFingerprint } != document)
                    throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            }
            else if (!WorkloadUpdateInputs.Same(previous.Inputs, target, correctiveSettings: correctiveSettings))
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            DeploymentIntents.ValidatePreparation(next);
            // Reconstruct the accepted old managed projection with its original bootstrap.
            // No target revision IDs or generation-specific runtime authority are invented.
            var previousReceipt = previous.Update is null ? null : InternalDeploymentAction.UpdateReceipt(previous, remaining - 1);
            var expected = DeploymentIntents.PrepareWithSelection(old, intent.Owner, intent.ManagedWorkload,
                intent.TargetGeneration, intent.Operation, previousReceipt, receipt.Projection.Runtime,
                InternalDeploymentAction.SelectedDocumentDelta(previous));
            if (intent.Owner.ToString() != previous.Key.DeploymentId.ToString() || intent.TargetGeneration != previous.Key.Generation.Value ||
                intent.Operation != previous.Marker || intent.ManagedWorkload != previous.ManagedIdentity ||
                DeploymentIntents.Encode(expected) != intentJson || receipt.Binding != intent.Binding ||
                receipt.Namespace != intent.Namespace || receipt.Name != intent.Name || receipt.Owner != intent.Owner ||
                receipt.ManagedWorkload != intent.ManagedWorkload || receipt.TargetGeneration != intent.TargetGeneration ||
                receipt.Operation != intent.Operation || DeploymentIntents.Encode(intent with { Target = receipt.Projection }) != intentJson)
                throw new InvalidDataException("Original Deployment proof mismatch.");
            var replicas = correctiveSettings ? CaptureReplicas(old, next) : null;
            var minReady = correctiveSettings ? CaptureMinReadySeconds(old, next) : null;
            var rollout = correctiveSettings ? CaptureRolloutSeconds(old, next) : null;
            var classification = old.ImageReference != next.ImageReference ? "ImageChanged" :
                replicas is not null ? "ReplicaChanged" : minReady is not null ? "MinReadySecondsChanged" :
                rollout is not null ? "RolloutSecondsChanged" : "UnchangedImage";
            return new(1, classification, old.ImageReference, next.ImageReference, receipt.Uid, intentJson, receiptJson, replicas, minReady, rollout);
        }
        catch (Exception exception) when (exception is WorkloadContractException or JsonException) { throw new InvalidDataException("Deployment update shape or proof refused."); }
    }
    internal static CorrectiveReplicaDelta? CaptureReplicas(EffectiveWorkload before, EffectiveWorkload after)
    {
        var previous = before.Settings.Replicas ?? 1;
        var target = after.Settings.Replicas ?? 1;
        if (previous == target) return null;
        if (!CorrectiveReplicaDelta.IsValid(previous, target)) throw new InvalidDataException("Invalid corrective replica delta.");
        return new(previous, target);
    }

    internal static CorrectiveMinReadySecondsDelta? CaptureMinReadySeconds(EffectiveWorkload before, EffectiveWorkload after)
    {
        var previous = before.Settings.MinReadySeconds ?? 0;
        var target = after.Settings.MinReadySeconds ?? 0;
        if (previous == target) return null;
        if (!CorrectiveMinReadySecondsDelta.IsValid(previous, target)) throw new InvalidDataException("Invalid corrective minimum ready time delta.");
        return new(previous, target);
    }

    internal static CorrectiveRolloutSecondsDelta? CaptureRolloutSeconds(EffectiveWorkload before, EffectiveWorkload after)
    {
        var previous = before.Settings.RolloutSeconds ?? 600;
        var target = after.Settings.RolloutSeconds ?? 600;
        if (previous == target) return null;
        if (!CorrectiveRolloutSecondsDelta.IsValid(previous, target) ||
            previous <= (before.Settings.MinReadySeconds ?? 0) || target <= (after.Settings.MinReadySeconds ?? 0))
            throw new InvalidDataException("Invalid corrective rollout deadline delta.");
        return new(previous, target);
    }

    private static DeploymentImageUpdateDocument CaptureDeliveryTransition(InternalActionContext previous,
        DurablePlanningInputs target, ProviderInput.Workload subject, EffectiveWorkload before, EffectiveWorkload after,
        DeploymentIntent intent, DeploymentReceipt receipt, string intentJson, string receiptJson)
    {
        if (previous.Key.Generation.Value != 1 || previous.Update is not null ||
            target.Acquisitions.WorkloadAdoption is not null || !before.Declaration.Documents.IsEmpty ||
            after.Declaration.Documents.IsEmpty || before.ImageReference == after.ImageReference ||
            !WorkloadUpdateInputs.Same(previous.Inputs, target, subject))
            throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);

        var request = previous.Inputs.Acquisitions.WorkloadAdoption!.RequireMember(subject).Member;
        KubernetesAdoptionPlanning.ValidateRequest(after, AdoptionConfigurationSource.HabyDelivery, request);
        var proof = InternalAdoptionTakeoverAction.Proof(previous);
        var original = proof.Objects.Single(x => x.Role == "deployment");
        var projection = DeploymentIntents.ProjectionFor(before) with
        {
            AdoptedSelector = proof.Target.Selector,
            AdoptedAccount = proof.Target.Account
        };
        if (proof.Target.Image != before.ImageReference || intent.TakeoverOperation is null ||
            intent.Binding != proof.Provider || intent.Component != proof.Component || intent.Workload != proof.Workload ||
            intent.Placement != proof.Placement || intent.PlacementRevision != proof.PlacementRevision ||
            intent.Namespace != proof.Namespace || intent.Name != original.Name || intent.ExpectedUid != original.Uid ||
            intent.Owner.ToString() != previous.Key.DeploymentId.ToString() || intent.TargetGeneration != previous.Key.Generation.Value ||
            intent.Operation != previous.Marker || intent.ManagedWorkload != previous.ManagedIdentity ||
            receipt.Uid != original.Uid || receipt.Binding != intent.Binding || receipt.Namespace != intent.Namespace ||
            receipt.Name != intent.Name || receipt.Owner != intent.Owner || receipt.ManagedWorkload != intent.ManagedWorkload ||
            receipt.TargetGeneration != intent.TargetGeneration || receipt.Operation != intent.Operation ||
            DeploymentIntents.Encode(intent with { Target = projection }) != intentJson ||
            DeploymentIntents.Encode(intent with { Target = receipt.Projection }) != intentJson)
            throw new InvalidDataException("Original adopted Deployment proof mismatch.");

        return new(1, "AdoptedDelivery", before.ImageReference, after.ImageReference, receipt.Uid, intentJson, receiptJson);
    }

    internal static bool ActivatesAdoptedDelivery(DurableActionPayload payload) => payload.Format == Format &&
        JsonSerializer.Deserialize(payload.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument)?.Classification == "AdoptedDelivery";

    internal static DurableActionPayload Payload(DeploymentImageUpdateDocument document) =>
        new(Format, JsonSerializer.Serialize(document, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument));
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(DeploymentImageUpdateDocument))]
internal partial class DeploymentUpdateMetadata : JsonSerializerContext;
