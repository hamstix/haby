using System.Text.Json;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Kubernetes.Contracts;

namespace Haby.Kubernetes;

/// <summary>Pure projection from frozen inputs; never resolves current selectors or credentials.</summary>
public sealed class KubernetesWorkloadPlanDescriber : IWorkloadPlanDescriber, IWorkloadUpdateDescriber, IWorkloadReleaseDescriber
{
    public string ImplementationId => KubernetesProviderConfigurationCodec.Implementation;
    string IWorkloadReleaseDescriber.ManagedTargetContract => "haby.kubernetes.workload-target/v1";

    internal static WorkloadObjectTarget RemovalDeployment(WorkloadRemoval removal)
    {
        if (removal.Facts.Where(x => x.Role == "deployment").ToArray() is not [var deployment])
            throw new InvalidDataException("Expected one Deployment.");
        var target = deployment.Target ?? throw new InvalidDataException("Missing Deployment review.");
        if (deployment.Contract != "haby.kubernetes.deployment-receipt/v4" || deployment.Format != 4 ||
            target.Identity != removal.Confirmation.Identity || target.Kind != "Deployment" ||
            removal.Target.Contract != "haby.kubernetes.workload-target/v1" || removal.Target.Format != 1 ||
            JsonSerializer.Deserialize(removal.Target.Payload, RuntimeIdentityJson.Default.WorkloadTarget) != new WorkloadTarget(target.Scope, target.Name))
            throw new InvalidDataException("Deletion review differs from the original Deployment.");
        return target;
    }

    internal static ReleaseTarget RemovalTarget(WorkloadObjectTarget target, WorkloadRemovalFact fact)
    {
        var value = fact.Target ?? throw new InvalidDataException("Missing deletion target.");
        var known = fact.Role switch
        {
            "deployment" => value == target,
            "runtime-identity" => fact.Format == 1 && fact.Contract == "haby.kubernetes.runtime-account-receipt/v1" &&
                value.Kind == "ServiceAccount" && value.Name == target.Name + "-runtime",
            _ when fact.Role.StartsWith("adopted-", StringComparison.Ordinal) =>
                fact.Format == 1 && fact.Contract == "haby.kubernetes.adoption-takeover-receipt/v1" &&
                WorkloadAdoptionAction.ValidRole(fact.Role[8..]) && WorkloadAdoptionAction.Kind(fact.Role[8..]) switch
                {
                    "service" => value.Kind == "Service",
                    "headless" => fact.Role == "adopted-headless" && value.Kind == "Service",
                    "ingress" => value.Kind == "Ingress",
                    _ => false
                },
            _ => false
        };
        if (!known || value.Scope != target.Scope) throw new InvalidDataException("Deletion scope differs.");
        return new ReleaseTarget(fact.Role, ReleaseChange.Delete, value.Scope, value.Kind, value.Name, value.Identity);
    }

    WorkloadPlanItem IWorkloadReleaseDescriber.DescribeRemoval(WorkloadRemoval removal)
    {
        var target = RemovalDeployment(removal);
        _ = RemovalSnapshot.Read(removal.Observation, removal.ManagedIdentity, target.Identity);
        var targets = removal.Facts.Where(fact => fact.Role != "primary-action" && !fact.Retired)
            .Select(fact => RemovalTarget(target, fact)).ToArray();
        return new(removal.Component, removal.Workload, "kubernetes.workload/v1alpha1", target.Name, removal.Confirmation.Image, [])
        {
            Release = new(ReleaseChange.Delete, removal.Provider, targets)
        };
    }

    WorkloadReleaseView IWorkloadReleaseDescriber.DescribeAddition(ManifestRevision revision, DurablePlanningInputs inputs,
        ProviderInput.Workload subject, WorkloadAddition addition)
    {
        var workload = InternalDeploymentAction.Resolve(inputs, revision.ApplicationVersion.Value, subject);
        var proof = KubernetesAdoptionObjects.Decode(addition.Proof);
        if (addition.Target != RuntimeIdentityCodec.Target(workload) ||
            proof is not { Objects: not null, Target: not null, Routes: not null, Documents: not null, Changes: not null } ||
            proof.Objects.Any(item => item is null) || !proof.Documents.SequenceEqual(addition.PrepareDocuments) ||
            proof.NamedServices?.Any(x => x?.Service is not { Addresses: not null, Families: not null, Ports: not null } ||
                x.Service.Ports.Any(port => port is null)) == true ||
            proof.NamedIngresses?.Any(x => x is null) == true)
            throw new InvalidDataException("Release acquisition evidence differs.");
        InternalAdoptionTakeoverAction.ValidateProof(workload, addition.Member, proof, inputs.Providers.Entries[subject]);
        return new(ReleaseChange.Create, addition.Member.Provider, proof.Objects.OrderBy(x => x.Role, StringComparer.Ordinal)
            .Select(x => new ReleaseTarget(x.Role, x.Action switch
            {
                AdoptionObjectAction.Create => ReleaseChange.Create,
                AdoptionObjectAction.Adopt => ReleaseChange.Adopt,
                _ => throw new InvalidDataException("Unknown acquisition action.")
            }, proof.Namespace, x.Kind, x.Name, x.Uid)).ToArray());
    }

