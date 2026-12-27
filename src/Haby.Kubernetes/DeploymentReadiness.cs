using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Kubernetes.Contracts;
using k8s.Autorest;
using static Haby.Kubernetes.DeploymentIntents;

namespace Haby.Kubernetes;

internal sealed record DeploymentStatusEvidence(int Format, string ReceiptHash, string Uid, long Generation,
    long ObservedGeneration, int Desired, int Total, int Updated, int Ready, int Available, int Unavailable,
    int? Terminating, bool Paused, bool Deleting, int ConditionFlags);

internal sealed record DeploymentSuspendedEvidence(Guid StopReference, DeploymentStatusEvidence Status, RecipientObservation Recipients);

/// <summary>apps/v1 completion criteria. This never proves recipient retirement or application correctness.</summary>
internal static class DeploymentReadiness
{
    internal const string Contract = "haby.kubernetes.deployment-readiness/v1";
    private static readonly string[] Codes = ["ready", "rollout-pending", "progress-deadline", "status-invalid",
        "suspended", "owned-state-conflict", "object-absent", "api-access-denied", "observation-unavailable", "api-rejected", "input-invalid"];
    private static string Hash(DeploymentReceipt receipt) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(Encode(receipt))));
    private static void Authority(DeploymentIntent intent, DeploymentReceipt receipt)
    {
        DeploymentIntents.Validate(intent); DeploymentIntents.Validate(receipt);
        Need(receipt.Binding == intent.Binding && receipt.Namespace == intent.Namespace && receipt.Name == intent.Name &&
            receipt.Owner == intent.Owner && receipt.ManagedWorkload == intent.ManagedWorkload && receipt.Operation == intent.Operation &&
            receipt.TargetGeneration == intent.TargetGeneration && receipt.StopReference == intent.StopReference && Encode(intent with { Target = receipt.Projection }) == Encode(intent), "submission-authority");
    }
    internal static int Budget(string intent, string receipt)
    {
        var target = Decode(intent); Authority(target, DecodeReceipt(receipt)); return target.Target.ProgressDeadlineSeconds;
    }
    internal static bool Validate(string intent, string receipt, RolloutObservation observation)
    {
        try
        {
            var target = Decode(intent); var saved = DecodeReceipt(receipt); Authority(target, saved);
            if (!Enum.IsDefined(observation.Outcome) || !Codes.Contains(observation.Code) ||
                observation.Temporary && observation.Outcome != RolloutOutcome.Unavailable) return false;
            if (observation.Outcome == RolloutOutcome.Suspended)
            {
                if (target.StopReference is not { } stop || observation.Contract != "haby.kubernetes.deployment-suspended/v1" ||
                    observation.Code != "suspended" || observation.Evidence is not { Length: <= 1_048_576 } suspendedJson || observation.Temporary) return false;
                var suspended = JsonSerializer.Deserialize(suspendedJson, ReadinessMetadata.Default.DeploymentSuspendedEvidence);
                return suspended is not null && suspended.StopReference == stop && suspended.Status.ReceiptHash == Hash(saved) &&
                    suspended.Status.Uid == saved.Uid && suspended.Status.Generation >= saved.KubernetesGeneration &&
                    Suspended(suspended.Status) && DeploymentRecipients.AllOwnedAbsent(target, saved, suspended.Recipients);
            }
            if (observation.Outcome == RolloutOutcome.Ready && target.StopReference is not null) return false;
            if (observation.Evidence is null) return observation.Contract is null && observation.Outcome != RolloutOutcome.Ready;
            if (observation.Contract != Contract || Encoding.UTF8.GetByteCount(observation.Evidence) > 16384) return false;
            var evidence = JsonSerializer.Deserialize(observation.Evidence, ReadinessMetadata.Default.DeploymentStatusEvidence);
            return evidence is { Format: 1 } && evidence.ReceiptHash == Hash(saved) && evidence.Uid == saved.Uid &&
                evidence.Desired == saved.Projection.Replicas && evidence.Generation >= saved.KubernetesGeneration &&
                ValidCounts(evidence) && evidence.ConditionFlags is >= 0 and <= 15 &&
                Result(evidence).Outcome == observation.Outcome && Result(evidence).Code == observation.Code && !observation.Temporary;
        }
        catch (Exception error) when (error is WorkloadContractException or JsonException or InvalidOperationException or ArgumentException) { return false; }
    }
    private static bool ValidCounts(DeploymentStatusEvidence e) => e.Generation > 0 && e.ObservedGeneration >= 0 && e.ObservedGeneration <= e.Generation &&
        e.Total >= 0 && e.Updated >= 0 && e.Ready >= 0 && e.Available >= 0 && e.Unavailable >= 0 &&
        e.Updated <= e.Total && e.Ready <= e.Total && e.Available <= e.Ready && e.Terminating is not < 0;
    private static bool Suspended(DeploymentStatusEvidence e) => e.Format == 1 && ValidCounts(e) &&
        !e.Paused && !e.Deleting && e.ObservedGeneration == e.Generation && e.Desired == 0 && e.Total == 0 &&
        e.Updated == 0 && e.Ready == 0 && e.Available == 0 && e.Unavailable == 0 && e.Terminating is null or 0 &&
        e.ConditionFlags is 0 or 1;

    internal static DeploymentStatusEvidence? SuspensionStatus(JsonObject obj, DeploymentIntent intent, DeploymentReceipt receipt)
    {
        if (intent.StopReference is null) return null;
        Authority(intent, receipt); OwnershipAndProjection(obj, intent, receipt);
        var observed = EvaluateStatus(obj, receipt, 0);
        var evidence = observed.Evidence is null ? null : JsonSerializer.Deserialize(observed.Evidence, ReadinessMetadata.Default.DeploymentStatusEvidence);
        return evidence is not null && Suspended(evidence) ? evidence : null;
    }

    internal static RolloutObservation Suspension(DeploymentIntent intent, DeploymentReceipt receipt, DeploymentStatusEvidence status, RecipientObservation recipients)
    {
        if (intent.StopReference is not { } stop || !Suspended(status) || !DeploymentRecipients.AllOwnedAbsent(intent, receipt, recipients))
            return new(RolloutOutcome.Pending, "rollout-pending");
        var evidence = JsonSerializer.Serialize(new DeploymentSuspendedEvidence(stop, status, recipients), ReadinessMetadata.Default.DeploymentSuspendedEvidence);
        return evidence.Length <= 1_048_576 ? new(RolloutOutcome.Suspended, "suspended", Contract: "haby.kubernetes.deployment-suspended/v1", Evidence: evidence) :
            new(RolloutOutcome.Unavailable, "observation-unavailable");
    }

    private static RolloutObservation Result(DeploymentStatusEvidence e)
    {
        var ready = e.Desired > 0 && !e.Paused && !e.Deleting && e.ObservedGeneration >= e.Generation &&
            e.Total == e.Desired && e.Updated == e.Desired && e.Ready == e.Desired && e.Available == e.Desired &&
            e.Unavailable == 0 && e.ConditionFlags == 0;
        return new(ready ? RolloutOutcome.Ready : RolloutOutcome.Pending,
            ready ? "ready" : (e.ConditionFlags & 8) != 0 ? "progress-deadline" : "rollout-pending",
            Contract: Contract, Evidence: JsonSerializer.Serialize(e, ReadinessMetadata.Default.DeploymentStatusEvidence));
    }
    internal static RolloutObservation Evaluate(JsonObject obj, DeploymentIntent intent, DeploymentReceipt receipt)
    {
        Authority(intent, receipt);
        try
        {
            OwnershipAndProjection(obj, intent, receipt);
        }
        catch (Exception error) when (error is WorkloadContractException or InvalidOperationException or FormatException or OverflowException)
        { return new(RolloutOutcome.Conflict, "owned-state-conflict"); }
        return EvaluateStatus(obj, receipt, receipt.Projection.Replicas);
    }

    internal static RolloutObservation EvaluateStatus(JsonObject obj, DeploymentReceipt receipt, int desired)
    {
        try
        {
            static long Integer(JsonNode? node, long missing = 0) => node is null ? missing :
                long.TryParse(node.ToJsonString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new FormatException();
            var generation = Integer(obj["metadata"]?["generation"]);
            var status = obj["status"] as JsonObject;
            if (obj["status"] is not null && status is null) throw new FormatException();
            int Count(string name) => checked((int)Integer(status?[name]));
            var paused = obj["spec"]?["paused"]?.GetValue<bool>() ?? false;
            var flags = 0;
            if (status?["conditions"] is { } raw)
            {
                if (raw is not JsonArray conditions || conditions.Count > 64) throw new FormatException();
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var condition in conditions)
                {
                    var type = condition?["type"]?.GetValue<string>();
                    var value = condition?["status"]?.GetValue<string>();
                    if (string.IsNullOrEmpty(type) || type.Length > 128 || !seen.Add(type) || value is not ("True" or "False" or "Unknown")) throw new FormatException();
                    if (type == "Available" && value != "True") flags |= 1;
                    if (type == "Progressing" && value != "True") flags |= 2;
                    if (type == "ReplicaFailure" && value != "False") flags |= 4;
                    if (type == "Progressing" && value == "False" && condition?["reason"]?.GetValue<string>() == "ProgressDeadlineExceeded") flags |= 8;
                }
            }
            var evidence = new DeploymentStatusEvidence(1, Hash(receipt), receipt.Uid, generation,
                Integer(status?["observedGeneration"]), desired, Count("replicas"), Count("updatedReplicas"),
                Count("readyReplicas"), Count("availableReplicas"), Count("unavailableReplicas"),
                status?["terminatingReplicas"] is null ? null : Count("terminatingReplicas"), paused,
                obj["metadata"]?["deletionTimestamp"] is not null, flags);
            // Kubernetes derives unavailable replicas from ReplicaSet desired totals, which can exceed
            // Deployment replicas during surge. Strict target completion remains in Result.
            if (generation < receipt.KubernetesGeneration || !ValidCounts(evidence)) throw new FormatException();
            return Result(evidence);
        }
        catch (Exception error) when (error is InvalidOperationException or FormatException or OverflowException or ArgumentException)
        { return new(RolloutOutcome.Pending, "status-invalid"); }
    }
    private static void OwnershipAndProjection(JsonObject obj, DeploymentIntent intent, DeploymentReceipt receipt)
    {
        DeploymentObjects.Ownership(obj, intent); DeploymentObjects.Matches(obj, receipt.Projection);
        Need(DeploymentObjects.HasMarkers(obj, intent) && DeploymentObjects.String(obj, "metadata", "uid") == receipt.Uid, "saved-object");
    }
}

