using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal enum DeploymentAdmissionMode { ResourceOnly, Internal, Operator }

// The trusted composition owns handlers. No public request can supply an internal capability.
internal sealed class PostgreSqlOperatorDeploymentAdmission(
    PostgreSqlDurableDeploymentPlanner planner, PostgreSqlDurableDesiredStateCommitter committer,
    IDbContextFactory<ManifestCatalogDbContext> contexts, IEnumerable<IInternalActionHandler> registrations) : IOperatorDeploymentAdmission
{
    private readonly IInternalActionHandler[] handlers = Unique(registrations);
    private static IInternalActionHandler[] Unique(IEnumerable<IInternalActionHandler> registrations)
    {
        var values = registrations.ToArray();
        if (values.GroupBy(x => (x.Contract.Subject, x.Contract.ProviderKind, x.Contract.Configuration, x.Contract.Implementation, x.UpdatesObject, x.AdoptionEffectRole, x.EstablishesIdentity)).Any(x => x.Count() != 1))
            throw new InvalidOperationException("Ambiguous operator admission registration.");
        return values;
    }
    public ValueTask<DurablePlanResult> CreatePlanAsync(DeploymentChangeSetId changeSet, string actor, CancellationToken token) =>
        planner.CreateOperatorPlanAsync(changeSet, actor, token, handlers);
    public ValueTask<DurablePlanCurrentStatus> CheckPlanAsync(DeploymentPlanId plan, CancellationToken token) =>
        planner.CheckOperatorPlanAsync(plan, handlers, token);
    public ValueTask<DurableCommitResult> CommitAsync(DeploymentChangeSetId changeSet, DeploymentPlanId plan, string actor, CancellationToken token) =>
        committer.CommitOperatorAsync(changeSet, plan, actor, token, handlers);

    public async ValueTask<OperatorGenerationStage?> ReadStageAsync(ApplicationDeploymentId deployment, DeploymentGeneration generation, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var transaction = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
        var id = Guid.Parse(deployment.ToString());
        var source = await db.DeploymentGenerations.AsNoTracking().Where(x => x.DeploymentId == id && x.Generation == generation.Value)
            .Select(x => new { x.InternalEffects }).SingleOrDefaultAsync(token);
        if (source is not { InternalEffects: true }) return null;
        var applied = await db.ApplicationDeployments.AsNoTracking().Where(x => x.Id == id).Select(x => x.AppliedGeneration).SingleAsync(token);
        // Absence is checked across the exact generation, including orphan operation evidence.
        // Never load payloads/receipts, run an observer or infer success from graph node counts.
        var evidence = await db.ActionIntents.AnyAsync(x => x.DeploymentId == id && x.Generation == generation.Value, token) ||
            await db.DurableOperations.AnyAsync(x => x.DeploymentId == id && x.Generation == generation.Value, token) ||
            await db.ActionObservations.AnyAsync(x => x.DeploymentId == id && x.Generation == generation.Value, token);
        return new(applied, evidence ? OperatorWorkloadSubmission.Unknown : OperatorWorkloadSubmission.NotSubmitted);
    }
}

public sealed partial class PostgreSqlDurableDeploymentPlanner
{
    internal ValueTask<DurablePlanResult> CreateOperatorPlanAsync(DeploymentChangeSetId change, string actor, CancellationToken token, IReadOnlyList<IInternalActionHandler> handlers) =>
        CreatePlanCoreAsync(change, actor, DeploymentAdmissionMode.Operator, token, handlers);

    internal static async Task<bool> ValidateOperatorPinsAsync(ManifestCatalogDbContext db, Guid plan, DurablePlanningInputs inputs, CancellationToken token)
    {
        var pins = await db.InternalPlanInputs.AsNoTracking().Where(x => x.PlanId == plan).ToArrayAsync(token);
        return pins.Length == inputs.Providers.Entries.Count && inputs.Providers.Entries.Values.All(exact =>
            pins.Any(pin => pin.Subject == (exact.Input is ProviderInput.Workload w ? "Workload/" + w.Component.Value + "/" + w.Id.Value :
                "Resource/" + ((ProviderInput.Resource)exact.Input).Id.Value) && pin.ProviderId.ToString() == exact.Instance.ToString() &&
                pin.ConfigurationRevision == exact.Configuration.Value && pin.PlacementId == (exact.Placement is { } placement ? InternalPlacementInput.Decode(placement).Id : (Guid?)null)));
    }

