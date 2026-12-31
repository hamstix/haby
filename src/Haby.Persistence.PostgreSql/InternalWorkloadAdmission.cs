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
        try
        {
            if (graph?.WorkloadUpdate?.Document.Release is not null)
                return (await RecaptureReleaseAsync(db, inputs, applicationVersion, handlers, graph, token)).Inventory.Fingerprint ==
                    graph.WorkloadUpdate.Fingerprint;
            _ = await SelectInternalDocumentsAsync(db, inputs, applicationVersion, handlers, token, graph);
            return true;
        }
        catch (WorkloadUpdateRefusedException) when (graph?.WorkloadUpdate?.Document.Release is not null) { return false; }
        catch (Exception error) when (error is ArgumentException or InvalidDataException or InvalidOperationException or System.Text.Json.JsonException)
        { return false; }
    }
    internal async Task<IReadOnlyDictionary<ProviderInput.Workload, IReadOnlyList<ManifestLocalId>>> SelectInternalDocumentsAsync(
        ManifestCatalogDbContext db, DurablePlanningInputs inputs, string applicationVersion,
        IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token, DurableOperationGraph? graph = null, DeploymentGenerationRow? source = null,
        ReleaseSelection? release = null)
    {
        inputs.Validate();
        var spec = inputs.Providers.Declaration.Spec;
        if (spec.Parameters.Count != 0 && inputs.Configuration?.Parameters is null) throw new InvalidDataException("Internal preparation admission refused.");
        var subjects = inputs.Providers.Entries.Values.Where(x => x.Input is ProviderInput.Workload).ToArray();
        var accepted = source is null ? null : graph?.WorkloadUpdate?.Document.Release;
        if (accepted is not null)
        {
            if (release is not null) throw new InvalidDataException("A release cannot replace accepted selection evidence.");
            release = await ReadAcceptedReleaseSelectionAsync(db, source!, inputs, graph!, token);
        }
        if (subjects.Length == 0 && release is not { RemovesAll: true })
            throw new InvalidDataException("Internal preparation admission refused.");
        var retained = release is not null ? release.Retained : graph is not null && (!graph.HasIncompleteSupersession || graph.WorkloadUpdate?.Document.Applied?.Kind == WorkloadAppliedBaselineKind.Workload)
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
            var addition = release?.Addition(subject);
            var preparation = addition is null ? inputs : inputs with
            {
                Acquisitions = new ResourceAcquisitionIntent(inputs.Acquisitions.Resources, new WorkloadAdoptionIntent([addition.Member]))
            };
            var adoption = preparation.Acquisitions.WorkloadDependencies;
            var matches = handlers.Where(x => x is not IInternalDeletionHandler && !x.UpdatesObject && !x.EstablishesIdentity &&
                x.AdoptionEffectRole == (adoption is null ? null : "target") && x.Contract.Subject == contract && x.Contract.ProviderKind == instance.ProviderKindId &&
                x.Contract.Configuration == revision.ConfigurationShapeId && x.Contract.Implementation == exact.Implementation.Value).ToArray();
            if (matches is not [var handler]) throw new InvalidDataException("Internal preparation admission refused.");
            var context = new InternalActionContext(key, preparation, subject, exact, PreparedConfiguration(instance.ProviderKindId, revision),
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
                    Adoption = addition?.Proof ?? graph?.AdoptionProof.ElementAtOrDefault(index)
                    ?? throw new InvalidDataException("Archived adoption proof unavailable.")
                };
            }
            else if (addition is null && retained is not null)
                context = context with { RetainedAdoption = retained.MemberFor(subject) };
            var documents = handler.PreparationDocuments(context);
            if (documents.Distinct().Count() != documents.Count || documents.Any(id =>
                !inputs.Configuration!.Layouts.Single(x => x.Component == subject.Component).Documents.Any(d => d.Definition.Id == id)))
                throw new InvalidDataException("Invalid preparation document selection.");
            if (addition is not null)
            {
                var registrations = handlers.Where(x => x is not IInternalDeletionHandler && !x.UpdatesObject &&
                    x.Contract.Subject == contract && x.Contract.ProviderKind == instance.ProviderKindId &&
                    x.Contract.Configuration == revision.ConfigurationShapeId && x.Contract.Implementation == exact.Implementation.Value).ToArray();
                var pins = addition.Member.Objects.Select(item =>
                {
                    var action = item.Role == "deployment" ? handler : WorkloadAdoptionAction.Require(registrations, item.Role);
                    return WorkloadAddition.Pin(item.Role, action.Contract, action.ObservationRecovery);
                }).ToArray();
                var target = handler.ManagedTarget(context) ?? throw new InvalidDataException("Release addition requires an exact managed target.");
                if (accepted is not null && (accepted.Addition(subject) is not { } frozen || frozen.Target != target ||
                    !frozen.ActionPins.SequenceEqual(pins) || !frozen.PrepareDocuments.SequenceEqual(documents.Select(id => id.Value).Order(StringComparer.Ordinal))))
                    throw new InvalidDataException("Accepted release addition preparation differs.");
                release!.AddedTargets.Add(subject, (target, pins, handler.Contract));
            }
            selected.Add(subject, documents);
        }
        if (selected.Count > ConfigurationApplicationLimits.MaxItems || selected.Values.Sum(x => (long)x.Count) > ConfigurationApplicationLimits.MaxItems)
            throw new InvalidDataException("Preparation selection exceeds its bound.");
        return selected;
    }

    private static async Task<ReleaseSelection> ReadAcceptedReleaseSelectionAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, DurablePlanningInputs inputs, DurableOperationGraph graph, CancellationToken token)
    {
        await using var snapshot = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead, token) : null;
        var update = graph.WorkloadUpdate!.Document;
        var release = update.Release!;
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(item => item.Id == source.DeploymentId, token);
        if (source.GraphJson != DurableOperationGraphCodec.Encode(graph) || source.Generation != update.TargetGeneration ||
            owner.Id != update.Deployment || owner.EnvironmentRecordId != source.EnvironmentRecordId ||
            owner.ApplicationRecordId != source.ApplicationRecordId || source.Fingerprint != DurableOperationGraphCodec.Fingerprint(inputs, graph) ||
            !await DirectResourceAdmission.IsAcceptedAsync(db, source, inputs, graph, token)) throw Invalid();
        var current = owner.AppliedGeneration == source.Generation;
        if (!current && (owner.AppliedGeneration != update.BaselineGeneration || owner.DesiredGeneration != source.Generation))
            throw Invalid();
        var installed = current ? source : await db.DeploymentGenerations.AsNoTracking().SingleAsync(item =>
            item.DeploymentId == owner.Id && item.Generation == update.BaselineGeneration, token);
        var roster = await AppliedMemberFacts.ReadRosterAsync(db, installed, token, current ? null : source);
        var shared = update.Members.Select(item =>
        {
            var row = roster.Managed.SingleOrDefault(row => row.Id == item.ManagedIdentity) ?? throw Invalid();
            var subject = Subject(item.Component, item.Workload);
            Bind(row, subject, new(item.TargetContract, item.TargetFormat, item.TargetPayload));
            return row;
        }).ToArray();
        if (current)
        {
            foreach (var addition in release.Added)
            {
                var member = addition.Member;
                var row = roster.Managed.SingleOrDefault(row => row.Component == member.Component && row.Workload == member.Workload)
                    ?? throw Invalid();
                Bind(row, Subject(member.Component, member.Workload), addition.Target);
            }
        }
        if (roster.Managed.Length != shared.Length + (current ? release.Added.Length : release.Removed.Length)) throw Invalid();
        var composition = new WorkloadComposition([.. release.Added.Select(item => Subject(item.Member.Component, item.Member.Workload))],
            [.. update.Members.Select(item => Subject(item.Component, item.Workload))],
            [.. release.Removed.Select(item => Subject(item.Component, item.Workload))]);
        if (!inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>().ToHashSet().SetEquals(composition.Added.Concat(composition.Shared)))
            throw Invalid();
        var additions = release.Added.Select(item => new ObservedWorkloadAcquisition(item.Member, item.Proof)).ToArray();
        var mode = additions.Any(x => x.Member.Objects.Any(item => item.Action == AdoptionObjectAction.Adopt))
            ? WorkloadAcquisitionMode.AdoptOrCreate : WorkloadAcquisitionMode.Create;
        return new(composition, shared, inputs, additions, mode)
        {
            Removals = release.Removed.ToDictionary(item => item.ManagedIdentity, item => item.Facts),
            Observations = release.Removed.ToDictionary(item => item.ManagedIdentity, item => item.Observation)
        };

        void Bind(ManagedWorkloadRow row, ProviderInput.Workload subject, InternalManagedTarget target) =>
            InternalDurableActions.BindManaged(source, subject, target, Guid.Parse(inputs.Providers.Entries[subject].Instance.ToString()),
                row, false, null, update);
        static ProviderInput.Workload Subject(string component, string workload) =>
            new(ManifestLocalId.Create(component), ManifestLocalId.Create(workload));
        static InvalidDataException Invalid() => new("Release selection differs from the accepted membership.");
    }

    private static async Task<InstalledDependencies?> ReadRetainedWorkloadDependenciesAsync(ManifestCatalogDbContext db,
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
                inputs.Acquisitions.WorkloadDependencies is not null || managed.Any(row => InternalDurableActions.InitialSelection(row) is not null))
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

    // Installed rows can originate in different releases. They are not a new
    // initial adoption request, and their positions never index its proof array.
    internal sealed class InstalledDependencies
    {
        private readonly Dictionary<(string Component, string Workload), WorkloadAdoptionIntent?> members = [];
        internal bool Required => members.Values.Any(local => local?.RequiresDependencies == true);

        internal InstalledDependencies(IEnumerable<(ManagedWorkloadRow Row, WorkloadAdoptionMember? Member)> selected)
        {
            foreach (var (row, member) in selected)
                if (!members.TryAdd((row.Component, row.Workload), member is null ? null : new([member])))
                    throw new InvalidDataException("Duplicate installed Workload acquisition.");
            if (members.Values.Any(local => local?.RequiresReplacement == true) && members.Values.Any(local =>
                local is null || !local.Members[0].Objects.Any(item => item.Role == "deployment") ||
                local.Members[0].Objects.Any(item => item.Action == AdoptionObjectAction.Update)))
                throw new InvalidDataException("Installed replacement acquisition differs.");
        }

        internal WorkloadAdoptionMember? MemberFor(ProviderInput subject)
        {
            if (subject is not ProviderInput.Workload workload ||
                !members.TryGetValue((workload.Component.Value, workload.Id.Value), out var local))
                throw new InvalidDataException("Missing installed Workload acquisition.");
            return local?.RequireMember(workload).Member;
        }
    }

    internal static InstalledDependencies? FrozenWorkloadDependencies(ManagedWorkloadRow[] managed)
    {
        if (managed.Length > 512) throw new InvalidDataException("Retained Workload acquisition bound exceeded.");
        var selected = managed.Select(row => (Row: row, Member: InternalDurableActions.InitialSelection(row))).ToArray();
        if (selected.Any(item => item.Member is { } member && (member.Component != item.Row.Component || member.Workload != item.Row.Workload || member.Provider != item.Row.ProviderId)))
            throw new InvalidDataException("Retained Workload acquisition differs from its member.");
        var installed = new InstalledDependencies(selected);
        return installed.Required ? installed : null;
    }

    // Catalog-only rebind. The accepted addition proof is compared with fresh external
    // observations separately. Never use a newly observed object to change a frozen action.
    internal async Task<(WorkloadUpdateInventory Inventory, WorkloadComposition Composition)> RecaptureReleaseAsync(ManifestCatalogDbContext db, DurablePlanningInputs inputs, string version,
        IReadOnlyList<IInternalActionHandler> handlers, DurableOperationGraph graph, CancellationToken token,
        List<InternalDurableActions.RemovalProbe>? probes = null, List<CompanionPlanningObservation>? companions = null)
    {
        if (db.Database.CurrentTransaction is null || graph.WorkloadUpdate?.Document.Release is not { } release ||
            graph.Baseline is not { } baseline || graph.HasIncompleteSupersession)
            throw new InvalidDataException("Release inventory unavailable.");
        var id = Guid.Parse(baseline.Deployment.ToString());
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleOrDefaultAsync(row => row.Id == id, token);
        if (owner is null || owner.EnvironmentRecordId.ToString() != inputs.Environment.ToString() ||
            owner.ApplicationRecordId.ToString() != inputs.Revision.ApplicationRecordId.ToString())
            throw new InvalidDataException("Release owner differs.");
        var current = await ReadReleaseRosterAsync(db, owner, inputs, graph, token);
        var additions = release.Added.Select(item => new ObservedWorkloadAcquisition(item.Member, item.Proof)).ToArray();
        var mode = additions.Any(x => x.Member.Objects.Any(item => item.Action == AdoptionObjectAction.Adopt))
            ? WorkloadAcquisitionMode.AdoptOrCreate : WorkloadAcquisitionMode.Create;
        var selection = new ReleaseSelection(current.Composition, current.Roster.Managed, inputs, additions, mode)
        {
            Removals = await InternalDurableActions.ReadRemovalFactsAsync(db, current.Applied,
                current.Composition.Removed, handlers, _codecs, token, probes),
            Observations = release.Removed.ToDictionary(item => item.ManagedIdentity, item => item.Observation)
        };
        var selected = await SelectInternalDocumentsAsync(db, inputs, version, handlers, token, graph, release: selection);
        var inventory = await CaptureWorkloadUpdateCoreAsync(db, owner, inputs, graph, version, handlers, selected, token, observe: companions, release: selection);
        return (inventory, current.Composition);
    }

    internal async Task<Func<CancellationToken, Task<bool>>> PrepareReleaseAdditionCheckAsync(ManifestCatalogDbContext db,
        DurablePlanningInputs inputs, string version, IReadOnlyList<IInternalActionHandler> handlers, DurableOperationGraph graph, CancellationToken token)
    {
        var removals = new List<InternalDurableActions.RemovalProbe>();
        var companions = new List<CompanionPlanningObservation>();
        var (inventory, composition) = await RecaptureReleaseAsync(db, inputs, version, handlers, graph, token, removals, companions);
        if (inventory.Fingerprint != graph.WorkloadUpdate!.Fingerprint)
            throw new InvalidDataException("Release inventory fingerprint differs.");
        var prepared = await PrepareAdoptionObservationsAsync(db, inputs, version, handlers, token, [], composition: composition);
        var expected = inventory.Document.Release!.Added.Select(item =>
            (Member: new WorkloadAdoptionIntent([item.Member]), item.Proof)).ToArray();
        var adoptable = composition.Added.Where((_, index) =>
            inventory.Document.Release.Added[index].Member.Objects.Any(item => item.Action == AdoptionObjectAction.Adopt)).ToHashSet();
        // Observation cannot grant adoption. The entire result must equal the previously frozen selection.
        async Task VerifySharedAsync(CancellationToken cancellation)
        {
            foreach (var item in companions)
            {
                var expectedChanges = item.Approved ?? [];
                var mode = expectedChanges.Any(change => change.RequiresHandoff)
                    ? WorkloadAcquisitionMode.AdoptOrCreate : WorkloadAcquisitionMode.Create;
                var actual = await item.ObserveAsync(inputs, version, mode, cancellation);
                if (actual.Length != expectedChanges.Length ||
                    actual.Where((change, index) => !WorkloadCompanionUpdate.Same(change, expectedChanges[index])).Any())
                    throw new InvalidDataException("Shared companion observation changed.");
            }
        }
        return async cancellation =>
        {
            var fresh = removals.Select(item => item with { Result = null }).ToList();
            var actual = await ObserveAdoptionAsync(prepared, WorkloadAcquisitionMode.Create, cancellation, [], adoptable: adoptable, removals: fresh, verifyShared: VerifySharedAsync);
            return fresh.All(item => inventory.Document.Release.Removed.Single(x => x.ManagedIdentity == item.Context.ManagedIdentity)
                .Observation == item.Result) && actual.Length == expected.Length && actual.Zip(expected).All(pair =>
                pair.Second.Member.Equals(new WorkloadAdoptionIntent([pair.First.Member])) && pair.First.Proof == pair.Second.Proof);
        };
    }

    internal sealed class ReleaseSelection
    {
        private readonly Dictionary<ProviderInput.Workload, ObservedWorkloadAcquisition> additions = [];
        private readonly HashSet<ProviderInput.Workload> shared;
        internal Dictionary<ProviderInput.Workload, (InternalManagedTarget Target, string[] Pins, InternalActionContract Contract)> AddedTargets { get; } = [];
        internal InstalledDependencies? Retained { get; }
        internal required IReadOnlyDictionary<Guid, WorkloadRemovalFact[]> Removals { get; init; }
        internal required IReadOnlyDictionary<Guid, DurableActionPayload> Observations { get; init; }
        internal bool RemovesAll => shared.Count == 0 && additions.Count == 0 && Removals.Count > 0;

        internal ReleaseSelection(WorkloadComposition composition, ManagedWorkloadRow[] managed, DurablePlanningInputs inputs,
            ObservedWorkloadAcquisition[] observed, WorkloadAcquisitionMode mode)
        {
            if (inputs.Acquisitions.WorkloadAdoption is not null || composition.Added.Length != observed.Length)
                throw new InvalidDataException("Release acquisition scope differs.");
            shared = composition.Shared.ToHashSet();
            Retained = FrozenWorkloadDependencies(managed);
            for (var index = 0; index < observed.Length; index++)
            {
                var subject = composition.Added[index];
                var exact = inputs.Providers.Entries[subject];
                var member = observed[index].Member;
                if (member.Component != subject.Component.Value || member.Workload != subject.Id.Value ||
                    member.Provider.ToString() != exact.Instance.ToString() || member.Configuration != exact.Configuration.Value ||
                    !member.Objects.Any(item => item.Role == "deployment") ||
                    member.Objects.Any(item => item.Action != AdoptionObjectAction.Create &&
                        (mode != WorkloadAcquisitionMode.AdoptOrCreate || item.Action != AdoptionObjectAction.Adopt)))
                    throw new InvalidDataException("Release addition differs from the observed subject.");
                additions.Add(subject, observed[index]);
            }
        }

        internal ObservedWorkloadAcquisition? Addition(ProviderInput.Workload subject) =>
            shared.Contains(subject) ? null : additions.TryGetValue(subject, out var item) ? item :
                throw new InvalidDataException("Release target outside the verified selection.");
    }

    private static async Task<(WorkloadComposition Composition, AppliedMemberFacts.AppliedRoster Roster, AppliedResourceState Applied)> ReadReleaseRosterAsync(
        ManifestCatalogDbContext db, ApplicationDeploymentRow owner, DurablePlanningInputs inputs, DurableOperationGraph graph,
        CancellationToken token)
    {
        var current = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
        if (graph.Baseline is not { } baseline || current?.Roster is not { } roster ||
            owner.AppliedGeneration != owner.DesiredGeneration || owner.Id.ToString() != baseline.Deployment.ToString() ||
            current.Source.Generation != baseline.Generation || current.Source.Fingerprint != baseline.Fingerprint ||
            current.Source.EnvironmentRecordId != owner.EnvironmentRecordId || current.Source.ApplicationRecordId != owner.ApplicationRecordId)
            throw new InvalidDataException("Release baseline differs.");
        var target = inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>();
        var declarations = inputs.Providers.Declaration.Spec.Components.SelectMany(component =>
            component.Value.Workloads.Keys.Select(id => new ProviderInput.Workload(component.Key, id)));
        var composition = WorkloadComposition.Compare(current.Inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>(),
            roster.Managed.Select(row => new ProviderInput.Workload(ManifestLocalId.Create(row.Component), ManifestLocalId.Create(row.Workload))),
            declarations, target);
        foreach (var row in roster.Managed)
        {
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(row.Component), ManifestLocalId.Create(row.Workload));
            if (row.ProviderId.ToString() != current.Inputs.Providers.Entries[subject].Instance.ToString() ||
                inputs.Providers.Entries.TryGetValue(subject, out var retained) && retained.Instance.ToString() != row.ProviderId.ToString())
                throw new InvalidDataException("Release Provider differs.");
        }
        return (composition, roster, current);
    }

    private sealed record AdoptionObservation(IInternalWorkloadAdoptionPlanner Planner, InternalActionContext Context);

    private async Task<AdoptionObservation[]> PrepareAdoptionObservationsAsync(ManifestCatalogDbContext db,
        DurablePlanningInputs inputs, string applicationVersion, IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token,
        ProviderInput.Workload[] replacements, DurableOperationGraph? reviewed = null, WorkloadComposition? composition = null)
    {
        var subjects = inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>()
            .Where(x => composition is null || composition.Added.Contains(x)).OrderBy(x => x.Component.Value, StringComparer.Ordinal)
            .ThenBy(x => x.Id.Value, StringComparer.Ordinal).ToArray();
        if (composition is null ? subjects.Length is < 1 or > 32 :
            subjects.Length > 512 || !subjects.SequenceEqual(composition.Added) || replacements.Length != 0 || reviewed is not null)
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
        IReadOnlyDictionary<ProviderInput.Workload, ReplacementProgress>? progress = null,
        IReadOnlySet<ProviderInput.Workload>? adoptable = null, List<InternalDurableActions.RemovalProbe>? removals = null,
        Func<CancellationToken, Task>? verifyShared = null)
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
                    observation.Context with { ReplacementCandidate = selected },
                    adoptable?.Contains((ProviderInput.Workload)observation.Context.Subject) == true
                        ? WorkloadAcquisitionMode.AdoptOrCreate : mode, budget.Token);
                if (selected != result[index].Member.Objects.Any(item => item.Action == AdoptionObjectAction.Replace))
                    throw new InvalidDataException("Replacement subset differs.");
                for (var peer = 0; peer < index; peer++)
                {
                    budget.Token.ThrowIfCancellationRequested();
                    result[index].RequireDisjoint(result[peer]);
                }
            }
            foreach (var removal in removals ?? [])
                removal.Result = await removal.ObserveAsync(budget.Token);
            if (verifyShared is not null) await verifyShared(budget.Token);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new InvalidDataException("Adoption observation budget expired."); }
        return result;
    }

}
