using System.Net;
using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.Json.Nodes;
using Haby.Kubernetes.Contracts;
using Haby.Application;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace Haby.Kubernetes;

internal sealed record AdoptionTakeoverIntent(int Version, string Role, KubernetesAdoptionProof Baseline, AdoptionOwnership Ownership,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NamedServiceUpdate? ServiceUpdate = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NamedNetworkLifecycle? Lifecycle = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] NamedIngressDependency[]? Dependencies = null);
internal sealed record AdoptionTakeoverReceipt(AdoptionTakeoverIntent Intent, string Uid, ConfirmationSource Source, AdoptionService? Network = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Retired = false);

internal sealed record NamedIngressDependency(string Member, EffectiveService Declaration, string Uid, AdoptionOwnership Ownership, AdoptionService Network,
    ImmutableSortedDictionary<string, string>? ExclusiveSelector);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(AdoptionTakeoverIntent))]
[JsonSerializable(typeof(AdoptionTakeoverReceipt))]
internal partial class AdoptionTakeoverJson : JsonSerializerContext;

internal sealed class InternalAdoptionTakeoverAction(ISecretStore secrets, string role, Func<CancellationToken, ValueTask<KernelClient>>? fixture = null) : IInternalActionHandler
{
    internal static string Action(string role) => role switch
    {
        "service" or "headless" or "ingress" => "haby.kubernetes.adopt-" + role + "/v1",
        _ => throw new InvalidDataException("Unsupported adoption object.")
    };
    public InternalActionContract Contract { get; } = new("kubernetes.workload/v1alpha1", KubernetesProviderConfigurationCodec.Kind,
        KubernetesProviderConfigurationCodec.Shape, KubernetesProviderConfigurationCodec.Implementation, Action(role),
        "haby.kubernetes.adoption-takeover-intent/v1", "haby.kubernetes.adoption-takeover-receipt/v1");
    public bool ObservationRecovery => true;
    public string AdoptionEffectRole => role;
    public int CompanionObservationCalls(InternalActionContext context) => 12 + (context.CompanionUpdate?.Dependencies?.Length ?? 0);

    public WorkloadObjectTarget DescribeOwnedObject(OwnedObjectOrigin origin, string intent, string receipt) =>
        KubernetesRemovalReview.Companion(role, origin, intent, receipt);
    public InternalManagedTarget ManagedTarget(InternalActionContext context) => RuntimeIdentityCodec.Target(InternalDeploymentAction.Resolve(context));

    public string Prepare(InternalActionContext context)
    {
        if (context.CompanionUpdate is { } update) return update.Delta.Format == NamedNetworkChanges.LifecycleFormat
            ? PrepareLifecycle(context, update) : PrepareCompanionUpdate(context, update);
        var baseline = Proof(context);
        var memberRole = context.ActionMember.Length == 0 ? role : context.ActionMember;
        if (WorkloadAdoptionAction.Kind(memberRole) != role || !baseline.Objects.Any(x => x.Role == memberRole))
            throw new InvalidDataException("Object not selected for adoption.");
        var ownership = new AdoptionOwnership(Guid.Parse(context.Key.DeploymentId.ToString()), context.ManagedIdentity,
            context.Key.Generation.Value, context.Marker);
        return JsonSerializer.Serialize(new AdoptionTakeoverIntent(1, memberRole, baseline, ownership), AdoptionTakeoverJson.Default.AdoptionTakeoverIntent);
    }

