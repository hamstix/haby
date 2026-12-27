using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Haby.Application;
using Haby.Kubernetes.Contracts;
using k8s;
using k8s.Autorest;
using k8s.Models;
using static Haby.Kubernetes.DeploymentIntents;

namespace Haby.Kubernetes;

/// <summary>Bounded adapter kernel. It neither persists dispatch authority nor advances Haby lifecycle state.</summary>
public sealed partial class DeploymentKernel
{
    internal enum PatchRejectionShape { Unknown, ResourceVersionTest, InvalidPatch, InvalidOther, Other422 }
    internal bool CapturePatchRejectionShape { get; init; }
    internal PatchRejectionShape LastPatchRejectionShape { get; private set; }

    private readonly KubernetesBinding _binding;
    private readonly Func<RecipientObservationOptions, CancellationToken, ValueTask<KernelClient>> _connectRecipients;
    private readonly Func<CancellationToken, ValueTask<KernelClient>> _connect;
    public DeploymentKernel(KubernetesConnection connection, ISecretStore secrets) : this(connection, secrets, false) { }

    internal DeploymentKernel(KubernetesConnection connection, ISecretStore secrets, bool boundedNetworkObservation)
    {
        connection.Validate(); ArgumentNullException.ThrowIfNull(secrets);
        _binding = connection.Binding;
        _connect = boundedNetworkObservation
            ? token => KubernetesClientFactory.CreateRuntime(connection, secrets, [new BoundedRecipientResponse(NamedServiceExclusivity.MaximumResponseBytes)], token)
            : token => KubernetesClientFactory.Create(connection, secrets, token);
        _connectRecipients = (options, token) => KubernetesClientFactory.CreateRuntime(connection, secrets, [new BoundedRecipientResponse(options.MaximumResponseBytes)], token);
    }
    internal DeploymentKernel(KubernetesBinding binding, Func<CancellationToken, ValueTask<KernelClient>> connect) { _binding = binding; _connect = connect; _connectRecipients = (_, token) => connect(token); }

    public Task<KernelResult> ExecuteAsync(DeploymentIntent intent, CancellationToken cancellationToken = default) =>
        ExecuteAsync(intent, null, cancellationToken);

