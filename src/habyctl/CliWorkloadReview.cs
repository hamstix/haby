using Haby.Operator.Contracts;
using System.Text.Json.Serialization;

namespace Haby.Cli;

internal sealed record CliWorkloadItem(string ComponentId, string WorkloadId, string Contract, string TargetName, string ImageReference, string[] Documents)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeploymentEffect { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeliveryEffect { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LiveReplicas { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? StartReplicas { get; init; }
}
internal sealed record CliWorkloadReview(string Status, CliWorkloadItem[] Items);

internal static partial class PlanningPresentation
{
    internal static CliWorkloadReview? WorkloadReview(WorkloadReview? value)
    {
        if (value is null) return null;
        if (value.Items.Any(item => item.HasDeploymentEffect || item.HasDeliveryEffect) &&
            (value.Status != "available" || value.Items.Any(item => !item.HasDeploymentEffect ||
                string.IsNullOrEmpty(item.ComponentId) || string.IsNullOrEmpty(item.WorkloadId)) ||
                value.Items.Select(item => (item.ComponentId, item.WorkloadId)).Distinct().Count() != value.Items.Count))
            throw new InvalidDataException("Inconsistent Workload review.");
        return new(value.Status, value.Items.Select(ReviewItem).ToArray());
    }

    private static CliWorkloadItem ReviewItem(WorkloadReviewItem item)
    {
        var result = new CliWorkloadItem(item.ComponentId, item.WorkloadId, item.Contract, item.TargetName, item.ImageReference, item.Documents.ToArray());
        if (item.HasLiveReplicas || item.HasStartReplicas)
        {
            if (!item.HasDeploymentEffect || !item.HasLiveReplicas || item.LiveReplicas != 0 ||
                !item.HasStartReplicas || item.StartReplicas is < 0 or > 10000)
                throw new InvalidDataException("Inconsistent stopped Workload review.");
            result = result with { LiveReplicas = item.LiveReplicas, StartReplicas = item.StartReplicas };
        }
        if (!item.HasDeploymentEffect && !item.HasDeliveryEffect) return result;
        if (!item.HasDeploymentEffect || item.HasDeliveryEffect != (item.Documents.Count > 0) ||
            item.DeliveryEffect == WorkloadDeliveryEffect.Prepare && item.DeploymentEffect != WorkloadDeploymentEffect.TemplateRollout)
            throw new InvalidDataException("Inconsistent Workload effects.");
        return result with
        {
            DeploymentEffect = item.DeploymentEffect switch
            {
                WorkloadDeploymentEffect.NoChange => "noChange",
                WorkloadDeploymentEffect.PatchInPlace => "patchInPlace",
                WorkloadDeploymentEffect.TemplateRollout => "templateRollout",
                _ => throw new InvalidDataException("Unknown Deployment effect.")
            },
            DeliveryEffect = item.DeliveryEffect switch
            {
                WorkloadDeliveryEffect.Reuse => "reuse",
                WorkloadDeliveryEffect.Prepare => "prepare",
                _ when !item.HasDeliveryEffect => null,
                _ => throw new InvalidDataException("Unknown delivery effect.")
            }
        };
    }
}

internal sealed partial class CliTextPresenter
{
    private void PrintWorkloadReview(CliWorkloadReview? review)
    {
        if (review is null) return;
        _output.WriteLine($"Workload description: {review.Status}; intended desired state only.");
        foreach (var item in review.Items)
        {
            _output.WriteLine($"Workload: {item.ComponentId}/{item.WorkloadId}; contract: {item.Contract}; target: {item.TargetName}; image: {item.ImageReference}; documents: {string.Join(", ", item.Documents)}");
            if (item.DeploymentEffect is { } effect)
            {
                var change = effect switch
                {
                    "noChange" => "no change",
                    "patchInPlace" => "patch in place",
                    "templateRollout" => "Pod template rollout",
                    _ => throw new InvalidDataException("Unknown Deployment effect.")
                };
                _output.WriteLine($"  Deployment — {change}" + (item.DeliveryEffect is { } delivery ? $", {delivery} delivery" : ""));
                if (item.StartReplicas is { } start)
                    _output.WriteLine($"  Stopped — live replicas 0, Start target {start}");
            }
        }
    }
}
