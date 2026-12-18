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
        var named = proof.NamedServices is null ? null : workload.Services.Single(item => "service:" + item.Key == target.Role);
        var headless = named?.Headless ?? target.Role == "headless";
        var saved = (proof.NamedServices?.Single(item => item.Role == target.Role).Service ?? (headless ? proof.Headless : proof.Service)) ?? throw new InvalidDataException("Service evidence unavailable.");
        var observed = KubernetesAdoptionPlanning.ReadService(service, workload, headless, named);
        IReadOnlyDictionary<string, string> selector = proof.NamedServices?.Single(item => item.Role == target.Role).ExclusiveSelector ??
            (IReadOnlyDictionary<string, string>)InternalAdoptionTakeoverAction.Selector(proof, ownership);
        if (service.Spec.Selector is not { } actual || actual.Count != selector.Count ||
            selector.Any(pair => !actual.TryGetValue(pair.Key, out var value) || pair.Value != value) ||
            observed.Type != saved.Type || !observed.Ports.SequenceEqual(saved.Ports) ||
            target.Action == AdoptionObjectAction.Adopt && !SameNetwork(saved, observed))
            throw new InvalidDataException("Service baseline changed.");
        return observed;
    }

    internal static bool SameNetwork(AdoptionService left, AdoptionService right) =>
        left.Type == right.Type && left.FamilyPolicy == right.FamilyPolicy &&
        left.Addresses.SequenceEqual(right.Addresses) && left.Families.SequenceEqual(right.Families) &&
        left.Ports.SequenceEqual(right.Ports);

    internal static void IngressBaseline(V1Ingress ingress, EffectiveWorkload workload, KubernetesAdoptionProof proof, AdoptionObjectProof? target = null)
    {
        if (proof.NamedIngresses is not null)
        {
            var named = workload.Ingresses.Single(item => "ingress:" + item.Key == target?.Role);
            if (!KubernetesAdoptionPlanning.ReadNamedIngress(ingress, workload, named, proof.NamedServices!).SequenceEqual(proof.NamedIngresses.Single(item => item.Role == target?.Role).Routes))
                throw new InvalidDataException("Ingress adoption baseline changed.");
            return;
        }
        var serviceName = proof.Objects.Single(x => x.Role == "service").Name;
        if (!KubernetesAdoptionPlanning.ReadIngress(ingress, workload, serviceName, proof.Service ?? throw new InvalidDataException("Service adoption evidence unavailable.")).SequenceEqual(proof.Routes))
            throw new InvalidDataException("Ingress adoption baseline changed.");
    }

    internal static async Task ConfirmDependenciesAsync(k8s.Kubernetes client, InternalActionContext context, CancellationToken token, IReadinessReadAdmission? admission = null, bool runtimeAccountOnly = false)
    {
        var proof = InternalAdoptionTakeoverAction.Proof(context);
        var scope = proof.Namespace;
        var workload = InternalDeploymentAction.Resolve(context);
        if (!runtimeAccountOnly) await RequireExclusivityAsync(client, proof, token, new(Guid.Parse(context.Key.DeploymentId.ToString()), context.ManagedIdentity, context.Key.Generation.Value, context.Marker), admission);
        var receipts = context.AdoptionReceipts ?? throw new InvalidDataException("Adoption dependency proof unavailable.");
        foreach (var target in proof.Objects.Where(item => !runtimeAccountOnly || item.Role == "service-account"))
        {
            switch (WorkloadAdoptionAction.Kind(target.Role))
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
                    IngressBaseline(ingress, workload, proof, target);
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

        Task<T> Read<T>(Func<CancellationToken, Task<T>> read) where T : class => ReadDependencyAsync(read, admission, token);
    }

    internal static async Task ConfirmCurrentDependenciesAsync(k8s.Kubernetes client, InternalActionContext context, InternalActionContext original,
        CancellationToken token, IReadinessReadAdmission? admission)
    {
        var update = context.Update ?? throw new InvalidDataException("Current companion origin unavailable.");
        var objects = update.CurrentCompanions ?? throw new InvalidDataException("Current companion roster unavailable.");
        var workload = InternalDeploymentAction.Resolve(context);
        var deploymentReceipt = DeploymentIntents.DecodeReceipt(update.Receipt);
        var scope = workload.Placement.Declaration.Namespace;
        var expected = workload.Objects.Where(item => item.Kind is "Service" or "Ingress").Select(item => KubernetesAdoptionPlanning.Role(workload, item)).Order(StringComparer.Ordinal).ToArray();
        if (!expected.SequenceEqual(objects.Select(item => item.Role[8..]))) throw new InvalidDataException("Current companion roster differs.");
        var receipts = objects.Select(item =>
        {
            var receipt = JsonSerializer.Deserialize(item.Payload, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
            if (receipt is null || receipt.Retired || receipt.Intent.Role != item.Role[8..] || receipt.Intent.Ownership.Owner != deploymentReceipt.Owner ||
                receipt.Intent.Ownership.Managed != context.ManagedIdentity || receipt.Intent.Ownership.Generation != item.OriginGeneration ||
                receipt.Intent.Baseline.Provider != deploymentReceipt.Binding || receipt.Intent.Baseline.Namespace != scope ||
                receipt.Intent.Baseline.Objects.Single(value => value.Role == receipt.Intent.Role).Name != workload.Objects.Single(value => KubernetesAdoptionPlanning.Role(workload, value) == receipt.Intent.Role).Name)
                throw new InvalidDataException("Current companion receipt differs.");
            return receipt;
        }).ToArray();
        var services = receipts.Where(item => WorkloadAdoptionAction.Kind(item.Intent.Role) == "service").Select(item => new NamedServiceProof(item.Intent.Role,
            item.Network ?? throw new InvalidDataException("Current Service network unavailable."), item.Intent.Baseline.NamedServices!.Single(value => value.Role == item.Intent.Role).ExclusiveSelector)).ToArray();
        var selectors = services.Where(item => item.ExclusiveSelector is not null).Select(item => (IReadOnlyDictionary<string, string>)item.ExclusiveSelector!).ToArray();
        if (selectors.Length != 0)
        {
            var deployment = await ReadDependencyAsync(ct => client.AppsV1.ReadNamespacedDeploymentAsync(deploymentReceipt.Name, scope, cancellationToken: ct), admission, token);
            if (deployment.Metadata.Uid != deploymentReceipt.Uid) throw new InvalidDataException("Current Deployment identity changed.");
            DeploymentObjects.Ownership(DeploymentObjects.Read(deployment), DeploymentIntents.Decode(update.Intent));
            await NamedServiceExclusivity.RequireAsync(client, deployment, selectors, token, admission);
        }
        foreach (var receipt in receipts)
        {
            var target = receipt.Intent.Baseline.Objects.Single(item => item.Role == receipt.Intent.Role);
            if (target.Kind == "Service")
            {
                var declaration = workload.Services.Single(item => "service:" + item.Key == target.Role);
                var saved = services.Single(item => item.Role == target.Role);
                var actual = await ReadDependencyAsync(ct => client.CoreV1.ReadNamespacedServiceAsync(target.Name, scope, cancellationToken: ct), admission, token);
                var selector = saved.ExclusiveSelector ?? (IReadOnlyDictionary<string, string>)InternalAdoptionTakeoverAction.Selector(receipt.Intent.Baseline, receipt.Intent.Ownership);
                if (!KubernetesAdoptionOwnership.Confirmed(actual.Metadata, scope, target.Name, receipt.Uid, receipt.Intent.Ownership) ||
                    !SameNetwork(saved.Service, KubernetesAdoptionPlanning.ReadService(actual, workload, declaration.Headless, declaration)) ||
                    actual.Spec.Selector is not { } labels || labels.Count != selector.Count || selector.Any(pair => !labels.TryGetValue(pair.Key, out var value) || value != pair.Value))
                    throw new InvalidDataException("Current Service state changed.");
            }
            else if (target.Kind == "Ingress")
            {
                var declaration = workload.Ingresses.Single(item => "ingress:" + item.Key == target.Role);
                var actual = await ReadDependencyAsync(ct => client.NetworkingV1.ReadNamespacedIngressAsync(target.Name, scope, cancellationToken: ct), admission, token);
                if (!KubernetesAdoptionOwnership.Confirmed(actual.Metadata, scope, target.Name, receipt.Uid, receipt.Intent.Ownership) ||
                    !KubernetesAdoptionPlanning.ReadNamedIngress(actual, workload, declaration, services).SequenceEqual(receipt.Intent.Baseline.NamedIngresses!.Single(item => item.Role == target.Role).Routes))
                    throw new InvalidDataException("Current Ingress state changed.");
            }
            else throw new InvalidDataException("Unknown current named companion.");
        }
        await ConfirmDependenciesAsync(client, original, token, admission, runtimeAccountOnly: true);
    }

    internal static async Task<T> ReadDependencyAsync<T>(Func<CancellationToken, Task<T>> read, IReadinessReadAdmission? admission, CancellationToken token) where T : class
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

    internal static async Task RequireExclusivityAsync(k8s.Kubernetes client, KubernetesAdoptionProof proof, CancellationToken token,
        AdoptionOwnership? createdDeployment = null, IReadinessReadAdmission? admission = null)
    {
        var selectors = proof.NamedServices?.Where(item => item.ExclusiveSelector is not null)
            .Select(item => (IReadOnlyDictionary<string, string>)item.ExclusiveSelector!).ToArray() ?? [];
        var target = proof.Objects.Single(item => item.Role == "deployment");
        var vacant = target.Uid is null && proof.NamedServices is not null && proof.SelectorLabels is not null;
        if (vacant) selectors = [proof.SelectorLabels!];
        if (selectors.Length == 0) return;
        V1Deployment deployment;
        try { deployment = await ReadDependencyAsync(ct => client.AppsV1.ReadNamespacedDeploymentAsync(target.Name, proof.Namespace, cancellationToken: ct), admission, token); }
        catch (k8s.Autorest.HttpOperationException error) when (vacant && error.Response?.StatusCode == System.Net.HttpStatusCode.NotFound)
        {
            await NamedServiceExclusivity.RequireVacantAsync(client, proof.Namespace, target.Name, selectors, token, admission);
            return;
        }
        if (vacant ? createdDeployment is null || !KubernetesAdoptionOwnership.Confirmed(deployment.Metadata, proof.Namespace, target.Name, deployment.Metadata.Uid, createdDeployment) : deployment.Metadata.Uid != target.Uid)
            throw new InvalidDataException("Deployment selector identity changed.");
        if (deployment.Metadata.NamespaceProperty != proof.Namespace || deployment.Spec.Selector.MatchLabels is not { } labels ||
            proof.SelectorLabels is null || !labels.OrderBy(x => x.Key, StringComparer.Ordinal).SequenceEqual(proof.SelectorLabels))
            throw new InvalidDataException("Deployment selector identity changed.");
        await NamedServiceExclusivity.RequireAsync(client, deployment, selectors, token, admission);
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
