using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlDurableDeploymentPlanner
{
    // Friend-only composition supplies exact handlers. Preparation is pure; these
    // preview identities are never persisted as an intent, attempt or result.
    internal async Task<bool> AdmitInternalWorkloadsAsync(ManifestCatalogDbContext db, DurablePlanningInputs inputs,
        string applicationVersion, IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token, DurableOperationGraph? graph = null)
    {
        try { _ = await SelectInternalDocumentsAsync(db, inputs, applicationVersion, handlers, token, graph); return true; }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        { return false; }
    }
    internal async Task<IReadOnlyDictionary<ProviderInput.Workload, IReadOnlyList<ManifestLocalId>>> SelectInternalDocumentsAsync(
        ManifestCatalogDbContext db, DurablePlanningInputs inputs, string applicationVersion,
        IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token, DurableOperationGraph? graph = null, DeploymentGenerationRow? source = null)
    {
        inputs.Validate();
        var spec = inputs.Providers.Declaration.Spec;
        if (spec.Parameters.Count != 0 && inputs.Configuration?.Parameters is null) throw new InvalidDataException("Internal preparation admission refused.");
        var subjects = inputs.Providers.Entries.Values.Where(x => x.Input is ProviderInput.Workload).ToArray();
        if (subjects.Length == 0) throw new InvalidDataException("Internal preparation admission refused.");
        var retained = graph is not null && (!graph.HasIncompleteSupersession || graph.WorkloadUpdate?.Document.Applied?.Kind == WorkloadAppliedBaselineKind.Workload)
            ? await ReadRetainedWorkloadDependenciesAsync(db, inputs, graph, source, token) : null;
        var selected = new Dictionary<ProviderInput.Workload, IReadOnlyList<ManifestLocalId>>();
        var key = new DurableOperationKey(ApplicationDeploymentId.New(), DeploymentGeneration.Create(1), OperationId.Create("admission"));
        foreach (var exact in subjects)
        {
            var subject = (ProviderInput.Workload)exact.Input;
            var contract = spec.Components[subject.Component].Workloads[subject.Id].Type.Value;
            var provider = Guid.Parse(exact.Instance.ToString());
            var environment = Guid.Parse(inputs.Environment.ToString());
            var pinned = await ResourceProviderDispatch.ReadPinnedProviderAsync(db, provider, environment, exact.Configuration.Value, token);
            var instance = pinned?.Owner;
            var revision = pinned?.Revision;
            if (instance is null || revision is null || revision.ImplementationId != exact.Implementation.Value ||
                !await CodecAvailableAsync(db, revision, token) || exact.Placement is null) throw new InvalidDataException("Internal preparation admission refused.");
            var adoption = inputs.Acquisitions.WorkloadDependencies;
            var matches = handlers.Where(x => !x.UpdatesObject && !x.EstablishesIdentity &&
                x.AdoptionEffectRole == (adoption is null ? null : "target") && x.Contract.Subject == contract && x.Contract.ProviderKind == instance.ProviderKindId &&
                x.Contract.Configuration == revision.ConfigurationShapeId && x.Contract.Implementation == exact.Implementation.Value).ToArray();
            if (matches is not [var handler]) throw new InvalidDataException("Internal preparation admission refused.");
            var context = new InternalActionContext(key, inputs, subject, exact, PreparedConfiguration(instance.ProviderKindId, revision),
                applicationVersion, Guid.CreateVersion7(), Guid.CreateVersion7(), InternalPlacementInput.Decode(exact.Placement).Declaration);
            if (adoption is not null)
            {
                var (member, index) = adoption.RequireMember(subject);
                if (WorkloadAdoptionAction.Replaces(member))
                    _ = WorkloadAdoptionAction.Require(handlers.Where(x => !x.UpdatesObject && x.Contract.Subject == contract &&
                        x.Contract.ProviderKind == instance.ProviderKindId && x.Contract.Configuration == revision.ConfigurationShapeId &&
                        x.Contract.Implementation == exact.Implementation.Value), WorkloadAdoptionAction.Delete);
                foreach (var item in member.Objects.Where(x => WorkloadAdoptionAction.IsDependency(x.Role)))
                {
                    _ = WorkloadAdoptionAction.Require(handlers.Where(x => !x.UpdatesObject && x.Contract.Subject == contract &&
                        x.Contract.ProviderKind == instance.ProviderKindId && x.Contract.Configuration == revision.ConfigurationShapeId &&
                        x.Contract.Implementation == exact.Implementation.Value), item.Role);
                }
                context = context with
                {
                    Adoption = graph?.AdoptionProof.ElementAtOrDefault(index)
                    ?? throw new InvalidDataException("Archived adoption proof unavailable.")
                };
            }
            else if (retained is not null)
                context = context with { RetainedAdoption = retained.RequireMember(subject).Member };
            var documents = handler.PreparationDocuments(context);
            if (documents.Distinct().Count() != documents.Count || documents.Any(id =>
                !inputs.Configuration!.Layouts.Single(x => x.Component == subject.Component).Documents.Any(d => d.Definition.Id == id)))
                throw new InvalidDataException("Invalid preparation document selection.");
            selected.Add(subject, documents);
        }
        if (selected.Count > ConfigurationApplicationLimits.MaxItems || selected.Values.Sum(x => (long)x.Count) > ConfigurationApplicationLimits.MaxItems)
            throw new InvalidDataException("Preparation selection exceeds its bound.");
        return selected;
    }

    private static async Task<WorkloadAdoptionIntent?> ReadRetainedWorkloadDependenciesAsync(ManifestCatalogDbContext db,
        DurablePlanningInputs inputs, DurableOperationGraph graph, DeploymentGenerationRow? source, CancellationToken token)
    {
        var baseline = graph.Baseline;
        if (baseline is null)
        {
            if (graph.HasIncompleteSupersession) throw new InvalidDataException("Retained Workload dependency baseline unavailable.");
            return null;
        }
        var deployment = Guid.Parse(baseline.Deployment.ToString());
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == deployment, token);
        if (owner.EnvironmentRecordId.ToString() != inputs.Environment.ToString() || owner.ApplicationRecordId.ToString() != inputs.Revision.ApplicationRecordId.ToString())
            throw new InvalidDataException("Retained Workload dependency scope differs.");
        if (graph.HasIncompleteSupersession)
        {
            var update = graph.WorkloadUpdate!.Document;
            if (update.Applied is not { Kind: WorkloadAppliedBaselineKind.Workload } prior || update.Deployment != owner.Id)
                throw new InvalidDataException("Retained Workload Applied dependency authority unavailable.");
            if (source is null)
            {
                // A proposed transition has no accepted source yet. Bind the pure
                // selection to its positively verified current Applied baseline.
                var applied = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
                if (owner.DesiredGeneration != update.ReplacedDesiredGeneration || applied?.Roster is not { } roster ||
                    applied.Completion?.Id != prior.Completion || applied.Source.Generation != prior.Generation ||
                    applied.Source.PlanId != prior.Plan || applied.Source.Fingerprint != prior.Fingerprint || roster.Anchor.EvidenceFingerprint != prior.CompletionHash)
                    throw new InvalidDataException("Retained Workload Applied dependency authority differs.");
            }
            // Runtime callers already verify the accepted source through the stage
            // or completion authority, including truthful historical reads.
            else if (source.DeploymentId != deployment || source.Generation != update.TargetGeneration ||
                source.EnvironmentRecordId != owner.EnvironmentRecordId || source.ApplicationRecordId != owner.ApplicationRecordId ||
                source.GraphJson != DurableOperationGraphCodec.Encode(graph))
                throw new InvalidDataException("Retained Workload dependency source differs.");
        }
        var managed = await db.ManagedWorkloads.AsNoTracking().Where(row => row.DeploymentId == deployment).Take(513).ToArrayAsync(token);
        if (managed.Length == 0)
        {
            // A Resource-only installation can accept its first Workload. An existing Workload
            // generation may not silently lose all managed acquisition records.
            if (!graph.HasIncompleteSupersession && owner.AppliedGeneration is { } applied && await db.DeploymentGenerations.AsNoTracking().AnyAsync(row =>
                row.DeploymentId == deployment && row.Generation == applied && !row.InternalEffects, token)) return null;
            throw new InvalidDataException("Retained Workload acquisition membership missing.");
        }
        var subjects = inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>().ToArray();
        if (managed.Length > 512 || managed.Any(row => row.EnvironmentId != owner.EnvironmentRecordId ||
            row.ApplicationId != owner.ApplicationRecordId || !subjects.Any(subject => subject.Component.Value == row.Component && subject.Id.Value == row.Workload &&
                inputs.Providers.Entries[subject].Instance.ToString() == row.ProviderId.ToString())))
            throw new InvalidDataException("Retained Workload acquisition membership differs.");
        if (managed.Length != subjects.Length)
        {
            // During the first Workload generation after a Resource-only installation,
            // runtime identities and CREATE admissions establish members individually.
            if (source is null || source.DeploymentId != deployment || source.Generation != owner.DesiredGeneration ||
                owner.AppliedGeneration != baseline.Generation || source.Generation != baseline.Generation + 1 ||
                graph.Retirement?.Document is not { Shape: "ResourceBaseline" } retirement || retirement.ResourceOnly?.Generation != baseline.Generation ||
                inputs.Acquisitions.WorkloadDependencies is not null || managed.Any(row => ResourceAcquisitionIntentCodec.DecodeWorkloadMember(row.InitialAcquisitionJson) is not null))
                throw new InvalidDataException("Retained Workload acquisition membership differs.");
            _ = await InternalGenerationAuthority.RequireStageAsync(db, source, token);
            await InitialRetirementAuthority.ValidateAsync(db, source, token);
            if (retirement.ResourceOnly.Fingerprint != baseline.Fingerprint || retirement.Targets.Length != subjects.Length ||
                subjects.Any(subject => !retirement.Targets.Any(target => target.Subject == "Workload/" + subject.Component.Value + "/" + subject.Id.Value &&
                    target.Contract == inputs.Providers.Declaration.Spec.Components[subject.Component].Workloads[subject.Id].Type.Value &&
                    target.Provider.ToString() == inputs.Providers.Entries[subject].Instance.ToString() &&
                    target.Configuration == inputs.Providers.Entries[subject].Configuration.Value &&
                    inputs.Providers.Entries[subject].Placement is { } placement &&
                    target.PlacementHash == ResourcesReadyCheckpointCodec.Hash(InternalPlacementInput.Decode(placement).Declaration.Payload))))
                throw new InvalidDataException("Initial Resource-only Workload target membership differs.");
            var intents = await db.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation == source.Generation)
                .Take(2049).ToArrayAsync(token);
            if (intents.Length > 2048 || intents.Any(intent => !managed.Any(row => row.Id == intent.ManagedIdentity &&
                row.Component == intent.Component && row.Workload == intent.LocalId && row.ProviderId == intent.ProviderId)))
                throw new InvalidDataException("Initial Workload admission membership differs.");
            return null;
        }
        return FrozenWorkloadDependencies(managed);
    }

    internal static WorkloadAdoptionIntent? FrozenWorkloadDependencies(ManagedWorkloadRow[] managed)
    {
        if (managed.Length > 512) throw new InvalidDataException("Retained Workload acquisition bound exceeded.");
        var selected = managed.Select(row => new { Row = row, Member = ResourceAcquisitionIntentCodec.DecodeWorkloadMember(row.InitialAcquisitionJson) }).ToArray();
        if (selected.Any(item => item.Member is { } member && (member.Component != item.Row.Component || member.Workload != item.Row.Workload || member.Provider != item.Row.ProviderId)))
            throw new InvalidDataException("Retained Workload acquisition differs from its member.");
        if (selected.All(item => item.Member is null)) return null;
        if (selected.Any(item => item.Member is null)) throw new InvalidDataException("Incomplete retained Workload acquisition selection.");
        var intent = new WorkloadAdoptionIntent(selected.Select(item => item.Member!).ToArray());
        return intent.RequiresDependencies ? intent : null;
    }

    private sealed record AdoptionObservation(IInternalWorkloadAdoptionPlanner Planner, InternalActionContext Context);

    private async Task<AdoptionObservation[]> PrepareAdoptionObservationsAsync(ManifestCatalogDbContext db,
        DurablePlanningInputs inputs, string applicationVersion, IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token,
        ProviderInput.Workload[] replacements, DurableOperationGraph? reviewed = null)
    {
        var subjects = inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>().OrderBy(x => x.Component.Value, StringComparer.Ordinal)
            .ThenBy(x => x.Id.Value, StringComparer.Ordinal).ToArray();
        if (subjects.Length is < 1 or > 32)
            throw new InvalidDataException("Adoption declaration coverage mismatch.");
        var prepared = new List<AdoptionObservation>(subjects.Length);
        foreach (var subject in subjects)
        {
            var exact = inputs.Providers.Entries[subject];
            var provider = Guid.Parse(exact.Instance.ToString());
            if (exact.Placement is null)
                throw new InvalidDataException("Adoption Provider scope mismatch.");
            var environment = Guid.Parse(inputs.Environment.ToString());
            var instance = await db.ProviderInstances.AsNoTracking().SingleAsync(x => x.Id == provider && x.EnvironmentRecordId == environment, token);
            var revision = await db.ProviderConfigurationRevisions.AsNoTracking().SingleAsync(x => x.ProviderInstanceId == provider &&
                x.EnvironmentRecordId == environment && x.RevisionNumber == exact.Configuration.Value && x.IsSealed &&
                x.ImplementationId == exact.Implementation.Value, token);
            if (!await CodecAvailableAsync(db, revision, token))
                throw new InvalidDataException("Adoption Provider input unavailable.");
            var type = inputs.Providers.Declaration.Spec.Components[subject.Component].Workloads[subject.Id].Type.Value;
            var matching = handlers.Where(x => !x.UpdatesObject && x.AdoptionEffectRole is null && x is IInternalWorkloadAdoptionPlanner && x.Contract.Subject == type &&
                x.Contract.ProviderKind == instance.ProviderKindId && x.Contract.Configuration == revision.ConfigurationShapeId &&
                x.Contract.Implementation == revision.ImplementationId).ToArray();
            if (matching is not [IInternalWorkloadAdoptionPlanner planner])
                throw new InvalidDataException("Adoption capability unavailable.");
            var key = new DurableOperationKey(ApplicationDeploymentId.New(), DeploymentGeneration.Create(1), OperationId.Create("adoption-preview"));
            var context = new InternalActionContext(key, inputs, subject, exact, PreparedConfiguration(instance.ProviderKindId, revision),
                applicationVersion, Guid.Empty, Guid.Empty, InternalPlacementInput.Decode(exact.Placement).Declaration);
            if (replacements.Contains(subject))
            {
                if (reviewed is not null)
                {
                    var (_, ordinal) = reviewed.Acquisitions.WorkloadAdoption!.RequireMember(subject);
                    context = context with { Adoption = reviewed.AdoptionProof[ordinal] };
                }
                else
                {
                    var manifest = inputs.Providers.Declaration;
                    var selector = manifest.Spec.Components[subject.Component].Workloads[subject.Id].PlacementRef?.Value;
                    var rows = await db.PlacementSelections.AsNoTracking().Where(x => x.EnvironmentRecordId == environment &&
                        x.ProviderAlias == exact.Alias.Value).ToArrayAsync(token);
                    var source = SelectPlacementSource(rows, manifest.ApplicationId.Value, subject.Component.Value, selector);
                    if (source is null || source.RevisionId != InternalPlacementInput.Decode(exact.Placement).Id)
                        throw new InvalidDataException("Replacement Placement unavailable.");
                    context = context with { PlacementAssignment = source.TargetKind };
                }
            }
            prepared.Add(new(planner, context));
        }
        return prepared.ToArray();
    }

    internal async Task<bool> CheckReplacementAsync(DeploymentGenerationRow source,
        IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token,
        IReadOnlyDictionary<ProviderInput.Workload, ReplacementProgress>? progress = null)
    {
        try
        {
            var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
            if (graph.Acquisitions.WorkloadAdoption is not { RequiresReplacement: true } roster) return false;
            AdoptionObservation[] prepared;
            await using (var db = await contexts.CreateDbContextAsync(token))
            {
                await using var tx = await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token);
                var inputs = (await InternalGenerationAuthority.RequireStageAsync(db, source, token)).Inputs();
                if (!await ValidateInternalProvidersAsync(db, inputs, token)) return false;
                var version = await db.Revisions.AsNoTracking().Where(r => r.ApplicationRecordId == source.ApplicationRecordId &&
                    r.LocalRevisionNumber == source.RevisionNumber).Select(r => r.ApplicationVersion).SingleAsync(token);
                prepared = await PrepareAdoptionObservationsAsync(db, inputs, version, handlers, token, roster.Replacements, graph);
            }
            var observed = await ObserveAdoptionAsync(prepared, WorkloadAcquisitionMode.AdoptOrCreate, token, roster.Replacements, progress);
            return new WorkloadAdoptionIntent(observed.Select(x => x.Member).ToArray()).Equals(roster) &&
                observed.Select(x => x.Proof).SequenceEqual(graph.AdoptionProof);
        }
        catch (ReplacementInputRefusedException) { return false; }
        catch (InvalidDataException) { return false; }
    }

    private static async Task<ObservedWorkloadAcquisition[]> ObserveAdoptionAsync(AdoptionObservation[] prepared,
        WorkloadAcquisitionMode mode, CancellationToken token, ProviderInput.Workload[] replacements,
        IReadOnlyDictionary<ProviderInput.Workload, ReplacementProgress>? progress = null)
    {
        if (replacements.Any(subject => !prepared.Any(item => item.Context.Subject == subject)))
            throw new InvalidDataException("Replacement subject is outside the adoption set.");
        var result = new ObservedWorkloadAcquisition[prepared.Length];
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            for (var index = 0; index < prepared.Length; index++)
            {
                var observation = prepared[index];
                var selected = replacements.Any(subject => subject == observation.Context.Subject);
                if (progress is not null && progress.TryGetValue((ProviderInput.Workload)observation.Context.Subject, out var saved))
                {
                    if (observation.Planner is not IReplacementObserver observer ||
                        saved.Context.Configuration.PayloadJson != observation.Context.Configuration.PayloadJson)
                        throw new InvalidDataException("Exact replacement observation unavailable.");
                    result[index] = await observer.ObserveProgressAsync(saved, budget.Token);
                }
                else result[index] = await observation.Planner.ObserveAcquisitionAsync(
                    observation.Context with { ReplacementCandidate = selected }, mode, budget.Token);
                if (selected != result[index].Member.Objects.Any(item => item.Action == AdoptionObjectAction.Replace))
                    throw new InvalidDataException("Replacement subset differs.");
                for (var peer = 0; peer < index; peer++)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    result[index].RequireDisjoint(result[peer]);
                }
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidDataException("Adoption observation budget expired."); }
        return result;
    }

}
