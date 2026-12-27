using Haby.Kubernetes.Contracts;
using System.Collections.Immutable;
using k8s;
using Haby.Application;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Haby.Kubernetes;

internal enum NamedNetworkAction { Unchanged, Create, Update, Retire }
internal sealed record NamedNetworkChange(string Member, string Name, NamedNetworkAction Action);

/// <summary>Compares declaration-owned companion state, independently of Deployment and publication changes.</summary>
internal static class NamedNetworkChanges
{
    internal static NamedNetworkChange[] Capture(EffectiveWorkload previous, EffectiveWorkload target)
    {
        if (previous.Declaration.Services is null || target.Declaration.Services is null ||
            previous.Objects.Single(item => item.Kind == "Deployment") != target.Objects.Single(item => item.Kind == "Deployment"))
            throw new InvalidDataException("Named network update identity differs.");
        var changes = new List<NamedNetworkChange>();
        foreach (var old in previous.Services)
        {
            var next = target.Services.SingleOrDefault(item => item.Key == old.Key);
            if (next is not null && (old.Name != next.Name || old.Headless != next.Headless) ||
                target.Services.Any(item => item.Name == old.Name && item.Key != old.Key))
                throw new InvalidDataException("Service identity cannot be replaced.");
            var action = next is null ? NamedNetworkAction.Retire : old.Ports.Count == next.Ports.Count && old.Ports.All(port =>
                next.Ports.TryGetValue(port.Key, out var current) && port.Value == current &&
                previous.Ports[port.Value.TargetPort].Protocol == target.Ports[current.TargetPort].Protocol)
                ? NamedNetworkAction.Unchanged : NamedNetworkAction.Update;
            changes.Add(new("service:" + old.Key, old.Name, action));
        }
        foreach (var next in target.Services.Where(item => !previous.Services.Any(old => old.Key == item.Key)))
            changes.Add(new("service:" + next.Key, next.Name, NamedNetworkAction.Create));
        foreach (var old in previous.Ingresses)
        {
            var next = target.Ingresses.SingleOrDefault(item => item.Key == old.Key);
            if (next is not null && old.Name != next.Name || target.Ingresses.Any(item => item.Name == old.Name && item.Key != old.Key))
                throw new InvalidDataException("Ingress identity cannot be replaced.");
            var action = next is null ? NamedNetworkAction.Retire : SameRoutes(old.Routes, next.Routes) && previous.Settings.Ingress == target.Settings.Ingress
                ? NamedNetworkAction.Unchanged : NamedNetworkAction.Update;
            changes.Add(new("ingress:" + old.Key, old.Name, action));
        }
        foreach (var next in target.Ingresses.Where(item => !previous.Ingresses.Any(old => old.Key == item.Key)))
            changes.Add(new("ingress:" + next.Key, next.Name, NamedNetworkAction.Create));
        return changes.OrderBy(item => item.Member, StringComparer.Ordinal).ToArray();
    }

    internal const string ServiceFormat = "haby.kubernetes.named-service-update/v1";

