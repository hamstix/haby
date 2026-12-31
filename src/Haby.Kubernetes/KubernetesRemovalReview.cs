using System.Text.Json;
using Haby.Application;

namespace Haby.Kubernetes;

// The current Applied terminal action supplies the identity, never a new declaration.
// This projection is for review only and grants no live deletion authority.
internal static class KubernetesRemovalReview
{
    internal static WorkloadObjectTarget Deployment(OwnedObjectOrigin origin, string intent, string receipt)
    {
        _ = DeploymentReadiness.Budget(intent, receipt);
        var planned = DeploymentIntents.Decode(intent);
        var saved = DeploymentIntents.DecodeReceipt(receipt);
        if (origin.Role != "deployment" || origin.Provider.Input is not ProviderInput.Workload subject ||
            subject.Component.Value != planned.Component || subject.Id.Value != planned.Workload ||
            planned.ExpectedUid is { } uid && saved.Uid != uid) throw Invalid();
        Require(origin, saved.Binding, saved.Namespace, saved.Name,
            new(saved.Owner, saved.ManagedWorkload, saved.TargetGeneration, saved.Operation), saved.Source);
        return new(saved.Namespace, "Deployment", saved.Name, saved.Uid);
    }

    internal static WorkloadObjectTarget Account(OwnedObjectOrigin origin, string intent, string receipt)
    {
        var saved = RuntimeIdentityCodec.Receipt(receipt);
        var planned = saved.Intent;
        if (origin.Role != "runtime-identity" || RuntimeIdentityCodec.Encode(planned) != intent) throw Invalid();
        Require(origin, planned.Binding, planned.Namespace, null,
            new(planned.Owner, planned.ManagedWorkload, planned.Generation, planned.Operation), saved.Source);
        return new(planned.Namespace, "ServiceAccount", planned.Name, saved.Uid);
    }

    internal static WorkloadObjectTarget Companion(string role, OwnedObjectOrigin origin, string intent, string receipt)
    {
        var saved = JsonSerializer.Deserialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
        if (saved is not { Retired: false, Intent: { Version: 1, Baseline: { Objects: not null } baseline } planned } ||
            planned.Role is null || WorkloadAdoptionAction.Kind(planned.Role) != role ||
            saved.Uid is not { Length: > 0 and <= 128 } ||
            origin.Role != "adopted-" + planned.Role || origin.Provider.Input is not ProviderInput.Workload subject ||
            baseline.Component != subject.Component.Value || baseline.Workload != subject.Id.Value ||
            planned.Lifecycle is not null && planned.ServiceUpdate is not null ||
            planned.Lifecycle is { Action: not (NamedNetworkAction.Create or NamedNetworkAction.Update) }) throw Invalid();
        if (baseline.Objects.Any(x => x is null) ||
            baseline.Objects.Where(x => x.Role == planned.Role).ToArray() is not [var target] ||
            planned.Lifecycle is { } lifecycle && (lifecycle.Target != target || lifecycle.Proof is null ||
                JsonSerializer.Serialize(lifecycle.Proof, AdoptionProofJson.Default.KubernetesAdoptionProof) !=
                JsonSerializer.Serialize(baseline, AdoptionProofJson.Default.KubernetesAdoptionProof))) throw Invalid();
        var kind = WorkloadAdoptionAction.Kind(planned.Role) switch
        {
            "service" or "headless" => "Service",
            "ingress" => "Ingress",
            _ => throw Invalid()
        };
        if (kind == "Service") RequireNetwork(saved, baseline, target);
        if (target.Kind != kind || target.Group != (kind == "Service" ? "" : "networking.k8s.io") ||
            !InternalAdoptionTakeoverAction.ReceiptMatches(role, saved, intent, origin.Observed) ||
            target.Action is not (AdoptionObjectAction.Adopt or AdoptionObjectAction.Create or AdoptionObjectAction.Update) ||
            (target.Action == AdoptionObjectAction.Create ? target.Uid is not null : target.Uid != saved.Uid) ||
            planned.ServiceUpdate is { } delta && (delta.Role != planned.Role || delta.Name != target.Name || delta.Uid != saved.Uid))
            throw Invalid();
        Require(origin, baseline.Provider, baseline.Namespace, null, planned.Ownership, saved.Source);
        return new(baseline.Namespace, kind, target.Name, saved.Uid);
    }

    private static void RequireNetwork(AdoptionTakeoverReceipt saved, KubernetesAdoptionProof baseline, AdoptionObjectProof target)
    {
        AdoptionService? expected;
        if (target.Role.Contains(':'))
        {
            if (baseline.NamedServices is not { } services || services.Any(x => x is null) ||
                services.Where(x => x.Role == target.Role).ToArray() is not [var named]) throw Invalid();
            expected = named.Service;
        }
        else expected = target.Role == "headless" ? baseline.Headless : baseline.Service;
        if (saved.Intent.ServiceUpdate is { } update) expected = update.Target;
        if (!Complete(expected) || !Complete(saved.Network) ||
            !KubernetesAdoptionPlanning.ValidNetwork(saved.Network!, expected!.Addresses is ["None"]) ||
            !saved.Network!.Ports.SequenceEqual(expected.Ports)) throw Invalid();

        static bool Complete(AdoptionService? value) => value is
        { Type: "ClusterIP", Addresses: not null, Families: not null, Ports.Length: > 0 } &&
            value.Addresses.All(x => !string.IsNullOrEmpty(x)) && value.Families.All(x => !string.IsNullOrEmpty(x)) &&
            value.Ports.All(x => x is not null);
    }

    private static void Require(OwnedObjectOrigin origin, KubernetesBinding binding, string scope, string? deployment,
        AdoptionOwnership owner, ConfirmationSource source)
    {
        var provider = origin.Provider;
        if (origin.Target is not { Contract: "haby.kubernetes.workload-target/v1", Format: 1 } ||
            JsonSerializer.Deserialize(origin.Target.Payload, RuntimeIdentityJson.Default.WorkloadTarget) is not { } target ||
            target.Namespace != scope || deployment is not null && deployment != target.BaseName ||
            binding != new KubernetesBinding(provider.Environment.ToString(), provider.Instance.ToString(),
                provider.Configuration.Value, provider.Implementation.Value) ||
            owner != new AdoptionOwnership(origin.Deployment, origin.Managed, origin.Generation, origin.Marker) ||
            source != (origin.Observed ? ConfirmationSource.Observation : ConfirmationSource.Response)) throw Invalid();
    }

    private static InvalidDataException Invalid() => new("Current object review differs from the terminal action.");
}