    WorkloadUpdateReview IWorkloadUpdateDescriber.DescribeUpdate(ManifestRevision revision, DurablePlanningInputs inputs,
        ProviderInput.Workload subject, WorkloadUpdateDocument update, WorkloadUpdateMember member) =>
        Review(InternalDeploymentAction.Resolve(inputs, revision.ApplicationVersion.Value, subject), update, member);

    internal static WorkloadUpdateReview Review(EffectiveWorkload workload, WorkloadUpdateDocument update, WorkloadUpdateMember member)
    {
        if (member.Delta.Format != DeploymentImageUpdate.Format || member.Delta.Json is null ||
            JsonSerializer.Deserialize(member.Delta.Json, DeploymentUpdateMetadata.Default.DeploymentImageUpdateDocument) is not { Version: 1 } delta ||
            DeploymentImageUpdate.Payload(delta) != member.Delta)
            throw new InvalidDataException("Unknown Deployment delta.");
        var intent = DeploymentIntents.Decode(delta.PreviousIntent);
        var receipt = DeploymentIntents.DecodeReceipt(delta.PreviousReceipt);
        _ = DeploymentReadiness.Budget(delta.PreviousIntent, delta.PreviousReceipt);
        var before = receipt.Projection;
        var target = DeploymentIntents.ProjectionFor(workload);
        var expectedClass = DeploymentImageUpdate.Classify(before.Image, target.Image, delta.Replicas, delta.MinReadySeconds, delta.RolloutSeconds);
        if (intent.Owner != update.Deployment || intent.ManagedWorkload != member.ManagedIdentity ||
            intent.Component != member.Component || intent.Workload != member.Workload ||
            intent.TargetGeneration != (member.OriginGeneration ?? update.BaselineGeneration) ||
            intent.Namespace != workload.Placement.Declaration.Namespace || intent.Name != workload.Objects.Single(x => x.Kind == "Deployment").Name ||
            intent.Binding.Provider != workload.Provider.Instance.ToString() || intent.Binding.Configuration != workload.Provider.Configuration.Value ||
            intent.Binding.Implementation != workload.Provider.Implementation.Value || intent.Binding.Environment != workload.Provider.Environment.ToString() ||
            receipt.Uid != delta.Uid || delta.Maintenance != member.Maintenance || delta.Maintenance is { } scale && scale.Uid != receipt.Uid ||
            (member.StartReplicas is not null) != (member.Maintenance?.StopReference is not null) ||
            member.StartReplicas is < 0 or > 10000 ||
            member.StartReplicas is { } start && (member.Maintenance is not { Valid: true, EffectiveReplicas: 0 } ||
                delta.Replicas is { } changed && start != changed.Target) ||
            delta.PreviousImage != before.Image || delta.TargetImage != target.Image || delta.Classification != expectedClass ||
            delta.Replicas is { } replicas && (!CorrectiveReplicaDelta.IsValid(replicas.Previous, replicas.Target) || replicas.Target != target.Replicas) ||
            (delta.MinReadySeconds is not null) != (before.MinReadySeconds != target.MinReadySeconds) ||
            (delta.RolloutSeconds is not null) != (before.ProgressDeadlineSeconds != target.ProgressDeadlineSeconds) ||
            delta.MinReadySeconds is { } min && (min.Previous != before.MinReadySeconds || min.Target != target.MinReadySeconds) ||
            delta.RolloutSeconds is { } deadline && (deadline.Previous != before.ProgressDeadlineSeconds || deadline.Target != target.ProgressDeadlineSeconds))
            throw new InvalidDataException("Deployment review evidence differs.");

        var preserved = member.RetainsDeployment || update.TargetGeneration == update.BaselineGeneration;
        var delivery = Delivery(workload, update, member, before.Runtime, preserved);
        // Keep only template differences. Reuse the adapter's quantity semantics
        // and account for bootstrap changes separately from the other fields.
        var template = target with
        {
            Replicas = before.Replicas,
            MinReadySeconds = before.MinReadySeconds,
            ProgressDeadlineSeconds = before.ProgressDeadlineSeconds,
            Strategy = before.Strategy,
            MaxSurge = before.MaxSurge,
            MaxUnavailable = before.MaxUnavailable,
            Runtime = before.Runtime,
            AdoptedAccount = before.AdoptedAccount,
            AdoptedSelector = before.AdoptedSelector,
            Resources = DeploymentResources.Same(before.Resources, target.Resources) ? before.Resources : target.Resources
        };
        var rollout = delivery == DeliveryChange.Prepare ||
            JsonSerializer.Serialize(before, KernelJson.Default.DeploymentProjection) != JsonSerializer.Serialize(template, KernelJson.Default.DeploymentProjection);
        if (preserved && (rollout || target.Strategy != before.Strategy || target.MaxSurge != before.MaxSurge ||
            target.MaxUnavailable != before.MaxUnavailable || target.MinReadySeconds != before.MinReadySeconds ||
            target.ProgressDeadlineSeconds != before.ProgressDeadlineSeconds ||
            delta.Replicas is not null && member.StartReplicas is null && member.Maintenance?.EffectiveReplicas != target.Replicas))
            throw new InvalidDataException("Retained Deployment differs.");
        var review = new WorkloadUpdateReview(preserved ? DeploymentChange.NoChange :
            rollout ? DeploymentChange.TemplateRollout : DeploymentChange.PatchInPlace, delivery, member.StartReplicas);
        if (update.Release is null) return review;
        if (RuntimeIdentityCodec.Target(workload) != new InternalManagedTarget(member.TargetContract, member.TargetFormat, member.TargetPayload))
            throw new InvalidDataException("Shared Workload target differs.");
        if (member.CompanionUpdates is { Length: > 0 }) throw new InvalidDataException("Companion review required.");
        var action = preserved && delta.Replicas is null ? ReleaseChange.Unchanged : ReleaseChange.Update;
        return review with
        {
            ReservedNames = workload.Objects.Where(x => x.Kind != "Deployment").Select(x => (x.Namespace, x.Kind, x.Name)).ToArray(),
            Release = new(action, Guid.Parse(receipt.Binding.Provider),
                [new("deployment", action, receipt.Namespace, "Deployment", receipt.Name, receipt.Uid)])
        };
    }

