using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace Haby.Kubernetes;

internal sealed record AdoptionTakeoverIntent(int Version, string Role, KubernetesAdoptionProof Baseline, AdoptionOwnership Ownership);
internal sealed record AdoptionTakeoverReceipt(AdoptionTakeoverIntent Intent, string Uid, ConfirmationSource Source, AdoptionService? Network = null);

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

    public InternalManagedTarget ManagedTarget(InternalActionContext context) => RuntimeIdentityCodec.Target(InternalDeploymentAction.Resolve(context));

    public string Prepare(InternalActionContext context)
    {
        var baseline = Proof(context);
        if (!baseline.Objects.Any(x => x.Role == role))
            throw new InvalidDataException("Object not selected for adoption.");
        var ownership = new AdoptionOwnership(Guid.Parse(context.Key.DeploymentId.ToString()), context.ManagedIdentity,
            context.Key.Generation.Value, context.Marker);
        return JsonSerializer.Serialize(new AdoptionTakeoverIntent(1, role, baseline, ownership), AdoptionTakeoverJson.Default.AdoptionTakeoverIntent);
    }

    internal static KubernetesAdoptionProof Proof(InternalActionContext context)
    {
        var intent = context.Inputs.Acquisitions.WorkloadAdoption ?? throw new InvalidDataException("Adoption intent required.");
        if (context.Subject is not ProviderInput.Workload subject || context.Adoption is not { } frozen)
            throw new InvalidDataException("Adoption subject or proof unavailable.");
        var member = intent.Members.Single(x => x.Component == subject.Component.Value && x.Workload == subject.Id.Value);
        var baseline = KubernetesAdoptionObjects.Decode(frozen);
        var workload = InternalDeploymentAction.Resolve(context);
        KubernetesAdoptionPlanning.ValidateRequest(workload, member);
        if (baseline.Component != member.Component || baseline.Workload != member.Workload ||
            baseline.Namespace != member.Scope || baseline.Placement != workload.Placement.Declaration.Reference.Name.Value ||
            baseline.PlacementRevision != workload.Placement.Declaration.Reference.Revision || baseline.Provider != new KubernetesBinding(context.Provider.Environment.ToString(),
                context.Provider.Instance.ToString(), context.Provider.Configuration.Value, context.Provider.Implementation.Value))
            throw new InvalidDataException("Frozen adoption scope differs.");
        var deployment = workload.Objects.Single(x => x.Kind == "Deployment");
        if (baseline.Objects.Length != workload.Objects.Length || workload.Objects.Any(item =>
            {
                var role = KubernetesAdoptionPlanning.Role(item, deployment.Name);
                var target = baseline.Objects.SingleOrDefault(x => x.Role == role);
                return target is null || (target.Group, target.Kind, target.Name) != (item.Group, item.Kind, item.Name) ||
                    target.Action != member.Objects.Single(x => x.Role == role).Action ||
                    target.Action == AdoptionObjectAction.Create && target.Uid is not null ||
                    target.Action == AdoptionObjectAction.Adopt && target.Uid is not { Length: > 0 and <= 128 };
            }))
            throw new InvalidDataException("Frozen adoption object roster differs.");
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
            return result is not null && Validate(context, payload) &&
                JsonSerializer.Serialize(result.Intent, AdoptionTakeoverJson.Default.AdoptionTakeoverIntent) == payload &&
                result.Uid is { Length: > 0 and <= 128 } &&
                (result.Intent.Baseline.Objects.Single(x => x.Role == role) is { } target) &&
                (target.Action == AdoptionObjectAction.Create || target.Uid == result.Uid) &&
                (role == "ingress" ? result.Network is null : result.Network is not null) &&
                result.Source == (observation ? ConfirmationSource.Observation : ConfirmationSource.Response);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException) { return false; }
    }

    public InternalObjectConfirmation ObjectConfirmation(InternalActionContext context, string payload, string receipt)
    {
        var result = JsonSerializer.Deserialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt)
            ?? throw new InvalidDataException("Adoption receipt unavailable.");
        if (!ValidateReceipt(context, payload, receipt, result.Source == ConfirmationSource.Observation))
            throw new InvalidDataException("Adoption receipt invalid.");
        return new("adopted-" + role, Contract.OutputContract, 1, receipt, result.Uid);
    }

    public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token) =>
        RunAsync(context, payload, false, token);
    public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token) =>
        RunAsync(context, payload, true, token);

    private async ValueTask<InternalActionResult> RunAsync(InternalActionContext context, string payload, bool observe, CancellationToken token)
    {
        if (!Validate(context, payload)) return new(InternalActionOutcome.Refused, "adoption-intent");
        var intent = JsonSerializer.Deserialize(payload, AdoptionTakeoverJson.Default.AdoptionTakeoverIntent)!;
        var baseline = intent.Baseline;
        var target = baseline.Objects.Single(x => x.Role == role);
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
                ? await KubernetesClientFactory.CreateAccess(context.Provider.Environment, configuration, secrets, budget.Token)
                : await fixture(budget.Token);
            var client = access.Client;
            var (metadata, network) = role switch
            {
                "service" or "headless" => await ConfirmAsync(
                    () => client.CoreV1.ReadNamespacedServiceAsync(target.Name, scope, cancellationToken: budget.Token),
                    patch => client.CoreV1.PatchNamespacedServiceAsync(patch, target.Name, scope, cancellationToken: budget.Token),
                    () => client.CoreV1.CreateNamespacedServiceAsync(BuildService(intent, target), scope, cancellationToken: budget.Token),
                    value => KubernetesAdoptionObjects.ServiceBaseline(value, workload, baseline, target, intent.Ownership)),
                "ingress" => await ConfirmAsync(
                    () => client.NetworkingV1.ReadNamespacedIngressAsync(target.Name, scope, cancellationToken: budget.Token),
                    patch => client.NetworkingV1.PatchNamespacedIngressAsync(patch, target.Name, scope, cancellationToken: budget.Token),
                    () => client.NetworkingV1.CreateNamespacedIngressAsync(BuildIngress(intent, target), scope, cancellationToken: budget.Token),
                    value =>
                    {
                        KubernetesAdoptionObjects.IngressBaseline(value, workload, baseline);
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

        async Task<(V1ObjectMeta, AdoptionService?)> ConfirmAsync<T>(Func<Task<T>> read, Func<V1Patch, Task<T>> patch,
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
                budget.Token.ThrowIfCancellationRequested();
                dispatched = true;
                var created = await create();
                return (created.Metadata, validate(created));
            }
            for (var attempt = 1; ; attempt++)
            {
                var current = await read();
                var network = validate(current);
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
        proof.SelectorLabels is { } labels
            ? new(labels, StringComparer.Ordinal)
            : new(StringComparer.Ordinal)
            {
                [DeploymentIntents.OwnerKey] = ownership.Owner.ToString("N"),
                [DeploymentIntents.ManagedKey] = ownership.Managed.ToString("N")
            };

    private static V1Service BuildService(AdoptionTakeoverIntent intent, AdoptionObjectProof target)
    {
        var headless = target.Role == "headless";
        var service = (headless ? intent.Baseline.Headless : intent.Baseline.Service)
            ?? throw new InvalidDataException("Service intent unavailable.");
        return new V1Service
        {
            ApiVersion = "v1",
            Kind = "Service",
            Metadata = Metadata(intent, target),
            Spec = new()
            {
                Type = "ClusterIP",
                ClusterIP = headless ? "None" : null,
                Selector = Selector(intent.Baseline, intent.Ownership),
                Ports = service.Ports.Select(port => new V1ServicePort
                {
                    Name = port.Name,
                    Port = port.Port,
                    Protocol = port.Protocol,
                    TargetPort = port.Name
                }).ToList()
            }
        };
    }

    private static V1Ingress BuildIngress(AdoptionTakeoverIntent intent, AdoptionObjectProof target)
    {
        var proof = intent.Baseline;
        var service = proof.Objects.Single(x => x.Role == "service").Name;
        return new V1Ingress
        {
            ApiVersion = "networking.k8s.io/v1",
            Kind = "Ingress",
            Metadata = Metadata(intent, target),
            Spec = new()
            {
                IngressClassName = proof.IngressClass,
                Rules = proof.Routes.GroupBy(route => route.Host, StringComparer.Ordinal).Select(group => new V1IngressRule
                {
                    Host = group.Key,
                    Http = new()
                    {
                        Paths = group.Select(route => new V1HTTPIngressPath
                        {
                            Path = route.Path,
                            PathType = route.PathType,
                            Backend = new() { Service = new() { Name = service, Port = new() { Name = route.Port } } }
                        }).ToList()
                    }
                }).ToList(),
                Tls = proof.TlsSecret is null ? null : [new V1IngressTLS
                {
                    SecretName = proof.TlsSecret,
                    Hosts = proof.Routes.Select(route => route.Host).Distinct(StringComparer.Ordinal).ToList()
                }]
            }
        };
    }
}