    private string PrepareLifecycle(InternalActionContext context, WorkloadCompanionUpdate update)
    {
        var delta = JsonSerializer.Deserialize(update.Delta.Json, NamedNetworkUpdateJson.Default.NamedNetworkLifecycle)
            ?? throw new InvalidDataException("Named companion lifecycle unavailable.");
        var workload = InternalDeploymentAction.Resolve(context);
        var target = delta.Target;
        var exists = workload.Objects.Any(item => KubernetesAdoptionPlanning.Role(workload, item) == update.Member && item.Name == target.Name);
        if (context.ActionMember != update.Member || target.Role != update.Member || WorkloadAdoptionAction.Kind(target.Role) != role ||
            target.Name != update.TargetName || target.Uid != update.TargetIdentity || update.RequiresHandoff != (target.Action == AdoptionObjectAction.Adopt) ||
            delta.Proof.Objects.Single(item => item.Role == target.Role) != target ||
            delta.Deployment.Owner.ToString() != context.Key.DeploymentId.ToString() || delta.Deployment.ManagedWorkload != context.ManagedIdentity ||
            delta.Deployment.Binding != new KubernetesBinding(context.Provider.Environment.ToString(), context.Provider.Instance.ToString(), context.Provider.Configuration.Value, context.Provider.Implementation.Value) ||
            delta.Deployment.Namespace != workload.Placement.Declaration.Namespace || delta.Deployment.Name != workload.Objects.Single(item => item.Kind == "Deployment").Name ||
            (delta.Proof.SelectorLabels is null) != (delta.Deployment.Projection.AdoptedSelector is null) ||
            delta.Proof.SelectorLabels is { } labels && KubernetesAdoptionPlanning.SelectorHash(labels) != delta.Deployment.Projection.AdoptedSelector ||
            update.Transition != (delta.Action == NamedNetworkAction.Create ? WorkloadCompanionTransition.Acquire : delta.Action == NamedNetworkAction.Retire ? WorkloadCompanionTransition.Retire : WorkloadCompanionTransition.Update) ||
            exists == (delta.Action == NamedNetworkAction.Retire))
            throw new InvalidDataException("Exact companion lifecycle target differs.");
        if (update.Previous is { } previous)
        {
            var saved = JsonSerializer.Deserialize(previous.Payload, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
            if (saved is null || delta.Prior is null || saved.Uid != delta.Prior.Uid || saved.Intent.Ownership != delta.Prior.Ownership || saved.Retired != previous.Retired ||
                delta.Action != NamedNetworkAction.Create && target.Uid != saved.Uid)
                throw new InvalidDataException("Exact previous companion lifecycle differs.");
        }
        else if (delta.Prior is not null || delta.Action != NamedNetworkAction.Create)
            throw new InvalidDataException("Prior companion evidence unavailable.");
        NamedIngressDependency[]? dependencies = null;
        if (role == "ingress" && delta.Action != NamedNetworkAction.Retire)
        {
            var required = delta.Ingress!.Routes.Select(route => "service:" + route.ServiceRef).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (update.Dependencies is not { } exact || !required.SequenceEqual(exact.Select(item => item.Member)) || context.AdoptionReceipts is not { } receipts || receipts.Count != exact.Length)
                throw new InvalidDataException("Exact Ingress Service dependencies unavailable.");
            dependencies = exact.Select(dependency =>
            {
                var receipt = JsonSerializer.Deserialize(receipts[dependency.Member], AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
                var declaration = (dependency.Previous is null ? workload.Services : delta.PreviousDeclarations.ToImmutableArray()).Single(item => "service:" + item.Key == dependency.Member);
                if (receipt is null || receipt.Retired || receipt.Network is not { } network || receipt.Intent.Role != dependency.Member ||
                    receipt.Intent.Ownership.Managed != context.ManagedIdentity || receipt.Intent.Ownership.Owner != delta.Deployment.Owner ||
                    receipt.Intent.Baseline.Objects.Single(item => item.Role == dependency.Member).Name != declaration.Name ||
                    !delta.Ingress.Routes.Where(route => "service:" + route.ServiceRef == dependency.Member).All(route => network.Ports.Any(port => port.Name == route.Port && port.Protocol == "TCP")))
                    throw new InvalidDataException("Exact route Service receipt differs.");
                return new NamedIngressDependency(dependency.Member, declaration, receipt.Uid, receipt.Intent.Ownership, network,
                    receipt.Intent.Baseline.NamedServices?.Single(item => item.Role == dependency.Member).ExclusiveSelector);
            }).ToArray();
        }
        else if (update.Dependencies is not null) throw new InvalidDataException("Unexpected named companion dependencies.");
        var ownership = new AdoptionOwnership(Guid.Parse(context.Key.DeploymentId.ToString()), context.ManagedIdentity, context.Key.Generation.Value, context.Marker);
        return JsonSerializer.Serialize(new AdoptionTakeoverIntent(1, target.Role, delta.Proof, ownership, Lifecycle: delta, Dependencies: dependencies), AdoptionTakeoverJson.Default.AdoptionTakeoverIntent);
    }

    private string PrepareCompanionUpdate(InternalActionContext context, WorkloadCompanionUpdate update)
    {
        if (role != "service" || context.ActionMember != update.Member || update.Delta.Format != NamedNetworkChanges.ServiceFormat ||
            update.Previous is not { Retired: false } previousObject || previousObject.Role != "adopted-" + context.ActionMember || previousObject.ManagedIdentity != context.ManagedIdentity)
            throw new InvalidDataException("Exact companion update authority differs.");
        var delta = JsonSerializer.Deserialize(update.Delta.Json, NamedNetworkUpdateJson.Default.NamedServiceUpdate)
            ?? throw new InvalidDataException("Service update evidence unavailable.");
        var previous = JsonSerializer.Deserialize(update.Previous.Payload, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)
            ?? throw new InvalidDataException("Previous Service evidence unavailable.");
        var workload = InternalDeploymentAction.Resolve(context);
        var target = workload.Services.Single(item => "service:" + item.Key == context.ActionMember);
        if (delta.Role != update.Member || delta.Name != target.Name || delta.Name != update.TargetName || delta.Uid != update.TargetIdentity || delta.Uid != previous.Uid || previous.Intent.Role != delta.Role ||
            delta.PreviousOwnership != previous.Intent.Ownership || previous.Network is not { } prior || !KubernetesAdoptionObjects.SameNetwork(prior, delta.Previous) ||
            delta.Deployment.Owner.ToString() != context.Key.DeploymentId.ToString() || delta.Deployment.ManagedWorkload != context.ManagedIdentity ||
            delta.Deployment.Binding != new KubernetesBinding(context.Provider.Environment.ToString(), context.Provider.Instance.ToString(), context.Provider.Configuration.Value, context.Provider.Implementation.Value) ||
            delta.Deployment.Namespace != workload.Placement.Declaration.Namespace || delta.Deployment.Name != workload.Objects.Single(item => item.Kind == "Deployment").Name ||
            delta.NewDeclaration.Headless != target.Headless || delta.NewDeclaration.Ports.Count != target.Ports.Count ||
            delta.NewDeclaration.Ports.Any(port => !target.Ports.TryGetValue(port.Key, out var actual) || actual != port.Value) ||
            delta.Target.Type != delta.Previous.Type || !delta.Target.Addresses.SequenceEqual(delta.Previous.Addresses) ||
            !delta.Target.Families.SequenceEqual(delta.Previous.Families) || delta.Target.FamilyPolicy != delta.Previous.FamilyPolicy ||
            !KubernetesAdoptionPlanning.SameServicePorts(delta.Target.Ports, KubernetesAdoptionPlanning.ServiceTarget(workload, target.Headless, target).Ports, workload))
            throw new InvalidDataException("Frozen Service update evidence differs.");
        var ownership = new AdoptionOwnership(Guid.Parse(context.Key.DeploymentId.ToString()), context.ManagedIdentity, context.Key.Generation.Value, context.Marker);
        return JsonSerializer.Serialize(new AdoptionTakeoverIntent(1, delta.Role, previous.Intent.Baseline, ownership, delta), AdoptionTakeoverJson.Default.AdoptionTakeoverIntent);
    }

    internal static KubernetesAdoptionProof Proof(InternalActionContext context)
    {
        var intent = context.Inputs.Acquisitions.WorkloadAdoption ?? throw new InvalidDataException("Adoption intent required.");
        if (context.Subject is not ProviderInput.Workload subject || context.Adoption is not { } frozen)
            throw new InvalidDataException("Adoption subject or proof unavailable.");
        var member = intent.Members.Single(x => x.Component == subject.Component.Value && x.Workload == subject.Id.Value);
        var baseline = KubernetesAdoptionObjects.Decode(frozen);
        var workload = InternalDeploymentAction.Resolve(context);
        return ValidateProof(workload, member, baseline, context.Provider);
    }

    internal static KubernetesAdoptionProof ValidateProof(EffectiveWorkload workload, WorkloadAdoptionMember member,
        KubernetesAdoptionProof baseline, ExactProviderResolution provider)
    {
        var replacing = member.Objects.Any(item => item.Action == AdoptionObjectAction.Replace);
        KubernetesAdoptionPlanning.ValidateRequest(workload, member, replacement: replacing);
        if (replacing != (baseline.Replacement is not null) ||
            replacing && (baseline.Baseline is null || baseline.Baseline.Selector != KubernetesAdoptionPlanning.SelectorHash(baseline.Replacement!.OldSelector) ||
                baseline.Target.Selector is null || baseline.Target.Selector == baseline.Baseline.Selector ||
                baseline.Replacement.Alias != workload.Provider.Alias.Value || baseline.Replacement.NamespaceUid is not { Length: > 0 and <= 128 } ||
                baseline.Replacement.ResourceVersion is not { Length: > 0 and <= 128 }))
            throw new InvalidDataException("Frozen replacement identity unavailable.");
        if (baseline.Component != member.Component || baseline.Workload != member.Workload ||
            baseline.Namespace != member.Scope || baseline.Placement != workload.Placement.Declaration.Reference.Name.Value ||
            baseline.PlacementRevision != workload.Placement.Declaration.Reference.Revision || baseline.Provider != new KubernetesBinding(provider.Environment.ToString(),
                provider.Instance.ToString(), provider.Configuration.Value, provider.Implementation.Value))
            throw new InvalidDataException("Frozen adoption scope differs.");
        var deployment = workload.Objects.Single(x => x.Kind == "Deployment");
        if (baseline.Objects.Length != workload.Objects.Length || workload.Objects.Any(item =>
            {
                var role = KubernetesAdoptionPlanning.Role(workload, item);
                var target = baseline.Objects.SingleOrDefault(x => x.Role == role);
                return target is null || (target.Group, target.Kind, target.Name) != (item.Group, item.Kind, item.Name) ||
                    target.Action != member.Objects.Single(x => x.Role == role).Action ||
                    target.Action == AdoptionObjectAction.Create && target.Uid is not null ||
                    target.Action is AdoptionObjectAction.Adopt or AdoptionObjectAction.Replace &&
                        (target.Uid is not { Length: > 0 and <= 128 } uid || uid.Any(c => !char.IsAsciiLetterOrDigit(c) && c != '-'));
            }))
            throw new InvalidDataException("Frozen adoption object roster differs.");
        KubernetesAdoptionPlanning.ValidateSelection(workload, baseline);
        KubernetesAdoptionPlanning.ValidateNamedProof(workload, baseline);
        return baseline;
    }

    public bool Validate(InternalActionContext context, string payload)
    {
        try { return Prepare(context) == payload; }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException) { return false; }
    }

    public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation)
    {
        try
        {
            var result = JsonSerializer.Deserialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
            return Validate(context, payload) && ReceiptMatches(role, result, payload, observation);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException) { return false; }
    }

