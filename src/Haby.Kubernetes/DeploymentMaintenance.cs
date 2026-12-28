using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Kubernetes.Contracts;
using k8s;
using k8s.Autorest;
using k8s.Models;
using static Haby.Kubernetes.DeploymentIntents;

namespace Haby.Kubernetes;

internal static class DeploymentMaintenance
{
    internal const string RequestKey = "haby.dev/maintenance-request";
    internal const string RestartKey = "haby.dev/maintenance-restart";

    internal static WorkloadMaintenanceSnapshot Capture(JsonObject obj, DeploymentIntent origin, DeploymentReceipt receipt)
    {
        _ = DeploymentReadiness.Budget(Encode(origin), Encode(receipt));
        DeploymentObjects.Ownership(obj, origin);
        Need(DeploymentObjects.HasMarkers(obj, origin) && DeploymentObjects.String(obj, "metadata", "uid") == receipt.Uid &&
            obj["metadata"]?["deletionTimestamp"] is null && obj["spec"]?["paused"]?.GetValue<bool>() != true, "maintenance-incarnation");
        var observed = checked((int)Integer(obj["spec"]?["replicas"], "maintenance-replicas"));
        Need(observed is >= 0 and <= 10000, "maintenance-replicas");
        DeploymentObjects.MatchesTarget(obj, origin with { Target = receipt.Projection with { Replicas = observed } });
        var generation = Integer(obj["metadata"]?["generation"], "maintenance-generation");
        Need(generation >= receipt.KubernetesGeneration, "maintenance-generation");
        var restart = DeploymentObjects.String(obj, "spec", "template", "metadata", "annotations", RestartKey);
        Need(restart is null || Guid.TryParseExact(restart, "N", out var marker) && marker != Guid.Empty, "maintenance-restart-marker");
        return new(receipt.Uid, DeploymentObjects.String(obj, "metadata", "resourceVersion")!, generation, observed,
            TemplateHash(obj["spec"]!["template"]!), restart);
    }

    internal static WorkloadMaintenanceEffect Prepare(DeploymentIntent origin, DeploymentReceipt receipt, Guid request,
        WorkloadMaintenanceKind kind, WorkloadMaintenanceSnapshot before, int targetReplicas)
    {
        _ = DeploymentReadiness.Budget(Encode(origin), Encode(receipt));
        Need(request != Guid.Empty && Enum.IsDefined(kind) && before.Uid == receipt.Uid && before.Generation >= receipt.KubernetesGeneration &&
            before.Replicas is >= 0 and <= 10000 && targetReplicas is >= 0 and <= 10000 &&
            (kind != WorkloadMaintenanceKind.Stop || targetReplicas == 0) &&
            (kind != WorkloadMaintenanceKind.Start || before.Replicas == 0) &&
            (kind != WorkloadMaintenanceKind.Restart || targetReplicas == before.Replicas && before.Replicas > 0) &&
            (kind != WorkloadMaintenanceKind.Scale || targetReplicas > 0), "maintenance-effect");
        Text(before.ResourceVersion, 128);
        Need(before.TemplateHash is { Length: 64 } && before.TemplateHash.All(char.IsAsciiHexDigit), "maintenance-template");
        return new(request, kind, before, targetReplicas);
    }