    private static DeliveryChange? Delivery(EffectiveWorkload workload, WorkloadUpdateDocument update, WorkloadUpdateMember member,
        DeploymentRuntime? before, bool preserved)
    {
        var documents = workload.Declaration.Documents.Select(x => x.Value).Order(StringComparer.Ordinal).ToArray();
        if (documents.Length == 0 && before is null && member.PrepareDocuments.Length == 0 && !member.RetainsDelivery &&
            !update.RetainedBindings.Any(x => x.ManagedIdentity == member.ManagedIdentity)) return null;
        if (before is null || documents.Length == 0) throw new InvalidDataException("Deployment delivery identity differs.");
        var binding = update.RetainedBindings.Single(x => x.ManagedIdentity == member.ManagedIdentity);
        var bootstrap = RuntimeBootstrapCodec.Decode(before.Bootstrap);
        var retained = update.RetainedPublications.Where(x => x.Binding == binding.Id).ToArray();
        var replaced = update.ObsoletePublications.Where(x => x.Binding == binding.Id).ToArray();
        var reuse = preserved || member.RetainsDelivery;
        var publications = reuse ? retained : replaced;
        if (binding.Id == Guid.Empty || binding.Token == Guid.Empty || bootstrap.BindingId != binding.Id.ToString("D") ||
            publications.Length != bootstrap.Documents.Count || publications.Select(x => x.Permission).Distinct().Count() != publications.Length ||
            publications.Any(x => x.BindingToken != binding.Token || x.Permission == Guid.Empty || x.PermissionToken == Guid.Empty ||
                x.Receipt == Guid.Empty || !InitialRetirementInventory.Hash(x.ReceiptHash) || string.IsNullOrEmpty(x.Request)) ||
            !publications.Select(x => x.Revision.ToString("D")).ToHashSet(StringComparer.Ordinal).SetEquals(bootstrap.Documents.Values) ||
            (reuse ? replaced.Length != 0 || member.PrepareDocuments.Length != 0 || !documents.SequenceEqual(bootstrap.Documents.Keys) :
                retained.Length != 0 || !documents.SequenceEqual(member.PrepareDocuments)))
            throw new InvalidDataException("Deployment publication evidence differs.");
        return reuse ? DeliveryChange.Reuse : DeliveryChange.Prepare;
    }

    public WorkloadPlanItem Describe(ManifestRevision revision, DurablePlanningInputs inputs, ProviderInput.Workload subject)
    {
        var effective = InternalDeploymentAction.Resolve(inputs, revision.ApplicationVersion.Value, subject);
        return new(subject.Component.Value, subject.Id.Value, inputs.Providers.Declaration.Spec.Components[subject.Component].Workloads[subject.Id].Type.Value,
            effective.Objects.Single(x => x.Kind == "Deployment").Name, effective.ImageReference,
            effective.Declaration.Documents.Select(x => x.Value).Order(StringComparer.Ordinal).ToArray());
    }
}