    internal static WorkloadCompanionUpdate[]? CaptureServiceUpdates(InternalActionContext deployment, DurablePlanningInputs previous,
        string previousVersion, DurablePlanningInputs target, string targetVersion, string deploymentReceipt,
        IReadOnlyList<WorkloadUpdateObject> objects, IReadOnlyList<WorkloadCompanionUpdate>? frozen = null)
    {
        if (deployment.Subject is not ProviderInput.Workload subject || !WorkloadUpdateInputs.SameApartFromNamedNetwork(previous, target)) return null;
        var before = InternalDeploymentAction.Resolve(previous, previousVersion, subject);
        var after = InternalDeploymentAction.Resolve(target, targetVersion, subject);
        if (before.Declaration.Services is null || after.Declaration.Services is null || before.ImageReference != after.ImageReference) return null;
        var changes = Capture(before, after).Where(item => item.Action != NamedNetworkAction.Unchanged).ToArray();
        var deploymentConfirmation = DeploymentIntents.DecodeReceipt(deploymentReceipt);
        var result = changes.OrderBy(change => TransitionOrder(change, before, after))
            .ThenBy(change => change.Member, StringComparer.Ordinal).Select(change =>
        {
            var role = "adopted-" + change.Member;
            var origin = objects.SingleOrDefault(item => item.ManagedIdentity == deployment.ManagedIdentity && item.Role == role);
            if (change.Action != NamedNetworkAction.Update || WorkloadAdoptionAction.Kind(change.Member) != "service")
                return CaptureLifecycle(change, deployment, before, after, deploymentConfirmation, origin, objects, changes);
            if (origin is null or { Retired: true }) throw new InvalidDataException("Exact companion origin unavailable.");
            var receipt = JsonSerializer.Deserialize(origin.Payload, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)
                ?? throw new InvalidDataException("Exact Service receipt unavailable.");
            var old = before.Services.Single(item => "service:" + item.Key == change.Member);
            var next = after.Services.Single(item => "service:" + item.Key == change.Member);
            if (receipt.Retired || receipt.Intent.Role != change.Member || receipt.Network is not { } network || receipt.Intent.Ownership.Managed != deployment.ManagedIdentity ||
                receipt.Intent.Ownership.Owner.ToString() != deployment.Key.DeploymentId.ToString() || receipt.Intent.Ownership.Generation != origin.OriginGeneration ||
                receipt.Intent.Baseline.Namespace != before.Placement.Declaration.Namespace || !KubernetesAdoptionPlanning.ValidNetwork(network, old.Headless) ||
                !KubernetesAdoptionPlanning.SameServicePorts(network.Ports, KubernetesAdoptionPlanning.ServiceTarget(before, old.Headless, old).Ports, before))
                throw new InvalidDataException("Exact Service update origin differs.");
            var plan = receipt.Intent.Baseline.NamedServices?.Single(item => item.Role == change.Member)
                ?? throw new InvalidDataException("Named Service proof unavailable.");
            var ports = next.Ports.OrderBy(port => port.Key, StringComparer.Ordinal).Select(port =>
            {
                var saved = network.Ports.SingleOrDefault(item => item.Name == port.Key);
                var previousPort = old.Ports.GetValueOrDefault(port.Key);
                var sameTarget = saved is not null && previousPort?.TargetPort == port.Value.TargetPort;
                return new AdoptionPort(port.Key, after.Ports[port.Value.TargetPort].Protocol, port.Value.Number, null,
                    sameTarget ? saved!.Target : port.Value.TargetPort);
            }).ToArray();
            var delta = new NamedServiceUpdate(change.Member, change.Name, receipt.Uid, deploymentConfirmation, receipt.Intent.Ownership,
                network, network with { Ports = ports }, old, next, plan.ExclusiveSelector);
            return new WorkloadCompanionUpdate(change.Member, origin, new(ServiceFormat, JsonSerializer.Serialize(delta, NamedNetworkUpdateJson.Default.NamedServiceUpdate)))
            { TargetName = change.Name, TargetIdentity = receipt.Uid };
        }).ToArray();
        if (frozen is null) return result;
        if (frozen.Count != result.Length) throw new InvalidDataException("Frozen companion inventory differs.");
        return result.Select((item, index) => Rebind(item, frozen[index], after)).ToArray();
    }