    internal static JsonArray Patch(JsonObject obj, DeploymentIntent origin, DeploymentReceipt receipt, WorkloadMaintenanceEffect effect)
    {
        Need(Prepare(origin, receipt, effect.Request, effect.Kind, effect.Before, effect.TargetReplicas) == effect &&
            effect.RequiresWrite && Capture(obj, origin, receipt) == effect.Before, "maintenance-capture-changed");
        var patch = new JsonArray();
        void Add(string op, string path, JsonNode value) => patch.Add(new JsonObject { ["op"] = op, ["path"] = path, ["value"] = value });
        Add("test", "/metadata/uid", JsonValue.Create(effect.Before.Uid)!);
        Add("test", "/metadata/resourceVersion", JsonValue.Create(effect.Before.ResourceVersion)!);
        Add("test", "/spec/replicas", JsonValue.Create(effect.Before.Replicas)!);
        Add("add", "/metadata/annotations/haby.dev~1maintenance-request", JsonValue.Create(effect.Request.ToString("N"))!);
        if (effect.Kind == WorkloadMaintenanceKind.Restart)
        {
            var metadata = obj["spec"]!["template"]!["metadata"]!;
            if (metadata["annotations"] is null)
                Add("add", "/spec/template/metadata/annotations", new JsonObject { [RestartKey] = effect.Request.ToString("N") });
            else Add("add", "/spec/template/metadata/annotations/haby.dev~1maintenance-restart", JsonValue.Create(effect.Request.ToString("N"))!);
        }
        else if (effect.Before.Replicas != effect.TargetReplicas)
            Add("replace", "/spec/replicas", JsonValue.Create(effect.TargetReplicas)!);
        return patch;
    }

    internal static bool MatchesEffect(JsonObject current, DeploymentIntent origin, DeploymentReceipt receipt, WorkloadMaintenanceEffect effect)
    {
        var observed = Capture(current, origin, receipt);
        if (observed.Replicas != effect.TargetReplicas) return false;
        if (!effect.RequiresWrite)
            return observed.Uid == effect.Before.Uid && observed.Generation == effect.Before.Generation && observed.TemplateHash == effect.Before.TemplateHash &&
                observed.RestartMarker == effect.Before.RestartMarker;
        if (DeploymentObjects.String(current, "metadata", "annotations", RequestKey) != effect.Request.ToString("N")) return false;
        return observed.TemplateHash == effect.Before.TemplateHash && observed.RestartMarker ==
            (effect.Kind == WorkloadMaintenanceKind.Restart ? effect.Request.ToString("N") : effect.Before.RestartMarker);
    }

    internal static bool HasNoAutoscaler(V2HorizontalPodAutoscalerList list, DeploymentIntent origin, int limit) =>
        HasNoAutoscaler(list, origin.Namespace, origin.Name, limit);

    internal static bool HasNoAutoscaler(V2HorizontalPodAutoscalerList list, string scope, string name, int limit)
    {
        if (list.Metadata is not { ResourceVersion.Length: > 0 } || !string.IsNullOrEmpty(list.Metadata.ContinueProperty) ||
            list.Metadata.RemainingItemCount is not (null or 0) || list.Items is null || list.Items.Count > limit) return false;
        return list.Items.All(item => item.Metadata?.NamespaceProperty == scope && item.Spec?.ScaleTargetRef is { Name.Length: > 0, Kind.Length: > 0 } target &&
            (target.Name != name || target.Kind != "Deployment"));
    }

    internal static bool IsQuiescent(JsonObject current, WorkloadMaintenanceSnapshot observation)
    {
        if (observation.Replicas != 0 || current["status"] is not JsonObject status) return false;
        return long.TryParse(status["observedGeneration"]?.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out var generation) && generation >= observation.Generation &&
            new[] { "replicas", "updatedReplicas", "readyReplicas", "availableReplicas", "unavailableReplicas", "terminatingReplicas" }
                .All(name => status[name] is null || long.TryParse(status[name]?.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value == 0);
    }

    private static long Integer(JsonNode? value, string code)
    {
        Need(long.TryParse(value?.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out var result), code);
        return result;
    }

    private static string TemplateHash(JsonNode template)
    {
        var normalized = template.DeepClone();
        if (normalized["metadata"]?["annotations"] is JsonObject annotations)
        {
            annotations.Remove(RestartKey);
            if (annotations.Count == 0) normalized["metadata"]!.AsObject().Remove("annotations");
        }
        JsonNode? Canonical(JsonNode? value) => value switch
        {
            JsonObject obj => new JsonObject(obj.OrderBy(item => item.Key, StringComparer.Ordinal).Select(item => new KeyValuePair<string, JsonNode?>(item.Key, Canonical(item.Value)))),
            JsonArray array => new JsonArray(array.Select(Canonical).ToArray()),
            _ => value?.DeepClone()
        };
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Canonical(normalized)!.ToJsonString())));
    }
}

