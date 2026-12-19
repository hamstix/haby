using Haby.Application;
using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal enum DeploymentAdmissionMode { ResourceOnly, Internal, Operator }

// The trusted composition owns handlers. No public request can supply an internal capability.
internal sealed class PostgreSqlOperatorDeploymentAdmission(
    PostgreSqlDurableDeploymentPlanner planner, PostgreSqlDurableDesiredStateCommitter committer,
    IDbContextFactory<ManifestCatalogDbContext> contexts, IEnumerable<IInternalActionHandler> registrations, PrepareResourceAcquisition? preparation = null) : IOperatorDeploymentAdmission
{
    private readonly IInternalActionHandler[] handlers = Unique(registrations);
    private static IInternalActionHandler[] Unique(IEnumerable<IInternalActionHandler> registrations)
    {
        var values = registrations.ToArray();
        if (values.GroupBy(x => (x.Contract.Subject, x.Contract.ProviderKind, x.Contract.Configuration, x.Contract.Implementation, x.UpdatesObject, x.AdoptionEffectRole, x.EstablishesIdentity)).Any(x => x.Count() != 1))
            throw new InvalidOperationException("Ambiguous operator admission registration.");
        return values;
    }
    public async ValueTask<DesiredDeploymentLookup> LookupDesiredDeploymentAsync(EnvironmentRecordId environment, ApplicationRecordId application, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(environment);
        ArgumentNullException.ThrowIfNull(application);
        await using var db = await contexts.CreateDbContextAsync(token);
        var environmentId = Guid.Parse(environment.ToString());
        var applicationId = Guid.Parse(application.ToString());
        // Both scope records must exist. The left joins retain the distinction between no owner
        // and an owner whose exact desired generation is missing or inconsistent.
        var saved = await (from scope in db.Environments.AsNoTracking().Where(row => row.Id == environmentId)
                           from app in db.Applications.AsNoTracking().Where(row => row.Id == applicationId)
                           join owner in db.ApplicationDeployments.AsNoTracking()
                               on new { Environment = scope.Id, Application = app.Id }
                               equals new { Environment = owner.EnvironmentRecordId, Application = owner.ApplicationRecordId } into owners
                           from owner in owners.DefaultIfEmpty()
                           join generation in db.DeploymentGenerations.AsNoTracking()
                               on new { Deployment = (Guid?)owner.Id, Generation = (long?)owner.DesiredGeneration }
                               equals new { Deployment = (Guid?)generation.DeploymentId, Generation = (long?)generation.Generation } into generations
                           from generation in generations.DefaultIfEmpty()
                           select new
                           {
                               Deployment = (Guid?)owner.Id,
                               Desired = (long?)owner.DesiredGeneration,
                               owner.AppliedGeneration,
                               Actual = (long?)generation.Generation,
                               Environment = (Guid?)generation.EnvironmentRecordId,
                               Application = (Guid?)generation.ApplicationRecordId,
                               generation.Presence
                           }).SingleOrDefaultAsync(token);
        if (saved is null) return new DesiredDeploymentLookup.ScopeUnavailable();
        if (saved.Deployment is null) return new DesiredDeploymentLookup.Absent();
        if (saved.Desired is not { } desired || desired <= 0 || saved.Actual != desired || saved.Environment != environmentId ||
            saved.Application != applicationId || saved.Presence != nameof(DesiredPresence.Present) ||
            saved.AppliedGeneration is { } applied && (applied <= 0 || applied > desired))
            return new DesiredDeploymentLookup.Unavailable();
        return new DesiredDeploymentLookup.Present(ApplicationDeploymentId.Parse(saved.Deployment.Value.ToString()), DeploymentGeneration.Create(desired));
    }

    public async ValueTask<DurablePlan?> FindPlanAsync(DeploymentPlanId plan, CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(plan);
        await using var db = await contexts.CreateDbContextAsync(token);
        var id = Guid.Parse(plan.ToString());
        var row = await db.DurablePlans.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, token);
        return row is null ? null : PostgreSqlDurableDeploymentPlanner.ToPlan(row);
    }
    public ValueTask<DurablePlanResult> CreateDirectPlanAsync(EnvironmentRecordId environment, ManifestRevisionRef revision,
        DeploymentPrecondition precondition, ResourceAcquisitionIntent? acquisitions,
        IReadOnlyList<(PreparedResourceAcquisitionGroup Binding, SecretMaterial? Material)> groups,
        ApplicationDeploymentId? correctiveDeployment, string actor, CancellationToken token,
        WorkloadAcquisitionMode? workloadMode = null) =>
        planner.CreateDirectPlanAsync(environment, revision, precondition, actor, handlers, token, correctiveDeployment, acquisitions, groups,
            workloadMode: workloadMode);

    async ValueTask<DurablePlanResult> IOperatorDeploymentAdmission.CreateInstalledPlanAsync(EnvironmentRecordId environment,
        ApplicationId application, string actor, CancellationToken token, InstalledCredentialSelection? replacement, ReconfigurePlanExpectation? expectation)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        var environmentRecord = Guid.Parse(environment.ToString());
        var installed = await (from owner in db.ApplicationDeployments.AsNoTracking()
                               join app in db.Applications.AsNoTracking() on owner.ApplicationRecordId equals app.Id
                               join source in db.DeploymentGenerations.AsNoTracking()
                                    on new { owner.EnvironmentRecordId, owner.ApplicationRecordId, Deployment = owner.Id, Generation = owner.AppliedGeneration }
                                    equals new { source.EnvironmentRecordId, source.ApplicationRecordId, Deployment = source.DeploymentId, Generation = (long?)source.Generation }
                                    into sources
                               from source in sources.DefaultIfEmpty()
                               where owner.EnvironmentRecordId == environmentRecord && app.ApplicationId == application.Value
                               select new
                               {
                                   owner.Id,
                                   owner.ApplicationRecordId,
                                   owner.AppliedGeneration,
                                   owner.DesiredGeneration,
                                   Revision = (long?)source.RevisionNumber,
                                   source.Presence,
                                   Source = source
                               }).SingleOrDefaultAsync(token);
        if (installed is null) return new(DurablePlanStatus.NoAppliedDeployment);
        if (installed.AppliedGeneration != installed.DesiredGeneration) return new(DurablePlanStatus.DeploymentPending);
        if (installed.Revision is not { } revision) return new(DurablePlanStatus.PlanInputUnavailable);
        if (installed.Presence != nameof(DesiredPresence.Present)) return new(DurablePlanStatus.NoAppliedDeployment);
        var reference = ManifestRevisionRef.Create(ApplicationRecordId.Parse(installed.ApplicationRecordId.ToString()),
            ManifestRevisionNumber.Create(revision));
        if (expectation is not null && (installed.Id.ToString() != expectation.Deployment.ToString() ||
            installed.AppliedGeneration != expectation.AppliedGeneration || reference != expectation.Revision)) return new(DurablePlanStatus.PlanStale);
        InstalledCredentialReplacement? bound = null;
        if (replacement is not null)
        {
            if (preparation is null || installed.Source is null ||
                await ReferencedCredentialRefresh.ResolveSelectionAsync(db, installed.Source, replacement, preparation, token) is not { } resource)
                return new(DurablePlanStatus.UnsupportedShape);
            bound = new(DeploymentGeneration.Create(installed.DesiredGeneration), resource, replacement.Material);
        }
        // The ordinary planner repeats the generation precondition under its existing aggregate lock.
        return await planner.CreateDirectPlanAsync(environment, reference,
            new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(installed.DesiredGeneration)), actor, handlers, token,
            replacement: bound, expectation: expectation);
    }

    async ValueTask<DurablePlanResult> IOperatorDeploymentAdmission.CreateDirectPreparedAcquisitionPlanAsync(EnvironmentRecordId environment,
        ManifestRevisionRef reference, DeploymentPrecondition precondition, ResourceAcquisitionIntent acquisitions,
        IReadOnlySet<ManifestLocalId> importMembers, Func<ManifestRevision, CancellationToken, ValueTask<DurablePlanStatus>> prepare,
        IReadOnlyList<(PreparedResourceAcquisitionGroup Binding, SecretMaterial? Material)> groups,
        string actor, CancellationToken token, WorkloadAcquisitionMode? workloadMode)
    {
        var (revision, configuration, refusal) = await planner.PrevalidateDirectAcquisitionAsync(environment, reference, importMembers, token);
        if (refusal is not null) return refusal;
        var status = await prepare(revision!, token);
        if (status != DurablePlanStatus.Planned) return new(status);
        return await planner.CreateDirectPlanAsync(environment, reference, precondition, actor, handlers, token,
            requestedAcquisitions: acquisitions, preparedImports: groups, workloadMode: workloadMode,
            importConfiguration: configuration);
    }

    public ValueTask<DurableCommitResult> CommitPlanAsync(DeploymentPlanId plan, string actor, CancellationToken token) =>
        committer.CommitDirectPlanAsync(plan, actor, token, handlers);

    public ValueTask<DurablePlanCurrentStatus> CheckPlanAsync(DeploymentPlanId plan, CancellationToken token) =>
        planner.CheckOperatorPlanAsync(plan, handlers, token);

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

    internal static async Task<bool> ValidateOperatorPinsAsync(ManifestCatalogDbContext db, Guid plan, DurablePlanningInputs inputs, CancellationToken token)
    {
        var pins = await db.InternalPlanInputs.AsNoTracking().Where(x => x.PlanId == plan).ToArrayAsync(token);
        return pins.Length == inputs.Providers.Entries.Count && inputs.Providers.Entries.Values.All(exact =>
            pins.Any(pin => pin.Subject == (exact.Input is ProviderInput.Workload w ? "Workload/" + w.Component.Value + "/" + w.Id.Value :
                "Resource/" + ((ProviderInput.Resource)exact.Input).Id.Value) && pin.ProviderId.ToString() == exact.Instance.ToString() &&
                pin.ConfigurationRevision == exact.Configuration.Value && pin.PlacementId == (exact.Placement is { } placement ? InternalPlacementInput.Decode(placement).Id : (Guid?)null)));
    }

    internal async Task<bool> OperatorWorkloadShapeAsync(ManifestCatalogDbContext db, DeploymentPlanningProposal change,
        ApplicationDeploymentRow? owner, DurablePlanningInputs inputs, DurableOperationGraph graph, CancellationToken token, bool unusedReplacement = false,
        IReadOnlyList<WorkloadReferenceRetirement>? referenceRetirements = null,
        IReadOnlyList<WorkloadReferenceRetirement>? referenceReintroductions = null)
    {
        var spec = inputs.Providers.Declaration.Spec;
        if (!spec.Components.Values.Any(x => x.Workloads.Count > 0) || graph.RetainedResources.Count != 0 || graph.Correction is not null) return false;
        if (owner is null)
            return (unusedReplacement || change.ExpectedAbsence && change.ExpectedGeneration is null) && (InternalResourceStage.IsEmpty(inputs, graph) || InternalResourceStage.IsInitialWithResources(inputs, graph)) &&
                !await db.CurrentResourceManagement.AnyAsync(x => x.Environment == change.EnvironmentRecordId && x.Application == change.ApplicationRecordId, token);
        var reintroducing = InternalResourceStage.HasReferenceReintroductions(inputs, graph, referenceReintroductions);
        if (graph.Nodes.Count != 0 && !reintroducing) return false;
        var sourceGeneration = unusedReplacement ? owner.AppliedGeneration : owner.DesiredGeneration;
        if (change.ExpectedAbsence || change.ExpectedGeneration != owner.DesiredGeneration || owner.AppliedGeneration != sourceGeneration || sourceGeneration is null ||
            graph.Baseline is not { } baseline || baseline.Deployment.ToString() != owner.Id.ToString() || baseline.Generation != sourceGeneration ||
            !reintroducing && graph.ReusedResources.Count != spec.Resources.Count || graph.ReusedResources.Any(x => x.Reintroduced)) return false;
        var previous = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == owner.Id && x.Generation == sourceGeneration, token);
        if (previous is null || baseline.Fingerprint != previous.Fingerprint) return false;
        // Initial planning calls this before the immutable UPDATE inventory is attached.
        // The exact persisted Applied Workload baseline establishes the mode; the
        // typed image-only comparator below remains mandatory before storing a Plan.
        if (previous.InternalEffects)
        {
            referenceRetirements ??= graph.WorkloadUpdate?.Document.ReferenceRetirements;
            referenceReintroductions ??= graph.WorkloadUpdate?.Document.ReferenceReintroductions;
            var remaining = previous.Inputs().Providers.Declaration.Spec.Resources.Keys.ToHashSet();
            foreach (var retirement in referenceRetirements ?? [])
                if (!remaining.Remove(ManifestLocalId.Create(retirement.Resource))) return false;
            foreach (var reintroduction in referenceReintroductions ?? [])
                if (!remaining.Add(ManifestLocalId.Create(reintroduction.Resource))) return false;
            return remaining.SetEquals(spec.Resources.Keys) &&
                await HasAppliedBaselineProofAsync(db, owner.Id, sourceGeneration.Value, token);
        }
        if (graph.WorkloadUpdate is not null || spec.Resources.Count == 0) return false;
        var old = previous.Inputs().Providers.Declaration.Spec;
        var oldGraph = DurableOperationGraphCodec.Decode(previous.GraphJson);
        return old.Components.Values.All(x => x.Workloads.Count == 0) && oldGraph.RetainedResources.Count == 0 &&
            old.Resources.Keys.ToHashSet().SetEquals(spec.Resources.Keys) &&
            graph.ReusedResources.Select(x => x.Resource).ToHashSet().SetEquals(spec.Resources.Keys) &&
            await DurableAggregateCompletion.HasProofAsync(db, owner.Id, sourceGeneration.Value, token);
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
        try
        {
            var plan = ToPlan(row);
            var change = DirectPlanProposal(plan);
            var gate = $"haby-deployment:{row.EnvironmentRecordId:N}:{row.ApplicationRecordId:N}";
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({gate}, 0))", token);
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(x => x.EnvironmentRecordId == row.EnvironmentRecordId && x.ApplicationRecordId == row.ApplicationRecordId, token);
            if (!Matches(change, owner)) return DurablePlanCurrentStatus.PlanStale;
            if (change.EnvironmentRecordId != row.EnvironmentRecordId || change.ApplicationRecordId != row.ApplicationRecordId || change.RevisionNumber != row.RevisionNumber) return DurablePlanCurrentStatus.PlanInputUnavailable;
            if (row.DirectReplacementFingerprint is not null)
            {
                if (owner is null) return DurablePlanCurrentStatus.PlanStale;
                await DurableAggregateCompletion.LockAsync(db, owner.Id, token);
                owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == owner.Id, token);
                if (!Matches(change, owner) ||
                    (await UnusedWorkloadReplacement.CaptureAsync(db, owner, token))?.Fingerprint != row.DirectReplacementFingerprint)
                    return DurablePlanCurrentStatus.PlanStale;
                if (owner.AppliedGeneration is null) owner = null;
            }
            var inputs = plan.Inputs;
            if (!await ValidateOperatorPinsAsync(db, row.Id, inputs, token)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            var adoption = inputs.Acquisitions.WorkloadAdoption;
            if (adoption is not null && (internalPlanning || owner is not null || !change.ExpectedAbsence ||
                plan.Graph.AdoptionProof.Count == 0))
                return DurablePlanCurrentStatus.PlanInputUnavailable;
            if (InternalResourceStage.SupportsReferenceAdoptionPreview(inputs.Acquisitions) &&
                !InternalResourceStage.IsInitialReferenceAdoptionPreview(inputs, plan.Graph))
                return DurablePlanCurrentStatus.PlanInputUnavailable;
            if (adoption is null && !await OperatorWorkloadShapeAsync(db, change, owner, inputs, plan.Graph, token, unusedReplacement: row.DirectReplacementFingerprint is not null)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            if ((adoption is not null || InternalResourceStage.IsInitialAcquisition(inputs, plan.Graph)) &&
                (await ReadPrivateCandidateOwnersAsync(db, row.Id, inputs, plan.Graph, token) is null ||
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
            var exports = await CaptureExportsAsync(db, inputs.Environment, frozen.Manifest, token);
            if (exports is null || !frozen.Exports.SequenceEqual(exports) ||
                !await PostgreSqlConfigurationApplicationAuthorization.HasExportUsesAsync(db, inputs.Environment, frozen, token)) return DurablePlanCurrentStatus.PlanStale;
            var capture = await ConfigurationPlanningCapture.CaptureAsync(db, new(inputs.Environment, inputs.EnvironmentKey),
                inputs.Revision, frozen.Manifest, token, _rendering, frozen.RenderPins, exports: exports);
            if (ConfigurationPlanningCapture.ParametersChanged(frozen.Parameters, capture.Snapshot, capture.Expansion))
                return DurablePlanCurrentStatus.PlanStale;
            if (capture.Snapshot?.WithConnections(frozen.Connections).Equals(frozen) != true ||
                adoption is null && !await AdmitInternalWorkloadsAsync(db, inputs, revision.ApplicationVersion.Value, handlers, token, plan.Graph))
                return DurablePlanCurrentStatus.PlanInputUnavailable;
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
                    !await ValidateGraphAsync(db, resource.Providers.Declaration.Spec, resource, adoption is null ? plan.Graph : InternalResourceStage.Project(plan.Graph), token)) return DurablePlanCurrentStatus.PlanInputUnavailable;
            }
            if (adoption is not null)
            {
                var prepared = await PrepareAdoptionObservationsAsync(db, inputs, revision.ApplicationVersion.Value, handlers, token);
                var observed = await ObserveAdoptionAsync(prepared, WorkloadAcquisitionMode.AdoptOrCreate, token);
                return new WorkloadAdoptionIntent(observed.Select(x => x.Member).ToArray()).Equals(adoption) &&
                    observed.Select(x => x.Proof).SequenceEqual(plan.Graph.AdoptionProof) && DurableOperationGraphCodec.Fingerprint(inputs, plan.Graph) == row.Fingerprint
                    ? DurablePlanCurrentStatus.Current : DurablePlanCurrentStatus.PlanStale;
            }
            var selected = await SelectInternalDocumentsAsync(db, inputs, revision.ApplicationVersion.Value, handlers, token, plan.Graph);
            if (plan.Graph.WorkloadUpdate is { } update)
            {
                if (owner is null || (await CaptureWorkloadUpdateAsync(db, owner, inputs, plan.Graph, revision.ApplicationVersion.Value, handlers, selected, token, row.DirectReplacementFingerprint is null ? null : row.DirectExpectedGeneration)).Fingerprint != update.Fingerprint) return DurablePlanCurrentStatus.PlanStale;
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
