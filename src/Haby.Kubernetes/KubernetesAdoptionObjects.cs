using System.Text.Json;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Kubernetes.Contracts;
using k8s;
using k8s.Models;

namespace Haby.Kubernetes;

internal static class KubernetesAdoptionObjects
{
    internal static AdoptionService ServiceBaseline(V1Service service, EffectiveWorkload workload, KubernetesAdoptionProof proof,
        AdoptionObjectProof target, AdoptionOwnership ownership)
    {
        var headless = target.Role == "headless";
        var saved = (headless ? proof.Headless : proof.Service) ?? throw new InvalidDataException("Service evidence unavailable.");
        var observed = KubernetesAdoptionPlanning.ReadService(service, workload, headless);
        var selector = InternalAdoptionTakeoverAction.Selector(proof, ownership);
        if (service.Spec.Selector is not { } actual || actual.Count != selector.Count ||
            selector.Any(pair => !actual.TryGetValue(pair.Key, out var value) || pair.Value != value) ||
            observed.Type != saved.Type || !observed.Ports.SequenceEqual(saved.Ports) ||
            target.Action == AdoptionObjectAction.Adopt && !SameNetwork(saved, observed))
            throw new InvalidDataException("Service baseline changed.");
        return observed;
    }

    private static bool SameNetwork(AdoptionService left, AdoptionService right) =>
        left.Type == right.Type && left.FamilyPolicy == right.FamilyPolicy &&
        left.Addresses.SequenceEqual(right.Addresses) && left.Families.SequenceEqual(right.Families) &&
        left.Ports.SequenceEqual(right.Ports);

    internal static void IngressBaseline(V1Ingress ingress, EffectiveWorkload workload, KubernetesAdoptionProof proof)
    {
        var serviceName = proof.Objects.Single(x => x.Role == "service").Name;
        if (!KubernetesAdoptionPlanning.ReadIngress(ingress, workload, serviceName, proof.Service ?? throw new InvalidDataException("Service adoption evidence unavailable.")).SequenceEqual(proof.Routes))
            throw new InvalidDataException("Ingress adoption baseline changed.");
    }

    internal static async Task ConfirmDependenciesAsync(k8s.Kubernetes client, InternalActionContext context, CancellationToken token, IReadinessReadAdmission? admission = null)
    {
        var proof = InternalAdoptionTakeoverAction.Proof(context);
        var scope = proof.Namespace;
        var workload = InternalDeploymentAction.Resolve(context);
        var receipts = context.AdoptionReceipts ?? throw new InvalidDataException("Adoption dependency proof unavailable.");
        foreach (var target in proof.Objects)
        {
            switch (target.Role)
            {
                case "deployment":
                    // The Deployment kernel checks the frozen UID and baseline in its own conditional write.
                    break;
                case "service":
                case "headless":
                    var service = await Read(ct => client.CoreV1.ReadNamespacedServiceAsync(target.Name, scope, cancellationToken: ct));
                    var savedService = RequireTakeover(service.Metadata, target, scope, receipts[target.Role]);
                    var network = ServiceBaseline(service, workload, proof, target, savedService.Intent.Ownership);
                    if (savedService.Network is null || !SameNetwork(savedService.Network, network))
                        throw new InvalidDataException("Confirmed Service network changed.");
                    break;
                case "ingress":
                    var ingress = await Read(ct => client.NetworkingV1.ReadNamespacedIngressAsync(target.Name, scope, cancellationToken: ct));
                    IngressBaseline(ingress, workload, proof);
                    RequireTakeover(ingress.Metadata, target, scope, receipts[target.Role]);
                    break;
                case "service-account":
                    var account = await Read(ct => client.CoreV1.ReadNamespacedServiceAccountAsync(target.Name, scope, cancellationToken: ct));
                    var saved = RuntimeIdentityCodec.Receipt(receipts[target.Role]);
                    if (account.AutomountServiceAccountToken != false ||
                        !KubernetesAdoptionOwnership.Confirmed(account.Metadata, scope, target.Name, saved.Uid,
                            new(saved.Intent.Owner, saved.Intent.ManagedWorkload, saved.Intent.Generation, saved.Intent.Operation)))
                        throw new InvalidDataException("Adoption runtime account drift.");
                    break;
                default:
                    throw new InvalidDataException("Unknown adoption dependency.");
            }
        }

        async Task<T> Read<T>(Func<CancellationToken, Task<T>> read) where T : class
        {
            if (admission is null) return await read(token);
            T? value = null;
            await admission.RunAsync(async ct =>
            {
                value = await read(ct);
                return new(RolloutOutcome.NotObserved, "adoption-dependency-read");
            }, token);
            return value ?? throw new InvalidDataException("Adoption dependency unavailable.");
        }
    }

    internal static AdoptionTakeoverReceipt RequireTakeover(V1ObjectMeta metadata, AdoptionObjectProof target, string scope, string receipt)
    {
        var saved = JsonSerializer.Deserialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
        if (saved is null || saved.Intent.Role != target.Role ||
            saved.Intent.Baseline.Objects.SingleOrDefault(x => x.Role == target.Role) != target ||
            target.Action == AdoptionObjectAction.Adopt && saved.Uid != target.Uid ||
            !KubernetesAdoptionOwnership.Confirmed(metadata, scope, target.Name, saved.Uid, saved.Intent.Ownership))
            throw new InvalidDataException("Acquired object drift.");
        return saved;
    }

    internal static KubernetesAdoptionProof Decode(DurableActionPayload payload)
    {
        if (payload.Format != KubernetesAdoptionPlanning.Format || payload.Json.Length is < 1 or > 32768)
            throw new InvalidDataException("Adoption proof unavailable.");
        return JsonSerializer.Deserialize(payload.Json, AdoptionProofJson.Default.KubernetesAdoptionProof) is { Version: 2 } proof
            ? proof : throw new InvalidDataException("Invalid adoption proof.");
    }
}
