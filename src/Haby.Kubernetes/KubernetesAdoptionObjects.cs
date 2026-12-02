using System.Text.Json;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Kubernetes.Contracts;
using k8s;
using k8s.Models;

namespace Haby.Kubernetes;

internal static class KubernetesAdoptionObjects
{
    internal static void DeploymentBaseline(V1Deployment deployment, EffectiveWorkload workload, KubernetesAdoptionProof proof)
    {
        var spec = DeploymentObjects.Read(deployment)["spec"]!.AsObject();
        var pod = spec["template"]!["spec"]!.AsObject();
        var template = deployment.Spec.Template.Metadata ?? throw new InvalidDataException("Pod metadata unavailable.");
        KubernetesAdoptionPlanning.NoHabyIdentity(template);
        var selector = deployment.Spec.Selector;
        if (selector.MatchExpressions is { Count: > 0 } || selector.MatchLabels is not { Count: > 0 and <= 64 } labels ||
            template.Labels is null || labels.Any(x => !template.Labels.TryGetValue(x.Key, out var value) || x.Value != value))
            throw new InvalidDataException("Invalid immutable selector.");
        var containers = pod["containers"]!.AsArray();
        var main = containers.Single(x => x?["name"]?.GetValue<string>() == proof.Baseline.Container)!;
        KubernetesAdoptionPlanning.ValidateBootstrap(proof.Source, pod, containers, main);
        var actual = KubernetesAdoptionPlanning.ReadDeployment(spec, proof.Baseline.Container, main["image"]!.GetValue<string>(),
            pod["serviceAccountName"]?.GetValue<string>() ?? "default", KubernetesAdoptionPlanning.SelectorHash(labels));
        if (proof.Baseline != actual) throw new InvalidDataException("Deployment adoption baseline changed.");
        var projected = DeploymentIntents.ProjectionFor(proof.Source == AdoptionConfigurationSource.PreviousSource
            ? workload with { Declaration = workload.Declaration with { Documents = [] } } : workload);
        DeploymentObjects.Matches(spec.Parent!.AsObject(), projected with
        {
            Image = actual.Image,
            Replicas = actual.Replicas,
            MinReadySeconds = actual.MinReadySeconds,
            ProgressDeadlineSeconds = actual.DeadlineSeconds,
            Strategy = actual.Strategy,
            MaxSurge = actual.MaxSurge,
            MaxUnavailable = actual.MaxUnavailable
        });
    }

    internal static void ServiceBaseline(V1Service service, EffectiveWorkload workload, KubernetesAdoptionProof proof)
    {
        var saved = proof.Service;
        var observed = KubernetesAdoptionPlanning.ReadService(service, workload);
        if (service.Spec.Selector is null || KubernetesAdoptionPlanning.SelectorHash(service.Spec.Selector) != proof.Baseline.Selector ||
            observed.Type != saved.Type || observed.FamilyPolicy != saved.FamilyPolicy || !observed.Addresses.SequenceEqual(saved.Addresses) ||
            !observed.Families.SequenceEqual(saved.Families) || !observed.Ports.SequenceEqual(saved.Ports))
            throw new InvalidDataException("Service adoption baseline changed.");
    }

    internal static void IngressBaseline(V1Ingress ingress, EffectiveWorkload workload, KubernetesAdoptionProof proof)
    {
        var serviceName = proof.Objects.Single(x => x.Role == "service").Name;
        if (!KubernetesAdoptionPlanning.ReadIngress(ingress, workload, serviceName, proof.Service).SequenceEqual(proof.Routes))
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
                    // DeploymentKernel already holds the exact original UID, baseline and takeover marker.
                    break;
                case "service":
                    var service = await Read(ct => client.CoreV1.ReadNamespacedServiceAsync(target.Name, scope, cancellationToken: ct));
                    ServiceBaseline(service, workload, proof);
                    RequireTakeover(service.Metadata, target, scope, receipts[target.Role]);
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
                case "headless":
                    var headless = await Read(ct => client.CoreV1.ReadNamespacedServiceAsync(target.Name, scope, cancellationToken: ct));
                    var dependency = JsonSerializer.Deserialize(receipts[target.Role], AdoptionHeadlessJson.Default.AdoptionHeadlessReceipt);
                    if (dependency is null || headless.Metadata.Uid != dependency.Uid || !InternalAdoptionHeadlessAction.Matches(headless, dependency.Intent))
                        throw new InvalidDataException("Adoption Headless Service drift.");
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

    internal static void RequireTakeover(V1ObjectMeta metadata, AdoptionObjectProof target, string scope, string receipt)
    {
        var saved = JsonSerializer.Deserialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
        if (saved is null || saved.Uid != target.Uid ||
            !KubernetesAdoptionOwnership.Confirmed(metadata, scope, target.Name, saved.Uid, saved.Intent.Ownership))
            throw new InvalidDataException("Adopted object drift.");
    }

    internal static KubernetesAdoptionProof Decode(DurableActionPayload payload)
    {
        if (payload.Format != KubernetesAdoptionPlanning.Format || payload.Json.Length is < 1 or > 32768)
            throw new InvalidDataException("Adoption proof unavailable.");
        return JsonSerializer.Deserialize(payload.Json, AdoptionProofJson.Default.KubernetesAdoptionProof)
            ?? throw new InvalidDataException("Invalid adoption proof.");
    }
}