public sealed partial class DeploymentKernel
{
    internal async Task<RolloutObservation> ReadinessAsync(DeploymentIntent intent, DeploymentReceipt receipt, CancellationToken token,
        IReadinessReadAdmission? admission = null, Func<k8s.Kubernetes, CancellationToken, Task>? verifyAdoption = null, bool replacement = false)
    {
        try
        {
            _ = DeploymentReadiness.Budget(Encode(intent), Encode(receipt)); Need(intent.Binding == _binding, "provider-binding");
        }
        catch (WorkloadContractException) { return new(RolloutOutcome.Refused, "input-invalid"); }
        try
        {
            token.ThrowIfCancellationRequested();
            if (intent.StopReference is not null)
                return await ObserveSuspension(token);
            using var lease = await _connect(token);
            if (verifyAdoption is not null) await verifyAdoption(lease.Client, token);
            return admission is null ? await Observe(token) : await admission.RunAsync(Observe, token);
            async ValueTask<RolloutObservation> ObserveSuspension(CancellationToken ct)
            {
                var options = new RecipientObservationOptions();
                using var bounded = await _connectRecipients(options, ct);
                if (verifyAdoption is not null) await verifyAdoption(bounded.Client, ct);
                var (status, recipients) = await ReadSuspendedRecipientsAsync(bounded.Client, intent, receipt, options, ct, admission);
                return status is null ? new(RolloutOutcome.Pending, "rollout-pending") : DeploymentReadiness.Suspension(intent, receipt, status, recipients);
            }
            async ValueTask<RolloutObservation> Observe(CancellationToken ct)
            {
                var current = await Read(lease.Client, intent, ct);
                if (replacement && current is not null) DeploymentPodInputs.RequireRecreatedTemplate(current, intent.Target);
                return current is null ? new(RolloutOutcome.Conflict, "object-absent") : DeploymentReadiness.Evaluate(current, intent, receipt);
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (RolloutBatchExhaustedException) { throw; }
        catch (RolloutReadRefusedException) { throw; }
        catch (JsonException) { return new(RolloutOutcome.Pending, "status-invalid"); }
        catch (InvalidDataException) when (verifyAdoption is not null) { return new(RolloutOutcome.Conflict, "owned-state-conflict"); }
        catch (WorkloadContractException) { return new(RolloutOutcome.Unavailable, "api-access-denied"); }
        catch (HttpOperationException error)
        {
            var status = (int?)error.Response?.StatusCode;
            return new(RolloutOutcome.Unavailable, status is 401 or 403 ? "api-access-denied" : status is 429 or >= 500 ? "observation-unavailable" : "api-rejected",
                status is null or 429 or >= 500);
        }
        catch (Exception) { return new(RolloutOutcome.Unavailable, "observation-unavailable", true); }
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(DeploymentStatusEvidence))]
[JsonSerializable(typeof(DeploymentSuspendedEvidence))]
internal partial class ReadinessMetadata : JsonSerializerContext;
