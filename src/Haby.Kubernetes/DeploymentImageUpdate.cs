using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Kubernetes.Contracts;

namespace Haby.Kubernetes;

internal sealed record DeploymentImageUpdateDocument(int Version, string Classification, string PreviousImage,
    string TargetImage, string Uid, string PreviousIntent, string PreviousReceipt,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveReplicaDelta? Replicas = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveMinReadySecondsDelta? MinReadySeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveRolloutSecondsDelta? RolloutSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkloadMaintenanceBaseline? Maintenance = null);

internal static class DeploymentImageUpdate
{
    internal const string Format = "haby.kubernetes.deployment-image-update/v1";
    // UpdateReceipt reconstructs and compares the entire frozen delta before preparation.
    internal static bool SupersedesScale(InternalUpdatePreparation? update) =>
        update is { Correction: null, Replacement: null, Maintenance: { StopReference: null, EffectiveReplicas: > 0 } scale } &&
        SupersedingReplicas(update.Delta, scale) is not null;

    internal static CorrectiveReplicaDelta? SupersedingReplicas(DurableActionPayload payload, WorkloadMaintenanceBaseline scale)
    {
        if (payload.Format == Format &&
            JsonSerializer.Deserialize(payload.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument) is { Version: 1 } delta &&
            delta.Maintenance == scale && delta.Uid == scale.Uid &&
            (delta.Replicas is null || CorrectiveReplicaDelta.IsValid(delta.Replicas.Previous, delta.Replicas.Target)))
            return delta.Replicas;
        if (scale.StopReference is not null) throw new InvalidDataException("Stopped Deployment delta differs.");
        return null;
    }

    internal static string Classify(string previousImage, string targetImage, CorrectiveReplicaDelta? replicas,
        CorrectiveMinReadySecondsDelta? minReady, CorrectiveRolloutSecondsDelta? rollout) =>
        previousImage != targetImage ? "ImageChanged" :
        replicas is not null ? "ReplicaChanged" : minReady is not null ? "MinReadySecondsChanged" :
        rollout is not null ? "RolloutSecondsChanged" : "UnchangedImage";

