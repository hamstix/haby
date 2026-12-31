using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

// Acquisition proofs belong to individual additions. Check earlier Adopt receipts
// across the release without constructing one initial-acquisition roster for it.
internal sealed record ReleaseDependencies(WorkloadAdoptionIntent Local, WorkloadAddition Addition, WorkloadRelease Release)
{
    internal DurableActionPayload Proof => Addition.Proof;
    internal IEnumerable<WorkloadAdoptionMember> Cohort => Release.Added.Select(item => item.Member);

    internal static ReleaseDependencies? For(WorkloadRelease? release, ProviderInput.Workload subject)
    {
        if (release?.Addition(subject) is not { } item) return null;
        var local = new WorkloadAdoptionIntent([item.Member]);
        return local.RequiresDependencies ? new(local, item, release) : null;
    }
}

// Catalog-only inspection shared by submission and public observation. No effect preparation.
internal sealed record WorkloadGenerationInspection(DurablePlanCommit? Accepted, ProviderInput.Workload[] Subjects, string? Reason = null, WorkloadAdoptionIntent? Adoption = null, ProviderInput.Workload[]? CompanionSubjects = null, bool CompanionHandoff = false, bool RetainedStop = false,
    WorkloadRelease? Release = null)
{
    internal string? HandoffRefusal(bool requested)
    {
        if (Release is null) return WorkloadAdoptionIntent.HandoffRefusal(Adoption, CompanionHandoff, requested);
        var selected = Subjects.Select(item => (item.Component.Value, item.Id.Value)).ToHashSet();
        if (Adoption is not null || selected.Count != Subjects.Length ||
            Release.Added.Any(item => !selected.Remove((item.Member.Component, item.Member.Workload)) ||
                !item.Member.Objects.Any(action => action.Role == "deployment") ||
                item.Member.Objects.Any(action => action.Action is not (AdoptionObjectAction.Adopt or AdoptionObjectAction.Create))))
            return "unsupported-shape";
        var transfer = Release.Added.Any(item => item.Member.Objects.Any(action => action.Action == AdoptionObjectAction.Adopt));
        return WorkloadAdoptionIntent.HandoffRefusal(null, CompanionHandoff || transfer, requested);
    }

    internal WorkloadAdoptionMember? DependenciesFor(ProviderInput.Workload subject)
    {
        if (Adoption is not null) return Adoption.RequireMember(subject).Member;
        return ReleaseDependencies.For(Release, subject)?.Addition.Member;
    }
}
internal static class WorkloadGenerationAuthority
{
    internal static async ValueTask<WorkloadGenerationInspection> InspectAsync(
        IDbContextFactory<ManifestCatalogDbContext> contexts, InternalWorkloadConfiguration configuration,
        InternalDurableActions actions, string deploymentAction, string identityAction,
        ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken token, bool completedRead = false)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        var id = Guid.Parse(deployment.ToString());
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == id && x.Generation == generation.Value, token);
        if (source is null) return new(null, [], "generation-not-found");
        var commit = await db.DeploymentPlanCommits.AsNoTracking().SingleOrDefaultAsync(x => x.PlanId == source.PlanId && x.DeploymentId == id && x.Generation == generation.Value, token);
        if (commit is null || !source.InternalEffects) return new(null, [], "unsupported-shape");
        var accepted = new DurablePlanCommit(DeploymentPlanId.Parse(commit.PlanId.ToString()), deployment, generation, commit.CommittedAt, commit.ActorId);
        if (source.SnapshotFormatVersion != DurableInputStorage.Version || source.GraphJson.Length > 2097152) return new(null, [], "unsupported-inventory");
        var inspectedGraph = source.GraphJson;
        var graph = DurableOperationGraphCodec.Decode(inspectedGraph);
        var transition = graph.WorkloadUpdate is not null;
        var retirement = graph.Retirement?.Document;
        if (!transition && (retirement is null || retirement.ObsoleteObjects.Length != 0 || retirement.ObsoletePublications.Length != 0)) return new(null, [], "unsupported-inventory");
        source = completedRead ? await InternalGenerationAuthority.RequireStageReadAsync(db, accepted, token) : await InternalGenerationAuthority.RequireStageAsync(db, accepted, token);
        if (inspectedGraph != source.GraphJson) throw new InvalidDataException("Generation changed during inspection.");
        if (!completedRead && (DeploymentExecutionScope.Current is not null || InternalResourceStage.IsInitialObservedAcquisition(source.Inputs(), graph)) &&
            await DurableAggregateCompletion.ReadAsync(db, source, token, internalResourceStage: true) is null)
            return new(null, [], "resources-not-ready");
        if (!completedRead && graph.WorkloadUpdate?.Document.Members.Any(member => member.Maintenance?.StopReference is not null) == true)
            await actions.RequireUpdateMaintenanceAsync(db, source, graph, token);
        var selection = await configuration.SelectAsync(db, source, token);
        await actions.RequireSubmissionSupportAsync(db, source, selection, deploymentAction, identityAction, token);
        var subjects = selection.Keys.OrderBy(x => x.Component.Value, StringComparer.Ordinal).ThenBy(x => x.Id.Value, StringComparer.Ordinal).ToArray();
        if (graph.WorkloadUpdate?.Document.Release is not null && graph.Acquisitions.WorkloadAdoption is not null)
            return new(null, [], "unsupported-shape");
        if (transition && graph.Acquisitions.WorkloadDependencies is not null) return new(null, [], "unsupported-shape");
        if (!transition && graph.Acquisitions.WorkloadAdoption is { } initial &&
            !initial.CoversInitialSubjects(subjects, graph.AdoptionProof.Count)) return new(null, [], "unsupported-shape");
        // All distinct item cardinalities are known before the first NEW write.
        if (subjects.Length > 512 || subjects.Length == 0 &&
            graph.WorkloadUpdate?.Document.Members.All(x => x.RetainsDeployment) != true ||
            selection.Values.Sum(x => (long)x.Count) > 512 || selection.Values.Any(x => x.Count > 64))
            return new(null, [], "target-bound");
        if (!transition && graph.Baseline is not null)
        {
            if (graph.ReusedResources.Any(x => x.Reintroduced)) return new(null, [], "unsupported-shape");
            await InitialRetirementAuthority.ValidateAsync(db, source, token);
        }
        var companionSubjects = new List<ProviderInput.Workload>();
        foreach (var member in graph.WorkloadUpdate?.Document.Members ?? [])
        {
            if (member.CompanionUpdates is not { Length: > 0 } companions) continue;
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
            foreach (var companion in companions) _ = await actions.AdoptionSubmissionActionAsync(db, source, subject, companion.Member, token);
            companionSubjects.Add(subject);
        }
        return new(accepted, subjects, Adoption: graph.Acquisitions.WorkloadDependencies, CompanionSubjects: companionSubjects.ToArray(),
            Release: graph.WorkloadUpdate?.Document.Release,
            RetainedStop: graph.WorkloadUpdate?.Document.Members.Any(member => member.RetainsDeployment && member.Maintenance?.StopReference is not null) == true,
            CompanionHandoff: graph.WorkloadUpdate?.Document.Members.Any(member => member.CompanionUpdates?.Any(item => item.RequiresHandoff) == true) == true);
    }
}
