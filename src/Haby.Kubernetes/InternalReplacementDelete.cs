using System.Net;
using System.Text.Json;
using Haby.Application;
using Haby.Kubernetes.Contracts;
using k8s;
using k8s.Autorest;
using k8s.Models;

namespace Haby.Kubernetes;

// This action owns only the old Deployment. Recreation has a different operation and marker.
internal sealed class InternalReplacementDelete(ISecretStore secrets,
    Func<CancellationToken, ValueTask<KernelClient>>? fixture = null) : IInternalActionHandler
{
    public InternalActionContract Contract { get; } = new("kubernetes.workload/v1alpha1", KubernetesProviderConfigurationCodec.Kind,
        KubernetesProviderConfigurationCodec.Shape, KubernetesProviderConfigurationCodec.Implementation,
        "haby.kubernetes.adopt-replacement-delete/v1", "haby.kubernetes.adoption-takeover-intent/v1",
        "haby.kubernetes.adoption-takeover-receipt/v1");
    public string AdoptionEffectRole => WorkloadAdoptionAction.Delete;
    public bool ObservationRecovery => true;
    public bool RequiresRuntimePublication => true;
    public IReadOnlyList<Haby.Domain.ManifestLocalId> PreparationDocuments(InternalActionContext context) =>
        InternalDeploymentAction.Resolve(context).Declaration.Documents.OrderBy(x => x.Value, StringComparer.Ordinal).ToArray();
    public InternalManagedTarget ManagedTarget(InternalActionContext context) => RuntimeIdentityCodec.Target(InternalDeploymentAction.Resolve(context));

    public string Prepare(InternalActionContext context)
    {
        var proof = InternalAdoptionTakeoverAction.Proof(context);
        if (proof.Replacement is null || context.ActionMember.Length != 0 ||
            proof.Objects.Single(item => item.Role == "deployment").Action != AdoptionObjectAction.Replace ||
            context.AdoptionReceipts is not { } receipts || receipts.Count != proof.Objects.Length - 1 ||
            proof.Objects.Any(item => item.Role != "deployment" && !receipts.ContainsKey(item.Role)))
            throw new InvalidDataException("Replacement deletion prerequisites absent.");
        var workload = InternalDeploymentAction.Resolve(context);
        // Exercise the same target builder while the old Deployment still exists.
        // The create action will receive its own marker only after confirmed vacancy.
        var runtime = InternalDeploymentAction.PrepareRuntime(context, workload);
        var target = DeploymentIntents.PrepareWithSelection(workload, Guid.Parse(context.Key.DeploymentId.ToString()),
            context.ManagedIdentity, context.Key.Generation.Value, context.Marker, null, runtime, null, acquisition: proof);
        DeploymentPodInputs.RequireRecreatedTemplate(DeploymentObjects.Read(DeploymentObjects.Create(target)), target.Target);
        var intent = new AdoptionTakeoverIntent(1, AdoptionEffectRole, proof,
            new(Guid.Parse(context.Key.DeploymentId.ToString()), context.ManagedIdentity, context.Key.Generation.Value, context.Marker));
        return JsonSerializer.Serialize(intent, AdoptionTakeoverJson.Default.AdoptionTakeoverIntent);
    }

    public bool Validate(InternalActionContext context, string payload)
    {
        try { return Prepare(context) == payload; }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException)
        { return false; }
    }

    public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation)
    {
        try
        {
            var removed = JsonSerializer.Deserialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt);
            return removed is { Retired: true, Network: null } && Validate(context, payload) &&
                JsonSerializer.Serialize(removed.Intent, AdoptionTakeoverJson.Default.AdoptionTakeoverIntent) == payload &&
                removed.Uid == removed.Intent.Baseline.Objects.Single(item => item.Role == "deployment").Uid &&
                removed.Source == (observation ? ConfirmationSource.Observation : ConfirmationSource.Response);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or JsonException)
        { return false; }
    }

    public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token) =>
        RunAsync(context, payload, false, token);
    public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token) =>
        RunAsync(context, payload, true, token);

    private async ValueTask<InternalActionResult> RunAsync(InternalActionContext context, string payload, bool observing, CancellationToken token)
    {
        if (!Validate(context, payload)) return new(InternalActionOutcome.Refused, "replacement-intent");
        var intent = JsonSerializer.Deserialize(payload, AdoptionTakeoverJson.Default.AdoptionTakeoverIntent)!;
        var proof = intent.Baseline;
        var original = proof.Objects.Single(item => item.Role == "deployment");
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        var ct = budget.Token;
        var attempted = false;
        try
        {
            var configuration = new KubernetesProviderConfigurationCodec().DecodeTyped(context.Configuration.PayloadJson);
            using var access = fixture is null
                ? await KubernetesClientFactory.CreateAccess(context.Provider.Environment, configuration, secrets, ct,
                    handlers: [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes)])
                : await fixture(ct);
            var client = access.Client;
            if (observing) await ReplacementPreflight.VerifyRecoveryAsync(client, context, null, ct);
            else await ReplacementPreflight.RecheckAsync(client, context, proof, true, ct);
            if (!observing)
            {
                await KubernetesAdoptionObjects.ConfirmDependenciesAsync(client, context, ct);
                ct.ThrowIfCancellationRequested();
                attempted = true;
                await client.AppsV1.DeleteNamespacedDeploymentAsync(original.Name, proof.Namespace,
                    new V1DeleteOptions
                    {
                        PropagationPolicy = "Foreground",
                        Preconditions = new() { Uid = original.Uid, ResourceVersion = proof.Replacement!.ResourceVersion }
                    }, cancellationToken: ct);
            }
            while (true)
            {
                try
                {
                    var current = await client.AppsV1.ReadNamespacedDeploymentAsync(original.Name, proof.Namespace, cancellationToken: ct);
                    if (current.Metadata.Uid != original.Uid || current.Metadata.DeletionTimestamp is null)
                        return new(InternalActionOutcome.NotConfirmed, "replacement-vacancy-unconfirmed");
                }
                catch (HttpOperationException error) when (error.Response?.StatusCode == HttpStatusCode.NotFound) { break; }
                await Task.Delay(TimeSpan.FromMilliseconds(250), ct);
            }
            await KubernetesAdoptionObjects.ConfirmDependenciesAsync(client, context, ct, requireVacancy: true);
            var receipt = new AdoptionTakeoverReceipt(intent, original.Uid!,
                observing ? ConfirmationSource.Observation : ConfirmationSource.Response, Retired: true);
            return new(InternalActionOutcome.Confirmed, "replacement-removed",
                JsonSerializer.Serialize(receipt, AdoptionTakeoverJson.Default.AdoptionTakeoverReceipt));
        }
        catch (Exception error) when (error is HttpOperationException or HttpRequestException or InvalidDataException or
            InvalidOperationException or ArgumentException or JsonException or OperationCanceledException or NullReferenceException)
        {
            token.ThrowIfCancellationRequested();
            return new(observing ? InternalActionOutcome.NotConfirmed : attempted ? InternalActionOutcome.Uncertain : InternalActionOutcome.Refused,
                attempted || observing ? "replacement-vacancy-unconfirmed" : "replacement-proof-unavailable");
        }
    }
}
