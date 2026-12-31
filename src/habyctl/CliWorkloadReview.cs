using Haby.Operator.Contracts;
using System.Text.Json.Serialization;

namespace Haby.Cli;

internal sealed record CliWorkloadItem(string ComponentId, string WorkloadId, string Contract, string TargetName, string ImageReference, string[] Documents)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CliReleaseReview? Release { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeploymentEffect { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeliveryEffect { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? LiveReplicas { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? StartReplicas { get; init; }
}
internal sealed record CliReleaseTarget(string Role, string Action, string Scope, string Kind, string Name,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Identity);
internal sealed record CliReleaseReview(string Action, string ProviderId, CliReleaseTarget[] Targets);
internal sealed record CliWorkloadReview(string Status, CliWorkloadItem[] Items);

internal static partial class PlanningPresentation
{
    internal static CliWorkloadReview? WorkloadReview(WorkloadReview? value)
    {
        if (value is null) return null;
        var release = value.Items.Any(item => item.Release is not null);
        if (release) ValidateRelease(value);
        if (!release && value.Items.Any(item => item.HasDeploymentEffect || item.HasDeliveryEffect) &&
            (value.Status != "available" || value.Items.Any(item => !item.HasDeploymentEffect ||
                string.IsNullOrEmpty(item.ComponentId) || string.IsNullOrEmpty(item.WorkloadId)) ||
                value.Items.Select(item => (item.ComponentId, item.WorkloadId)).Distinct().Count() != value.Items.Count))
            throw new InvalidDataException("Inconsistent Workload review.");
        return new(value.Status, value.Items.Select(ReviewItem).ToArray());
    }

    private static void ValidateRelease(WorkloadReview value)
    {
        if (value.Status != "available" || value.Items.Any(item => item.Release is null) ||
            !value.Items.Any(item => item.Release.Action is WorkloadReleaseAction.Create or WorkloadReleaseAction.Delete) ||
            value.Items.Select(item => (item.ComponentId, item.WorkloadId)).Distinct().Count() != value.Items.Count) throw Invalid();
        var names = new HashSet<(string, string, string)>();
        var identities = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in value.Items)
        {
            var review = item.Release;
            if (!Field(item.ComponentId) || !Field(item.WorkloadId) || !Field(item.Contract) ||
                item.ImageReference.Length is 0 or > 2048 || item.ImageReference.Any(c => char.IsControl(c) || char.IsWhiteSpace(c)) ||
                item.Documents.Any(document => !Field(document)) || item.Documents.Distinct().Count() != item.Documents.Count ||
                !Guid.TryParseExact(review.ProviderId, "D", out var provider) || provider == Guid.Empty ||
                review.Targets.Select(x => x.Role).Distinct().Count() != review.Targets.Count ||
                review.Targets.Where(x => x.Role == "deployment").ToArray() is not [var primary] ||
                primary.Name != item.TargetName) throw Invalid();
            var valid = review.Action switch
            {
                WorkloadReleaseAction.Create => !item.HasDeploymentEffect && item.HasDeliveryEffect == (item.Documents.Count > 0) &&
                    review.Targets.Any(t => t.Role == "service-account") == item.HasDeliveryEffect &&
                    (!item.HasDeliveryEffect || item.DeliveryEffect == WorkloadDeliveryEffect.Prepare),
                WorkloadReleaseAction.Delete => !item.HasDeploymentEffect && !item.HasDeliveryEffect && item.Documents.Count == 0,
                WorkloadReleaseAction.Update => item.HasDeploymentEffect,
                WorkloadReleaseAction.Unchanged => item.DeploymentEffect == WorkloadDeploymentEffect.NoChange,
                _ => false
            };
            if (!valid) throw Invalid();
            foreach (var target in review.Targets)
                if (!Field(target.Name) || !Field(target.Scope) || !Field(target.Kind) || !Field(target.Role) ||
                    !MatchesRole(target, review.Action) || target.Scope != primary.Scope || !names.Add((target.Scope, target.Kind, target.Name)) ||
                    (review.Action == WorkloadReleaseAction.Create ?
                        target.Action is not (WorkloadReleaseAction.Create or WorkloadReleaseAction.Adopt) : target.Action != review.Action) ||
                    (target.Action == WorkloadReleaseAction.Create ? target.HasIdentity :
                        !Field(target.Identity) || !identities.Add(target.Identity))) throw Invalid();
        }
        static bool MatchesRole(WorkloadReleaseTarget target, WorkloadReleaseAction action)
        {
            if (target.Role == "deployment") return target.Kind == "Deployment";
            var role = target.Role;
            if (action == WorkloadReleaseAction.Delete)
            {
                if (role == "runtime-identity") return target.Kind == "ServiceAccount";
                if (!role.StartsWith("adopted-", StringComparison.Ordinal)) return false;
                role = role[8..];
            }
            else if (action != WorkloadReleaseAction.Create) return false;
            else if (role == "service-account")
                return target.Kind == "ServiceAccount" && target.Action == WorkloadReleaseAction.Create;
            var parts = role.Split(':');
            if (parts.Length > 2 || parts.Length == 2 && (parts[1].Length is 0 or > 63 ||
                parts[1][0] == '-' || parts[1][^1] == '-' || parts[1].Any(c => !char.IsAsciiLetterLower(c) && !char.IsAsciiDigit(c) && c != '-'))) return false;
            return parts[0] switch
            {
                "service" => target.Kind == "Service",
                "headless" => target.Kind == "Service" && parts.Length == 1,
                "ingress" => target.Kind == "Ingress",
                _ => false
            };
        }
        static bool Field(string value) => value.Length is > 0 and <= 256 && !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));
        static InvalidDataException Invalid() => new("Inconsistent release review.");
    }