    internal static bool ReceiptMatches(string role, AdoptionTakeoverReceipt? result, string payload, bool observation)
    {
        if (result?.Intent.Lifecycle is { } lifecycle)
            return JsonSerializer.Serialize(result.Intent, AdoptionTakeoverJson.Default.AdoptionTakeoverIntent) == payload &&
                result.Uid is { Length: > 0 and <= 128 } && (lifecycle.Target.Uid is null || lifecycle.Target.Uid == result.Uid) &&
                result.Retired == (lifecycle.Action == NamedNetworkAction.Retire) &&
                (result.Retired || role == "ingress" ? result.Network is null : result.Network is { } network &&
                    KubernetesAdoptionPlanning.ValidNetwork(network, lifecycle.Proof.NamedServices!.Single(item => item.Role == lifecycle.Target.Role).Service.Addresses is ["None"]) &&
                    network.Ports.SequenceEqual(lifecycle.Proof.NamedServices!.Single(item => item.Role == lifecycle.Target.Role).Service.Ports)) &&
                result.Source == (observation ? ConfirmationSource.Observation : ConfirmationSource.Response);
        if (result?.Intent.ServiceUpdate is { } update)
            return JsonSerializer.Serialize(result.Intent, AdoptionTakeoverJson.Default.AdoptionTakeoverIntent) == payload &&
                result.Uid == update.Uid && result.Network is { } network && KubernetesAdoptionObjects.SameNetwork(network, update.Target) &&
                result.Source == (observation ? ConfirmationSource.Observation : ConfirmationSource.Response);
        return result is not null &&
            JsonSerializer.Serialize(result.Intent, AdoptionTakeoverJson.Default.AdoptionTakeoverIntent) == payload &&
            result.Uid is { Length: > 0 and <= 128 } &&
            (result.Intent.Baseline.Objects.Single(x => x.Role == result.Intent.Role) is { } target) &&
            (target.Action == AdoptionObjectAction.Create || target.Uid == result.Uid) &&
            (role == "ingress" ? result.Network is null : result.Network is not null) &&
            NamedNetworkReceiptMatches(result) &&
            result.Source == (observation ? ConfirmationSource.Observation : ConfirmationSource.Response);
    }

    private static bool NamedNetworkReceiptMatches(AdoptionTakeoverReceipt result)
    {
        if (result.Intent.Baseline.NamedServices is not { } services || WorkloadAdoptionAction.Kind(result.Intent.Role) != "service") return true;
        var saved = services.Single(item => item.Role == result.Intent.Role).Service;
        if (result.Network is not { } network || !KubernetesAdoptionPlanning.ValidNetwork(network, saved.Addresses is ["None"]) ||
            !network.Ports.SequenceEqual(saved.Ports)) return false;
        return result.Intent.Baseline.Objects.Single(item => item.Role == result.Intent.Role).Action == AdoptionObjectAction.Create ||
            network.Addresses.SequenceEqual(saved.Addresses) && network.Families.SequenceEqual(saved.Families) && network.FamilyPolicy == saved.FamilyPolicy;
    }