    internal async Task<bool> OperatorWorkloadShapeAsync(ManifestCatalogDbContext db, DurableChangeSetRow change,
        ApplicationDeploymentRow? owner, DurablePlanningInputs inputs, DurableOperationGraph graph, CancellationToken token)
    {
        var spec = inputs.Providers.Declaration.Spec;
        if (!spec.Components.Values.Any(x => x.Workloads.Count > 0) || graph.RetainedResources.Count != 0 || graph.Correction is not null) return false;
        if (owner is null)
            return change.ExpectedAbsence && change.ExpectedGeneration is null && (InternalResourceStage.IsEmpty(inputs, graph) || InternalResourceStage.IsInitialWithResources(inputs, graph)) &&
                !await db.CurrentResourceManagement.AnyAsync(x => x.Environment == change.EnvironmentRecordId && x.Application == change.ApplicationRecordId, token);
        if (graph.Nodes.Count != 0) return false;
        if (change.ExpectedAbsence || change.ExpectedGeneration != owner.DesiredGeneration || owner.AppliedGeneration != owner.DesiredGeneration ||
            graph.Baseline is not { } baseline || baseline.Deployment.ToString() != owner.Id.ToString() || baseline.Generation != owner.DesiredGeneration ||
            graph.ReusedResources.Count != spec.Resources.Count || graph.ReusedResources.Any(x => x.Reintroduced)) return false;
        var previous = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == owner.Id && x.Generation == owner.DesiredGeneration, token);
        if (previous is null || baseline.Fingerprint != previous.Fingerprint) return false;
        // Initial planning calls this before the immutable UPDATE inventory is attached.
        // The exact persisted Applied Workload baseline establishes the mode; the
        // typed image-only comparator below remains mandatory before storing a Plan.
        if (previous.InternalEffects)
            return previous.Inputs().Providers.Declaration.Spec.Resources.Keys.ToHashSet().SetEquals(spec.Resources.Keys) &&
                await HasAppliedBaselineProofAsync(db, owner.Id, owner.DesiredGeneration, token);
        if (graph.WorkloadUpdate is not null || spec.Resources.Count == 0) return false;
        var old = previous.Inputs().Providers.Declaration.Spec;
        var oldGraph = DurableOperationGraphCodec.Decode(previous.GraphJson);
        return old.Components.Values.All(x => x.Workloads.Count == 0) && oldGraph.RetainedResources.Count == 0 &&
            old.Resources.Keys.ToHashSet().SetEquals(spec.Resources.Keys) &&
            graph.ReusedResources.Select(x => x.Resource).ToHashSet().SetEquals(spec.Resources.Keys) &&
            await DurableAggregateCompletion.HasProofAsync(db, owner.Id, owner.DesiredGeneration, token);
    }

    internal ValueTask<DurablePlanCurrentStatus> CheckOperatorPlanAsync(DeploymentPlanId id, IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token) => CheckWorkloadPlanAsync(id, handlers, token, false);
    internal ValueTask<DurablePlanCurrentStatus> CheckInternalPlanAsync(DeploymentPlanId id, IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token) => CheckWorkloadPlanAsync(id, handlers, token, true);
    private async ValueTask<DurablePlanCurrentStatus> CheckWorkloadPlanAsync(DeploymentPlanId id, IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token, bool internalPlanning)
    {
        ArgumentNullException.ThrowIfNull(id);
        await using var db = await contexts.CreateDbContextAsync(token);
        var row = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == Guid.Parse(id.ToString()), token);
        if (row is null) return DurablePlanCurrentStatus.PlanNotFound;
        if (DurableOperationGraphCodec.Decode(row.GraphJson).Correction is not null)
            return await CheckCorrectivePlanAsync(db, row, handlers, token);
        if (!row.InternalEffects) return await CheckPlanAsync(id, token);
        await using var transaction = await db.Database.BeginTransactionAsync(token);
        if (clock.GetUtcNow() >= row.ExpiresAt) return DurablePlanCurrentStatus.Expired;
        if (await db.DurablePlanClosures.AnyAsync(x => x.PlanId == row.Id, token)) return DurablePlanCurrentStatus.Closed;
        try
        {
            var plan = ToPlan(row, null, null);
            var change = await db.DurableChangeSets.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.ChangeSetId, token);
            var gate = $"haby-deployment:{row.EnvironmentRecordId:N}:{row.ApplicationRecordId:N}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({gate}, 0))", token);
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(x => x.EnvironmentRecordId == row.EnvironmentRecordId && x.ApplicationRecordId == row.ApplicationRecordId, token);
            if (change is null || !Matches(change, owner) || await db.ChangeSetCommits.AnyAsync(x => x.ChangeSetId == row.ChangeSetId, token)) return DurablePlanCurrentStatus.ChangeSetStale;
            if (change.EnvironmentRecordId != row.EnvironmentRecordId || change.ApplicationRecordId != row.ApplicationRecordId || change.RevisionNumber != row.RevisionNumber) return DurablePlanCurrentStatus.PlanInputUnavailable;
            var inputs = plan.Inputs;
            if (!await ValidateOperatorPinsAsync(db, row.Id, inputs, token)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            var adoption = inputs.Acquisitions.WorkloadAdoption;
            if (adoption is not null && (internalPlanning || owner is not null || !change.ExpectedAbsence ||
                plan.Graph.AdoptionProof.Count == 0))
                return DurablePlanCurrentStatus.PlanInputUnavailable;
            if (InternalResourceStage.SupportsReferenceAdoptionPreview(inputs.Acquisitions) &&
                !InternalResourceStage.IsInitialReferenceAdoptionPreview(inputs, plan.Graph))
                return DurablePlanCurrentStatus.PlanInputUnavailable;
            if (adoption is null && !await OperatorWorkloadShapeAsync(db, change, owner, inputs, plan.Graph, token)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            if ((adoption is not null || InternalResourceStage.IsInitialAcquisition(inputs, plan.Graph)) &&
                (!await GenericImportIntake.ValidateAsync(db, change, token) ||
                !ResourceAcquisitionIntentCodec.Decode(change.AcquisitionIntentJson!).Equals(inputs.Acquisitions)))
                return DurablePlanCurrentStatus.PlanInputUnavailable;
            if (plan.Graph.WorkloadUpdate is not null && owner is not null)
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM application_deployments WHERE id = {owner.Id} FOR SHARE", token);
            var revision = await revisions.FindAsync(inputs.Revision, token);
            var environment = await db.Environments.AsNoTracking().SingleOrDefaultAsync(x => x.Id == row.EnvironmentRecordId, token);
            if (revision is null || environment?.EnvironmentId != inputs.EnvironmentKey.Value || !revision.Declaration.Equals(inputs.Providers.Declaration)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            foreach (var exact in inputs.Providers.Entries.Values.OrderBy(x => x.Alias.Value, StringComparer.Ordinal))
            {
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT environment_record_id FROM provider_aliases WHERE environment_record_id = {row.EnvironmentRecordId} AND alias = {exact.Alias.Value} FOR SHARE", token);
                var alias = await db.ProviderAliases.AsNoTracking().SingleOrDefaultAsync(x => x.EnvironmentRecordId == row.EnvironmentRecordId && x.Alias == exact.Alias.Value, token);
                if (alias is null) return DurablePlanCurrentStatus.PlanInputUnavailable;
                if (alias.ProviderInstanceId.ToString() != exact.Instance.ToString() || alias.RevisionNumber != exact.Configuration.Value) return DurablePlanCurrentStatus.PlanStale;
                if (exact.Input is ProviderInput.Resource && (await PostgreSqlResourceNamingStore.CaptureAsync(db, row.EnvironmentRecordId, exact.Alias.Value, token)).Snapshot != exact.ResourceNaming()) return DurablePlanCurrentStatus.PlanStale;
            }
            if (!await ValidateInternalProvidersAsync(db, inputs, token)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            var frozen = inputs.Configuration!;
            var scopes = await ConfigurationPlanningCapture.ReadScopesAsync(db, new(inputs.Environment, inputs.EnvironmentKey), frozen.Manifest, token);
            if (!ConfigurationPlanningCapture.SameScopes(scopes, frozen.Scopes)) return DurablePlanCurrentStatus.PlanStale;
            if (!SupportsRendering(frozen)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            var capture = await ConfigurationPlanningCapture.CaptureAsync(db, new(inputs.Environment, inputs.EnvironmentKey), inputs.Revision, frozen.Manifest, token, _rendering, frozen.RenderPins);
            if (capture.Snapshot is null || !capture.Snapshot.Equals(frozen) || adoption is null && !await AdmitInternalWorkloadsAsync(db, inputs, revision.ApplicationVersion.Value, handlers, token, plan.Graph)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            if (!InternalResourceStage.IsEmpty(inputs, plan.Graph) && !(plan.Graph.WorkloadUpdate is not null && inputs.Providers.Declaration.Spec.Resources.Count == 0))
            {
                var resource = InternalResourceStage.Project(inputs);
                // The exact declaration-keyed dispatch validates all Resource
                // Providers. This compatibility argument represents only one entry.
                var exact = resource.Providers.Entries.Values.First();
                var provider = await db.ProviderConfigurationRevisions.AsNoTracking().SingleOrDefaultAsync(x =>
                    x.ProviderInstanceId == Guid.Parse(exact.Instance.ToString()) && x.RevisionNumber == exact.Configuration.Value &&
                    x.EnvironmentRecordId == row.EnvironmentRecordId && x.IsSealed, token);
                if (provider is null || await AdmitAsync(db, resource.Providers.Declaration.Spec, provider, resource, token) != DurablePlanStatus.Planned ||
                    !await ValidateGraphAsync(db, resource.Providers.Declaration.Spec, provider, resource, adoption is null ? plan.Graph : InternalResourceStage.Project(plan.Graph), token)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            }
            if (adoption is not null)
            {
                var observed = await CaptureAdoptionAsync(db, inputs, revision.ApplicationVersion.Value, handlers, token);
                return observed.SequenceEqual(plan.Graph.AdoptionProof) && DurableOperationGraphCodec.Fingerprint(inputs, plan.Graph) == row.Fingerprint
                    ? DurablePlanCurrentStatus.Current : DurablePlanCurrentStatus.PlanStale;
            }
            var selected = await SelectInternalDocumentsAsync(db, inputs, revision.ApplicationVersion.Value, handlers, token, plan.Graph);
            if (plan.Graph.WorkloadUpdate is { } update)
            {
                if (owner is null || (await CaptureWorkloadUpdateAsync(db, owner, inputs, plan.Graph, revision.ApplicationVersion.Value, handlers, selected, token)).Fingerprint != update.Fingerprint) return DurablePlanCurrentStatus.PlanStale;
            }
            else
            {
                var inventory = await InitialRetirementAuthority.CaptureAsync(db, inputs, plan.Graph, owner, selected, token);
                if (plan.Graph.Retirement is null || !InitialRetirementAuthority.Same(inventory, plan.Graph.Retirement)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            }
            return DurablePlanCurrentStatus.Current;
        }
        catch (WorkloadUpdateRefusedException) { return DurablePlanCurrentStatus.PlanStale; }
        catch (Exception error) when (error is InvalidDataException or ArgumentException or InvalidOperationException)
        { return DurablePlanCurrentStatus.PlanInputUnavailable; }
    }
}
