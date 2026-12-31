using Haby.Domain;

namespace Haby.Application;

/// <summary>Allowlisted intended Workload fields; never runtime/bootstrap or secret material.</summary>
public sealed record WorkloadPlanItem(string Component, string Workload, string Contract, string TargetName, string ImageReference, IReadOnlyList<string> Documents)
{
    internal WorkloadUpdateReview? Update { get; init; }
    internal WorkloadReleaseView? Release { get; init; }
}

internal enum ReleaseChange { Create, Adopt, Update, Delete, Unchanged }
internal sealed record ReleaseTarget(string Role, ReleaseChange Action, string Scope, string Kind, string Name, string? Identity);
internal sealed record WorkloadReleaseView(ReleaseChange Action, Guid Provider, ReleaseTarget[] Targets);
internal interface IWorkloadReleaseDescriber
{
    string ManagedTargetContract { get; }
    WorkloadPlanItem DescribeRemoval(WorkloadRemoval removal);
    WorkloadReleaseView DescribeAddition(ManifestRevision revision, DurablePlanningInputs inputs, ProviderInput.Workload subject, WorkloadAddition addition);
}

internal enum DeploymentChange { NoChange, PatchInPlace, TemplateRollout }
internal enum DeliveryChange { Reuse, Prepare }
internal sealed record WorkloadUpdateReview(DeploymentChange Deployment, DeliveryChange? Delivery, int? StartReplicas = null)
{
    internal WorkloadReleaseView? Release { get; init; }
    // Unchanged dependencies reserve their physical names without introducing an action.
    internal (string Scope, string Kind, string Name)[] ReservedNames { get; init; } = [];
}
internal interface IWorkloadUpdateDescriber
{
    WorkloadUpdateReview DescribeUpdate(ManifestRevision revision, DurablePlanningInputs inputs, ProviderInput.Workload subject,
        WorkloadUpdateDocument update, WorkloadUpdateMember member);
}

public enum WorkloadPlanDescriptionStatus { NotApplicable, Available, Unavailable }
public sealed record WorkloadPlanDescription(WorkloadPlanDescriptionStatus Status, IReadOnlyList<WorkloadPlanItem> Items);
public interface IWorkloadPlanDescriber
{
    string ImplementationId { get; }
    WorkloadPlanItem Describe(ManifestRevision revision, DurablePlanningInputs inputs, ProviderInput.Workload subject);
}

public sealed class DescribeWorkloadPlan(IManifestRevisionQuery revisions, IEnumerable<IWorkloadPlanDescriber> registrations)
{
    private readonly IWorkloadPlanDescriber[] describers = registrations.ToArray();
    public ValueTask<WorkloadPlanDescription> ExecuteAsync(DurablePlanningInputs inputs, CancellationToken token) =>
        ExecuteAsync(inputs, null, token);

    internal async ValueTask<WorkloadPlanDescription> ExecuteAsync(DurablePlanningInputs inputs, DurableOperationGraph? graph, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (graph?.WorkloadUpdate?.Document.Release is null && !inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>().Any())
            return new(WorkloadPlanDescriptionStatus.NotApplicable, []);
        try
        {
            var revision = await revisions.FindAsync(inputs.Revision, token);
            return Project(inputs, graph, revision, token);
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
        { return new(WorkloadPlanDescriptionStatus.Unavailable, []); }
    }

    internal WorkloadPlanDescription Project(DurablePlanningInputs inputs, DurableOperationGraph? graph,
        ManifestRevision? revision, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var subjects = inputs.Providers.Entries.Values.Where(x => x.Input is ProviderInput.Workload).ToArray();
        if (subjects.Length > ConfigurationApplicationLimits.MaxItems) return new(WorkloadPlanDescriptionStatus.Unavailable, []);
        var update = graph?.WorkloadUpdate?.Document;
        if (subjects.Length == 0 && update?.Release is null) return new(WorkloadPlanDescriptionStatus.NotApplicable, []);
        try
        {
            inputs.Validate();
            if (revision is null || revision.Reference != inputs.Revision || !revision.Declaration.Equals(inputs.Providers.Declaration)) return new(WorkloadPlanDescriptionStatus.Unavailable, []);
            if (update is { SupersededIncomplete: not null } or { ReplacedDesiredGeneration: not null }) update = null;
            if (update is not null && (graph!.Baseline is not { } baseline || update.Deployment.ToString() != baseline.Deployment.ToString() ||
                update.BaselineGeneration != baseline.Generation || update.Fingerprint != baseline.Fingerprint ||
                update.Members.Length + (update.Release?.Added.Length ?? 0) != subjects.Length))
                return new(WorkloadPlanDescriptionStatus.Unavailable, []);
            var items = new List<WorkloadPlanItem>();
            foreach (var exact in subjects)
            {
                token.ThrowIfCancellationRequested();
                var matches = describers.Where(x => x.ImplementationId == exact.Implementation.Value).Take(2).ToArray();
                if (matches is not [var describer]) return new(WorkloadPlanDescriptionStatus.Unavailable, []);
                var subject = (ProviderInput.Workload)exact.Input;
                var item = describer.Describe(revision, inputs, subject);
                if (update is not null)
                {
                    if (describer is not IWorkloadUpdateDescriber adapter || item.Component != subject.Component.Value || item.Workload != subject.Id.Value)
                        return new(WorkloadPlanDescriptionStatus.Unavailable, []);
                    if (update.Release?.Added.SingleOrDefault(x => x.Member.Component == item.Component &&
                        x.Member.Workload == item.Workload) is { } addition)
                    {
                        if (describer is not IWorkloadReleaseDescriber release || !addition.PrepareDocuments.SequenceEqual(item.Documents))
                            throw new InvalidDataException("Release acquisition review unavailable.");
                        item = item with { Release = release.DescribeAddition(revision, inputs, subject, addition) };
                    }
                    else
                    {
                        var member = update.Members.Single(x => x.Component == item.Component && x.Workload == item.Workload);
                        var detail = adapter.DescribeUpdate(revision, inputs, subject, update, member);
                        if ((update.Release is null) != (detail.Release is null)) throw new InvalidDataException("Release update review unavailable.");
                        item = item with { Update = detail, Release = detail.Release };
                    }
                }
                items.Add(item);
            }
            if (update?.Release is { } composition)
            {
                foreach (var removal in composition.Removed)
                {
                    token.ThrowIfCancellationRequested();
                    var adapter = describers.OfType<IWorkloadReleaseDescriber>().Single(x => x.ManagedTargetContract == removal.Target.Contract);
                    items.Add(adapter.DescribeRemoval(removal));
                }
                // Separate Provider registrations can address the same cluster.
                var targets = items.SelectMany(item => item.Release!.Targets).ToArray();
                var names = targets.Select(x => (x.Scope, x.Kind, x.Name)).Concat(items.SelectMany(x => x.Update?.ReservedNames ?? [])).ToArray();
                if (names.Distinct().Count() != names.Length ||
                    targets.Where(x => x.Identity is not null).GroupBy(x => x.Identity).Any(group => group.Count() > 1))
                    throw new InvalidDataException("Release review contains conflicting objects.");
            }
            return new(WorkloadPlanDescriptionStatus.Available, items.OrderBy(x => x.Component, StringComparer.Ordinal).ThenBy(x => x.Workload, StringComparer.Ordinal).ToArray());
        }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException)
        { return new(WorkloadPlanDescriptionStatus.Unavailable, []); }
    }
}