    private static int TransitionOrder(NamedNetworkChange change, EffectiveWorkload before, EffectiveWorkload after)
    {
        if (WorkloadAdoptionAction.Kind(change.Member) == "ingress") return change.Action == NamedNetworkAction.Retire ? 3 : 2;
        if (change.Action == NamedNetworkAction.Create) return 0;
        if (change.Action == NamedNetworkAction.Retire) return 5;
        var prior = before.Services.Single(item => item.Name == change.Name);
        var next = after.Services.Single(item => item.Name == change.Name);
        var removed = before.Ingresses.SelectMany(item => item.Routes).Any(route => route.ServiceRef == prior.Key && !next.Ports.ContainsKey(route.Port));
        if (!removed) return 1;
        if (after.Ingresses.SelectMany(item => item.Routes).Any(route => route.ServiceRef == next.Key && !prior.Ports.ContainsKey(route.Port)))
            throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.UnsupportedWorkload);
        return 4;
    }

    internal const string LifecycleFormat = "haby.kubernetes.named-network-transition/v1";

    private static WorkloadCompanionUpdate CaptureLifecycle(NamedNetworkChange change, InternalActionContext deployment,
        EffectiveWorkload before, EffectiveWorkload after, DeploymentReceipt deploymentConfirmation, WorkloadUpdateObject? origin, IReadOnlyList<WorkloadUpdateObject> objects, NamedNetworkChange[] changes)
    {
        var acquiring = change.Action == NamedNetworkAction.Create;
        if (acquiring ? origin is { Retired: false } : origin is null or { Retired: true })
            throw new InvalidDataException("Exact companion membership differs.");
        var prior = origin is null ? null : JsonSerializer.Deserialize(origin.Payload, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
        if (deployment.ConfirmedFact is not { } fact || deployment.RetainedAdoption is null ||
            !DeploymentImageUpdate.MatchesConfirmedFact(deployment, fact.Intent, fact.Receipt, before) ||
            DeploymentIntents.Encode(deploymentConfirmation) != fact.Receipt)
            throw new InvalidDataException("Exact current Deployment fact required for companion lifecycle.");
        var confirmedIntent = DeploymentIntents.Decode(fact.Intent);
        var projection = deploymentConfirmation.Projection;
        var account = projection.Runtime?.ServiceAccount ?? projection.AdoptedAccount ?? "default";
        var confirmed = KubernetesAdoptionPlanning.TargetDeployment(projection, account, projection.AdoptedSelector);
        var selector = prior?.Intent.Baseline.SelectorLabels ?? confirmedIntent.CreateSelector;
        if (selector is not null && KubernetesAdoptionPlanning.SelectorHash(selector) != projection.AdoptedSelector ||
            !acquiring && projection.AdoptedSelector is not null && selector is null)
            throw new InvalidDataException("Exact retained Deployment selector unavailable.");
        if (prior is not null && (prior.Retired != origin!.Retired || prior.Intent.Role != change.Member || prior.Intent.Ownership.Managed != deployment.ManagedIdentity ||
            prior.Intent.Ownership.Owner != deploymentConfirmation.Owner || prior.Intent.Ownership.Generation != origin!.OriginGeneration))
            throw new InvalidDataException("Named companion origin differs.");
        var service = WorkloadAdoptionAction.Kind(change.Member) == "service";
        var retiring = change.Action == NamedNetworkAction.Retire;
        var target = (retiring ? before : after).Objects.Single(item => item.Name == change.Name && item.Kind == (service ? "Service" : "Ingress"));
        var exact = new AdoptionObjectProof(change.Member, target.Group, target.Kind, target.Name, acquiring ? null : prior!.Uid,
            acquiring ? AdoptionObjectAction.Create : AdoptionObjectAction.Update);
        var selected = retiring ? before : after;
        var services = selected.Services.Select(item => new NamedServiceProof("service:" + item.Key, KubernetesAdoptionPlanning.ServiceTarget(selected, item.Headless, item))).ToArray();
        var routes = selected.Ingresses.Select(item => new NamedIngressProof("ingress:" + item.Key, KubernetesAdoptionPlanning.Routes(selected, item))).ToArray();
        var proof = new KubernetesAdoptionProof(2, confirmedIntent.Component, confirmedIntent.Workload, deploymentConfirmation.Binding,
            deploymentConfirmation.Namespace, confirmedIntent.Placement, confirmedIntent.PlacementRevision,
            [new("deployment", "apps", "Deployment", deploymentConfirmation.Name, deploymentConfirmation.Uid, AdoptionObjectAction.Update), exact],
            confirmed, confirmed, null, null, selector, [], selected.Settings.Ingress!.ClassName, selected.Settings.Ingress.TlsSecret,
            selected.Declaration.Documents.Select(item => item.Value).Order(StringComparer.Ordinal).ToArray(), [], false, false, services, routes, projection.Selection);
        var priorOrigin = prior is null ? null : new NamedCompanionOrigin(prior.Uid, prior.Intent.Ownership, prior.Network,
            prior.Intent.Baseline.NamedServices?.SingleOrDefault(item => item.Role == change.Member)?.ExclusiveSelector,
            prior.Intent.Baseline.NamedIngresses?.SingleOrDefault(item => item.Role == change.Member)?.Routes);
        var delta = new NamedNetworkLifecycle(change.Action, exact, deploymentConfirmation, proof, priorOrigin,
            service ? selected.Services.Single(item => item.Name == target.Name) : null,
            service ? null : selected.Ingresses.Single(item => item.Name == target.Name),
            !service && !acquiring ? before.Ingresses.Single(item => item.Name == target.Name) : null,
            before.Services.Select(item => new NamedServiceProof("service:" + item.Key, KubernetesAdoptionPlanning.ServiceTarget(before, item.Headless, item))).ToArray(), before.Services.ToArray());
        var dependencies = service || retiring ? null : after.Ingresses.Single(item => item.Name == target.Name).Routes.Select(route => "service:" + route.ServiceRef)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).Select(member =>
            {
                var changed = changes.SingleOrDefault(item => item.Member == member);
                var precedes = changed is not null && TransitionOrder(changed, before, after) < TransitionOrder(change, before, after);
                var previous = precedes ? null : objects.SingleOrDefault(item => item.ManagedIdentity == deployment.ManagedIdentity && item.Role == "adopted-" + member && !item.Retired)
                    ?? throw new InvalidDataException("Exact retained Service dependency unavailable.");
                return new WorkloadCompanionDependency(member, previous);
            }).ToArray();
        return new WorkloadCompanionUpdate(change.Member, origin, new(LifecycleFormat, JsonSerializer.Serialize(delta, NamedNetworkUpdateJson.Default.NamedNetworkLifecycle)))
        {
            Transition = acquiring ? WorkloadCompanionTransition.Acquire : retiring ? WorkloadCompanionTransition.Retire : WorkloadCompanionTransition.Update,
            TargetName = change.Name,
            TargetIdentity = exact.Uid,
            Dependencies = dependencies
        };
    }

    private static WorkloadCompanionUpdate Rebind(WorkloadCompanionUpdate expected, WorkloadCompanionUpdate frozen, EffectiveWorkload workload)
    {
        if (expected.Delta == frozen.Delta && expected.Previous == frozen.Previous && expected.Transition == frozen.Transition && expected.Member == frozen.Member &&
            expected.TargetName == frozen.TargetName && expected.TargetIdentity == frozen.TargetIdentity && expected.RequiresHandoff == frozen.RequiresHandoff &&
            (expected.Dependencies ?? []).SequenceEqual(frozen.Dependencies ?? []))
        {
            if (expected.Delta.Format == LifecycleFormat && JsonSerializer.Deserialize(expected.Delta.Json, NamedNetworkUpdateJson.Default.NamedNetworkLifecycle) is { } lifecycle &&
                lifecycle.Deployment.Projection.AdoptedSelector is not null && lifecycle.Proof.SelectorLabels is null)
                throw new InvalidDataException("Observed Deployment selector unavailable.");
            return expected;
        }
        if (expected.Member != frozen.Member || expected.Previous != frozen.Previous || expected.Transition != frozen.Transition || expected.TargetName != frozen.TargetName || !(expected.Dependencies ?? []).SequenceEqual(frozen.Dependencies ?? []) ||
            expected.Delta.Format != LifecycleFormat || frozen.Delta.Format != LifecycleFormat || expected.Transition != WorkloadCompanionTransition.Acquire)
            throw new InvalidDataException("Frozen companion transition differs.");
        var draft = JsonSerializer.Deserialize(expected.Delta.Json, NamedNetworkUpdateJson.Default.NamedNetworkLifecycle)!;
        var observed = JsonSerializer.Deserialize(frozen.Delta.Json, NamedNetworkUpdateJson.Default.NamedNetworkLifecycle)!;
        if (observed.Target.Action is not (AdoptionObjectAction.Create or AdoptionObjectAction.Adopt) ||
            (observed.Target.Action == AdoptionObjectAction.Create) != (observed.Target.Uid is null) || frozen.TargetIdentity != observed.Target.Uid ||
            frozen.RequiresHandoff != (observed.Target.Action == AdoptionObjectAction.Adopt) ||
            observed.Target with { Action = draft.Target.Action, Uid = draft.Target.Uid } != draft.Target)
            throw new InvalidDataException("Observed companion identity differs.");
        var service = observed.Proof.NamedServices?.SingleOrDefault(item => item.Role == expected.Member);
        var pureService = draft.Proof.NamedServices?.SingleOrDefault(item => item.Role == expected.Member);
        if (service is not null && (pureService is null || !KubernetesAdoptionPlanning.SameServicePorts(service.Service.Ports, pureService.Service.Ports, workload) ||
            observed.Target.Action == AdoptionObjectAction.Adopt && !KubernetesAdoptionPlanning.ValidNetwork(service.Service, draft.Service!.Headless)))
            throw new InvalidDataException("Observed Service network differs.");
        var selector = observed.Proof.SelectorLabels;
        if ((selector is null) != (draft.Deployment.Projection.AdoptedSelector is null) ||
            selector is not null && KubernetesAdoptionPlanning.SelectorHash(selector) != draft.Deployment.Projection.AdoptedSelector ||
            draft.Proof.SelectorLabels is { } expectedSelector && (selector is null || !expectedSelector.WithComparers(StringComparer.Ordinal).SequenceEqual(selector.WithComparers(StringComparer.Ordinal))))
            throw new InvalidDataException("Observed Deployment selector differs.");
        var normalized = observed with
        {
            Target = draft.Target,
            Proof = observed.Proof with
            {
                Objects = [observed.Proof.Objects.Single(item => item.Role == "deployment"), draft.Target],
                SelectorLabels = draft.Proof.SelectorLabels,
                NamedServices = observed.Proof.NamedServices?.Select(item => item.Role == expected.Member ? pureService! : item).ToArray()
            }
        };
        if (JsonSerializer.Serialize(normalized, NamedNetworkUpdateJson.Default.NamedNetworkLifecycle) != expected.Delta.Json)
            throw new InvalidDataException("Frozen companion declaration differs.");
        return frozen;
    }

    internal static async Task RequireServicesAsync(k8s.Kubernetes client, k8s.Models.V1Deployment deployment, DeploymentReceipt receipt,
        WorkloadCompanionScope? scope, CancellationToken token, AdoptionTakeoverIntent? observed = null, string? observedUid = null)
    {
        if (scope is null) throw new InvalidDataException("Current Service inventory missing.");
        var known = new Dictionary<string, SelectionService>(StringComparer.Ordinal);
        var primary = deployment.Spec.Selector.MatchLabels.ToDictionary(StringComparer.Ordinal);
        var generated = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [DeploymentIntents.OwnerKey] = receipt.Owner.ToString("N"),
            [DeploymentIntents.ManagedKey] = receipt.ManagedWorkload.ToString("N")
        };
        var expected = receipt.Projection.Selection?.Selector ?? (IReadOnlyDictionary<string, string>)generated;
        if (deployment.Spec.Selector.MatchExpressions is { Count: > 0 } ||
            generated.Any(pair => !deployment.Spec.Template.Metadata.Labels.TryGetValue(pair.Key, out var value) || value != pair.Value) ||
            (receipt.Projection.AdoptedSelector is { } hash ? KubernetesAdoptionPlanning.SelectorHash(primary) != hash :
                expected.Count != primary.Count || expected.Any(pair => primary.GetValueOrDefault(pair.Key) != pair.Value)))
            throw new InvalidDataException("Retained Deployment selector changed.");
        foreach (var item in scope.Current.Where(item => item.Role.StartsWith("adopted-service:", StringComparison.Ordinal)))
        {
            var saved = JsonSerializer.Deserialize(item.Payload, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)
                ?? throw new InvalidDataException("Current Service receipt missing.");
            var intent = saved.Intent;
            var target = intent.Baseline.Objects.Single(member => member.Role == intent.Role);
            if (saved.Retired || item.Retired || item.Role != "adopted-" + intent.Role || target.Kind != "Service" ||
                item.ManagedIdentity != receipt.ManagedWorkload || intent.Ownership.Managed != item.ManagedIdentity ||
                intent.Ownership.Owner != receipt.Owner || intent.Ownership.Generation != item.OriginGeneration ||
                intent.Baseline.Provider != receipt.Binding || intent.Baseline.Namespace != receipt.Namespace ||
                intent.Baseline.Objects.Single(member => member.Role == "deployment").Name != receipt.Name ||
                target.Uid is not null && target.Uid != saved.Uid)
                throw new InvalidDataException("Current Service identity differs.");
            known.Add(intent.Role, new(target.Name, saved.Uid, null, Selector(intent.Baseline, intent.Role), intent.Ownership));
        }
        foreach (var update in scope.Pending.Where(item => item.RequiresHandoff && WorkloadAdoptionAction.Kind(item.Member) == "service"))
        {
            var delta = JsonSerializer.Deserialize(update.Delta.Json, NamedNetworkUpdateJson.Default.NamedNetworkLifecycle);
            if (delta is not { Action: NamedNetworkAction.Create, Target.Action: AdoptionObjectAction.Adopt } ||
                delta.Target.Role != update.Member || delta.Target.Name != update.TargetName || delta.Target.Uid is not { } uid || uid != update.TargetIdentity ||
                delta.Deployment.Uid != receipt.Uid || delta.Deployment.Binding != receipt.Binding || delta.Deployment.ManagedWorkload != receipt.ManagedWorkload)
                throw new InvalidDataException("Incoming Service identity differs.");
            known.Add(update.Member, new(update.TargetName, uid, null, Selector(delta.Proof, update.Member), PendingAdopt: true));
        }
        if (observed is not null && WorkloadAdoptionAction.Kind(observed.Role) == "service")
        {
            var target = observed.Baseline.Objects.Single(member => member.Role == observed.Role);
            if (observed.Lifecycle?.Action == NamedNetworkAction.Retire) known.Remove(observed.Role);
            else if (observedUid is null || known.TryGetValue(observed.Role, out var previous) && previous.Uid != observedUid)
                throw new InvalidDataException("Observed Service identity differs.");
            else known[observed.Role] = new(target.Name, observedUid, null, Selector(observed.Baseline, observed.Role), observed.Ownership);
        }
        await NamedServiceExclusivity.RequireAsync(client, deployment, [primary, .. known.Values.Select(item => item.Selector)],
            token, services: known.Values.ToArray());

        IReadOnlyDictionary<string, string> Selector(KubernetesAdoptionProof proof, string role)
        {
            if (proof.NamedServices!.Single(item => item.Role == role).ExclusiveSelector is not { } distinct) return primary;
            if (distinct.Keys.Any(DeploymentIntents.Reserved.Contains)) throw new InvalidDataException("Reserved Service selector.");
            return distinct;
        }
    }

    internal static async Task<WorkloadCompanionUpdate[]> ObserveAsync(k8s.Kubernetes client, EffectiveWorkload workload,
        WorkloadCompanionUpdate[] updates, WorkloadAcquisitionMode mode, WorkloadUpdateObject[] current, CancellationToken token)
    {
        var result = new List<WorkloadCompanionUpdate>(updates.Length);
        k8s.Models.V1Deployment? observed = null;
        DeploymentReceipt? saved = null;
        var scope = workload.Placement.Declaration.Namespace;
        foreach (var update in updates)
        {
            var lifecycle = update.Delta.Format == LifecycleFormat ? JsonSerializer.Deserialize(update.Delta.Json, NamedNetworkUpdateJson.Default.NamedNetworkLifecycle) : null;
            var scalar = update.Delta.Format == ServiceFormat ? JsonSerializer.Deserialize(update.Delta.Json, NamedNetworkUpdateJson.Default.NamedServiceUpdate) : null;
            var receipt = lifecycle?.Deployment ?? scalar?.Deployment ?? throw new InvalidDataException("Companion observation unavailable.");
            var deployment = await client.AppsV1.ReadNamespacedDeploymentAsync(receipt.Name, scope, cancellationToken: token);
            if (!KubernetesAdoptionOwnership.Confirmed(deployment.Metadata, scope, receipt.Name, receipt.Uid,
                new(receipt.Owner, receipt.ManagedWorkload, receipt.TargetGeneration, receipt.Operation))) throw new InvalidDataException("Retained Deployment identity changed.");
            DeploymentObjects.Matches(DeploymentObjects.Read(deployment), receipt.Projection);
            observed = deployment;
            saved = receipt;
            if (scalar is not null)
            {
                var live = await client.CoreV1.ReadNamespacedServiceAsync(scalar.Name, scope, cancellationToken: token);
                var network = KubernetesAdoptionPlanning.ReadService(live, workload, scalar.OldDeclaration.Headless, scalar.OldDeclaration);
                if (!KubernetesAdoptionOwnership.Confirmed(live.Metadata, scope, scalar.Name, scalar.Uid, scalar.PreviousOwnership) ||
                    !KubernetesAdoptionObjects.SameNetwork(network, scalar.Previous)) throw new InvalidDataException("Previous Service changed.");
                CheckSelector(live, deployment, scalar.ExclusiveSelector);
                result.Add(update);
                continue;
            }
            var delta = lifecycle!;
            var target = delta.Target;
            var acquisition = delta.Action == NamedNetworkAction.Create;
            var proof = delta.Proof;
            if (receipt.Projection.AdoptedSelector is { } selectorHash)
            {
                var labels = deployment.Spec.Selector.MatchLabels?.ToImmutableSortedDictionary(StringComparer.Ordinal)
                    ?? throw new InvalidDataException("Observed Deployment selector unavailable.");
                if (labels.IsEmpty || KubernetesAdoptionPlanning.SelectorHash(labels) != selectorHash ||
                    proof.SelectorLabels is { } expectedLabels && !expectedLabels.WithComparers(StringComparer.Ordinal).SequenceEqual(labels))
                    throw new InvalidDataException("Observed Deployment selector differs.");
                proof = proof with { SelectorLabels = labels };
            }
            if (target.Kind == "Service")
            {
                var live = await Optional(() => client.CoreV1.ReadNamespacedServiceAsync(target.Name, scope, cancellationToken: token));
                if (acquisition && live is not null)
                {
                    if (mode != WorkloadAcquisitionMode.AdoptOrCreate) throw new InvalidDataException("Explicit companion adoption required.");
                    target = KubernetesAdoptionPlanning.Identity(live.Metadata, scope, target.Name, target.Role, target.Group, target.Kind);
                    var network = KubernetesAdoptionPlanning.ReadService(live, workload, delta.Service!.Headless, delta.Service);
                    var selector = CheckSelector(live, deployment, null, allowDifferent: true);
                    proof = proof with { NamedServices = proof.NamedServices!.Select(item => item.Role == target.Role ? new NamedServiceProof(target.Role, network, selector) : item).ToArray() };
                }
                else if (!acquisition)
                {
                    if (live is null || delta.Prior is null || !KubernetesAdoptionOwnership.Confirmed(live.Metadata, scope, target.Name, target.Uid!, delta.Prior.Ownership) ||
                        !KubernetesAdoptionObjects.SameNetwork(KubernetesAdoptionPlanning.ReadService(live, workload, delta.Service!.Headless, delta.Service), delta.Prior.Network!))
                        throw new InvalidDataException("Previous Service changed.");
                    CheckSelector(live, deployment, delta.Prior.ExclusiveSelector);
                }
            }
            else if (target.Kind == "Ingress")
            {
                var live = await Optional(() => client.NetworkingV1.ReadNamespacedIngressAsync(target.Name, scope, cancellationToken: token));
                if (acquisition && live is not null)
                {
                    if (mode != WorkloadAcquisitionMode.AdoptOrCreate) throw new InvalidDataException("Explicit companion adoption required.");
                    target = KubernetesAdoptionPlanning.Identity(live.Metadata, scope, target.Name, target.Role, target.Group, target.Kind);
                    _ = KubernetesAdoptionPlanning.ReadNamedIngress(live, workload, delta.Ingress!, proof.NamedServices!);
                }
                else if (!acquisition)
                {
                    if (live is null || delta.Prior is null || !KubernetesAdoptionOwnership.Confirmed(live.Metadata, scope, target.Name, target.Uid!, delta.Prior.Ownership) ||
                        !KubernetesAdoptionPlanning.ReadNamedIngress(live, workload with { Services = delta.PreviousDeclarations.ToImmutableArray() }, delta.PreviousIngress!, delta.PreviousServices).SequenceEqual(delta.Prior.Routes!))
                        throw new InvalidDataException("Previous Ingress changed.");
                }
            }
            else throw new InvalidDataException("Unknown companion kind.");
            proof = proof with { Objects = [proof.Objects.Single(item => item.Role == "deployment"), target] };
            result.Add(update with
            {
                Delta = new(LifecycleFormat, JsonSerializer.Serialize(delta with { Target = target, Proof = proof }, NamedNetworkUpdateJson.Default.NamedNetworkLifecycle)),
                TargetIdentity = target.Uid,
                RequiresHandoff = acquisition && target.Action == AdoptionObjectAction.Adopt
            });
        }
        if (observed is not null) await RequireServicesAsync(client, observed, saved!, new(current, result.ToArray()), token);
        return result.ToArray();

        static ImmutableSortedDictionary<string, string>? CheckSelector(k8s.Models.V1Service service, k8s.Models.V1Deployment deployment,
            System.Collections.Immutable.ImmutableSortedDictionary<string, string>? expected, bool allowDifferent = false)
        {
            var selector = service.Spec.Selector?.ToImmutableSortedDictionary(StringComparer.Ordinal) ?? throw new InvalidDataException("Service selector missing.");
            if (selector.IsEmpty || selector.Keys.Any(DeploymentIntents.Reserved.Contains) && expected is not null) throw new InvalidDataException("Service selector refused.");
            var baseline = deployment.Spec.Selector.MatchLabels.ToImmutableSortedDictionary(StringComparer.Ordinal);
            if (expected is not null && !expected.WithComparers(StringComparer.Ordinal).SequenceEqual(selector) || expected is null && !allowDifferent && !baseline.SequenceEqual(selector))
                throw new InvalidDataException("Service selector changed.");
            if (selector.SequenceEqual(baseline)) return null;
            if (selector.Keys.Any(DeploymentIntents.Reserved.Contains)) throw new InvalidDataException("Reserved Service selector.");
            return selector;
        }
        static async Task<T?> Optional<T>(Func<Task<T>> read) where T : class
        {
            try { return await read(); }
            catch (k8s.Autorest.HttpOperationException error) when (error.Response?.StatusCode == System.Net.HttpStatusCode.NotFound) { return null; }
        }
    }

    private static bool SameRoutes(IEnumerable<IngressRoute> before, IEnumerable<IngressRoute> after) =>
        before.OrderBy(route => route.HostLabel, StringComparer.Ordinal).ThenBy(route => route.Path, StringComparer.Ordinal)
            .SequenceEqual(after.OrderBy(route => route.HostLabel, StringComparer.Ordinal).ThenBy(route => route.Path, StringComparer.Ordinal));
}

internal sealed record NamedServiceUpdate(string Role, string Name, string Uid, DeploymentReceipt Deployment, AdoptionOwnership PreviousOwnership,
    AdoptionService Previous, AdoptionService Target, EffectiveService OldDeclaration, EffectiveService NewDeclaration,
    System.Collections.Immutable.ImmutableSortedDictionary<string, string>? ExclusiveSelector);

internal sealed record NamedNetworkLifecycle(NamedNetworkAction Action, AdoptionObjectProof Target, DeploymentReceipt Deployment, KubernetesAdoptionProof Proof, NamedCompanionOrigin? Prior, EffectiveService? Service, EffectiveIngress? Ingress, EffectiveIngress? PreviousIngress, NamedServiceProof[] PreviousServices, EffectiveService[] PreviousDeclarations);
internal sealed record NamedCompanionOrigin(string Uid, AdoptionOwnership Ownership, AdoptionService? Network,
    System.Collections.Immutable.ImmutableSortedDictionary<string, string>? ExclusiveSelector, AdoptionRoute[]? Routes);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(NamedServiceUpdate))]
[JsonSerializable(typeof(NamedNetworkLifecycle))]
internal partial class NamedNetworkUpdateJson : JsonSerializerContext;