    internal static DeploymentImageUpdateDocument Capture(InternalActionContext previous,
        DurablePlanningInputs target, string targetVersion, string intentJson, string receiptJson, int remaining = 256,
        DurablePlanningInputs? applied = null)
    {
        try
        {
            if (remaining < 1) throw new InvalidDataException("Confirmed update history exceeds bound.");
            if (previous.Subject is not ProviderInput.Workload workload)
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            var old = InternalDeploymentAction.Resolve(previous);
            // A retained Deployment keeps its original physical receipt. Compare the
            // declaration against the exact Applied network-only successor, without
            // treating its later companion receipts as Deployment confirmation.
            var comparison = applied is not null && old.Declaration.Services is not null &&
                WorkloadUpdateInputs.SameApartFromNamedNetwork(previous.Inputs, applied) ? applied : previous.Inputs;
            var next = InternalDeploymentAction.Resolve(target, targetVersion, workload);
            var intent = DeploymentIntents.Decode(intentJson);
            var receipt = DeploymentIntents.DecodeReceipt(receiptJson);
            var unsupported = false;
            if (previous.ReleaseComposition is not null)
                unsupported = !WorkloadUpdateInputs.SameReleaseSettings(previous, target);
            else if (previous.ReferenceRemovals is { Count: > 0 } removals)
            {
                if (old.ImageReference != next.ImageReference ||
                    !WorkloadUpdateInputs.SameAfterReferenceRemoval(previous.Inputs, target, removals))
                    throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            }
            else if (previous.ReferenceReintroductions is { Count: > 0 } reintroductions)
            {
                if (old.ImageReference != next.ImageReference ||
                    !WorkloadUpdateInputs.SameAfterReferenceRemoval(target, previous.Inputs, reintroductions))
                    throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            }
            else if (!(old.Declaration.Services is not null && next.Declaration.Services is not null && old.ImageReference == next.ImageReference &&
                WorkloadUpdateInputs.SameApartFromNamedNetwork(previous.Inputs, target)) &&
                !WorkloadUpdateInputs.Same(comparison, target) &&
                !WorkloadUpdateInputs.SameApartFromDeploymentSettings(comparison, target) &&
                (previous.ApplicationVersion != targetVersion || old.ImageReference != next.ImageReference ||
                 !WorkloadUpdateInputs.ParameterConfigurationChanged(previous.Inputs, target) &&
                 !WorkloadUpdateInputs.ProfileConfigurationChanged(previous.Inputs, target) &&
                 !WorkloadUpdateInputs.ResourceConnectionInputsChanged(previous.Inputs, target)))
                unsupported = true;
            DeploymentIntents.ValidatePreparation(next, previous.Adoption is not null || previous.RetainedAdoption is not null);
            // Reconstruct the accepted old managed projection with its original bootstrap.
            // No target revision IDs or generation-specific runtime authority are invented.
            if (previous.ConfirmedFact is not null)
            {
                if (!MatchesConfirmedFact(previous, intentJson, receiptJson, old))
                    throw new InvalidDataException("Confirmed Deployment fact differs from current Applied inputs.");
            }
            else
            {
                var previousReceipt = previous.Update is null ? null : InternalDeploymentAction.UpdateReceipt(previous, remaining - 1);
                var expected = previous.Adoption is not null
                    ? InternalDeploymentAction.AdoptionIntent(previous, old, receipt.Projection.Runtime)
                    : DeploymentIntents.PrepareWithSelection(old, intent.Owner, intent.ManagedWorkload,
                        intent.TargetGeneration, intent.Operation, previousReceipt, receipt.Projection.Runtime,
                        InternalDeploymentAction.SelectedDocumentDelta(previous), retainedDependencies: previous.RetainedAdoption is not null, maintenance: previous.Update?.Maintenance,
                        supersedesScale: SupersedesScale(previous.Update));
                if (DeploymentIntents.Encode(expected) != intentJson) throw new InvalidDataException("Original Deployment proof mismatch.");
            }
            if (intent.Owner.ToString() != previous.Key.DeploymentId.ToString() || intent.TargetGeneration != previous.Key.Generation.Value ||
                intent.Operation != previous.Marker || intent.ManagedWorkload != previous.ManagedIdentity || receipt.Binding != intent.Binding ||
                receipt.Namespace != intent.Namespace || receipt.Name != intent.Name || receipt.Owner != intent.Owner ||
                receipt.ManagedWorkload != intent.ManagedWorkload || receipt.TargetGeneration != intent.TargetGeneration ||
                receipt.Operation != intent.Operation || receipt.StopReference != intent.StopReference || DeploymentIntents.Encode(intent with { Target = receipt.Projection }) != intentJson)
                throw new InvalidDataException("Original Deployment proof mismatch.");
            if (next.Declaration.Selection?.Selector is { } requested &&
                (receipt.Projection.AdoptedSelector is { } hash ? KubernetesAdoptionPlanning.SelectorHash(requested) != hash :
                    receipt.Projection.Selection?.Selector is not { } installed || !requested.SequenceEqual(installed)))
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.ImmutableSelectorMismatch);
            if (unsupported) throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            // Legacy Services expose every declared port. Named Services retain their
            // own public port and follow the same target name and protocol.
            if (old.Declaration.Services is null && old.Services.Length != 0 &&
                    (old.Ports.Count != next.Ports.Count || old.Ports.Any(pair => next.Ports.GetValueOrDefault(pair.Key) != pair.Value)) ||
                old.Declaration.Services is not null && old.Services.Any(service => service.Ports.Values.Any(port =>
                    next.Ports.TryGetValue(port.TargetPort, out var updated) && updated.Protocol != old.Ports[port.TargetPort].Protocol)))
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            var replicas = CaptureReplicas(old, next);
            var minReady = CaptureMinReadySeconds(old, next);
            var rollout = CaptureRolloutSeconds(old, next);
            var classification = Classify(old.ImageReference, next.ImageReference, replicas, minReady, rollout);
            var maintenance = previous.MaintenanceTarget;
            if (maintenance is { StopReference: null, EffectiveReplicas: 0 } && replicas is not null)
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            if (maintenance is not null && (!maintenance.Valid || maintenance.Uid != receipt.Uid))
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            return new(1, classification, old.ImageReference, next.ImageReference, receipt.Uid, intentJson, receiptJson, replicas, minReady, rollout, maintenance);
        }
        catch (Exception exception) when (exception is WorkloadContractException or JsonException) { throw new InvalidDataException("Deployment update shape or proof refused."); }
    }
    internal static CorrectivePhysicalUpdate CapturePhysicalCorrection(InternalActionContext current, DurablePlanningInputs target,
        string targetVersion, CorrectivePhysicalWorkloadFact physical, CorrectiveDocumentDelta? document, CorrectiveSelectionDelta? selection, bool adoptedTarget = false)
    {
        if (current.Subject is not ProviderInput.Workload subject || physical.Operation != current.Key ||
            physical.ManagedIdentity != current.ManagedIdentity || physical.Marker != current.Marker)
            throw new InvalidDataException("Exact corrective physical member required.");
        var next = InternalDeploymentAction.Resolve(target, targetVersion, subject);
        InternalDeploymentAction.ValidateRetainedAdoption(next, current.RetainedAdoption);
        DeploymentIntents.ValidatePreparation(next, current.RetainedAdoption is not null);
        var intent = DeploymentIntents.Decode(physical.Intent);
        var receipt = DeploymentIntents.DecodeReceipt(physical.Receipt);
        var binding = new KubernetesBinding(next.Provider.Environment.ToString(), next.Provider.Instance.ToString(),
            next.Provider.Configuration.Value, next.Provider.Implementation.Value);
        var obj = next.Objects.Single(item => item.Kind == "Deployment");
        if (intent.Owner.ToString() != physical.Operation.DeploymentId.ToString() || intent.TargetGeneration != physical.Operation.Generation.Value ||
            intent.ManagedWorkload != physical.ManagedIdentity || intent.Operation != physical.Marker ||
            intent.Component != subject.Component.Value || intent.Workload != subject.Id.Value ||
            intent.Binding != binding || binding.Provider != current.Provider.Instance.ToString() ||
            binding.Environment != current.Provider.Environment.ToString() || binding.Configuration != current.Provider.Configuration.Value ||
            binding.Implementation != current.Provider.Implementation.Value || intent.Namespace != obj.Namespace || intent.Name != obj.Name ||
            intent.Placement != next.Placement.Declaration.Reference.Name.Value || intent.PlacementRevision != next.Placement.Declaration.Reference.Revision ||
            receipt.Binding != intent.Binding || receipt.Namespace != intent.Namespace || receipt.Name != intent.Name ||
            receipt.Owner != intent.Owner || receipt.ManagedWorkload != intent.ManagedWorkload ||
            receipt.TargetGeneration != intent.TargetGeneration || receipt.Operation != intent.Operation ||
            DeploymentIntents.Encode(intent with { Target = receipt.Projection }) != physical.Intent)
            throw new InvalidDataException("Corrective physical intent and receipt differ.");
        var before = intent.Target;
        var after = DeploymentIntents.ProjectionFor(next);
        var exact = after with
        {
            Image = before.Image,
            Replicas = before.Replicas,
            MinReadySeconds = before.MinReadySeconds,
            ProgressDeadlineSeconds = before.ProgressDeadlineSeconds,
            Runtime = before.Runtime,
            AdoptedSelector = before.AdoptedSelector,
            AdoptedAccount = before.AdoptedAccount
        };
        if (DeploymentIntents.Encode(intent with { Target = exact }) != physical.Intent)
            throw new InvalidDataException("Corrective physical projection differs.");
        var selected = next.Declaration.Documents.Select(item => item.Value).Order(StringComparer.Ordinal).ToArray();
        var bootstrap = before.Runtime is null ? null : RuntimeBootstrapCodec.Decode(before.Runtime.Bootstrap);
        var originalDocuments = bootstrap?.Documents.Keys.Order(StringComparer.Ordinal).ToArray() ?? [];
        if (selection is not null && selection.Component == subject.Component.Value && selection.Workload == subject.Id.Value)
        {
            if (document is not null || !CorrectiveSelectionDelta.IsValid(selection) ||
                !selection.Before.SequenceEqual(originalDocuments) || !selection.After.SequenceEqual(selected))
                throw new InvalidDataException("Corrective physical selection differs.");
        }
        else if (!originalDocuments.SequenceEqual(selected))
            throw new InvalidDataException("Corrective physical documents differ.");
        if (document is not null && (before.Image != after.Image || document.Profile is null && !WorkloadUpdateInputs.MatchesDocumentTarget(target, document)))
            throw new InvalidDataException("Corrective physical document target differs.");
        if (before.Runtime is not null &&
            (selected.Length != 0 && before.Runtime.ServiceAccount != next.Objects.Single(item => item.Kind == "ServiceAccount").Name ||
             bootstrap!.Delivery != next.Placement.Declaration.RuntimeConfiguration))
            throw new InvalidDataException("Corrective physical runtime scope differs.");
        var maintenance = current.MaintenanceTarget;
        if (maintenance is not null && (!maintenance.Valid || maintenance.StopReference is not null ||
            maintenance.EffectiveReplicas == 0 || maintenance.Uid != receipt.Uid))
            throw new InvalidDataException("Corrective maintenance authority differs.");
        var replicas = maintenance is not null || before.Replicas == after.Replicas ? null : new CorrectiveReplicaDelta(before.Replicas, after.Replicas);
        var minReady = before.MinReadySeconds == after.MinReadySeconds ? null : new CorrectiveMinReadySecondsDelta(before.MinReadySeconds, after.MinReadySeconds);
        var rollout = before.ProgressDeadlineSeconds == after.ProgressDeadlineSeconds ? null : new CorrectiveRolloutSecondsDelta(before.ProgressDeadlineSeconds, after.ProgressDeadlineSeconds);
        if (replicas is not null && !CorrectiveReplicaDelta.IsValid(replicas.Previous, replicas.Target) ||
            minReady is not null && !CorrectiveMinReadySecondsDelta.IsValid(minReady.Previous, minReady.Target) ||
            rollout is not null && (!CorrectiveRolloutSecondsDelta.IsValid(rollout.Previous, rollout.Target) ||
                rollout.Previous <= before.MinReadySeconds || rollout.Target <= after.MinReadySeconds))
            throw new InvalidDataException("Corrective physical scalar delta differs.");
        var classification = Classify(before.Image, after.Image, replicas, minReady, rollout);
        var delta = Payload(new(1, classification, before.Image, after.Image, receipt.Uid, physical.Intent, physical.Receipt, replicas, minReady, rollout, maintenance));
        var owned = before.Runtime is null && intent.ExpectedUid is null && !intent.AdoptsObject && !adoptedTarget ? null :
            new InternalObjectConfirmation("deployment", "haby.kubernetes.deployment-receipt/v4", 4, physical.Receipt, receipt.Uid);
        return new(new(receipt.Uid, before.Image), delta, owned);
    }
    internal static bool MatchesConfirmedFact(InternalActionContext context, string intentJson, string receiptJson, EffectiveWorkload workload)
    {
        if (context.ConfirmedFact is not { } fact || fact.Operation != context.Key || fact.ManagedIdentity != context.ManagedIdentity ||
            fact.Marker != context.Marker || fact.Intent != intentJson || fact.Receipt != receiptJson) return false;
        var intent = DeploymentIntents.Decode(intentJson);
        if (workload.Declaration.Documents.IsEmpty != (intent.Target.Runtime is null) ||
            context.Runtime is not null && InternalDeploymentAction.PrepareRuntime(context, workload) != intent.Target.Runtime) return false;
        var expectedTarget = DeploymentIntents.ProjectionFor(workload) with
        {
            Runtime = intent.Target.Runtime,
            AdoptedSelector = intent.Target.AdoptedSelector,
            AdoptedAccount = intent.Target.AdoptedAccount
        };
        if (DeploymentResources.Same(expectedTarget.Resources, intent.Target.Resources))
            expectedTarget = expectedTarget with { Resources = intent.Target.Resources };
        // Only the transition that wrote this action authenticates its replica
        // override. A later Stop, Start or Scale changes the next target.
        if (intent.StopReference != fact.Maintenance?.StopReference ||
            fact.WrittenScaleSuperseded && fact.Maintenance is not { EffectiveReplicas: > 0, StopReference: null }) return false;
        if (fact.RetainedReplicas is { } bridge)
        {
            if (fact.RetainedScale is not { } retained || !retained.Valid ||
                retained.Request != bridge.Request || retained.Generation < intent.TargetGeneration &&
                (fact.WrittenScaleSuperseded || retained != fact.Maintenance) ||
                retained.Uid != DeploymentIntents.DecodeReceipt(receiptJson).Uid || retained.StopReference is null && retained.EffectiveReplicas != expectedTarget.Replicas)
                return false;
            expectedTarget = expectedTarget with { Replicas = bridge.OriginalDeclared };
        }
        else if (fact.RetainedScale is not null) return false;
        if (fact.Maintenance is { } maintenance)
        {
            var receipt = DeploymentIntents.DecodeReceipt(receiptJson);
            var count = maintenance.EffectiveReplicas;
            if (!maintenance.Valid || maintenance.Generation >= intent.TargetGeneration ||
                (count == 0) != (maintenance.StopReference is not null) || intent.PreviousSuspended != (count == 0) ||
                intent.AdoptsObject || intent.ExpectedUid != maintenance.Uid || intent.LastConfirmed?.Replicas != count ||
                count == 0 && intent.Target.Replicas != 0 || receipt.Uid != maintenance.Uid || receipt.StopReference != maintenance.StopReference ||
                DeploymentIntents.Encode(intent with { Target = receipt.Projection }) != intentJson) return false;
            if (!fact.WrittenScaleSuperseded) expectedTarget = expectedTarget with { Replicas = count };
        }
        return intent.Owner.ToString() == context.Key.DeploymentId.ToString() && intent.TargetGeneration == context.Key.Generation.Value &&
            intent.Operation == context.Marker && intent.ManagedWorkload == context.ManagedIdentity &&
            intent.Namespace == workload.Placement.Declaration.Namespace && intent.Name == workload.Objects.Single(item => item.Kind == "Deployment").Name &&
            intent.Binding.Provider == context.Provider.Instance.ToString() && intent.Binding.Configuration == context.Provider.Configuration.Value &&
            intent.Binding.Environment == context.Provider.Environment.ToString() && intent.Binding.Implementation == context.Provider.Implementation.Value &&
            DeploymentIntents.Encode(intent with { Target = expectedTarget }) == intentJson;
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

    internal static DurableActionPayload Payload(DeploymentImageUpdateDocument document) =>
        new(Format, JsonSerializer.Serialize(document, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument));
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(DeploymentImageUpdateDocument))]
internal partial class DeploymentUpdateMetadata : JsonSerializerContext;