public sealed partial class DeploymentKernel
{
    internal async ValueTask<WorkloadMaintenanceSnapshot?> CaptureMaintenanceAsync(DeploymentIntent origin, DeploymentReceipt receipt, CancellationToken token, Func<k8s.Kubernetes, CancellationToken, Task>? verifyAdoption = null)
    {
        try
        {
            Need(origin.Binding == _binding, "maintenance-provider");
            var bounds = new RecipientObservationOptions();
            using var lease = await _connectRecipients(bounds, token);
            var current = await ReadMaintenanceTargetAsync(lease.Client, origin, bounds, token, verifyAdoption);
            if (current is null) return null;
            return DeploymentMaintenance.Capture(current, origin, receipt);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return null; }
    }

    internal async ValueTask<WorkloadMaintenanceResult> ExecuteMaintenanceAsync(DeploymentIntent origin, DeploymentReceipt receipt,
        WorkloadMaintenanceEffect effect, CancellationToken token, Func<k8s.Kubernetes, CancellationToken, Task>? verifyAdoption = null)
    {
        var dispatched = false;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            Need(origin.Binding == _binding, "maintenance-provider");
            var bounds = new RecipientObservationOptions();
            using var lease = await _connectRecipients(bounds, budget.Token);
            var current = await ReadMaintenanceTargetAsync(lease.Client, origin, bounds, budget.Token, verifyAdoption);
            if (current is null) return new(WorkloadMaintenanceOutcome.Conflict, "maintenance-authority-unavailable");
            var patch = DeploymentMaintenance.Patch(current, origin, receipt, effect);
            budget.Token.ThrowIfCancellationRequested();
            dispatched = true;
            using var response = await lease.Client.AppsV1.PatchNamespacedDeploymentWithHttpMessagesAsync(
                new V1Patch(DeploymentPatchTransport.Serialize(patch), V1Patch.PatchType.JsonPatch), origin.Name, origin.Namespace, cancellationToken: budget.Token);
            var next = DeploymentObjects.Read(response.Body);
            if (!DeploymentMaintenance.MatchesEffect(next, origin, receipt, effect)) return new(WorkloadMaintenanceOutcome.Uncertain, "maintenance-response-unconfirmed");
            return new(WorkloadMaintenanceOutcome.Pending, "maintenance-observation-required", DeploymentMaintenance.Capture(next, origin, receipt));
        }
        catch (HttpOperationException error) when ((int?)error.Response?.StatusCode is 400 or 401 or 403 or 404 or 409 or 422)
        { return new(WorkloadMaintenanceOutcome.Conflict, "maintenance-api-conflict"); }
        catch (Exception) { return new(dispatched ? WorkloadMaintenanceOutcome.Uncertain : WorkloadMaintenanceOutcome.Unavailable, dispatched ? "maintenance-dispatch-uncertain" : "maintenance-unavailable"); }
    }

    internal async ValueTask<WorkloadMaintenanceResult> ObserveMaintenanceAsync(DeploymentIntent origin, DeploymentReceipt receipt,
        WorkloadMaintenanceEffect effect, CancellationToken token, Func<k8s.Kubernetes, CancellationToken, Task>? verifyAdoption = null,
        WorkloadMaintenanceBaseline? incorporated = null)
    {
        bool Matches(JsonObject current)
        {
            if (incorporated is null) return DeploymentMaintenance.MatchesEffect(current, origin, receipt, effect);
            // An intervening confirmed write incorporated this request. Verify the
            // writer's exact target instead of requiring a superseded template hash.
            return incorporated.Valid && incorporated.StopReference == receipt.StopReference && incorporated.Request == effect.Request &&
                incorporated.Generation < origin.TargetGeneration && incorporated.Uid == receipt.Uid &&
                incorporated.EffectiveReplicas == effect.TargetReplicas && receipt.Projection.Replicas == effect.TargetReplicas &&
                DeploymentMaintenance.Capture(current, origin, receipt).Replicas == effect.TargetReplicas;
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            Need(origin.Binding == _binding, "maintenance-provider");
            var bounds = new RecipientObservationOptions();
            using var lease = await _connectRecipients(bounds, budget.Token);
            var current = await ReadMaintenanceTargetAsync(lease.Client, origin, bounds, budget.Token, verifyAdoption);
            if (current is null) return new(WorkloadMaintenanceOutcome.Conflict, "maintenance-authority-unavailable");
            var observed = DeploymentMaintenance.Capture(current, origin, receipt);
            if (!Matches(current))
                return new(observed == effect.Before ? WorkloadMaintenanceOutcome.NotConfirmed : WorkloadMaintenanceOutcome.Conflict, "maintenance-effect-not-confirmed");
            if (effect.TargetReplicas == 0 ? !DeploymentMaintenance.IsQuiescent(current, observed) :
                DeploymentReadiness.EvaluateStatus(current, receipt, effect.TargetReplicas).Outcome != RolloutOutcome.Ready)
                return new(WorkloadMaintenanceOutcome.Pending, "maintenance-rollout-pending", observed);
            using var sets = await lease.Client.AppsV1.ListNamespacedReplicaSetWithHttpMessagesAsync(origin.Namespace, limit: bounds.MaximumObjects, cancellationToken: budget.Token);
            using var pods = await lease.Client.CoreV1.ListNamespacedPodWithHttpMessagesAsync(origin.Namespace, limit: bounds.MaximumObjects, cancellationToken: budget.Token);
            var recipients = DeploymentRecipients.Evaluate(origin, receipt, sets.Body, pods.Body, bounds,
                restartMarker: incorporated is null && effect.Kind == WorkloadMaintenanceKind.Restart ? effect.Request.ToString("N") : null);
            var absent = effect.TargetReplicas == 0 ? DeploymentRecipients.AllOwnedAbsent(origin, receipt, recipients) : recipients.Absent;
            var after = await Read(lease.Client, origin, budget.Token);
            if (after is null || !Matches(after) ||
                DeploymentMaintenance.Capture(after, origin, receipt).Generation != observed.Generation ||
                !await NoAutoscaler(lease.Client, origin, bounds, budget.Token)) return new(WorkloadMaintenanceOutcome.Conflict, "maintenance-target-changed");
            if (!absent || (effect.TargetReplicas == 0 ? !DeploymentMaintenance.IsQuiescent(after, observed) :
                DeploymentReadiness.EvaluateStatus(after, receipt, effect.TargetReplicas).Outcome != RolloutOutcome.Ready))
                return new(WorkloadMaintenanceOutcome.Pending, "maintenance-recipients-pending", observed);
            return new(WorkloadMaintenanceOutcome.Completed, "maintenance-confirmed", DeploymentMaintenance.Capture(after, origin, receipt), recipients.Evidence);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new(WorkloadMaintenanceOutcome.Unavailable, "maintenance-observation-unavailable"); }
    }

    private async Task<JsonObject?> ReadMaintenanceTargetAsync(k8s.Kubernetes client, DeploymentIntent origin, RecipientObservationOptions bounds,
        CancellationToken token, Func<k8s.Kubernetes, CancellationToken, Task>? verifyAdoption)
    {
        await RequireRuntimeAccount(client, origin, token);
        if (verifyAdoption is not null) await verifyAdoption(client, token);
        var current = await Read(client, origin, token);
        return current is not null && await NoAutoscaler(client, origin, bounds, token) ? current : null;
    }

    private static async Task<bool> NoAutoscaler(k8s.Kubernetes client, DeploymentIntent origin, RecipientObservationOptions bounds, CancellationToken token, IReadinessReadAdmission? admission = null)
    {
        var response = await KubernetesAdoptionObjects.ReadDependencyAsync(ct => client.AutoscalingV2.ListNamespacedHorizontalPodAutoscalerAsync(origin.Namespace,
            limit: bounds.MaximumObjects, cancellationToken: ct), admission, token);
        return DeploymentMaintenance.HasNoAutoscaler(response, origin, bounds.MaximumObjects);
    }
}
