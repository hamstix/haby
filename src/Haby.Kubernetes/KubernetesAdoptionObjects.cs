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
        var observed = KubernetesAdoptionPlanning.ReadService(service, workload, headless, named, saved.ReplacementSelector is not null);
        IReadOnlyDictionary<string, string> selector = proof.NamedServices?.Single(item => item.Role == target.Role).ExclusiveSelector ?? saved.ReplacementSelector ??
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
        left.Ports.SequenceEqual(right.Ports) &&
        (left.ReplacementSelector is null ? right.ReplacementSelector is null : right.ReplacementSelector is { } other &&
            left.ReplacementSelector.Count == other.Count && left.ReplacementSelector.All(pair => other.GetValueOrDefault(pair.Key) == pair.Value));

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

    internal static async Task<IWorkloadSelectionSnapshot?> ConfirmDependenciesAsync(k8s.Kubernetes client, InternalActionContext context,
        CancellationToken token, IReadinessReadAdmission? admission = null, bool runtimeAccountOnly = false, bool requireVacancy = false,
        bool partial = false)
    {
        var proof = InternalAdoptionTakeoverAction.Proof(context);
        var scope = proof.Namespace;
        var workload = InternalDeploymentAction.Resolve(context);
        var receipts = context.AdoptionReceipts ?? throw new InvalidDataException("Adoption dependency proof unavailable.");
        var ownership = new AdoptionOwnership(Guid.Parse(context.Key.DeploymentId.ToString()), context.ManagedIdentity, context.Key.Generation.Value, context.Marker);
        var snapshot = runtimeAccountOnly ? null : await RequireExclusivityAsync(client, proof, token, ownership, admission,
            receipts, requireVacancy: requireVacancy, requireSnapshot: partial);
        foreach (var target in proof.Objects.Where(item => !runtimeAccountOnly || item.Role == "service-account"))
        {
            if (target.Role != "deployment" && !receipts.ContainsKey(target.Role))
            {
                if (!partial) throw new InvalidDataException("Missing companion receipt.");
                await RequirePendingDependencyAsync(client, workload, proof, target, ownership, token);
                continue;
            }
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

        return snapshot;
        Task<T> Read<T>(Func<CancellationToken, Task<T>> read) where T : class => ReadDependencyAsync(read, admission, token);
    }

    private static async Task RequirePendingDependencyAsync(k8s.Kubernetes client, EffectiveWorkload workload, KubernetesAdoptionProof proof,
        AdoptionObjectProof target, AdoptionOwnership ownership, CancellationToken token)
    {
        try
        {
            V1ObjectMeta metadata;
            switch (WorkloadAdoptionAction.Kind(target.Role))
            {
                case "service" or "headless":
                    var service = await client.CoreV1.ReadNamespacedServiceAsync(target.Name, proof.Namespace, cancellationToken: token);
                    metadata = service.Metadata;
                    _ = ServiceBaseline(service, workload, proof, target, ownership);
                    break;
                case "ingress":
                    var ingress = await client.NetworkingV1.ReadNamespacedIngressAsync(target.Name, proof.Namespace, cancellationToken: token);
                    metadata = ingress.Metadata;
                    IngressBaseline(ingress, workload, proof, target);
                    break;
                case "service-account":
                    metadata = (await client.CoreV1.ReadNamespacedServiceAccountAsync(target.Name, proof.Namespace, cancellationToken: token)).Metadata;
                    break;
                default: throw new InvalidDataException("Unsupported dependency.");
            }
            if (target.Action != AdoptionObjectAction.Adopt ||
                KubernetesAdoptionPlanning.Identity(metadata, proof.Namespace, target.Name, target.Role, target.Group, target.Kind) != target)
                throw new InvalidDataException("Pending dependency changed.");
        }
        catch (k8s.Autorest.HttpOperationException error) when (target.Action == AdoptionObjectAction.Create &&
            error.Response?.StatusCode == System.Net.HttpStatusCode.NotFound)
        { }
    }

    private static void RequireRemovable(V1ObjectMeta? metadata, bool expectedKind)
    {
        if (!expectedKind || metadata is null || string.IsNullOrWhiteSpace(metadata.ResourceVersion) ||
            metadata.DeletionTimestamp is not null || metadata.OwnerReferences is { Count: > 0 } ||
            metadata.Finalizers is { Count: > 0 })
            throw new InvalidDataException("Retirement dependency is not independently removable.");
    }

    internal static async Task ConfirmRemovalDependenciesAsync(k8s.Kubernetes client, InternalActionContext context,
        DeploymentReceipt deployment, WorkloadUpdateObject[] active, CancellationToken token, RemovalDependencies? progress = null)
    {
        if (context.ConfirmedFact is not { } fact || context.Runtime is not null || context.Update is not null ||
            active.Any(item => item.ManagedIdentity != context.ManagedIdentity || item.Retired))
            throw new InvalidDataException("Retirement dependency authority differs.");
        var identity = active.SingleOrDefault(item => item.Role == RuntimeIdentityCodec.Role);
        var companions = active.Where(item => item.Role.StartsWith("adopted-", StringComparison.Ordinal)).ToArray();
        if ((deployment.Projection.Runtime is null) != (identity is null) ||
            active.Length != companions.Length + (identity is null ? 0 : 1))
            throw new InvalidDataException("Retirement dependency roster differs.");
        progress?.RequireSubset(client, companions.Select(item => item.Role[8..]));
        if (ResolveLegacy())
        {
            var receipts = companions.ToDictionary(item => item.Role[8..], item => item.Payload, StringComparer.Ordinal);
            await ConfirmLegacyDependenciesAsync(client, context with { AdoptionReceipts = receipts }, token, null, active, progress);
        }
        else
        {
            var current = context with { ConfirmedFact = fact with { CurrentCompanions = companions } };
            await ConfirmCurrentDependenciesAsync(client, current, current, token, null, active, progress);
        }
        progress?.Complete();

        bool ResolveLegacy() => context.RetainedAdoption is not null &&
            InternalDeploymentAction.Resolve(context).Declaration.Services is null;
    }

    internal static async Task ConfirmCurrentDependenciesAsync(k8s.Kubernetes client, InternalActionContext context, InternalActionContext original,
        CancellationToken token, IReadinessReadAdmission? admission, WorkloadUpdateObject[]? removing = null,
        RemovalDependencies? progress = null)
    {
        var update = context.Update;
        var confirmed = context.ConfirmedFact;
        if (update is null && (confirmed is null || confirmed.Operation != context.Key || confirmed.ManagedIdentity != context.ManagedIdentity ||
            confirmed.Marker != context.Marker))
            throw new InvalidDataException("Current companion origin unavailable.");
        var objects = (update is not null ? update.CurrentCompanions : confirmed!.CurrentCompanions)
            ?? throw new InvalidDataException("Current companion roster unavailable.");
        var workload = InternalDeploymentAction.Resolve(context);
        var deploymentReceipt = DeploymentIntents.DecodeReceipt(update?.Receipt ?? confirmed!.Receipt);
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
        var known = new List<SelectionService>();
        foreach (var receipt in receipts)
        {
            var target = receipt.Intent.Baseline.Objects.Single(item => item.Role == receipt.Intent.Role);
            if (progress is not null && await progress.IsAbsentAsync(client, target.Role,
                new(scope, target.Kind, target.Name, receipt.Uid), token)) continue;
            if (target.Kind == "Service")
            {
                var declaration = workload.Services.Single(item => "service:" + item.Key == target.Role);
                var saved = services.Single(item => item.Role == target.Role);
                var actual = await ReadDependencyAsync(ct => client.CoreV1.ReadNamespacedServiceAsync(target.Name, scope, cancellationToken: ct), admission, token);
                if (removing is not null)
                {
                    if (actual is null) throw new InvalidDataException("Retirement dependency unavailable.");
                    RequireRemovable(actual.Metadata, actual is { ApiVersion: "v1", Kind: "Service" });
                }
                var selector = saved.ExclusiveSelector ?? (IReadOnlyDictionary<string, string>)InternalAdoptionTakeoverAction.Selector(receipt.Intent.Baseline, receipt.Intent.Ownership);
                if (!KubernetesAdoptionOwnership.Confirmed(actual.Metadata, scope, target.Name, receipt.Uid, receipt.Intent.Ownership) ||
                    !SameNetwork(saved.Service, KubernetesAdoptionPlanning.ReadService(actual, workload, declaration.Headless, declaration)) ||
                    actual.Spec.Selector is not { } labels || labels.Count != selector.Count || selector.Any(pair => !labels.TryGetValue(pair.Key, out var value) || value != pair.Value))
                    throw new InvalidDataException("Current Service state changed.");
                progress?.Present(target.Role, target.Kind, actual.Metadata);
                known.Add(new(target.Name, receipt.Uid, actual.Metadata.ResourceVersion, selector, receipt.Intent.Ownership));
            }
            else if (target.Kind == "Ingress")
            {
                var declaration = workload.Ingresses.Single(item => "ingress:" + item.Key == target.Role);
                var actual = await ReadDependencyAsync(ct => client.NetworkingV1.ReadNamespacedIngressAsync(target.Name, scope, cancellationToken: ct), admission, token);
                if (removing is not null)
                {
                    if (actual is null) throw new InvalidDataException("Retirement dependency unavailable.");
                    RequireRemovable(actual.Metadata, actual is { ApiVersion: "networking.k8s.io/v1", Kind: "Ingress" });
                }
                if (!KubernetesAdoptionOwnership.Confirmed(actual.Metadata, scope, target.Name, receipt.Uid, receipt.Intent.Ownership) ||
                    !KubernetesAdoptionPlanning.ReadNamedIngress(actual, workload, declaration, services).SequenceEqual(receipt.Intent.Baseline.NamedIngresses!.Single(item => item.Role == target.Role).Routes))
                    throw new InvalidDataException("Current Ingress state changed.");
                progress?.Present(target.Role, target.Kind, actual.Metadata);
            }
            else throw new InvalidDataException("Unknown current named companion.");
        }
        await ConfirmSelectionAsync(client, context, deploymentReceipt, known, token, admission);
        if (original.ConfirmedFact is null)
        {
            await ConfirmDependenciesAsync(client, original, token, admission, runtimeAccountOnly: true);
            return;
        }
        await ConfirmCurrentRuntimeAccountAsync(client, context, workload, deploymentReceipt, token, admission, removing);
    }

    internal static async Task ConfirmLegacyDependenciesAsync(k8s.Kubernetes client, InternalActionContext context,
        CancellationToken token, IReadinessReadAdmission? admission, WorkloadUpdateObject[]? removing = null,
        RemovalDependencies? progress = null)
    {
        var originalReceipt = context.Update is { } update ? update.Receipt :
            context.ConfirmedFact is { } confirmed && confirmed.Operation == context.Key && confirmed.ManagedIdentity == context.ManagedIdentity &&
                confirmed.Marker == context.Marker ? confirmed.Receipt : throw new InvalidDataException("Current legacy dependency origin unavailable.");
        var selection = context.RetainedAdoption ?? throw new InvalidDataException("Current legacy dependency selection unavailable.");
        var receipts = context.AdoptionReceipts ?? throw new InvalidDataException("Current legacy dependency receipts unavailable.");
        var workload = InternalDeploymentAction.Resolve(context);
        var deploymentReceipt = DeploymentIntents.DecodeReceipt(originalReceipt);
        var scope = workload.Placement.Declaration.Namespace;
        var targets = workload.Objects.Where(item => item.Kind is "Service" or "Ingress").ToDictionary(item => KubernetesAdoptionPlanning.Role(workload, item));
        var selected = selection.Objects.Where(item => item.Role is not ("deployment" or "service-account")).ToDictionary(item => item.Role);
        if (workload.Declaration.Services is not null || !targets.Keys.ToHashSet().SetEquals(receipts.Keys) ||
            !targets.Keys.ToHashSet().SetEquals(selected.Keys) || selection.Scope != scope)
            throw new InvalidDataException("Current legacy dependency roster differs.");
        var known = new List<SelectionService>();
        foreach (var (role, payload) in receipts)
        {
            var saved = JsonSerializer.Deserialize(payload, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
            if (saved is null || saved.Retired || saved.Intent.Role != role || saved.Intent.ServiceUpdate is not null || saved.Intent.Lifecycle is not null ||
                saved.Intent.Ownership.Owner != deploymentReceipt.Owner || saved.Intent.Ownership.Managed != context.ManagedIdentity ||
                saved.Intent.Baseline.Provider != deploymentReceipt.Binding || saved.Intent.Baseline.Namespace != scope ||
                saved.Intent.Baseline.Component != selection.Component || saved.Intent.Baseline.Workload != selection.Workload ||
                saved.Intent.Baseline.NamedServices is not null || saved.Intent.Baseline.NamedIngresses is not null ||
                saved.Intent.Baseline.Objects.Single(item => item.Role == "deployment").Name != deploymentReceipt.Name ||
                saved.Intent.Baseline.Target.Selector != deploymentReceipt.Projection.AdoptedSelector ||
                (saved.Intent.Baseline.SelectorLabels is null) != (deploymentReceipt.Projection.AdoptedSelector is null) ||
                saved.Intent.Baseline.SelectorLabels is { } selector && KubernetesAdoptionPlanning.SelectorHash(selector) != deploymentReceipt.Projection.AdoptedSelector)
                throw new InvalidDataException("Current legacy dependency receipt differs.");
            var target = saved.Intent.Baseline.Objects.Single(item => item.Role == role);
            if (target.Name != targets[role].Name || target.Kind != targets[role].Kind || target.Group != targets[role].Group || target.Action != selected[role].Action)
                throw new InvalidDataException("Current legacy dependency target differs.");
            if (progress is not null && await progress.IsAbsentAsync(client, role,
                new(scope, target.Kind, target.Name, saved.Uid), token)) continue;
            if (target.Kind == "Service")
            {
                var actual = await ReadDependencyAsync(ct => client.CoreV1.ReadNamespacedServiceAsync(target.Name, scope, cancellationToken: ct), admission, token);
                if (removing is not null)
                {
                    if (actual is null) throw new InvalidDataException("Retirement dependency unavailable.");
                    RequireRemovable(actual.Metadata, actual is { ApiVersion: "v1", Kind: "Service" });
                }
                _ = RequireTakeover(actual.Metadata, target, scope, payload);
                var network = ServiceBaseline(actual, workload, saved.Intent.Baseline, target, saved.Intent.Ownership);
                if (saved.Network is null || !SameNetwork(saved.Network, network))
                    throw new InvalidDataException("Current legacy Service network changed.");
                progress?.Present(target.Role, target.Kind, actual.Metadata);
                known.Add(new(target.Name, saved.Uid, actual.Metadata.ResourceVersion,
                    (IReadOnlyDictionary<string, string>?)network.ReplacementSelector ??
                        InternalAdoptionTakeoverAction.Selector(saved.Intent.Baseline, saved.Intent.Ownership), saved.Intent.Ownership));
            }
            else
            {
                var actual = await ReadDependencyAsync(ct => client.NetworkingV1.ReadNamespacedIngressAsync(target.Name, scope, cancellationToken: ct), admission, token);
                if (removing is not null)
                {
                    if (actual is null) throw new InvalidDataException("Retirement dependency unavailable.");
                    RequireRemovable(actual.Metadata, actual is { ApiVersion: "networking.k8s.io/v1", Kind: "Ingress" });
                }
                _ = RequireTakeover(actual.Metadata, target, scope, payload);
                IngressBaseline(actual, workload, saved.Intent.Baseline, target);
                progress?.Present(target.Role, target.Kind, actual.Metadata);
            }
        }
        await ConfirmSelectionAsync(client, context, deploymentReceipt, known, token, admission);
        await ConfirmCurrentRuntimeAccountAsync(client, context, workload, deploymentReceipt, token, admission, removing);
    }

    private static async Task ConfirmSelectionAsync(k8s.Kubernetes client, InternalActionContext context, DeploymentReceipt receipt,
        List<SelectionService> known, CancellationToken token, IReadinessReadAdmission? admission)
    {
        var target = DeploymentIntents.ProjectionFor(InternalDeploymentAction.Resolve(context));
        if (target.Selection is null && receipt.Projection.Selection is null && receipt.Projection.AdoptedSelector is null &&
            known.All(service => service.Selector.Count == 2 &&
                service.Selector.GetValueOrDefault(DeploymentIntents.ManagedKey) == receipt.ManagedWorkload.ToString("N") &&
                service.Selector.GetValueOrDefault(DeploymentIntents.OwnerKey) == receipt.Owner.ToString("N"))) return;
        var deployment = await ReadDependencyAsync(ct => client.AppsV1.ReadNamespacedDeploymentAsync(receipt.Name, receipt.Namespace, cancellationToken: ct), admission, token);
        if (deployment.Metadata.Uid != receipt.Uid) throw new InvalidDataException("Current Deployment identity changed.");
        DeploymentObjects.Ownership(DeploymentObjects.Read(deployment), DeploymentIntents.Decode(context.Update?.Intent ?? context.ConfirmedFact!.Intent));
        var primary = deployment.Spec.Selector.MatchLabels.ToDictionary(StringComparer.Ordinal);
        await NamedServiceExclusivity.RequireAsync(client, deployment, [primary, .. known.Select(item => item.Selector)], token, admission, known,
            DeploymentObjects.EffectiveLabels(deployment, receipt.Projection, target, beforeWrite: context.Update is null));
    }

    private static async Task ConfirmCurrentRuntimeAccountAsync(k8s.Kubernetes client, InternalActionContext context,
        EffectiveWorkload workload, DeploymentReceipt deploymentReceipt, CancellationToken token, IReadinessReadAdmission? admission,
        WorkloadUpdateObject[]? removing)
    {
        var scope = workload.Placement.Declaration.Namespace;
        if (removing is not null && deploymentReceipt.Projection.Runtime is null &&
            context.RetainedAdoption?.Objects.Any(item => item.Role == "service-account") != true) return;
        if (deploymentReceipt.Projection.Runtime is null && context.Runtime is null &&
            context.RetainedAdoption?.Objects.All(item => item.Role != "service-account") == true) return;
        var identity = removing is null ? context.Runtime?.IdentityReceipt :
            removing.SingleOrDefault(item => item.Role == RuntimeIdentityCodec.Role)?.Payload;
        var savedAccount = RuntimeIdentityCodec.Receipt(identity ?? throw new InvalidDataException("Current runtime account proof unavailable."));
        if (deploymentReceipt.Projection.Runtime is not { } previousRuntime || savedAccount.Uid != previousRuntime.ServiceAccountUid ||
            savedAccount.Intent.Name != previousRuntime.ServiceAccount || savedAccount.Intent.Owner != deploymentReceipt.Owner ||
            savedAccount.Intent.ManagedWorkload != context.ManagedIdentity || savedAccount.Intent.Namespace != scope ||
            savedAccount.Intent.Binding != deploymentReceipt.Binding || savedAccount.Intent.Name != workload.Objects.Single(item => item.Kind == "ServiceAccount").Name)
            throw new InvalidDataException("Current runtime account proof differs.");
        var account = await ReadDependencyAsync(ct => client.CoreV1.ReadNamespacedServiceAccountAsync(savedAccount.Intent.Name, scope, cancellationToken: ct), admission, token);
        VerifyRuntimeAccount(account, savedAccount, removing is not null);
    }

    internal static void VerifyRuntimeAccount(V1ServiceAccount account, RuntimeAccountReceipt savedAccount, bool retiring)
    {
        if (retiring)
        {
            if (account is null) throw new InvalidDataException("Retiring account unavailable.");
            RequireRemovable(account.Metadata, account is { ApiVersion: "v1", Kind: "ServiceAccount" });
            if (account.Secrets is { Count: > 0 } || account.ImagePullSecrets is { Count: > 0 })
                throw new InvalidDataException("Runtime account retirement blocked.");
        }
        if (account.AutomountServiceAccountToken != false || !KubernetesAdoptionOwnership.Confirmed(account.Metadata, savedAccount.Intent.Namespace, savedAccount.Intent.Name, savedAccount.Uid,
            new(savedAccount.Intent.Owner, savedAccount.Intent.ManagedWorkload, savedAccount.Intent.Generation, savedAccount.Intent.Operation)))
            throw new InvalidDataException("Current runtime account drift.");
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

    internal static async Task<IWorkloadSelectionSnapshot?> RequireExclusivityAsync(k8s.Kubernetes client, KubernetesAdoptionProof proof, CancellationToken token,
        AdoptionOwnership? createdDeployment = null, IReadinessReadAdmission? admission = null,
        IReadOnlyDictionary<string, string>? receipts = null, AdoptionTakeoverIntent? effect = null, V1ObjectMeta? current = null,
        bool requireVacancy = false, bool requireSnapshot = false)
    {
        if (proof.Selection is null && proof.SelectorLabels is null && !requireSnapshot) return null;
        var replacing = proof.Replacement;
        var removed = replacing is not null && (requireVacancy || receipts?.ContainsKey(WorkloadAdoptionAction.Delete) == true);
        var target = proof.Objects.Single(item => item.Role == "deployment");
        var ownership = effect?.Ownership ?? createdDeployment;
        V1Deployment? deployment = null;
        try { deployment = await ReadDependencyAsync(ct => client.AppsV1.ReadNamespacedDeploymentAsync(target.Name, proof.Namespace, cancellationToken: ct), admission, token); }
        catch (k8s.Autorest.HttpOperationException error) when ((target.Uid is null || removed) && error.Response?.StatusCode == System.Net.HttpStatusCode.NotFound) { }
        if (deployment is not null)
        {
            if (requireVacancy || removed && deployment.Metadata.Uid == target.Uid ||
                replacing is not null && !removed && deployment.Metadata.ResourceVersion != replacing.ResourceVersion)
                throw new InvalidDataException("Replacement target changed.");
            if (target.Uid is null || removed ? createdDeployment is null || !KubernetesAdoptionOwnership.Confirmed(deployment.Metadata,
                proof.Namespace, target.Name, deployment.Metadata.Uid, createdDeployment) : deployment.Metadata.Uid != target.Uid)
                throw new InvalidDataException("Deployment selector identity changed.");
            var expected = replacing is not null && !removed ? replacing.OldSelector : proof.SelectorLabels ?? proof.Selection?.Selector;
            if (deployment.Metadata.NamespaceProperty != proof.Namespace || deployment.Spec.Selector.MatchExpressions is { Count: > 0 } ||
                deployment.Spec.Selector.MatchLabels is not { } labels ||
                !(expected is not null ? expected.OrderBy(x => x.Key, StringComparer.Ordinal).SequenceEqual(labels.OrderBy(x => x.Key, StringComparer.Ordinal)) :
                    ownership is not null && InternalAdoptionTakeoverAction.Selector(proof, ownership).OrderBy(x => x.Key, StringComparer.Ordinal)
                        .SequenceEqual(labels.OrderBy(x => x.Key, StringComparer.Ordinal))))
                throw new InvalidDataException("Deployment selector identity changed.");
        }

        var known = new List<SelectionService>();
        foreach (var service in proof.Objects.Where(item => item.Kind == "Service"))
        {
            var uid = service.Uid;
            AdoptionOwnership? verified = null;
            string? version = null;
            if (effect?.Role == service.Role && current is not null)
            {
                version = current.ResourceVersion;
                if (uid is null)
                {
                    uid = current.Uid;
                    verified = effect.Ownership;
                }
            }
            else if (receipts is not null && receipts.TryGetValue(service.Role, out var payload))
            {
                var saved = JsonSerializer.Deserialize(payload, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
                if (ownership is null || saved is null || saved.Retired || saved.Intent.Role != service.Role ||
                    saved.Intent.Baseline.Namespace != proof.Namespace || saved.Intent.Baseline.Provider != proof.Provider ||
                    saved.Intent.Baseline.Component != proof.Component || saved.Intent.Baseline.Workload != proof.Workload ||
                    saved.Intent.Baseline.Objects.Single(item => item.Role == service.Role) != service ||
                    saved.Intent.Ownership.Owner != ownership.Owner || saved.Intent.Ownership.Managed != ownership.Managed ||
                    saved.Intent.Ownership.Generation != ownership.Generation || uid is not null && saved.Uid != uid)
                    throw new InvalidDataException("Service selection receipt differs.");
                uid = saved.Uid;
                verified = saved.Intent.Ownership;
            }
            if (uid is null) continue;
            IReadOnlyDictionary<string, string>? selector = proof.NamedServices?.Single(item => item.Role == service.Role).ExclusiveSelector ??
                (service.Role == "headless" ? proof.Headless : proof.Service)?.ReplacementSelector ?? proof.Selection?.Selector ?? proof.SelectorLabels;
            selector ??= ownership is not null ? InternalAdoptionTakeoverAction.Selector(proof, ownership) :
                throw new InvalidDataException("Service selector unavailable.");
            known.Add(new(service.Name, uid, version, selector, verified));
        }
        if (replacing is not null && !removed)
            await NamedServiceExclusivity.RequireAsync(client, deployment!, [replacing.OldSelector], token, admission, known);
        return await NamedServiceExclusivity.RequireTargetAsync(client, proof, deployment, known, ownership, token, admission);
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
