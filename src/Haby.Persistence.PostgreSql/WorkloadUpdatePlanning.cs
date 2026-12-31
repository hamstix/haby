using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlDurableDeploymentPlanner
{
    internal static async Task<bool> HasAppliedBaselineProofAsync(ManifestCatalogDbContext db, Guid deployment, long generation, CancellationToken token)
    {
        var source = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == generation, token);
        return source is not null && await HasAppliedBaselineProofAsync(db, source, token);
    }
    internal static async Task<bool> HasAppliedBaselineProofAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token)
    {
        if (!source.InternalEffects) return await DurableAggregateCompletion.HasProofAsync(db, source.DeploymentId, source.Generation, token);
        try { _ = await InitialRetirementCompletion.RequireProofAsync(db, source, token); return true; }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException) { return false; }
    }
    internal static async Task<bool> HasWorkloadBaselineAsync(ManifestCatalogDbContext db, ApplicationDeploymentRow? owner, CancellationToken token) =>
        owner is not null && await db.DeploymentGenerations.AsNoTracking().AnyAsync(x => x.DeploymentId == owner.Id &&
            (x.Generation == owner.DesiredGeneration || x.Generation == owner.AppliedGeneration) && x.InternalEffects, token);

    private static async Task<Dictionary<(Guid, long, string), ResourceObservationReceiptIntegrity.ExactMember>> ReadComparisonOutputsAsync(
        ManifestCatalogDbContext db, Guid deployment, DurableOperationGraph graph, ConfigurationPlanningSnapshot snapshot, CancellationToken token)
    {
        var ids = graph.ReusedResources.Select(reuse => reuse.ManagementId).Concat(snapshot.Exports.Select(export => export.Association)).Distinct().ToArray();
        if (ids.Length == 0) return [];
        var selected = db.CurrentResourceManagement.AsNoTracking().Where(row => ids.Contains(row.Id));
        var associations = await selected.ToArrayAsync(token);
        if (associations.Length != ids.Length || graph.ReusedResources.Any(reuse => !associations.Any(row => row.Id == reuse.ManagementId &&
            row.Deployment == deployment && row.Resource == reuse.Resource.Value && row.SourceGeneration == reuse.SourceGeneration)) ||
            snapshot.Exports.Any(export => !associations.Any(row => row.Id == export.Association &&
                row.Deployment.ToString() == export.Producer.DeploymentId.ToString() && row.Application.ToString() == export.Revision.ApplicationRecordId.ToString() &&
                row.Resource == export.Resource.Value && row.SourceGeneration == export.Producer.Generation.Value)))
            throw new InvalidDataException("Comparison output association differs.");
        var exact = selected.Select(row => new { row.Deployment, Generation = row.SourceGeneration }).Distinct();
        var operations = snapshot.RenderPins.Select(pin => pin.Producer.Value).Distinct(StringComparer.Ordinal).ToArray();
        var rows = await (from member in ResourceObservationReceiptIntegrity.ConfirmedMembers(db)
                          join source in exact on new { member.Deployment, member.Generation } equals new { source.Deployment, source.Generation }
                          where operations.Contains(member.Operation)
                          select member).ToArrayAsync(token);
        return rows.ToDictionary(row => (row.Deployment, row.Generation, row.Operation));
    }

    internal sealed record CompanionPlanningObservation(IInternalWorkloadUpdatePlanner Adapter, InternalActionContext Context, WorkloadCompanionUpdate[] Updates,
        WorkloadMaintenanceBaseline? Stop = null, bool CheckLabels = false, WorkloadCompanionUpdate[]? Approved = null)
    {
        internal async Task<WorkloadCompanionUpdate[]> ObserveAsync(DurablePlanningInputs inputs, string version, WorkloadAcquisitionMode mode, CancellationToken token)
        {
            if (Stop is { } stop && (Adapter is not IInternalWorkloadMaintenance maintenance ||
                Context.ConfirmedFact is not { } fact ||
                await maintenance.CaptureMaintenanceAsync(Context, fact.Intent, fact.Receipt, token) is not { Replicas: 0 } snapshot ||
                snapshot.Uid != stop.Uid))
                throw new InvalidDataException("Stopped Workload observation differs.");
            return Stop is not null && !CheckLabels ? [] :
                await Adapter.ObserveCompanionUpdatesAsync(Context, inputs, version, Updates, mode, token);
        }
    }

    internal Task<WorkloadUpdateInventory> CaptureWorkloadUpdateAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, DurablePlanningInputs inputs, DurableOperationGraph graph,
        string version, IReadOnlyList<IInternalActionHandler> handlers,
        IReadOnlyDictionary<ProviderInput.Workload, IReadOnlyList<ManifestLocalId>> selected, CancellationToken token, long? replacedDesired = null,
        IReadOnlyList<WorkloadReferenceRetirement>? referenceRetirements = null,
        IReadOnlyList<WorkloadReferenceRetirement>? referenceReintroductions = null) =>
        CaptureWorkloadUpdateCoreAsync(db, owner, inputs, graph, version, handlers, selected, token, replacedDesired, referenceRetirements, referenceReintroductions);

    private async Task<WorkloadUpdateInventory> CaptureWorkloadUpdateCoreAsync(ManifestCatalogDbContext db,
        ApplicationDeploymentRow owner, DurablePlanningInputs inputs, DurableOperationGraph graph,
        string version, IReadOnlyList<IInternalActionHandler> handlers,
        IReadOnlyDictionary<ProviderInput.Workload, IReadOnlyList<ManifestLocalId>> selected, CancellationToken token, long? replacedDesired = null,
        IReadOnlyList<WorkloadReferenceRetirement>? referenceRetirements = null,
        IReadOnlyList<WorkloadReferenceRetirement>? referenceReintroductions = null, List<CompanionPlanningObservation>? observe = null,
        ReleaseSelection? release = null)
    {
        referenceRetirements ??= graph.WorkloadUpdate?.Document.ReferenceRetirements;
        referenceReintroductions ??= graph.WorkloadUpdate?.Document.ReferenceReintroductions;
        var reintroducing = InternalResourceStage.HasReferenceReintroductions(inputs, graph, referenceReintroductions);
        var provisioned = replacedDesired is null && (release is not null || graph.Nodes.Count == 0) &&
            referenceRetirements is not { Count: > 0 } && referenceReintroductions is not { Count: > 0 } &&
            InternalResourceStage.ProvisionedRelease(inputs, graph, proposal: true);
        var baselineGeneration = replacedDesired is null ? owner.DesiredGeneration : owner.AppliedGeneration;
        if (owner.AppliedGeneration != baselineGeneration || baselineGeneration is null ||
            replacedDesired is not null && (replacedDesired != owner.DesiredGeneration || baselineGeneration != replacedDesired - 1) ||
            !provisioned && graph.RetainedResources.Count != 0 ||
            !provisioned && !reintroducing && (graph.Nodes.Count != 0 || graph.ReusedResources.Count != inputs.Providers.Declaration.Spec.Resources.Count) ||
            !provisioned && graph.ReusedResources.Any(x => x.Reintroduced) ||
            graph.Baseline?.Generation != baselineGeneration || graph.Baseline.Deployment.ToString() != owner.Id.ToString())
            throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.BaselineUnavailable);
        var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == owner.Id && x.Generation == baselineGeneration, token);
        var baseline = await InternalGenerationAuthority.RequireCompletedBaselineAsync(db, source, token);
        source = baseline.Source;
        var proof = baseline.Completion;
        var completion = await db.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.Id == proof.Id, token);
        var previous = source.Inputs();
        var equivalent = release is null && replacedDesired is null && previous.Revision == inputs.Revision && previous.Configuration!.Equals(inputs.Configuration) && previous.Providers.Equals(inputs.Providers);
        if (source.Fingerprint != graph.Baseline.Fingerprint)
            throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
        var selective = replacedDesired is null && previous.SameProvidersApartFromResourceConnections(inputs) &&
            previous.Acquisitions.Resources.SequenceEqual(inputs.Acquisitions.Resources);
        var beforeConfiguration = previous.Configuration!;
        var afterConfiguration = inputs.Configuration!;
        var compareOutputs = !beforeConfiguration.Connections.SequenceEqual(afterConfiguration.Connections) ||
            !beforeConfiguration.Exports.SequenceEqual(afterConfiguration.Exports) ||
            !beforeConfiguration.RenderPins.Select(pin => (pin.Options, pin.SharedDeliveryFacts)).SequenceEqual(
                afterConfiguration.RenderPins.Select(pin => (pin.Options, pin.SharedDeliveryFacts)));
        var confirmedOutputs = compareOutputs
            ? await ReadComparisonOutputsAsync(db, owner.Id, graph, beforeConfiguration, token) : [];
        ExternalOperationOutput? OriginalOutput(ConfigurationRenderPin pin, ApplicationExportSource? export)
        {
            var producer = export?.Producer;
            if (producer is null)
            {
                var reuse = graph.ReusedResources.SingleOrDefault(resource => resource.Resource == pin.ResourceLocalId);
                if (reuse is null) return null;
                producer = new(ApplicationDeploymentId.Parse(owner.Id.ToString()), DeploymentGeneration.Create(reuse.SourceGeneration), pin.Producer);
            }
            var key = (Guid.Parse(producer.DeploymentId.ToString()), producer.Generation.Value, producer.OperationId.Value);
            if (!confirmedOutputs.TryGetValue(key, out var output) || output.Contract != pin.OutputContract || output.Key != pin.OutputKey ||
                export is not null && (output.Attempt != export.Attempt || !export.Matches(new ExternalOperationOutput(output.Contract, output.Key, output.Payload)))) return null;
            return new(output.Contract, output.Key, output.Payload);
        }
        var priorGraph = DurableOperationGraphCodec.Decode(source.GraphJson);
        if (provisioned && !InternalResourceStage.MatchesProvisionedRelease(previous, priorGraph, inputs, graph))
            throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
        var priorUpdate = priorGraph.WorkloadUpdate?.Document;
        var roster = await AppliedMemberFacts.ReadRosterAsync(db, source, token);
        var managed = roster.Managed.OrderBy(x => x.Component, StringComparer.Ordinal).ThenBy(x => x.Workload, StringComparer.Ordinal).ToArray();
        var composition = WorkloadComposition.Compare(previous.Providers.Entries.Keys.OfType<ProviderInput.Workload>(),
            managed.Select(x => new ProviderInput.Workload(ManifestLocalId.Create(x.Component), ManifestLocalId.Create(x.Workload))),
            inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>(), selected.Keys);
        if (provisioned) composition = composition with { ProvisionedTransition = true };
        var compositionChanged = !composition.Added.IsEmpty || !composition.Removed.IsEmpty;
        if (compositionChanged != (release is not null) || compositionChanged && (replacedDesired is not null ||
                release!.Removals.Count != composition.Removed.Length) ||
            managed.Any(x => x.EnvironmentId != source.EnvironmentRecordId || x.ApplicationId != source.ApplicationRecordId))
            throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
        var appliedFacts = roster.Facts.Where(fact => fact.Role == AppliedMemberFacts.PrimaryRole).ToArray();
        var appliedActions = await AppliedMemberFacts.ReadActionsAsync(db, appliedFacts, token);
        if (release is not null && composition.Shared.IsEmpty &&
            (provisioned || referenceRetirements is { Count: > 0 } || referenceReintroductions is { Count: > 0 }))
        {
            // A complete replacement (including an empty side) has no shared action to compare inputs.
            // Require one registered update adapter for every departing and incoming deployment.
            var contracts = appliedFacts.Select(fact =>
            {
                var origin = appliedActions[(fact.ManagedWorkloadId, fact.Role)].Intent;
                return (Subject: origin.SubjectContract, Kind: origin.ProviderKind, Configuration: origin.ConfigurationContract,
                    Implementation: origin.Implementation);
            }).Concat(composition.Added.Select(subject =>
            {
                var contract = release.AddedTargets[subject].Contract;
                return (contract.Subject, Kind: contract.ProviderKind, contract.Configuration, contract.Implementation);
            })).Distinct().ToArray();
            if (contracts is not [var required] || handlers.Where(item => item.UpdatesObject &&
                    (item.Contract.Subject, item.Contract.ProviderKind, item.Contract.Configuration, item.Contract.Implementation) == required)
                .ToArray() is not [IInternalWorkloadUpdatePlanner planner] ||
                !planner.SupportsDisjointResourceRelease(previous, inputs, composition,
                    referenceRetirements?.Select(x => x.Resource).ToArray() ?? [],
                    referenceReintroductions?.Select(x => x.Resource).ToArray() ?? []))
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.UnsupportedWorkload);
        }
        var retainedAcquisition = FrozenWorkloadDependencies(managed);
        var appliedVersion = await db.Revisions.AsNoTracking().Where(row => row.ApplicationRecordId == source.ApplicationRecordId &&
            row.LocalRevisionNumber == source.RevisionNumber).Select(row => row.ApplicationVersion).SingleAsync(token);
        var starts = new Dictionary<Guid, int>();
        var maintenance = await InternalDurableActions.CaptureMaintenanceBaselinesAsync(db, owner.Id, source.Generation, token, starts: starts);

        var objects = await db.OwnedObjects.AsNoTracking().Where(x => x.DeploymentId == owner.Id)
            .OrderBy(x => x.ManagedWorkloadId).ThenBy(x => x.Role).ToArrayAsync(token);
        var originalObjects = objects.Select(x => new WorkloadUpdateObject(x.ManagedWorkloadId, x.Role, x.Contract, x.Format,
            x.Payload, x.Generation, x.OperationId)).ToArray();
        var ids = managed.Select(x => x.Id).ToArray();
        var bindings = await db.RuntimeIdentityBindings.AsNoTracking().Where(x => ids.Contains(x.ManagedWorkloadId)).OrderBy(x => x.Id).ToArrayAsync(token);
        var publicationInventory = proof.Publications.Select(x => new WorkloadUpdatePublication(x.Permission, x.Binding, x.Revision,
            x.PermissionToken, x.BindingToken, x.Request, x.Receipt, x.ReceiptHash))
            .Concat(priorUpdate?.RetainedPublications ?? []).OrderBy(x => x.Permission).ToArray();
        foreach (var binding in bindings)
            if (binding.Status != "Prepared") throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
        foreach (var publication in publicationInventory)
            if (!await db.RuntimeConfigurationPermissions.AnyAsync(x => x.Id == publication.Permission && x.Status == "Published" &&
                x.ConcurrencyToken == publication.PermissionToken, token)) throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
        // Every current permission for the retained identities must be represented. Refuse
        // unexplained live rights rather than silently dropping retirement obligations.
        var bindingIds = bindings.Select(x => x.Id).ToArray();
        // Revoked rows are immutable history, not live retirement obligations.
        // The baseline completion proof above authenticates their retirement; every
        // still-Published permission must remain represented exactly.
        var permissions = await db.RuntimeConfigurationPermissions.AsNoTracking().Where(x => bindingIds.Contains(x.BindingId) && x.Status == "Published")
            .Select(x => x.Id).ToArrayAsync(token);
        if (!permissions.ToHashSet().SetEquals(publicationInventory.Select(x => x.Permission)))
            throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
        WorkloadUpdateObject[]? currentCompanions = null;
        var members = new List<WorkloadUpdateMember>();
        var removed = new List<WorkloadRemoval>();
        var additions = composition.Added.Select(subject =>
        {
            var addition = release!.Addition(subject) ?? throw new InvalidDataException("Release acquisition required.");
            if (!release.AddedTargets.TryGetValue(subject, out var target))
                throw new InvalidDataException("Release addition target missing.");
            return new WorkloadAddition(addition.Member, addition.Proof,
                selected[subject].Select(item => item.Value).Order(StringComparer.Ordinal).ToArray(), target.Target, target.Pins);
        }).ToArray();
        foreach (var stable in managed)
        {
            var subject = new ProviderInput.Workload(ManifestLocalId.Create(stable.Component), ManifestLocalId.Create(stable.Workload));
            var retiring = composition.Removed.Contains(subject);
            var exact = (retiring ? previous : inputs).Providers.Entries[subject];
            var fact = appliedFacts.Single(row => row.ManagedWorkloadId == stable.Id && row.Role == AppliedMemberFacts.PrimaryRole);
            var action = appliedActions[(fact.ManagedWorkloadId, fact.Role)];
            var intent = action.Intent;
            var output = action.Output;
            var observation = action.Confirmation;
            var registered = handlers.Where(handler => handler is IInternalWorkloadUpdatePlanner &&
                handler.Contract == new InternalActionContract(intent.SubjectContract, intent.ProviderKind, intent.ConfigurationContract,
                    intent.Implementation, intent.ActionContract, intent.InputFormat, intent.OutputContract)).ToArray();
            if (registered is not [var handler]) throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.UnsupportedWorkload);
            if (intent.Component != stable.Component || intent.LocalId != stable.Workload || stable.ProviderId.ToString() != exact.Instance.ToString() ||
                intent.ProviderId != stable.ProviderId || intent.ConfigurationRevision != exact.Configuration.Value || intent.PlacementId != InternalPlacementInput.Decode(exact.Placement!).Id)
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
            var provider = await db.ProviderConfigurationRevisions.AsNoTracking().SingleAsync(row => row.ProviderInstanceId == intent.ProviderId && row.RevisionNumber == intent.ConfigurationRevision, token);
            var key = new DurableOperationKey(ApplicationDeploymentId.Parse(owner.Id.ToString()), DeploymentGeneration.Create(intent.Generation), OperationId.Create(intent.OperationId));
            var oldContext = new InternalActionContext(key, previous, subject, previous.Providers.Entries[subject], PreparedConfiguration(intent.ProviderKind, provider),
                appliedVersion, intent.Marker, stable.Id, InternalPlacementInput.Decode(exact.Placement!).Declaration)
            {
                ConfirmedFact = await AppliedMemberFacts.PrimaryFactAsync(db, source, key, action, priorUpdate, token)
            };
            if (retainedAcquisition is not null)
                oldContext = oldContext with { RetainedAdoption = retainedAcquisition.MemberFor(subject) };
            if (handler.ManagedTarget(oldContext) != new InternalManagedTarget(stable.TargetContract, stable.TargetFormat, stable.TargetPayload) ||
                output.Contract != intent.OutputContract) throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
            if (retiring)
            {
                if (handler is not IInternalWorkloadCorrectionPlanner prior ||
                    !release!.Removals.TryGetValue(stable.Id, out var facts) ||
                    facts.SingleOrDefault(item => item.Role == AppliedMemberFacts.PrimaryRole) is not { } primary ||
                    primary.Operation != intent.OperationId || primary.OriginGeneration != intent.Generation ||
                    primary.Attempt != action.Attempt.AttemptId || primary.Observation != observation?.Id ||
                    primary.ReceiptHash != ResourcesReadyCheckpointCodec.Hash(output.Payload))
                    throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
                var confirmed = prior.CaptureConfirmedObject(oldContext, intent.Payload, output.Payload);
                if (handler is not IInternalRemovalPlanner removalPlanner ||
                    !release.Observations.TryGetValue(stable.Id, out var observationProof))
                    throw new InvalidDataException("Current removal observation unavailable.");
                removalPlanner.ValidateRemovalObservation(oldContext.ConfirmedFact!, observationProof);
                removed.Add(new(stable.Component, stable.Workload, stable.Id, stable.ProviderId, intent.ConfigurationRevision,
                    new(stable.TargetContract, stable.TargetFormat, stable.TargetPayload), confirmed, facts, maintenance.GetValueOrDefault(stable.Id))
                { PlacementId = InternalPlacementInput.Decode(exact.Placement!).Id, Observation = observationProof });
                continue;
            }
            if (release is not null)
            {
                if (release.Addition(subject) is not null) throw new InvalidDataException("Shared Workload required.");
                oldContext = oldContext with { ReleaseComposition = composition };
            }
            var adapter = (IInternalWorkloadUpdatePlanner)handler;
            var named = adapter.UsesCompanionTransitions(oldContext);
            oldContext = oldContext with
            {
                ReferenceRemovals = referenceRetirements?.Select(x => x.Resource).ToArray(),
                ReferenceReintroductions = referenceReintroductions?.Select(x => x.Resource).ToArray()
            };
            var delta = adapter.CaptureUpdate(oldContext with { MaintenanceTarget = maintenance.GetValueOrDefault(stable.Id) },
                inputs, version, intent.Payload, output.Payload, named && fact.FactGeneration != source.Generation ? previous : null);
            var labelsChanged = adapter.ChangesLabels(oldContext, inputs, version);
            var held = maintenance.GetValueOrDefault(stable.Id)?.StopReference is not null;
            if (named || labelsChanged || held && observe is not null)
                currentCompanions ??= await CurrentCompanionObjectsAsync(db, source, roster, originalObjects, token);
            var frozenCompanions = graph.WorkloadUpdate?.Document.Members.Single(item => item.ManagedIdentity == stable.Id).CompanionUpdates;
            var companions = adapter.CaptureCompanionUpdates(oldContext, previous, appliedVersion, inputs, version, output.Payload, currentCompanions ?? originalObjects, frozenCompanions);
            if (observe is not null && companions is { Length: > 0 })
            {
                // Acquisition starts from the declaration even when the approved observation was Adopt.
                var proposed = frozenCompanions is null ? companions :
                    adapter.CaptureCompanionUpdates(oldContext, previous, appliedVersion, inputs, version, output.Payload, currentCompanions!)
                    ?? throw new InvalidDataException("Companion observation input unavailable.");
                observe.Add(new(adapter, oldContext with { CompanionScope = new(LiveCompanions(currentCompanions!, stable.Id), proposed) },
                    proposed, Approved: frozenCompanions));
            }
            var retained = !labelsChanged && maintenance.GetValueOrDefault(stable.Id)?.StopReference is null && (selective || companions is not null) && beforeConfiguration.SameDocuments(afterConfiguration, subject.Component, selected[subject], _rendering, OriginalOutput);
            if (maintenance.GetValueOrDefault(stable.Id) is { StopReference: null, EffectiveReplicas: 0 } && !equivalent && !retained)
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            if (companions is not null && !retained) throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            var prepareDocuments = selected[subject];
            var retainDelivery = false;
            if (!retained && prepareDocuments.Count > 0 &&
                handler.PreparationDocuments(oldContext).ToHashSet().SetEquals(prepareDocuments) &&
                beforeConfiguration.SameDocuments(afterConfiguration, subject.Component, prepareDocuments))
            {
                var binding = bindings.SingleOrDefault(item => item.ManagedWorkloadId == stable.Id)
                    ?? throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
                var identity = objects.SingleOrDefault(item => item.ManagedWorkloadId == stable.Id && item.Role == binding.Role)
                    ?? throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
                var publications = publicationInventory.Where(item => item.Binding == binding.Id).ToArray();
                var runtime = await InternalRuntimePublication.RetainedRuntimeAsync(db, source, stable, binding, identity, publications, prepareDocuments, token);
                if (adapter.CanRetainDelivery(oldContext, inputs, version, output.Payload, runtime))
                {
                    await RequireRetainedDeliveryInputsAsync(db, binding, publications, afterConfiguration, token);
                    retainDelivery = true;
                    if (labelsChanged) oldContext = oldContext with { Runtime = runtime };
                }
            }
            // A new manifest revision may merely spell an existing default explicitly.
            // Retain its exact action only after any runtime publication has also been revalidated.
            if (!retained && replacedDesired is null &&
                (prepareDocuments.Count == 0 || retainDelivery) && adapter.SameDeploymentSettings(oldContext with { MaintenanceTarget = maintenance.GetValueOrDefault(stable.Id) }, inputs, version))
            {
                retained = true;
                retainDelivery = false;
            }
            if ((labelsChanged || held) && observe is not null)
            {
                if (companions is not null) throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
                var projected = named
                    ? oldContext with { ConfirmedFact = oldContext.ConfirmedFact! with { CurrentCompanions = LiveCompanions(currentCompanions!, stable.Id) } }
                    : oldContext with
                    {
                        AdoptionReceipts = currentCompanions!.Where(item => item.ManagedIdentity == stable.Id &&
                        !item.Retired && item.Role.StartsWith("adopted-", StringComparison.Ordinal))
                        .ToDictionary(item => item.Role[8..], item => item.Payload, StringComparer.Ordinal)
                    };
                observe.Add(new(adapter, projected, [], held ? maintenance[stable.Id] : null, labelsChanged));
            }
            var scale = maintenance.GetValueOrDefault(stable.Id);
            var change = scale is { StopReference: null, EffectiveReplicas: > 0 } ? adapter.SupersedingReplicas(delta, scale) : null;
            if (change is not null && (replacedDesired is not null || retained && change.Target != scale!.EffectiveReplicas))
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            var retainedReplicas = retained ? oldContext.ConfirmedFact!.RetainedReplicas : null;
            var heldChange = scale?.StopReference is not null ? adapter.SupersedingReplicas(delta, scale) : null;
            if (heldChange is not null && replacedDesired is not null)
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.InputChanged);
            if (retained && (change ?? heldChange) is { } changed)
                retainedReplicas = new(scale!.Request, retainedReplicas?.OriginalDeclared ?? changed.Previous);
            members.Add(new(stable.Component, stable.Workload, stable.Id, stable.TargetContract, stable.TargetFormat,
                stable.TargetPayload, intent.OperationId, action.Attempt.AttemptId, observation?.Id, delta,
                equivalent || retained || retainDelivery ? [] : prepareDocuments.Select(x => x.Value).Order(StringComparer.Ordinal).ToArray())
            {
                RetainsDeployment = retained,
                RetainedOriginFingerprint = retained && intent.Generation < source.Generation ? intent.InputFingerprint : null,
                WrittenScaleSuperseded = retained ? oldContext.ConfirmedFact!.WrittenScaleSuperseded : change is not null,
                RetainedReplicas = retainedReplicas,
                RetainedMaintenanceRequest = retained ? oldContext.ConfirmedFact!.Maintenance?.Request : null,
                RetainsDelivery = retainDelivery,
                Maintenance = scale,
                StartReplicas = scale?.StopReference is not null ? heldChange?.Target ?? starts[stable.Id] : null,
                CompanionUpdates = companions,
                CurrentCompanions = named && !retained ? LiveCompanions(currentCompanions!, stable.Id) : null,
                OriginGeneration = intent.Generation == source.Generation ? null : intent.Generation
            });
        }
        var retainedIdentities = members.Where(x => x.RetainsDeployment || x.RetainsDelivery).Select(x => x.ManagedIdentity).ToHashSet();
        var retainedBindings = bindings.Where(x => retainedIdentities.Contains(x.ManagedWorkloadId)).Select(x => x.Id).ToHashSet();
        return new(new(2, owner.Id, equivalent ? source.Generation : checked((replacedDesired ?? source.Generation) + 1), new(source.Generation, source.PlanId, source.Fingerprint,
            proof.Id, completion.EvidenceFingerprint, WorkloadAppliedBaselineKind.Workload), members.ToArray(), objects.Select(x => new WorkloadUpdateObject(x.ManagedWorkloadId,
                x.Role, x.Contract, x.Format, x.Payload, x.Generation, x.OperationId)).ToArray(),
            bindings.Select(x => new WorkloadUpdateBinding(x.Id, x.ManagedWorkloadId, x.ConcurrencyToken, x.Contract, x.Format, x.ValidationPayload)).ToArray(),
            publicationInventory.Where(x => equivalent || retainedBindings.Contains(x.Binding)).ToArray(),
            publicationInventory.Where(x => !equivalent && !retainedBindings.Contains(x.Binding)).ToArray())
        {
            Release = release is null ? null : new(additions, removed.ToArray()),
            ReplacedDesiredGeneration = replacedDesired,
            ReferenceRetirements = referenceRetirements is { Count: > 0 } ? referenceRetirements.ToArray() : null,
            ReferenceReintroductions = referenceReintroductions is { Count: > 0 } ? referenceReintroductions.ToArray() : null
        });
    }

    private async Task RequireRetainedDeliveryInputsAsync(ManifestCatalogDbContext db, RuntimeIdentityBindingRow binding,
        WorkloadUpdatePublication[] publications, ConfigurationPlanningSnapshot target, CancellationToken token)
    {
        foreach (var publication in publications)
        {
            var authority = await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(db, binding.Id, publication.Revision, token)
                ?? throw new InvalidDataException("Current retained publication unavailable.");
            if (authority.Permission != publication.Permission || authority.Binding != binding.Id)
                throw new InvalidDataException("Current retained publication differs.");
            var row = await db.ConfigurationDocuments.AsNoTracking().SingleAsync(item => item.Id == publication.Revision, token);
            var revision = ConfigurationDocumentCodec.Decode(row.Payload, authority.Fingerprint);
            var metadata = revision.Metadata;
            var frozen = ConfigurationPlanningSnapshotCodec.Decode(revision.FrozenInputs, metadata.Revision);
            if (metadata.Id.ToString() != publication.Revision.ToString() || metadata.Target.Deployment.ToString() != authority.Deployment.ToString() ||
                metadata.Target.Generation.Value != authority.Generation || metadata.Target.Component.Value != authority.Component ||
                metadata.Target.Document.Value != authority.Document || metadata.Plan.ToString() != authority.Plan.ToString() ||
                metadata.Revision.ApplicationRecordId.ToString() != authority.Application.ToString() || metadata.Revision.RevisionNumber.Value != authority.ManifestRevision ||
                !frozen.SameDocuments(target, metadata.Target.Component, [metadata.Target.Document]))
                throw new InvalidDataException("Frozen retained document inputs differ.");
            var artifact = new ConfigurationDeliveryArtifact(revision, EnvironmentRecordId.Parse(authority.Environment.ToString()));
            var plan = ConfigurationResolutionPlan.Build(artifact, _rendering, resolutionBindings ?? [], token);
            if (!await PostgreSqlConfigurationApplicationAuthorization.HasExactUsesAsync(db, artifact.Environment, plan.SharedUses.Select(item => item.Scope), token))
                throw new InvalidDataException("Current retained shared delivery grant unavailable.");
            foreach (var secret in plan.StaticSecrets.Values.Select(item => (item.Definition, item.Node.Reference))
                         .Concat(plan.Authorized.Values.Select(item => (item.Definition, item.Reference))).Distinct())
            {
                var secretId = Guid.Parse(secret.Reference.SecretId.ToString());
                var versionId = Guid.Parse(secret.Reference.SecretVersionId.ToString());
                var exact = await (from owner in db.Secrets.AsNoTracking()
                                   join saved in db.SecretVersions.AsNoTracking() on owner.Id equals saved.SecretId
                                   where owner.Id == secretId && saved.Id == versionId
                                   select new { Owner = owner, saved.ProtectionFormat, saved.FormatVersion }).SingleOrDefaultAsync(token);
                if (exact is null || !SecretRowMapping.Matches(secret.Definition, exact.Owner, db.SecretProtection.Backend) ||
                    !db.SecretProtection.Matches(exact.ProtectionFormat, exact.FormatVersion))
                    throw new InvalidDataException("Retained delivery secret metadata unavailable.");
            }
        }
    }
    internal static WorkloadUpdateObject[] LiveCompanions(WorkloadUpdateObject[] objects, Guid managed) => objects.Where(item => item.ManagedIdentity == managed &&
        !item.Retired && item.Role.StartsWith("adopted-", StringComparison.Ordinal) && WorkloadAdoptionAction.Member(item.Role[8..]).Length != 0).OrderBy(item => item.Role, StringComparer.Ordinal).ToArray();

    internal static string[] NamedDependencyRoles(InternalActionContext context)
    {
        var selection = context.RetainedAdoption ?? throw new InvalidDataException("Named companion selection unavailable.");
        var roles = selection.Objects.Where(item => item.Role is not ("deployment" or "service-account"))
            .Select(item => "adopted-" + item.Role).Order(StringComparer.Ordinal).ToArray();
        if (roles.Any(role => WorkloadAdoptionAction.Member(role[8..]).Length == 0) || roles.Distinct(StringComparer.Ordinal).Count() != roles.Length)
            throw new InvalidDataException("Named companion selection differs.");
        return roles;
    }

    internal static async Task<WorkloadUpdateObject[]> ReadConfirmedNamedCompanionsAsync(ManifestCatalogDbContext db,
        AppliedResourceState baseline, InternalActionContext context, WorkloadUpdateDocument transition, CancellationToken token)
    {
        var roster = baseline.Roster ?? throw new InvalidDataException("Named companion Applied roster unavailable.");
        return await ReadAppliedNamedCompanionsAsync(db, baseline.Source, roster, context, transition.RetainedObjects, token);
    }

    internal static async Task<WorkloadUpdateObject[]> ReadAppliedNamedCompanionsAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, AppliedMemberFacts.AppliedRoster roster, InternalActionContext context,
        WorkloadUpdateObject[]? frozen, CancellationToken token)
    {
        var managed = roster.Managed.Select(row => row.Id).ToArray();
        var owned = await db.OwnedObjects.AsNoTracking().Where(row => (row.DeploymentId == source.DeploymentId || managed.Contains(row.ManagedWorkloadId)) && row.Role.StartsWith("adopted-")).Take(1025).ToArrayAsync(token);
        if (owned.Length > 1024 || owned.Any(row => row.DeploymentId != source.DeploymentId))
            throw new InvalidDataException("Named companion ownership scope differs.");
        var original = owned.Select(row => new WorkloadUpdateObject(row.ManagedWorkloadId, row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId)).ToArray();
        var current = await CurrentCompanionObjectsAsync(db, source, roster, original, token, frozen);
        var selected = LiveCompanions(current, context.ManagedIdentity);
        if (!selected.Select(item => item.Role).SequenceEqual(NamedDependencyRoles(context)))
            throw new InvalidDataException("Exact unchanged named companion roster differs.");
        return selected;
    }

    internal static async Task<WorkloadUpdateObject[]> CurrentCompanionObjectsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        AppliedMemberFacts.AppliedRoster roster, WorkloadUpdateObject[] original, CancellationToken token, WorkloadUpdateObject[]? frozen = null)
    {
        if (roster.Anchor.DeploymentId != source.DeploymentId || roster.Anchor.Generation != source.Generation ||
            roster.Anchor.InputFingerprint != source.Fingerprint)
            throw new InvalidDataException("Current companion roster source differs.");
        var facts = roster.Facts.Where(item => item.Role.StartsWith("adopted-", StringComparison.Ordinal)).ToArray();
        var ids = roster.Managed.Select(row => row.Id).ToArray();
        var states = await db.ManagedObjectStates.AsNoTracking().Where(row => (row.DeploymentId == source.DeploymentId || ids.Contains(row.ManagedWorkloadId)) && row.Role.StartsWith("adopted-")).Take(1025).ToArrayAsync(token);
        if (states.Any(row => row.DeploymentId != source.DeploymentId)) throw new InvalidDataException("Current companion scope differs.");
        if (frozen is not null)
        {
            var actual = original.Where(item => item.Role.StartsWith("adopted-", StringComparison.Ordinal)).Concat(states.Select(row =>
                new WorkloadUpdateObject(row.ManagedWorkloadId, "Current/" + row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId))).ToArray();
            var expected = frozen.Where(item => item.Role.StartsWith("adopted-", StringComparison.Ordinal) || item.Role.StartsWith("Current/adopted-", StringComparison.Ordinal)).ToArray();
            if (actual.Length != expected.Length || !actual.ToHashSet().SetEquals(expected))
                throw new InvalidDataException("Frozen named companion physical inventory differs.");
        }
        var objects = original.Where(item => item.Role.StartsWith("adopted-", StringComparison.Ordinal)).ToDictionary(item => (item.ManagedIdentity, item.Role));
        foreach (var state in states)
            objects[(state.ManagedWorkloadId, state.Role)] = new(state.ManagedWorkloadId, state.Role, state.Contract, state.Format, state.Payload, state.Generation, state.OperationId);
        if (states.Length > 1024 || !objects.Keys.ToHashSet().SetEquals(facts.Select(item => (item.ManagedWorkloadId, item.Role))))
            throw new InvalidDataException("Current companion membership differs from the Applied roster.");
        var current = new List<WorkloadUpdateObject>();
        var actions = await AppliedMemberFacts.ReadActionsAsync(db, facts, token);
        foreach (var fact in facts)
        {
            var saved = objects[(fact.ManagedWorkloadId, fact.Role)];
            var action = actions[(fact.ManagedWorkloadId, fact.Role)];
            if (saved.OriginGeneration != fact.FactGeneration || saved.OriginOperation != fact.OperationId || saved.Contract != fact.OutputContract || saved.Format != fact.ObjectFormat ||
                saved.Payload != action.Output.Payload || action.Intent.ActionMember != WorkloadAdoptionAction.Member(fact.Role[8..]))
                throw new InvalidDataException("Current companion projection differs from its Applied fact.");
            current.Add(saved with { Retired = fact.Retired });
        }
        return original.Where(item => !item.Role.StartsWith("adopted-", StringComparison.Ordinal)).Concat(current).ToArray();
    }

}
