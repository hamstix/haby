using Haby.Application;
using Haby.Operator.Contracts;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    private async Task<WorkloadReview?> WorkloadSummaryAsync(DurablePlanningInputs inputs, DurableOperationGraph graph, CancellationToken token)
    {
        var description = await workloadDescriptions.ExecuteAsync(inputs, graph, token);
        if (description.Status == WorkloadPlanDescriptionStatus.NotApplicable) return null;
        var result = new WorkloadReview { Status = description.Status == WorkloadPlanDescriptionStatus.Available ? "available" : "unavailable" };
        foreach (var item in description.Items)
        {
            var summary = new WorkloadReviewItem
            {
                ComponentId = item.Component,
                WorkloadId = item.Workload,
                Contract = item.Contract,
                TargetName = item.TargetName,
                ImageReference = item.ImageReference
            };
            if (item.Update is { } update)
            {
                summary.DeploymentEffect = update.Deployment switch
                {
                    DeploymentChange.NoChange => WorkloadDeploymentEffect.NoChange,
                    DeploymentChange.PatchInPlace => WorkloadDeploymentEffect.PatchInPlace,
                    DeploymentChange.TemplateRollout => WorkloadDeploymentEffect.TemplateRollout,
                    _ => throw new InvalidDataException("Unknown Deployment change.")
                };
                if (update.StartReplicas is { } start)
                {
                    summary.LiveReplicas = 0;
                    summary.StartReplicas = start;
                }
                if (update.Delivery is { } delivery)
                    summary.DeliveryEffect = delivery switch
                    {
                        DeliveryChange.Reuse => WorkloadDeliveryEffect.Reuse,
                        DeliveryChange.Prepare => WorkloadDeliveryEffect.Prepare,
                        _ => throw new InvalidDataException("Unknown delivery change.")
                    };
            }
            if (item.Release is { } release)
            {
                summary.Release = new() { Action = Action(release.Action), ProviderId = release.Provider.ToString("D") };
                if (release.Action == ReleaseChange.Create && item.Documents.Count > 0)
                    summary.DeliveryEffect = WorkloadDeliveryEffect.Prepare;
                foreach (var target in release.Targets)
                {
                    var value = new WorkloadReleaseTarget
                    {
                        Role = target.Role,
                        Action = Action(target.Action),
                        Scope = target.Scope,
                        Kind = target.Kind,
                        Name = target.Name
                    };
                    if (target.Identity is { } identity) value.Identity = identity;
                    summary.Release.Targets.Add(value);
                }
            }
            summary.Documents.AddRange(item.Documents);
            result.Items.Add(summary);
        }
        return result;

        static WorkloadReleaseAction Action(ReleaseChange change) => change switch
        {
            ReleaseChange.Create => WorkloadReleaseAction.Create,
            ReleaseChange.Adopt => WorkloadReleaseAction.Adopt,
            ReleaseChange.Update => WorkloadReleaseAction.Update,
            ReleaseChange.Delete => WorkloadReleaseAction.Delete,
            ReleaseChange.Unchanged => WorkloadReleaseAction.Unchanged,
            _ => throw new InvalidDataException("Unknown release change.")
        };
    }
}