    internal async Task<KernelResult> ExecuteAsync(DeploymentIntent intent,
        Func<k8s.Kubernetes, CancellationToken, Task>? verifyAdoption, CancellationToken cancellationToken, bool replacement = false)
    {
        var writes = 0; var dispatchInFlight = false; var validatingLiveObject = false; var validIntent = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); budget.CancelAfter(TimeSpan.FromSeconds(10));
        var clock = Stopwatch.StartNew();
        try
        {
            Validate(intent); Need(intent.Binding == _binding, "provider-binding"); budget.Token.ThrowIfCancellationRequested();
            validIntent = true;
            var limits = new RecipientObservationOptions();
            using var lease = intent.StopReference is not null ? await _connectRecipients(limits, budget.Token) :
                (intent.Target.Selection is not null || intent.LastConfirmed?.Selection is not null) && verifyAdoption is null
                    ? await _connectRecipients(new RecipientObservationOptions(MaximumResponseBytes: NamedServiceExclusivity.MaximumResponseBytes), budget.Token)
                    : await _connect(budget.Token);
            var client = lease.Client;
            if (verifyAdoption is null) await RequireRuntimeAccount(client, intent, budget.Token);
            while (true)
            {
                var current = await Read(client, intent, budget.Token, intent.AdoptsObject);
                if (intent.ExpectedUid is null)
                {
                    if (current is not null) return new(KernelOutcome.Conflict, "occupied-name", writes);
                    if (verifyAdoption is not null) await verifyAdoption(client, budget.Token);
                    var body = DeploymentObjects.Create(intent);
                    if (verifyAdoption is null && intent.Target.Selection is not null)
                        await NamedServiceExclusivity.RequireVacantAsync(client, intent.Namespace, intent.Name,
                            [body.Spec.Selector.MatchLabels.ToDictionary(StringComparer.Ordinal)], budget.Token, effective: body.Spec.Template.Metadata.Labels);
                    budget.Token.ThrowIfCancellationRequested(); dispatchInFlight = true; writes++;
                    using var response = await client.AppsV1.CreateNamespacedDeploymentWithHttpMessagesAsync(body, intent.Namespace, cancellationToken: budget.Token);
                    var observed = DeploymentObjects.Read(response.Body);
                    if (replacement) DeploymentPodInputs.RequireRecreatedTemplate(observed, intent.Target);
                    // Successful response with unexpected content is still an uncertain effect, never a refusal.
                    var receipt = DeploymentObjects.Receipt(observed, intent, ConfirmationSource.Response);
                    return new(KernelOutcome.Confirmed, "response-confirmed", writes, receipt);
                }
                if (current is null) return new(KernelOutcome.Conflict, "managed-object-missing", writes);
                validatingLiveObject = true;
                if (intent.AdoptsObject) DeploymentObjects.Unmanaged(current, intent);
                else DeploymentObjects.Ownership(current, intent);
                Need(DeploymentObjects.String(current, "metadata", "uid") == intent.ExpectedUid, "uid-conflict");
                DeploymentObjects.MatchesPreimage(current, intent);
                if (verifyAdoption is not null) await verifyAdoption(client, budget.Token);
                if (verifyAdoption is null && (intent.Target.Selection is not null || intent.LastConfirmed?.Selection is not null))
                {
                    var existing = KubernetesJson.Deserialize<V1Deployment>(current.ToJsonString());
                    var effective = DeploymentObjects.EffectiveLabels(existing, intent.LastConfirmed!, intent.Target, beforeWrite: !intent.AdoptsObject);
                    if (intent.AdoptsObject)
                        foreach (var pair in DeploymentObjects.Create(intent).Spec.Template.Metadata.Labels) effective[pair.Key] = pair.Value;
                    await NamedServiceExclusivity.RequireAsync(client, existing,
                        [existing.Spec.Selector.MatchLabels.ToDictionary(StringComparer.Ordinal)], budget.Token, effective: effective);
                }
                if (intent.StopReference is not null && !await NoAutoscaler(client, intent, limits, budget.Token))
                    return new(KernelOutcome.Conflict, "maintenance-autoscaler", writes);
                var patch = DeploymentObjects.Patch(current, intent);
                budget.Token.ThrowIfCancellationRequested();
                if (clock.Elapsed >= TimeSpan.FromSeconds(10)) return new(KernelOutcome.Conflict, "action-budget", writes);
                dispatchInFlight = true; writes++;
                try
                {
                    using var response = await client.AppsV1.PatchNamespacedDeploymentWithHttpMessagesAsync(
                        new V1Patch(DeploymentPatchTransport.Serialize(patch), V1Patch.PatchType.JsonPatch), intent.Name, intent.Namespace, cancellationToken: budget.Token);
                    var observed = DeploymentObjects.Read(response.Body);
                    Need(DeploymentObjects.String(observed, "metadata", "uid") == intent.ExpectedUid, "uid-conflict");
                    return new(KernelOutcome.Confirmed, "response-confirmed", writes, DeploymentObjects.Receipt(observed, intent, ConfirmationSource.Response));
                }
                catch (HttpOperationException error) when (IsResourceVersionTestRejection(error))
                {
                    if (CapturePatchRejectionShape) LastPatchRejectionShape = PatchRejectionShape.ResourceVersionTest;
                    dispatchInFlight = false;
                    if (writes >= 3 || clock.Elapsed >= TimeSpan.FromSeconds(10)) return new(KernelOutcome.Conflict, "precondition-limit", writes);
                    // A positively rejected test changed nothing. Next iteration reads and validates everything again.
                }
            }
        }
        catch (OperationCanceledException) { return new(dispatchInFlight ? KernelOutcome.Uncertain : writes == 0 ? KernelOutcome.CanceledBeforeDispatch : KernelOutcome.Conflict, dispatchInFlight ? "dispatch-uncertain" : "action-canceled", writes); }
        catch (WorkloadContractException)
        {
            return new(dispatchInFlight ? KernelOutcome.Uncertain : validatingLiveObject || writes > 0 ? KernelOutcome.Conflict : KernelOutcome.Refused,
            dispatchInFlight ? "response-unconfirmed" : validatingLiveObject ? "owned-state-conflict" : validIntent ? "connection-unavailable" : "invalid-input", writes);
        }
        catch (HttpOperationException error)
        {
            var status = (int?)error.Response?.StatusCode;
            if (CapturePatchRejectionShape && dispatchInFlight && intent.ExpectedUid is not null && status == 422)
                LastPatchRejectionShape = ClassifyOtherPatchRejection(error.Response?.Content);
            if (dispatchInFlight && status is not (400 or 401 or 403 or 404 or 409 or 422)) return new(KernelOutcome.Uncertain, "dispatch-uncertain", writes);
            return new(KernelOutcome.Conflict, status is 401 or 403 ? "api-access-denied" : "api-conflict", writes);
        }
        catch (Exception) { return new(dispatchInFlight ? KernelOutcome.Uncertain : KernelOutcome.Refused, dispatchInFlight ? "dispatch-uncertain" : "connection-unavailable", writes); }
    }

    /// <summary>Read-only evidence recovery using the same immutable intent; zero write calls.</summary>
    public Task<KernelResult> ObserveAsync(DeploymentIntent intent, CancellationToken cancellationToken = default) =>
        ObserveAsync(intent, null, cancellationToken);

    internal async Task<KernelResult> ObserveAsync(DeploymentIntent intent,
        Func<k8s.Kubernetes, CancellationToken, Task>? verifyAdoption, CancellationToken cancellationToken, bool replacement = false)
    {
        var validIntent = false; var receivedObject = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken); budget.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            Validate(intent); Need(intent.Binding == _binding, "provider-binding"); budget.Token.ThrowIfCancellationRequested();
            validIntent = true;
            var limits = new RecipientObservationOptions();
            using var lease = intent.StopReference is null ? await _connect(budget.Token) : await _connectRecipients(limits, budget.Token);
            var current = await Read(lease.Client, intent, budget.Token);
            if (current is null) return new(KernelOutcome.NotConfirmed, "object-absent", 0);
            receivedObject = true;
            if (intent.StopReference is not null && !await NoAutoscaler(lease.Client, intent, limits, budget.Token))
                return new(KernelOutcome.ObservationUnavailable, "maintenance-autoscaler", 0);
            if (verifyAdoption is null) await RequireRuntimeAccount(lease.Client, intent, budget.Token);
            else await verifyAdoption(lease.Client, budget.Token);
            DeploymentObjects.Ownership(current, intent);
            Need(intent.ExpectedUid is null || DeploymentObjects.String(current, "metadata", "uid") == intent.ExpectedUid, "uid-conflict");
            if (replacement) DeploymentPodInputs.RequireRecreatedTemplate(current, intent.Target);
            return new(KernelOutcome.Confirmed, "observation-confirmed", 0, DeploymentObjects.Receipt(current, intent, ConfirmationSource.Observation));
        }
        catch (WorkloadContractException)
        {
            return new(validIntent && !receivedObject ? KernelOutcome.ObservationUnavailable : KernelOutcome.NotConfirmed,
            validIntent && !receivedObject ? "observation-unavailable" : "evidence-not-confirmed", 0);
        }
        catch (Exception)
        { return new(KernelOutcome.ObservationUnavailable, "observation-unavailable", 0); }
    }

    private static async Task RequireRuntimeAccount(k8s.Kubernetes client, DeploymentIntent intent, CancellationToken token)
    {
        if (intent.Target.Runtime is not { } runtime) return;
        try
        {
            using var account = await client.CoreV1.ReadNamespacedServiceAccountWithHttpMessagesAsync(runtime.ServiceAccount, intent.Namespace, cancellationToken: token);
            Need(account.Body.Metadata.Name == runtime.ServiceAccount && account.Body.Metadata.NamespaceProperty == intent.Namespace &&
                account.Body.Metadata.Uid == runtime.ServiceAccountUid && account.Body.AutomountServiceAccountToken == false &&
                account.Body.Metadata.Labels is { } labels && labels.TryGetValue(OwnerKey, out var owner) && owner == intent.Owner.ToString("N") &&
                labels.TryGetValue(ManagedKey, out var managed) && managed == intent.ManagedWorkload.ToString("N"), "runtime-account-unconfirmed");
        }
        catch (HttpOperationException error) when (error.Response?.StatusCode == HttpStatusCode.NotFound)
        { throw new WorkloadContractException("runtime-account-missing"); }
    }
    private static async Task<System.Text.Json.Nodes.JsonObject?> Read(k8s.Kubernetes client, DeploymentIntent i, CancellationToken token,
        bool unmanagedAdoption = false)
    {
        try
        {
            if (unmanagedAdoption && i.LastConfirmed!.Probes is not { Startup: null, Liveness: null, Readiness: null })
                return (await DeploymentObjects.ReadAdoptionAsync(client, i.Name, i.Namespace, i.LastConfirmed.Container, token)).Preimage;
            using var response = await client.AppsV1.ReadNamespacedDeploymentWithHttpMessagesAsync(i.Name, i.Namespace, cancellationToken: token);
            return DeploymentObjects.Read(response.Body);
        }
        catch (HttpOperationException error) when (error.Response?.StatusCode == HttpStatusCode.NotFound) { return null; }
    }
    private static PatchRejectionShape ClassifyOtherPatchRejection(string? content)
    {
        if (content is not { Length: > 0 and <= 131072 }) return PatchRejectionShape.Unknown;
        try
        {
            using var json = JsonDocument.Parse(content);
            var root = json.RootElement;
            if (root.GetProperty("code"u8).GetInt32() != 422 || root.GetProperty("reason"u8).GetString() is not { Length: > 0 } reason)
                return PatchRejectionShape.Unknown;
            if (reason != "Invalid") return PatchRejectionShape.Other422;
            if (root.TryGetProperty("details"u8, out var details) && details.ValueKind == JsonValueKind.Object &&
                details.TryGetProperty("causes"u8, out var causes) && causes.ValueKind == JsonValueKind.Array && causes.GetArrayLength() == 1 &&
                causes[0].TryGetProperty("field"u8, out var field) && field.GetString() == "patch" &&
                causes[0].TryGetProperty("reason"u8, out var cause) && cause.GetString() == "FieldValueInvalid")
                return PatchRejectionShape.InvalidPatch;
            return PatchRejectionShape.InvalidOther;
        }
        catch (Exception malformed) when (malformed is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        {
            return PatchRejectionShape.Unknown;
        }
    }

    internal static bool IsResourceVersionTestRejection(HttpOperationException error)
    {
        if ((int?)error.Response?.StatusCode != 422 || error.Response.Content is not { Length: <= 131072 } body) return false;
        try
        {
            using var json = JsonDocument.Parse(body); var root = json.RootElement;
            if (root.GetProperty("reason"u8).GetString() != "Invalid" || root.GetProperty("code"u8).GetInt32() != 422) return false;
            var causes = root.GetProperty("details"u8).GetProperty("causes"u8); if (causes.GetArrayLength() != 1) return false;
            var cause = causes[0];
            return cause.GetProperty("field"u8).GetString() == "patch" && cause.GetProperty("reason"u8).GetString() == "FieldValueInvalid" &&
                cause.GetProperty("message"u8).GetString()!.EndsWith(": testing value /metadata/resourceVersion failed: test failed", StringComparison.Ordinal);
        }
        catch (Exception malformed) when (malformed is JsonException or KeyNotFoundException or InvalidOperationException) { return false; }
    }
}
