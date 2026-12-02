using System.Net;
using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace Haby.Kubernetes;

internal sealed record AdoptionHeadlessIntent(string Name, KubernetesAdoptionProof Baseline, AdoptionOwnership Ownership);
internal sealed record AdoptionHeadlessReceipt(AdoptionHeadlessIntent Intent, string Uid, ConfirmationSource Source);

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)]
[JsonSerializable(typeof(AdoptionHeadlessIntent))]
[JsonSerializable(typeof(AdoptionHeadlessReceipt))]
internal partial class AdoptionHeadlessJson : JsonSerializerContext;

internal sealed class InternalAdoptionHeadlessAction(ISecretStore secrets, Func<CancellationToken, ValueTask<KernelClient>>? fixture = null) : IInternalActionHandler
{
    internal const string Action = "haby.kubernetes.adoption-headless-create/v1";
    public InternalActionContract Contract { get; } = new("kubernetes.workload/v1alpha1", KubernetesProviderConfigurationCodec.Kind,
        KubernetesProviderConfigurationCodec.Shape, KubernetesProviderConfigurationCodec.Implementation, Action,
        "haby.kubernetes.adoption-headless-intent/v1", "haby.kubernetes.adoption-headless-receipt/v1");
    public bool ObservationRecovery => true;
    public string AdoptionEffectRole => "headless";

    public InternalManagedTarget ManagedTarget(InternalActionContext context) => RuntimeIdentityCodec.Target(InternalDeploymentAction.Resolve(context));

    public string Prepare(InternalActionContext context)
    {
        var baseline = InternalAdoptionTakeoverAction.Proof(context);
        var name = baseline.Objects.Single(x => x.Role == "headless" && x.Uid is null).Name;
        return JsonSerializer.Serialize(new AdoptionHeadlessIntent(name, baseline, new AdoptionOwnership(Guid.Parse(context.Key.DeploymentId.ToString()),
            context.ManagedIdentity, context.Key.Generation.Value, context.Marker)), AdoptionHeadlessJson.Default.AdoptionHeadlessIntent);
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
            var saved = JsonSerializer.Deserialize(receipt, AdoptionHeadlessJson.Default.AdoptionHeadlessReceipt);
            return saved?.Uid is { Length: > 0 and <= 128 } && Validate(context, payload) &&
                JsonSerializer.Serialize(saved.Intent, AdoptionHeadlessJson.Default.AdoptionHeadlessIntent) == payload &&
                saved.Source == (observation ? ConfirmationSource.Observation : ConfirmationSource.Response);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException) { return false; }
    }

    public InternalObjectConfirmation ObjectConfirmation(InternalActionContext context, string payload, string receipt)
    {
        var result = JsonSerializer.Deserialize(receipt, AdoptionHeadlessJson.Default.AdoptionHeadlessReceipt)
            ?? throw new InvalidDataException("Headless Service receipt unavailable.");
        if (!ValidateReceipt(context, payload, receipt, result.Source == ConfirmationSource.Observation))
            throw new InvalidDataException("Headless Service receipt invalid.");
        return new("headless", Contract.OutputContract, 1, receipt, result.Uid);
    }

    public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token) =>
        RunAsync(context, payload, false, token);
    public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token) =>
        RunAsync(context, payload, true, token);

    private async ValueTask<InternalActionResult> RunAsync(InternalActionContext context, string payload, bool observe, CancellationToken token)
    {
        if (!Validate(context, payload)) return new(InternalActionOutcome.Refused, "headless-intent");
        var intent = JsonSerializer.Deserialize(payload, AdoptionHeadlessJson.Default.AdoptionHeadlessIntent)!;
        var scope = intent.Baseline.Namespace;
        var originalObject = intent.Baseline.Objects.Single(x => x.Role == "service");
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
            var current = await Read(client, intent.Name, scope, budget.Token);
            if (!observe)
            {
                if (current is not null) return new(InternalActionOutcome.Refused, "headless-name-occupied");
                var original = await client.CoreV1.ReadNamespacedServiceAsync(originalObject.Name, scope, cancellationToken: budget.Token);
                KubernetesAdoptionObjects.ServiceBaseline(original, workload, intent.Baseline);
                if (context.AdoptionReceipts is null || !context.AdoptionReceipts.TryGetValue("service", out var originalReceipt))
                    return new(InternalActionOutcome.Refused, "headless-selector-authority");
                KubernetesAdoptionObjects.RequireTakeover(original.Metadata, originalObject, scope, originalReceipt);
                var body = new V1Service
                {
                    ApiVersion = "v1",
                    Kind = "Service",
                    Metadata = Metadata(intent),
                    Spec = new()
                    {
                        ClusterIP = "None",
                        Type = "ClusterIP",
                        Selector = new Dictionary<string, string>(original.Spec.Selector),
                        Ports = intent.Baseline.Service.Ports.Select(port => new V1ServicePort
                        {
                            Name = port.Name,
                            Port = port.Port,
                            Protocol = port.Protocol,
                            TargetPort = port.Name
                        }).ToList()
                    }
                };
                budget.Token.ThrowIfCancellationRequested();
                dispatched = true;
                current = await client.CoreV1.CreateNamespacedServiceAsync(body, scope, cancellationToken: budget.Token);
            }
            if (current is null || !Matches(current, intent))
                return new(dispatched ? InternalActionOutcome.Uncertain : InternalActionOutcome.NotConfirmed, "headless-unconfirmed");
            var receipt = new AdoptionHeadlessReceipt(intent, current.Metadata.Uid,
                observe ? ConfirmationSource.Observation : ConfirmationSource.Response);
            return new(InternalActionOutcome.Confirmed, "headless-confirmed", JsonSerializer.Serialize(receipt, AdoptionHeadlessJson.Default.AdoptionHeadlessReceipt));
        }
        catch (Exception error) when (error is HttpOperationException or HttpRequestException or OperationCanceledException or
            InvalidDataException or InvalidOperationException or ArgumentException or JsonException)
        { return new(dispatched ? InternalActionOutcome.Uncertain : InternalActionOutcome.Unavailable, "headless-unavailable"); }
    }

    private static async Task<V1Service?> Read(k8s.Kubernetes client, string name, string scope, CancellationToken token)
    {
        try { return await client.CoreV1.ReadNamespacedServiceAsync(name, scope, cancellationToken: token); }
        catch (HttpOperationException error) when (error.Response?.StatusCode == HttpStatusCode.NotFound) { return null; }
    }

    internal static bool Matches(V1Service current, AdoptionHeadlessIntent intent) =>
        current.Spec is { Type: "ClusterIP", ClusterIP: "None", Selector: not null } spec &&
        spec.PublishNotReadyAddresses is not true && spec.ExternalIPs is not { Count: > 0 } &&
        KubernetesAdoptionOwnership.Confirmed(current.Metadata, intent.Baseline.Namespace, intent.Name, current.Metadata.Uid, intent.Ownership) &&
        KubernetesAdoptionPlanning.SelectorHash(spec.Selector) == intent.Baseline.Baseline.Selector &&
        spec.Ports.Count == intent.Baseline.Service.Ports.Length &&
        intent.Baseline.Service.Ports.All(port => spec.Ports.Count(p => p.Name == port.Name && p.Port == port.Port &&
            p.Protocol == port.Protocol && p.TargetPort?.ToString() == port.Name && p.NodePort is null or 0) == 1);

    private static V1ObjectMeta Metadata(AdoptionHeadlessIntent intent) => new()
    {
        Name = intent.Name,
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
}