    public InternalObjectConfirmation ObjectConfirmation(InternalActionContext context, string payload, string receipt)
    {
        var result = JsonSerializer.Deserialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)
            ?? throw new InvalidDataException("Adoption receipt unavailable.");
        if (!ValidateReceipt(context, payload, receipt, result.Source == ConfirmationSource.Observation))
            throw new InvalidDataException("Adoption receipt invalid.");
        return new("adopted-" + result.Intent.Role, Contract.OutputContract, 1, receipt, result.Uid);
    }

    public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token) =>
        RunAsync(context, payload, false, token);
    public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token) =>
        RunAsync(context, payload, true, token);

    private async ValueTask<InternalActionResult> RunAsync(InternalActionContext context, string payload, bool observe, CancellationToken token)
    {
        if (!Validate(context, payload)) return new(InternalActionOutcome.Refused, "adoption-intent");
        var intent = JsonSerializer.Deserialize(payload, AdoptionTakeoverJson.Default.AdoptionTakeoverIntent)!;
        if (intent.ServiceUpdate is not null) return await RunServiceUpdateAsync(context, intent, observe, token);
        if (intent.Lifecycle is not null) return await RunLifecycleAsync(context, intent, observe, token);
        var baseline = intent.Baseline;
        var target = baseline.Objects.Single(x => x.Role == intent.Role);
        var creating = target.Action == AdoptionObjectAction.Create;
        var scope = baseline.Namespace;
        var workload = InternalDeploymentAction.Resolve(context);
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var dispatched = false;
        try
        {
            var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
            using var access = fixture is null
                ? await KubernetesClientFactory.CreateAccess(context.Provider.Environment, configuration, secrets, budget.Token,
                    handlers: [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes)])
                : await fixture(budget.Token);
            var client = access.Client;
            var (metadata, network) = role switch
            {
                "service" or "headless" => await ConfirmAsync(client,
                    () => client.CoreV1.ReadNamespacedServiceAsync(target.Name, scope, cancellationToken: budget.Token),
                    patch => client.CoreV1.PatchNamespacedServiceAsync(patch, target.Name, scope, cancellationToken: budget.Token),
                    () => client.CoreV1.CreateNamespacedServiceAsync(BuildService(intent, target), scope, cancellationToken: budget.Token),
                    value => KubernetesAdoptionObjects.ServiceBaseline(value, workload, baseline, target, intent.Ownership)),
                "ingress" => await ConfirmAsync(client,
                    () => client.NetworkingV1.ReadNamespacedIngressAsync(target.Name, scope, cancellationToken: budget.Token),
                    patch => client.NetworkingV1.PatchNamespacedIngressAsync(patch, target.Name, scope, cancellationToken: budget.Token),
                    () => client.NetworkingV1.CreateNamespacedIngressAsync(BuildIngress(intent, target), scope, cancellationToken: budget.Token),
                    value =>
                    {
                        KubernetesAdoptionObjects.IngressBaseline(value, workload, baseline, target);
                        return null;
                    }),
                _ => throw new InvalidDataException("Unsupported adoption role.")
            };
            var uid = target.Uid ?? metadata.Uid;
            if (uid is not { Length: > 0 and <= 128 } ||
                !KubernetesAdoptionOwnership.Confirmed(metadata, scope, target.Name, uid, intent.Ownership))
                return new(observe ? InternalActionOutcome.NotConfirmed : InternalActionOutcome.Uncertain, "adoption-proof-unavailable");
            var receipt = new AdoptionTakeoverReceipt(intent, uid, observe ? ConfirmationSource.Observation : ConfirmationSource.Response, network);
            return new(InternalActionOutcome.Confirmed, "adopted", JsonSerializer.Serialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt));
        }
        catch (HttpOperationException error) when (error.Response.StatusCode == HttpStatusCode.NotFound && observe)
        { return new(InternalActionOutcome.NotConfirmed, "adoption-object-missing"); }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException or NullReferenceException)
        { return new(dispatched ? InternalActionOutcome.Uncertain : InternalActionOutcome.Refused, "adoption-baseline-refused"); }
        catch (Exception error) when (error is HttpOperationException or HttpRequestException or OperationCanceledException)
        { return new(dispatched ? InternalActionOutcome.Uncertain : InternalActionOutcome.Unavailable, "adoption-api-unavailable"); }

        async Task<(V1ObjectMeta, AdoptionService?)> ConfirmAsync<T>(k8s.Kubernetes client, Func<Task<T>> read, Func<V1Patch, Task<T>> patch,
            Func<Task<T>> create, Func<T, AdoptionService?> validate) where T : IMetadata<V1ObjectMeta>
        {
            if (creating && !observe)
            {
                try
                {
                    _ = await read();
                    throw new InvalidDataException("Required creation name occupied.");
                }
                catch (HttpOperationException error) when (error.Response?.StatusCode == HttpStatusCode.NotFound) { }
                await KubernetesAdoptionObjects.RequireExclusivityAsync(client, baseline, budget.Token,
                    receipts: context.AdoptionReceipts, effect: intent);
                budget.Token.ThrowIfCancellationRequested();
                dispatched = true;
                var created = await create();
                return (created.Metadata, validate(created));
            }
            for (var attempt = 1; ; attempt++)
            {
                var current = await read();
                var network = validate(current);
                if (observe && !KubernetesAdoptionOwnership.Confirmed(current.Metadata, scope, target.Name,
                    target.Uid ?? current.Metadata.Uid, intent.Ownership)) return (current.Metadata, network);
                await KubernetesAdoptionObjects.RequireExclusivityAsync(client, baseline, budget.Token,
                    receipts: context.AdoptionReceipts, effect: intent, current: current.Metadata);
                if (observe) return (current.Metadata, network);
                var ops = KubernetesAdoptionOwnership.Takeover(current.Metadata, scope, target.Name, target.Uid!, intent.Ownership);
                budget.Token.ThrowIfCancellationRequested();
                dispatched = true;
                try
                {
                    var updated = await patch(new V1Patch(DeploymentPatchTransport.Serialize(ops), V1Patch.PatchType.JsonPatch));
                    return (updated.Metadata, validate(updated));
                }
                catch (HttpOperationException error) when (attempt < 3 && DeploymentKernel.IsResourceVersionTestRejection(error))
                {
                    // A positively rejected RV test applied no changes. Read and
                    // validate the full baseline before constructing the next patch.
                    dispatched = false;
                }
            }
        }
    }

    private async ValueTask<InternalActionResult> RunLifecycleAsync(InternalActionContext context, AdoptionTakeoverIntent intent, bool observe, CancellationToken token)
    {
        var delta = intent.Lifecycle!;
        var target = delta.Target;
        var scope = intent.Baseline.Namespace;
        var workload = InternalDeploymentAction.Resolve(context);
        var retiring = delta.Action == NamedNetworkAction.Retire;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var dispatched = false;
        try
        {
            var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
            using var access = fixture is null
                ? await KubernetesClientFactory.CreateAccess(context.Provider.Environment, configuration, secrets, budget.Token,
                    handlers: [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes)])
                : await fixture(budget.Token);
            var client = access.Client;
            var deployment = await client.AppsV1.ReadNamespacedDeploymentAsync(delta.Deployment.Name, scope, cancellationToken: budget.Token);
            if (!KubernetesAdoptionOwnership.Confirmed(deployment.Metadata, scope, delta.Deployment.Name, delta.Deployment.Uid,
                new(delta.Deployment.Owner, delta.Deployment.ManagedWorkload, delta.Deployment.TargetGeneration, delta.Deployment.Operation)))
                throw new InvalidDataException("Retained Deployment identity changed.");
            DeploymentObjects.Matches(DeploymentObjects.Read(deployment), delta.Deployment.Projection);
            if (!observe || role != "service")
                await NamedNetworkChanges.RequireServicesAsync(client, deployment, delta.Deployment, context.CompanionScope, budget.Token);
            if (role == "service")
                return await TransitionAsync(() => client.CoreV1.ReadNamespacedServiceAsync(target.Name, scope, cancellationToken: budget.Token),
                    () => client.CoreV1.CreateNamespacedServiceAsync(BuildService(intent, target), scope, cancellationToken: budget.Token),
                    patch => client.CoreV1.PatchNamespacedServiceAsync(patch, target.Name, scope, cancellationToken: budget.Token),
                    options => client.CoreV1.DeleteNamespacedServiceAsync(target.Name, scope, body: options, cancellationToken: budget.Token), ValidateService);
            if (role == "ingress" && !retiring)
            {
                var dependencies = intent.Dependencies ?? throw new InvalidDataException("Ingress Service dependencies unavailable.");
                foreach (var dependency in dependencies)
                {
                    var service = await client.CoreV1.ReadNamespacedServiceAsync(dependency.Declaration.Name, scope, cancellationToken: budget.Token);
                    var network = KubernetesAdoptionPlanning.ReadService(service, workload, dependency.Declaration.Headless, dependency.Declaration);
                    var selector = dependency.ExclusiveSelector ?? (IReadOnlyDictionary<string, string>)Selector(intent.Baseline, intent.Ownership);
                    if (!KubernetesAdoptionOwnership.Confirmed(service.Metadata, scope, dependency.Declaration.Name, dependency.Uid, dependency.Ownership) ||
                        !KubernetesAdoptionObjects.SameNetwork(network, dependency.Network) || service.Spec.Selector is not { } actual || actual.Count != selector.Count ||
                        selector.Any(pair => !actual.TryGetValue(pair.Key, out var value) || value != pair.Value))
                        throw new InvalidDataException("Ingress Service dependency changed.");
                }
            }
            if (role == "ingress")
                return await TransitionAsync(() => client.NetworkingV1.ReadNamespacedIngressAsync(target.Name, scope, cancellationToken: budget.Token),
                    () => client.NetworkingV1.CreateNamespacedIngressAsync(BuildIngress(intent, target), scope, cancellationToken: budget.Token),
                    patch => client.NetworkingV1.PatchNamespacedIngressAsync(patch, target.Name, scope, cancellationToken: budget.Token),
                    options => client.NetworkingV1.DeleteNamespacedIngressAsync(target.Name, scope, body: options, cancellationToken: budget.Token), ValidateIngress);
            throw new InvalidDataException("Unsupported companion lifecycle role.");

            async Task<InternalActionResult> TransitionAsync<T>(Func<Task<T>> read, Func<Task<T>> create, Func<V1Patch, Task<T>> patch,
                Func<V1DeleteOptions, Task> delete, Func<T, bool, AdoptionService?> validate) where T : class, IMetadata<V1ObjectMeta>
            {
                T? current;
                try { current = await read(); }
                catch (HttpOperationException error) when (error.Response?.StatusCode == HttpStatusCode.NotFound) { current = null; }
                if (observe && role == "service")
                    await NamedNetworkChanges.RequireServicesAsync(client, deployment, delta.Deployment, context.CompanionScope, budget.Token, intent, current?.Metadata.Uid);
                if (observe && retiring && current is null) return Confirmed(target.Uid!, null, true);
                if (current is null)
                {
                    if (observe || delta.Action != NamedNetworkAction.Create || target.Action != AdoptionObjectAction.Create)
                        return new(observe ? InternalActionOutcome.NotConfirmed : InternalActionOutcome.Refused, "companion-object-missing");
                    budget.Token.ThrowIfCancellationRequested();
                    dispatched = true;
                    var created = await create();
                    return ConfirmLive(created);
                }
                var metadata = current.Metadata;
                if (observe)
                {
                    if (retiring) return new(InternalActionOutcome.NotConfirmed, "companion-retirement-incomplete");
                    return ConfirmLive(current);
                }
                if (delta.Action == NamedNetworkAction.Create && target.Action != AdoptionObjectAction.Adopt)
                    throw new InvalidDataException("Companion acquisition name occupied.");
                if (delta.Action != NamedNetworkAction.Create && (delta.Prior is null || !KubernetesAdoptionOwnership.Confirmed(metadata, scope, target.Name, target.Uid!, delta.Prior.Ownership)))
                    throw new InvalidDataException("Companion ownership changed.");
                _ = validate(current, delta.Action != NamedNetworkAction.Create);
                if (retiring)
                {
                    if (role == "service") await RequireNoIngressRoutesAsync(client, scope, target.Name, budget.Token);
                    if (string.IsNullOrEmpty(metadata.ResourceVersion)) throw new InvalidDataException("Companion version unavailable.");
                    budget.Token.ThrowIfCancellationRequested();
                    dispatched = true;
                    await delete(new V1DeleteOptions { Preconditions = new V1Preconditions { Uid = metadata.Uid, ResourceVersion = metadata.ResourceVersion } });
                    try { _ = await read(); }
                    catch (HttpOperationException error) when (error.Response?.StatusCode == HttpStatusCode.NotFound) { return Confirmed(target.Uid!, null, true); }
                    return new(InternalActionOutcome.Uncertain, "companion-retirement-incomplete");
                }
                var operations = delta.Action == NamedNetworkAction.Create ? KubernetesAdoptionOwnership.Takeover(metadata, scope, target.Name, target.Uid!, intent.Ownership) :
                    KubernetesAdoptionOwnership.Preconditions(metadata, target.Uid!);
                if (delta.Action == NamedNetworkAction.Update)
                {
                    if (role != "ingress") throw new InvalidDataException("Unsupported network update.");
                    var replacement = BuildIngress(intent, target);
                    var replacementSpec = JsonNode.Parse(KubernetesJson.Serialize(replacement.Spec))!;
                    operations.Add(new JsonObject { ["op"] = "replace", ["path"] = "/spec/rules", ["value"] = replacementSpec["rules"]!.DeepClone() });
                    if (replacement.Spec.Tls is { Count: > 0 }) operations.Add(new JsonObject { ["op"] = "replace", ["path"] = "/spec/tls", ["value"] = replacementSpec["tls"]!.DeepClone() });
                    KubernetesAdoptionOwnership.Write(operations, metadata, intent.Ownership);
                }
                budget.Token.ThrowIfCancellationRequested();
                dispatched = true;
                return ConfirmLive(await patch(new V1Patch(DeploymentPatchTransport.Serialize(operations), V1Patch.PatchType.JsonPatch)));

                InternalActionResult ConfirmLive(T value)
                {
                    var uid = target.Uid ?? value.Metadata.Uid;
                    if (!KubernetesAdoptionOwnership.Confirmed(value.Metadata, scope, target.Name, uid, intent.Ownership))
                        throw new InvalidDataException("Companion confirmation identity changed.");
                    return Confirmed(uid, validate(value, false), false);
                }
            }
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException or NullReferenceException)
        { return new(dispatched ? InternalActionOutcome.Uncertain : observe ? InternalActionOutcome.NotConfirmed : InternalActionOutcome.Refused, "companion-lifecycle-refused"); }
        catch (Exception error) when (error is HttpOperationException or HttpRequestException or OperationCanceledException)
        { return new(dispatched ? InternalActionOutcome.Uncertain : InternalActionOutcome.Unavailable, "companion-lifecycle-unavailable"); }

        AdoptionService ValidateService(V1Service service, bool previous)
        {
            var declaration = delta.Service ?? throw new InvalidDataException("Service declaration unavailable.");
            var live = KubernetesAdoptionPlanning.ReadService(service, workload, declaration.Headless, declaration);
            var expected = previous ? delta.Prior?.Network ?? throw new InvalidDataException("Service origin unavailable.") :
                delta.Proof.NamedServices!.Single(item => item.Role == target.Role).Service;
            var selector = (previous ? delta.Prior?.ExclusiveSelector : delta.Proof.NamedServices!.Single(item => item.Role == target.Role).ExclusiveSelector) ??
                (IReadOnlyDictionary<string, string>)Selector(intent.Baseline, intent.Ownership);
            if (service.Spec.Selector is not { } actual || actual.Count != selector.Count || selector.Any(pair => !actual.TryGetValue(pair.Key, out var value) || value != pair.Value) ||
                !live.Ports.SequenceEqual(expected.Ports) || (previous || target.Action == AdoptionObjectAction.Adopt) && !KubernetesAdoptionObjects.SameNetwork(live, expected))
                throw new InvalidDataException("Companion Service state differs.");
            return live;
        }
        AdoptionService? ValidateIngress(V1Ingress ingress, bool previous)
        {
            var declaration = (previous ? delta.PreviousIngress : delta.Ingress) ?? throw new InvalidDataException("Ingress declaration unavailable.");
            var routes = KubernetesAdoptionPlanning.ReadNamedIngress(ingress, previous ? workload with { Services = delta.PreviousDeclarations.ToImmutableArray() } : workload, declaration, previous ? delta.PreviousServices : delta.Proof.NamedServices!);
            if (!routes.SequenceEqual(previous ? delta.Prior?.Routes ?? throw new InvalidDataException("Ingress origin unavailable.") :
                delta.Proof.NamedIngresses!.Single(item => item.Role == target.Role).Routes)) throw new InvalidDataException("Ingress routes changed.");
            return null;
        }
        InternalActionResult Confirmed(string uid, AdoptionService? network, bool retired) => new(InternalActionOutcome.Confirmed,
            retired ? "companion-retired" : "companion-confirmed", JsonSerializer.Serialize(new AdoptionTakeoverReceipt(intent, uid,
                observe ? ConfirmationSource.Observation : ConfirmationSource.Response, network, retired), AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt));
    }

    private static async Task RequireNoIngressRoutesAsync(k8s.Kubernetes client, string scope, string service, CancellationToken token,
        IReadOnlySet<string>? removedNames = null, IReadOnlySet<int>? removedNumbers = null)
    {
        var list = await client.NetworkingV1.ListNamespacedIngressAsync(scope, limit: NamedServiceExclusivity.MaximumObjects, cancellationToken: token);
        if (list.Metadata is not { ResourceVersion.Length: > 0 } metadata || !string.IsNullOrEmpty(metadata.ContinueProperty) || metadata.RemainingItemCount is not (null or 0) ||
            list.Items is null || list.Items.Count > NamedServiceExclusivity.MaximumObjects || list.Items.Any(item => item.Metadata.NamespaceProperty != scope || item.Spec is null ||
                Blocked(item.Spec.DefaultBackend?.Service) || item.Spec.Rules?.Any(rule => rule.Http?.Paths?.Any(path => Blocked(path.Backend?.Service)) == true) == true))
            throw new InvalidDataException("Companion Service still has Ingress routes or incomplete route inventory.");
        bool Blocked(V1IngressServiceBackend? backend) => backend?.Name == service &&
            (removedNames is null || removedNumbers is null || backend.Port is null ||
                backend.Port.Name is { } name && removedNames.Contains(name) || backend.Port.Number is { } number && removedNumbers.Contains(number));
    }

    private async ValueTask<InternalActionResult> RunServiceUpdateAsync(InternalActionContext context, AdoptionTakeoverIntent intent, bool observe, CancellationToken token)
    {
        var update = intent.ServiceUpdate!;
        var workload = InternalDeploymentAction.Resolve(context);
        var scope = intent.Baseline.Namespace;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var dispatched = false;
        try
        {
            var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
            using var access = fixture is null
                ? await KubernetesClientFactory.CreateAccess(context.Provider.Environment, configuration, secrets, budget.Token,
                    handlers: [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes)])
                : await fixture(budget.Token);
            var client = access.Client;
            for (var attempt = 1; ; attempt++)
            {
                var deployment = await client.AppsV1.ReadNamespacedDeploymentAsync(update.Deployment.Name, scope, cancellationToken: budget.Token);
                var deploymentOwner = new AdoptionOwnership(update.Deployment.Owner, update.Deployment.ManagedWorkload,
                    update.Deployment.TargetGeneration, update.Deployment.Operation);
                if (!KubernetesAdoptionOwnership.Confirmed(deployment.Metadata, scope, update.Deployment.Name, update.Deployment.Uid, deploymentOwner))
                    throw new InvalidDataException("Retained Deployment identity changed.");
                DeploymentObjects.Matches(DeploymentObjects.Read(deployment), update.Deployment.Projection);
                await NamedNetworkChanges.RequireServicesAsync(client, deployment, update.Deployment, context.CompanionScope, budget.Token,
                    observe ? intent : null, update.Uid);
                var existing = await client.CoreV1.ReadNamespacedServiceAsync(update.Name, scope, cancellationToken: budget.Token);
                var owner = observe ? intent.Ownership : update.PreviousOwnership;
                if (!KubernetesAdoptionOwnership.Confirmed(existing.Metadata, scope, update.Name, update.Uid, owner))
                    throw new InvalidDataException("Owned Service identity changed.");
                var expected = observe ? update.Target : update.Previous;
                var declaration = observe ? update.NewDeclaration : update.OldDeclaration;
                var live = ValidateNetwork(existing, declaration, expected);
                if (observe) return Confirmed(live, ConfirmationSource.Observation);
                var removedNames = update.Previous.Ports.Where(port => !update.Target.Ports.Any(item => item.Name == port.Name && item.Protocol == port.Protocol)).Select(port => port.Name).ToHashSet(StringComparer.Ordinal);
                var removedNumbers = update.Previous.Ports.Where(port => !update.Target.Ports.Any(item => item.Name == port.Name && item.Port == port.Port && item.Protocol == port.Protocol)).Select(port => port.Port).ToHashSet();
                if (removedNames.Count != 0 || removedNumbers.Count != 0)
                    await RequireNoIngressRoutesAsync(client, scope, update.Name, budget.Token, removedNames, removedNumbers);
                var patch = KubernetesAdoptionOwnership.Preconditions(existing.Metadata, update.Uid);
                if (update.Previous.Ports.Select(item => item.Name).SequenceEqual(update.Target.Ports.Select(item => item.Name)))
                {
                    for (var index = 0; index < existing.Spec.Ports.Count; index++)
                    {
                        var port = existing.Spec.Ports[index];
                        var desired = update.Target.Ports.Single(item => item.Name == port.Name);
                        if (port.Port != desired.Port) patch.Add(new JsonObject { ["op"] = "replace", ["path"] = "/spec/ports/" + index + "/port", ["value"] = desired.Port });
                        var priorPort = update.Previous.Ports.Single(item => item.Name == port.Name);
                        if (priorPort.Protocol != desired.Protocol) Replace("protocol", JsonValue.Create(desired.Protocol)!);
                        if (priorPort.Target != desired.Target || port.TargetPort is null && port.Port != desired.Port) Replace("targetPort", TargetValue(desired.Target!));
                        void Replace(string field, JsonNode value) => patch.Add(new JsonObject { ["op"] = "add", ["path"] = "/spec/ports/" + index + "/" + field, ["value"] = value });
                    }
                }
                else
                {
                    var existingPorts = JsonNode.Parse(KubernetesJson.Serialize(existing))!["spec"]!["ports"]!.AsArray();
                    var desiredPorts = new JsonArray();
                    foreach (var desired in update.Target.Ports)
                    {
                        var old = existingPorts.SingleOrDefault(item => (string?)item?["name"] == desired.Name);
                        var port = old?.DeepClone().AsObject() ?? new JsonObject { ["name"] = desired.Name };
                        port["port"] = desired.Port; port["protocol"] = desired.Protocol;
                        if (update.Previous.Ports.SingleOrDefault(item => item.Name == desired.Name)?.Target != desired.Target || old?["targetPort"] is null)
                            port["targetPort"] = TargetValue(desired.Target!);
                        desiredPorts.Add(port);
                    }
                    patch.Add(new JsonObject { ["op"] = "replace", ["path"] = "/spec/ports", ["value"] = desiredPorts });
                }
                KubernetesAdoptionOwnership.Write(patch, existing.Metadata, intent.Ownership);
                budget.Token.ThrowIfCancellationRequested();
                dispatched = true;
                try
                {
                    var updated = await client.CoreV1.PatchNamespacedServiceAsync(new V1Patch(DeploymentPatchTransport.Serialize(patch), V1Patch.PatchType.JsonPatch),
                        update.Name, scope, cancellationToken: budget.Token);
                    if (!KubernetesAdoptionOwnership.Confirmed(updated.Metadata, scope, update.Name, update.Uid, intent.Ownership))
                        throw new InvalidDataException("Service update confirmation differs.");
                    return Confirmed(ValidateNetwork(updated, update.NewDeclaration, update.Target), ConfirmationSource.Response);
                }
                catch (HttpOperationException error) when (attempt < 3 && DeploymentKernel.IsResourceVersionTestRejection(error)) { dispatched = false; }
            }
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException or NullReferenceException)
        { return new(dispatched ? InternalActionOutcome.Uncertain : observe ? InternalActionOutcome.NotConfirmed : InternalActionOutcome.Refused, "service-update-baseline-refused"); }
        catch (Exception error) when (error is HttpOperationException or HttpRequestException or OperationCanceledException)
        { return new(dispatched ? InternalActionOutcome.Uncertain : InternalActionOutcome.Unavailable, "service-update-unavailable"); }

        AdoptionService ValidateNetwork(V1Service service, EffectiveService declaration, AdoptionService expected)
        {
            IReadOnlyDictionary<string, string> selector = update.ExclusiveSelector ?? (IReadOnlyDictionary<string, string>)Selector(intent.Baseline, intent.Ownership);
            var observed = KubernetesAdoptionPlanning.ReadService(service, workload, declaration.Headless, declaration);
            if (service.Spec.Selector is not { } actual || actual.Count != selector.Count || selector.Any(pair => !actual.TryGetValue(pair.Key, out var value) || value != pair.Value) ||
                !KubernetesAdoptionObjects.SameNetwork(observed, expected)) throw new InvalidDataException("Service network changed.");
            return observed;
        }
        InternalActionResult Confirmed(AdoptionService network, ConfirmationSource source) => new(InternalActionOutcome.Confirmed, "service-updated",
            JsonSerializer.Serialize(new AdoptionTakeoverReceipt(intent, update.Uid, source, network), AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt));
    }

    private static JsonNode TargetValue(string target) => int.TryParse(target, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var port)
        ? JsonValue.Create(port)! : JsonValue.Create(target)!;

    private static V1ObjectMeta Metadata(AdoptionTakeoverIntent intent, AdoptionObjectProof target) => new()
    {
        Name = target.Name,
        NamespaceProperty = intent.Baseline.Namespace,
        Labels = new Dictionary<string, string>
        {
            [DeploymentIntents.OwnerKey] = intent.Ownership.Owner.ToString("N"),
            [DeploymentIntents.ManagedKey] = intent.Ownership.Managed.ToString("N")
        },
        Annotations = new Dictionary<string, string>
        {
            [DeploymentIntents.OperationKey] = intent.Ownership.Operation.ToString("N"),
            [DeploymentIntents.GenerationKey] = intent.Ownership.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture)
        }
    };

    internal static Dictionary<string, string> Selector(KubernetesAdoptionProof proof, AdoptionOwnership ownership) =>
        (proof.Selection?.Selector ?? proof.SelectorLabels) is { } labels
            ? new(labels, StringComparer.Ordinal)
            : new(StringComparer.Ordinal)
            {
                [DeploymentIntents.OwnerKey] = ownership.Owner.ToString("N"),
                [DeploymentIntents.ManagedKey] = ownership.Managed.ToString("N")
            };

    private static V1Service BuildService(AdoptionTakeoverIntent intent, AdoptionObjectProof target)
    {
        var service = intent.Baseline.NamedServices?.Single(x => x.Role == target.Role).Service ?? (target.Role == "headless" ? intent.Baseline.Headless : intent.Baseline.Service)
            ?? throw new InvalidDataException("Service intent unavailable.");
        return new V1Service
        {
            ApiVersion = "v1",
            Kind = "Service",
            Metadata = Metadata(intent, target),
            Spec = new()
            {
                Type = "ClusterIP",
                ClusterIP = service.Addresses is ["None"] ? "None" : null,
                Selector = Selector(intent.Baseline, intent.Ownership),
                Ports = service.Ports.Select(port => new V1ServicePort
                {
                    Name = port.Name,
                    Port = port.Port,
                    Protocol = port.Protocol,
                    TargetPort = port.Target ?? port.Name
                }).ToList()
            }
        };
    }

    private static V1Ingress BuildIngress(AdoptionTakeoverIntent intent, AdoptionObjectProof target)
    {
        var proof = intent.Baseline;
        var routes = proof.NamedIngresses?.Single(x => x.Role == target.Role).Routes ?? proof.Routes;
        var service = proof.NamedIngresses is null ? proof.Objects.Single(x => x.Role == "service").Name : null;
        return new V1Ingress
        {
            ApiVersion = "networking.k8s.io/v1",
            Kind = "Ingress",
            Metadata = Metadata(intent, target),
            Spec = new()
            {
                IngressClassName = proof.IngressClass,
                Rules = routes.GroupBy(route => route.Host, StringComparer.Ordinal).Select(group => new V1IngressRule
                {
                    Host = group.Key,
                    Http = new()
                    {
                        Paths = group.Select(route => new V1HTTPIngressPath
                        {
                            Path = route.Path,
                            PathType = route.PathType,
                            Backend = new() { Service = new() { Name = route.Service ?? service, Port = new() { Name = route.Port } } }
                        }).ToList()
                    }
                }).ToList(),
                Tls = proof.TlsSecret is null ? null : [new V1IngressTLS
                {
                    SecretName = proof.TlsSecret,
                    Hosts = routes.Select(route => route.Host).Distinct(StringComparer.Ordinal).ToList()
                }]
            }
        };
    }
}