    private static string ReleaseAction(WorkloadReleaseAction action) => action switch
    {
        WorkloadReleaseAction.Create => "create",
        WorkloadReleaseAction.Adopt => "adopt",
        WorkloadReleaseAction.Update => "update",
        WorkloadReleaseAction.Delete => "delete",
        WorkloadReleaseAction.Unchanged => "unchanged",
        _ => throw new InvalidDataException("Unknown release action.")
    };

    private static CliWorkloadItem ReviewItem(WorkloadReviewItem item)
    {
        var result = new CliWorkloadItem(item.ComponentId, item.WorkloadId, item.Contract, item.TargetName, item.ImageReference, item.Documents.ToArray());
        if (item.Release is { } release)
            result = result with
            {
                Release = new(ReleaseAction(release.Action), release.ProviderId, release.Targets.Select(target =>
                    new CliReleaseTarget(target.Role, ReleaseAction(target.Action), target.Scope, target.Kind, target.Name,
                        target.HasIdentity ? target.Identity : null)).ToArray())
            };
        if (item.HasLiveReplicas || item.HasStartReplicas)
        {
            if (!item.HasDeploymentEffect || !item.HasLiveReplicas || item.LiveReplicas != 0 ||
                !item.HasStartReplicas || item.StartReplicas is < 0 or > 10000)
                throw new InvalidDataException("Inconsistent stopped Workload review.");
            result = result with { LiveReplicas = item.LiveReplicas, StartReplicas = item.StartReplicas };
        }
        if (item.Release?.Action == WorkloadReleaseAction.Create && item.HasDeliveryEffect)
            return result with { DeliveryEffect = "prepare" };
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
        static string Title(string value) => char.ToUpperInvariant(value[0]) + value[1..];
        _output.WriteLine($"Workload description: {review.Status}; intended desired state only.");
        foreach (var item in review.Items)
        {
            _output.WriteLine($"Workload: {item.ComponentId}/{item.WorkloadId}; contract: {item.Contract}; target: {item.TargetName}; image: {item.ImageReference}; documents: {string.Join(", ", item.Documents)}");
            if (item.Release is { } release)
            {
                _output.WriteLine($"  {Title(release.Action)} {item.ComponentId}/{item.WorkloadId} on provider {release.ProviderId}");
                foreach (var target in release.Targets)
                    _output.WriteLine($"    {Title(target.Action)} {target.Scope}/{target.Kind}/{target.Name}" +
                        (target.Identity is null ? "" : $" [{target.Identity}]"));
                if (item.DeliveryEffect == "prepare" && item.DeploymentEffect is null) _output.WriteLine("  Prepare delivery");
            }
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
