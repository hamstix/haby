using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

public sealed partial class PostgreSqlDurableDeploymentPlanner
{
    private async Task<DurablePlanResult> CreateCorrectivePlanAsync(ManifestCatalogDbContext db,
        DeploymentPlanningProposal change, ApplicationDeploymentRow? owner, string actor, IReadOnlyList<IInternalActionHandler> handlers,
        Func<DurablePlanningInputs, DurableOperationGraph, CancellationToken, Task<RetainedWorkloadObservation?>> observe, CancellationToken token)
    {
        try
        {
            if (owner is null) return new(DurablePlanStatus.PlanStale);
            var captured = await CaptureCorrectiveAsync(db, change, owner, handlers, token);
            if (RetainedWorkloadObservation.Required(captured.Graph))
            {
                var expected = DurableOperationGraphCodec.Fingerprint(captured.Inputs, captured.Graph);
                var observed = await observe(captured.Inputs, captured.Graph, token);
                var gate = $"haby-deployment:{change.EnvironmentRecordId:N}:{change.ApplicationRecordId:N}";
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({gate}, 0))", token);
                await DurableAggregateCompletion.LockAsync(db, owner.Id, token);
                owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == owner.Id, token);
                if (!Matches(change, owner)) return new(DurablePlanStatus.PlanStale);
                captured = await CaptureCorrectiveAsync(db, change, owner, handlers, token);
                if (DurableOperationGraphCodec.Fingerprint(captured.Inputs, captured.Graph) != expected) return new(DurablePlanStatus.PlanStale);
                RetainedWorkloadObservation.RequireMatch(observed, owner, captured.Inputs, captured.Graph);
            }
            return await StorePlanAsync(db, change, captured.Inputs, captured.Graph, internalEffects: true, actor, null, token);
        }
        catch (Exception error) when (error is InvalidDataException or WorkloadUpdateRefusedException or ArgumentException or System.Text.Json.JsonException)
        { return new(DurablePlanStatus.PlanInputUnavailable); }
    }

    internal Task<RetainedWorkloadObservation?> ObserveRetainedWorkloadsAsync(DurablePlanningInputs inputs, DurableOperationGraph graph,
        IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token) =>
        RetainedWorkloadObservation.ObserveAsync(contexts, inputs, graph, handlers, _codecs, accepted: false, token);

    internal async Task<(DurablePlanningInputs Inputs, DurableOperationGraph Graph)> CaptureCorrectiveAsync(ManifestCatalogDbContext db,
        DeploymentPlanningProposal change, ApplicationDeploymentRow owner, IReadOnlyList<IInternalActionHandler> handlers, CancellationToken token)
    {
        var intent = change.CorrectiveIntent ?? throw new InvalidDataException("Explicit corrective intent required.");
        if (intent.Deployment.ToString() != owner.Id.ToString() || intent.ExpectedIncompleteDesiredGeneration.Value != owner.DesiredGeneration ||
            owner.AppliedGeneration >= owner.DesiredGeneration || change.ExpectedAbsence || change.ExpectedGeneration != owner.DesiredGeneration)
            throw new InvalidDataException("Exact incomplete desired generation required.");
        // Catalog capture only: this shared lock freezes publication writers, not an executor handoff.
        // No execution authority is granted here. The accepting caller owns the
        // deployment-wide gate, locked recapture and atomic desired-owner CAS.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT id FROM application_deployments WHERE id = {owner.Id} FOR SHARE", token);
        if (await db.WorkloadMaintenanceMembers.AsNoTracking().AnyAsync(row => row.DeploymentId == owner.Id && row.ActiveHold, token))
            throw new InvalidDataException("Active Workload maintenance hold blocks corrective replacement.");
        var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.DeploymentId == owner.Id && x.Generation == owner.DesiredGeneration, token);
        source = await InternalGenerationAuthority.RequireStageAsync(db, source, token);
        await InternalGenerationAuthority.RequireCurrentStageRightsAsync(db, source, token);
        if (await db.GenerationStageCheckpoints.AnyAsync(x => x.DeploymentId == owner.Id && x.Generation == source.Generation &&
                (x.Stage == "RetirementStarted" || x.Stage == "RetirementCompleted"), token) ||
            await db.DurableOperations.AnyAsync(x => x.DeploymentId == owner.Id && x.Generation == source.Generation &&
                (x.State == "Preparing" || x.State == "Dispatching" || x.State == "NeedsAttention"), token))
            throw new InvalidDataException("Unresolved dispatch or retirement blocks correction.");
        var proof = await DurableAggregateCompletion.ReadAsync(db, source, token, true) ?? throw new InvalidDataException("ResourcesReady required.");
        var metadata = await DurableAggregateCompletion.InspectMetadataAsync(db, owner.Id, source.Generation, outputContracts ?? [], _codecs, token, admission, internalResourceStage: true);
        if (metadata is null || !await DurableAggregateCompletion.CheckCredentialMetadataAsync(db, metadata, token)) throw new InvalidDataException("Current Resource authority required.");
        var previous = source.Inputs();
        var currentGraph = DurableOperationGraphCodec.Decode(source.GraphJson);
        if (!SupportsRendering(previous.Configuration!)) throw new InvalidDataException("Frozen renderer support unavailable.");
        var revision = ManifestRevisionRef.Create(ApplicationRecordId.Parse(change.ApplicationRecordId.ToString()), ManifestRevisionNumber.Create(change.RevisionNumber));
        var target = await revisions.FindAsync(revision, token) ?? throw new InvalidDataException("Target revision unavailable.");
        var resourceProviders = target.Declaration.Spec.Resources.Count == 0 ? [] : (await CaptureResourceProvidersAsync(db, target.Declaration, previous.Environment, token)).Resources;
        var providers = await CaptureInternalProvidersAsync(db, target.Declaration, previous.Environment, resourceProviders, token);
        if (!await ValidateInternalProvidersAsync(db, previous, token)) throw new InvalidDataException("Current exact Provider authority unavailable.");
        var exports = await CaptureExportsAsync(db, previous.Environment, target.Declaration, token)
            ?? throw new InvalidDataException("Current Application export authority unavailable.");
        var configuration = await ConfigurationPlanningCapture.CaptureAsync(db, new(previous.Environment, previous.EnvironmentKey), revision,
            target.Declaration, token, _rendering, previous.Configuration!.RenderPins, exports: exports);
        var inputs = new DurablePlanningInputs(previous.Environment, previous.EnvironmentKey, revision, providers)
        { Configuration = configuration.Snapshot ?? throw new InvalidDataException("Target configuration unavailable."), Acquisitions = previous.Acquisitions };
        if (previous.Revision == inputs.Revision && previous.Configuration.Equals(inputs.Configuration) && previous.Providers.Equals(inputs.Providers))
            throw new InvalidDataException("Unchanged desired input must resume its generation.");
        var oldVersion = await db.Revisions.AsNoTracking().Where(x => x.ApplicationRecordId == source.ApplicationRecordId && x.LocalRevisionNumber == source.RevisionNumber).Select(x => x.ApplicationVersion).SingleAsync(token);
        var selected = await SelectInternalDocumentsAsync(db, inputs, target.ApplicationVersion.Value, handlers, token,
            currentGraph.WorkloadUpdate?.Document.Applied?.Kind == WorkloadAppliedBaselineKind.Workload ? currentGraph : null, source);
        if (!selected.Keys.ToHashSet().SetEquals(previous.Providers.Entries.Keys.OfType<ProviderInput.Workload>()))
            throw new InvalidDataException("Corrective Workload identity set changed.");
        var stable = await db.ManagedWorkloads.AsNoTracking().Where(x => x.DeploymentId == owner.Id).OrderBy(x => x.Component).ThenBy(x => x.Workload).Take(513).ToArrayAsync(token);
        var objects = await db.OwnedObjects.AsNoTracking().Where(x => x.DeploymentId == owner.Id).OrderBy(x => x.ManagedWorkloadId).ThenBy(x => x.Role).Take(1025).ToArrayAsync(token);
        var states = await db.ManagedObjectStates.AsNoTracking().Where(x => x.DeploymentId == owner.Id).OrderBy(x => x.ManagedWorkloadId).ThenBy(x => x.Role).Take(1025).ToArrayAsync(token);
        var physicalObjects = objects.Select(row => new WorkloadUpdateObject(row.ManagedWorkloadId, row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId))
            .Concat(states.Select(row => new WorkloadUpdateObject(row.ManagedWorkloadId, "Current/" + row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId))).ToArray();
        var updateBaseline = currentGraph.WorkloadUpdate?.Document;
        var inheritedTransition = currentGraph.IncompleteSupersession;
        WorkloadAppliedBaseline? resourceOnly = null;
        if (currentGraph.Retirement?.Document is { Shape: "ResourceBaseline" } initialResource)
        {
            resourceOnly = await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, token);
            if (resourceOnly is null || initialResource.ResourceOnly != resourceOnly || currentGraph.Baseline?.Generation != resourceOnly.Generation ||
                currentGraph.Baseline.Fingerprint != resourceOnly.Fingerprint)
                throw new InvalidDataException("Exact prior Resource-only baseline differs.");
        }
        else if (updateBaseline?.Applied is { Kind: WorkloadAppliedBaselineKind.ResourceOnly } priorResourceOnly)
        {
            resourceOnly = await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, token);
            if (resourceOnly != priorResourceOnly) throw new InvalidDataException("Exact inherited Resource-only baseline differs.");
        }
        WorkloadHandoffBoundary? handoff = null;
        if (inheritedTransition is not null)
        {
            if (owner.AppliedGeneration != updateBaseline!.Applied?.Generation)
                throw new InvalidDataException("Current incomplete transition Applied authority differs.");
            var undispatched = await UnusedWorkloadReplacement.HasUndispatchedIntermediateAsync(db, owner.Id, source.Generation, token);
            if (!undispatched) handoff = await UnusedWorkloadReplacement.CaptureHandoffAsync(db, source, token);
        }
        AppliedMemberFacts.AppliedRoster? appliedRoster = null;
        AppliedResourceState? appliedState = null;
        if (updateBaseline is not null && inheritedTransition is null)
        {
            appliedState = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
            if (appliedState?.Roster is not { } roster || appliedState.Completion is not { } completion ||
                updateBaseline.Deployment != owner.Id || updateBaseline.BaselineGeneration != owner.AppliedGeneration ||
                updateBaseline.TargetGeneration != source.Generation || updateBaseline.Plan != appliedState.Source.PlanId ||
                updateBaseline.Fingerprint != appliedState.Source.Fingerprint || updateBaseline.Completion != completion.Id ||
                updateBaseline.CompletionHash != roster.Anchor.EvidenceFingerprint)
                throw new InvalidDataException("Exact prior Applied correction baseline required.");
            await InternalDurableActions.RequireMaintenanceBaselinesAsync(db, owner.Id, appliedState.Source.Generation, updateBaseline.Members, token);
            appliedRoster = roster;
            handoff = await UnusedWorkloadReplacement.CaptureHandoffAsync(db, source, token);
        }
        var initialTransition = resourceOnly is not null || owner.AppliedGeneration is null && (currentGraph.Retirement?.Document.Shape == "Initial" || inheritedTransition is not null);
        if (!initialTransition && appliedRoster is null && inheritedTransition is null)
            throw new InvalidDataException("Exact Workload transition authority unavailable.");
        var inheritedKeys = inheritedTransition is null ? [] : updateBaseline!.Members.Select(member =>
            (member.OriginGeneration ?? throw new InvalidDataException("Confirmed existing member origin unavailable."), member.Operation)).ToArray();
        var appliedPrimary = appliedRoster?.Facts.Where(fact => fact.Role == AppliedMemberFacts.PrimaryRole).ToDictionary(fact => fact.ManagedWorkloadId);
        var selectedTerminals = await AppliedMemberFacts.ReadSelectedActionsAsync(db, source.DeploymentId,
            inheritedKeys.Concat(appliedPrimary?.Values.Select(fact => (fact.FactGeneration, fact.OperationId)) ?? []).ToArray(), token);
        var retainedAcquisition = updateBaseline?.Applied?.Kind == WorkloadAppliedBaselineKind.Workload
            ? FrozenWorkloadDependencies(stable) : null;
        var retentionCandidates = new Dictionary<Guid, (IInternalActionHandler Handler, InternalActionContext Context, CompletedActionEvidence Terminal, bool SameDeployment)>();
        var confirmedMembers = new List<WorkloadUpdateMember>();
        var initialMembers = new List<PositiveNeverDispatchedInitial>();
        var significantInput = oldVersion != target.ApplicationVersion.Value;
        foreach (var subject in selected.Keys.OrderBy(x => x.Component.Value, StringComparer.Ordinal).ThenBy(x => x.Id.Value, StringComparer.Ordinal))
        {
            var exact = previous.Providers.Entries[subject];
            var providerId = Guid.Parse(exact.Instance.ToString());
            var providerInstance = await db.ProviderInstances.AsNoTracking().SingleAsync(x => x.Id == providerId, token);
            var exactRevision = await db.ProviderConfigurationRevisions.AsNoTracking().SingleAsync(x => x.ProviderInstanceId == providerInstance.Id && x.RevisionNumber == exact.Configuration.Value, token);
            var candidates = handlers.Where(x => x is IInternalWorkloadCorrectionPlanner && !x.UpdatesObject && x.AdoptionEffectRole is null &&
                x.Contract.Subject == previous.Providers.Declaration.Spec.Components[subject.Component].Workloads[subject.Id].Type.Value &&
                x.Contract.Implementation == exact.Implementation.Value && x.Contract.ProviderKind == providerInstance.ProviderKindId &&
                x.Contract.Configuration == exactRevision.ConfigurationShapeId).ToArray();
            if (candidates is not [var handler]) throw new InvalidDataException("Exact corrective planning support unavailable.");
            if (handler is not IInternalReadinessHandler || handler is not IInternalRecipientObserver)
                throw new InvalidDataException("Complete corrective CREATE continuation unavailable.");
            var retainedAdoption = retainedAcquisition?.RequireMember(subject).Member;
            var image = ((IInternalWorkloadCorrectionPlanner)handler).CaptureCorrection(previous, oldVersion, inputs, target.ApplicationVersion.Value, subject, retainedAdoption);
            significantInput |= image.PreviousImage != image.TargetImage || image.Replicas is not null || image.MinReadySeconds is not null || image.RolloutSeconds is not null || image.Document is not null || image.Selection is not null;
            var document = image.Document;
            if (document is not null && (document.Component != subject.Component.Value || document.Workload != subject.Id.Value))
                image = image with { Document = null };
            var selection = image.Selection;
            if (selection is not null && (selection.Component != subject.Component.Value || selection.Workload != subject.Id.Value))
                image = image with { Selection = null };
            var managed = stable.SingleOrDefault(x => x.Component == subject.Component.Value && x.Workload == subject.Id.Value);
            var inheritedConfirmed = inheritedTransition is null ? null : updateBaseline!.Members.SingleOrDefault(item => item.Component == subject.Component.Value && item.Workload == subject.Id.Value);
            var inheritedInitial = inheritedTransition?.InitialMembers.SingleOrDefault(item => item.Component == subject.Component.Value && item.Workload == subject.Id.Value);
            if (inheritedTransition is not null && ((inheritedConfirmed is null) == (inheritedInitial is null)))
                throw new InvalidDataException("Exact inherited initial member unavailable.");
            var currentTarget = new WorkloadInitialOriginTarget("Workload/" + subject.Component.Value + "/" + subject.Id.Value,
                handler.Contract.Subject, providerId, exact.Configuration.Value, ResourcesReadyCheckpointCodec.Hash(InternalPlacementInput.Decode(exact.Placement!).Declaration.Payload));
            var initialTarget = inheritedTransition is not null ? inheritedConfirmed?.ConfirmedExisting?.InitialTarget ?? inheritedInitial?.InitialTarget :
                initialTransition ? WorkloadInitialOriginTarget.From(currentGraph.Retirement!.Document.Targets.Single(item =>
                    item.Subject == currentTarget.Subject)) : appliedRoster is not null ? currentTarget : null;
            if (initialTarget != currentTarget)
                throw new InvalidDataException("Initial member target pin differs.");
            var currentActions = db.ActionIntents.AsNoTracking().Where(x => x.DeploymentId == owner.Id && x.Generation == source.Generation && x.SubjectKind == "Workload" && x.Component == subject.Component.Value && x.LocalId == subject.Id.Value && x.OutputContract == handler.Contract.OutputContract);
            var history = await currentActions.OrderBy(x => x.OperationId).Take(257).ToArrayAsync(token);
            if (history.Length > 256) throw new InvalidDataException("Current member action bound exceeded.");
            var current = history.SingleOrDefault(x => x.Generation == source.Generation && x.ActionContract == handler.Contract.Action);
            var confirmed = new List<(DurableActionIntentRow Intent, DurableOperationRow Operation, OperationOutputRow Output)>();
            foreach (var action in history)
            {
                var operation = await db.DurableOperations.AsNoTracking().SingleAsync(x => x.DeploymentId == owner.Id && x.Generation == action.Generation && x.OperationId == action.OperationId, token);
                var output = await db.OperationOutputs.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == owner.Id && x.Generation == action.Generation && x.OperationId == action.OperationId, token);
                if (operation.State == "Succeeded" && output is not null) confirmed.Add((action, operation, output));
                else if (operation.State != "Pending" || operation.AttemptNumber != 0 || operation.CurrentAttemptId is not null || operation.DispatchedAt is not null || output is not null ||
                    await db.DurableOperationAttempts.AnyAsync(x => x.DeploymentId == owner.Id && x.Generation == action.Generation && x.OperationId == action.OperationId, token))
                    throw new InvalidDataException("Unproven member outcome blocks correction.");
            }
            CompletedActionEvidence? retainedTerminal = null;
            if (inheritedConfirmed is not null)
            {
                if (managed?.Id != inheritedConfirmed.ManagedIdentity || managed.TargetContract != inheritedConfirmed.TargetContract ||
                    managed.TargetFormat != inheritedConfirmed.TargetFormat || managed.TargetPayload != inheritedConfirmed.TargetPayload)
                    throw new InvalidDataException("Exact inherited confirmed target differs.");
                var inheritedTerminal = AppliedMemberFacts.RequireConfirmedExisting(source, previous, inheritedConfirmed, inheritedConfirmed.OriginGeneration!.Value,
                    inheritedConfirmed.ConfirmedExisting!.OriginFingerprint ?? inheritedTransition!.CheckpointFingerprint, handler.Contract.OutputContract,
                    selectedTerminals[(inheritedConfirmed.OriginGeneration.Value, inheritedConfirmed.Operation)]);
                if (confirmed.Count == 0)
                {
                    retainedTerminal = inheritedTerminal;
                    confirmed.Add((inheritedTerminal.Intent, inheritedTerminal.Operation, inheritedTerminal.Output));
                }
                else if (confirmed.Count != 1 || states.SingleOrDefault(item => item.ManagedWorkloadId == managed.Id &&
                    item.Generation == source.Generation && item.OperationId == confirmed[0].Intent.OperationId) is not { } currentState ||
                    currentState.OriginGeneration != inheritedTerminal.Intent.Generation || currentState.OriginOperation != inheritedTerminal.Intent.OperationId)
                    throw new InvalidDataException("Current confirmed physical predecessor differs.");
            }
            if (appliedRoster is not null)
            {
                var member = updateBaseline!.Members.SingleOrDefault(item => item.Component == subject.Component.Value &&
                    item.Workload == subject.Id.Value && item.ManagedIdentity == managed?.Id);
                var fact = managed is not null ? appliedPrimary!.GetValueOrDefault(managed.Id) : null;
                if (member is null || fact is null || fact.Retired || fact.FactGeneration != (member.OriginGeneration ?? updateBaseline.BaselineGeneration) ||
                    fact.OperationId != member.Operation || fact.AttemptId != member.Attempt || fact.ConfirmationId != member.Observation ||
                    managed!.TargetContract != member.TargetContract || managed.TargetFormat != member.TargetFormat || managed.TargetPayload != member.TargetPayload)
                    throw new InvalidDataException("Exact prior Applied member proof required.");
                var appliedTerminal = selectedTerminals[(fact.FactGeneration, fact.OperationId)];
                AppliedMemberFacts.RequireFact(fact, appliedTerminal);
                if (confirmed.Count == 0)
                {
                    retainedTerminal = appliedTerminal;
                    confirmed.Add((appliedTerminal.Intent, appliedTerminal.Operation, appliedTerminal.Output));
                }
                else if (confirmed.Count != 1 || states.SingleOrDefault(item => item.ManagedWorkloadId == managed.Id &&
                    item.Generation == source.Generation && item.OperationId == confirmed[0].Intent.OperationId) is not { } currentState ||
                    currentState.OriginGeneration != fact.FactGeneration || currentState.OriginOperation != fact.OperationId)
                    throw new InvalidDataException("Current confirmed Applied physical predecessor differs.");
            }
            if (confirmed.Count > 0)
            {
                var updateHandlers = handlers.Where(x => x.UpdatesObject && x.Contract.Subject == handler.Contract.Subject &&
                    x.Contract.ProviderKind == handler.Contract.ProviderKind && x.Contract.Configuration == handler.Contract.Configuration &&
                    x.Contract.Implementation == handler.Contract.Implementation && x.Contract.OutputContract == handler.Contract.OutputContract).ToArray();
                if (updateHandlers is not [var updateHandler] || updateHandler is not IInternalReadinessHandler || updateHandler is not IInternalRecipientObserver ||
                    updateHandler is not IInternalWorkloadUpdatePlanner || updateHandler is not IInternalWorkloadCorrectionPlanner)
                    throw new InvalidDataException("Complete corrective UPDATE continuation unavailable.");
                var last = confirmed[^1];
                if (managed is null || last.Intent.ManagedIdentity != managed.Id || last.Operation.CurrentAttemptId is null || last.Output.Contract != last.Intent.OutputContract ||
                    managed.EnvironmentId != source.EnvironmentRecordId || managed.ApplicationId != source.ApplicationRecordId || managed.ProviderId.ToString() != exact.Instance.ToString())
                    throw new InvalidDataException("Confirmed owned member proof unavailable.");
                if (confirmed.Count != 1 || last.Intent.Component != subject.Component.Value || last.Intent.LocalId != subject.Id.Value ||
                    last.Intent.SubjectKind != "Workload" || last.Intent.ProviderId != providerId ||
                    last.Intent.ConfigurationRevision != exact.Configuration.Value || last.Intent.SubjectContract != handler.Contract.Subject ||
                    last.Intent.ProviderKind != handler.Contract.ProviderKind || last.Intent.ConfigurationContract != handler.Contract.Configuration ||
                    last.Intent.Implementation != handler.Contract.Implementation || last.Intent.OutputContract != handler.Contract.OutputContract ||
                    last.Intent.InputFormat != handler.Contract.InputFormat || last.Intent.ActionMember.Length != 0 ||
                    retainedTerminal is null && last.Intent.ActionContract != handler.Contract.Action && last.Intent.ActionContract != updateHandler.Contract.Action)
                    throw new InvalidDataException("Exact selected corrective terminal member required.");
                var terminal = retainedTerminal ?? await AppliedMemberFacts.ReadActionAsync(db, owner.Id, last.Intent.Generation, last.Intent.OperationId,
                    managed.Id, handler.Contract.OutputContract, token);
                var physical = new CorrectivePhysicalWorkloadFact(new(ApplicationDeploymentId.Parse(owner.Id.ToString()),
                    DeploymentGeneration.Create(last.Intent.Generation), OperationId.Create(last.Intent.OperationId)), managed.Id,
                    last.Intent.Marker, terminal.Intent.Payload, terminal.Output.Payload);
                var original = last.Intent.ActionContract == handler.Contract.Action ? handler : updateHandler;
                var priorApplied = retainedTerminal is not null && appliedState is not null;
                if (priorApplied)
                {
                    var originalContract = new InternalActionContract(last.Intent.SubjectContract, last.Intent.ProviderKind, last.Intent.ConfigurationContract,
                        last.Intent.Implementation, last.Intent.ActionContract, last.Intent.InputFormat, last.Intent.OutputContract);
                    var registered = handlers.Where(candidate => candidate.Contract == originalContract && candidate is IInternalWorkloadCorrectionPlanner &&
                        candidate is IInternalWorkloadUpdatePlanner).ToArray();
                    if (registered is not [var exactOriginal]) throw new InvalidDataException("Exact retained Applied adapter unavailable.");
                    original = exactOriginal;
                }
                else if (last.Intent.ActionContract != original.Contract.Action)
                    throw new InvalidDataException("Exact confirmed adapter unavailable.");
                var maintenance = updateBaseline?.Members.SingleOrDefault(item => item.ManagedIdentity == managed.Id)?.Maintenance;
                if (maintenance is not null && (maintenance.StopReference is not null || maintenance.EffectiveReplicas == 0 || image.Replicas is not null))
                    throw new InvalidDataException("Superseding update requires an unchanged positive maintenance baseline.");
                var actualInputs = priorApplied ? appliedState!.Inputs : previous;
                var actualVersion = priorApplied ? await db.Revisions.AsNoTracking().Where(row => row.ApplicationRecordId == appliedState!.Source.ApplicationRecordId &&
                    row.LocalRevisionNumber == appliedState.Source.RevisionNumber).Select(row => row.ApplicationVersion).SingleAsync(token) : oldVersion;
                var actual = new InternalActionContext(physical.Operation, actualInputs, subject, actualInputs.Providers.Entries[subject],
                    PreparedConfiguration(providerInstance.ProviderKindId, exactRevision), actualVersion, physical.Marker,
                    managed.Id, InternalPlacementInput.Decode(exact.Placement!).Declaration)
                {
                    RetainedAdoption = retainedAdoption,
                    MaintenanceTarget = maintenance,
                    ConfirmedFact = priorApplied
                        ? await AppliedMemberFacts.PrimaryFactAsync(db, appliedState!.Source, physical.Operation, terminal, appliedState.Graph.WorkloadUpdate?.Document, token)
                        : new(physical.Operation, managed.Id, physical.Marker, physical.Intent, physical.Receipt)
                };
                var adapter = (IInternalWorkloadCorrectionPlanner)original;
                var captured = adapter.CapturePhysicalCorrection(actual, inputs, target.ApplicationVersion.Value, physical, document, selection);
                if (inheritedConfirmed is not null && (inheritedConfirmed.ConfirmedExisting!.Confirmation.Identity != captured.Confirmation.Identity ||
                    retainedTerminal is not null && inheritedConfirmed.ConfirmedExisting.Confirmation != captured.Confirmation ||
                    inheritedConfirmed.ConfirmedExisting.Role != captured.Object?.Role || inheritedConfirmed.ConfirmedExisting.Format != captured.Object?.Format))
                    throw new InvalidDataException("Retained corrective physical confirmation differs.");
                AppliedMemberFacts.RequireCorrectivePhysicalMember(physicalObjects, managed.Id, terminal, captured.Object);
                if (captured.Object is not null && captured.Object.Contract != terminal.Output.Contract)
                    throw new InvalidDataException("Confirmed physical object contract differs.");
                var currentState = states.SingleOrDefault(item => item.ManagedWorkloadId == managed.Id && item.Generation == terminal.Intent.Generation && item.OperationId == terminal.Intent.OperationId);
                if (last.Intent.ActionContract == updateHandler.Contract.Action && currentState is null || last.Intent.ActionContract == handler.Contract.Action && currentState is not null)
                    throw new InvalidDataException("Confirmed physical member action differs.");
                if (priorApplied && currentGraph.ReusedResources.Count == 0 && previous.Acquisitions.Resources.SequenceEqual(inputs.Acquisitions.Resources))
                {
                    var actualDelta = adapter.CaptureCorrection(actualInputs, actualVersion, inputs, target.ApplicationVersion.Value, subject, retainedAdoption);
                    var sameDeployment = actualDelta.PreviousImage == actualDelta.TargetImage && actualDelta.Replicas is null &&
                        actualDelta.MinReadySeconds is null && actualDelta.RolloutSeconds is null && actualDelta.Document is null && actualDelta.Selection is null;
                    retentionCandidates.Add(managed.Id, (original, actual, terminal, sameDeployment));
                }
                confirmedMembers.Add(new(subject.Component.Value, subject.Id.Value, managed.Id, managed.TargetContract, managed.TargetFormat, managed.TargetPayload,
                    terminal.Intent.OperationId, terminal.Attempt.AttemptId, terminal.Confirmation?.Id, captured.Delta, selected[subject].Select(item => item.Value).Order(StringComparer.Ordinal).ToArray())
                {
                    OriginGeneration = terminal.Intent.Generation,
                    Maintenance = maintenance,
                    ConfirmedExisting = new(ResourcesReadyCheckpointCodec.Hash(terminal.Intent.Payload), ResourcesReadyCheckpointCodec.Hash(terminal.Output.Payload),
                        captured.Confirmation, terminal.Intent.ActionContract, captured.Object?.Role, terminal.Output.Contract, captured.Object?.Format,
                        currentState?.OriginGeneration, currentState?.OriginOperation, image, initialTarget,
                        terminal.Intent.Generation == proof.Generation ? null : terminal.Intent.InputFingerprint)
                });
            }
            else
            {
                // Positive accepted initial target or the current accepted correction obligation.
                if (inheritedInitial is null && !HasOriginalInitialTarget(source, subject) ||
                    inheritedInitial is not null && (inheritedInitial.ManagedIdentity != managed?.Id || inheritedInitial.Action != handler.Contract.Action || inheritedInitial.OutputContract != handler.Contract.OutputContract) ||
                    managed is not null && objects.Any(x => x.ManagedWorkloadId == managed.Id && !db.RuntimeIdentityBindings.Any(b => b.ManagedWorkloadId == x.ManagedWorkloadId && b.Role == x.Role)) || managed is not null && states.Any(x => x.ManagedWorkloadId == managed.Id))
                    throw new InvalidDataException("Pending initial creation is not proven.");
                if (!initialTransition) throw new InvalidDataException("Initial CREATE cannot be inferred from prior Applied.");
                initialMembers.Add(new(subject.Component.Value, subject.Id.Value, handler.Contract.Action, handler.Contract.OutputContract, managed?.Id,
                        inheritedInitial?.AdmittedGeneration ?? current?.Generation, inheritedInitial?.Operation ?? current?.OperationId,
                        inheritedInitial?.IntentHash ?? (current is null ? null : ResourcesReadyCheckpointCodec.Hash(current.Payload)), image,
                        selected[subject].Select(item => item.Value).Order(StringComparer.Ordinal).ToArray(), initialTarget!));
            }
        }
        if (!significantInput) throw new InvalidDataException("Unchanged desired input must resume its generation.");
        if (confirmedMembers.Count + initialMembers.Count != selected.Count || selected.Count == 0 ||
            stable.Any(x => !confirmedMembers.Any(m => m.ManagedIdentity == x.Id) && !initialMembers.Any(m => m.ManagedIdentity == x.Id))) throw new InvalidDataException("Unexplained managed member.");
        var ids = stable.Select(x => x.Id).ToArray();
        var bindings = await db.RuntimeIdentityBindings.AsNoTracking().Where(x => ids.Contains(x.ManagedWorkloadId)).OrderBy(x => x.Id).Take(513).ToArrayAsync(token);
        if (bindings.Any(x => x.Status != "Prepared")) throw new InvalidDataException("Revoked runtime identity cannot be revived.");
        var permissions = await db.RuntimeConfigurationPermissions.AsNoTracking().Where(x => bindings.Select(b => b.Id).Contains(x.BindingId)).OrderBy(x => x.Id).Take(1025).ToArrayAsync(token);
        var publications = new List<WorkloadUpdatePublication>();
        foreach (var permission in permissions)
        {
            var receipt = await db.RuntimePublicationReceipts.AsNoTracking().SingleOrDefaultAsync(x => x.RequestKey == permission.LastRequest, token)
                ?? throw new InvalidDataException("Publication receipt unavailable.");
            var confirmed = InternalRuntimePublication.ReadReceipt(receipt);
            if (inheritedTransition is not null && handoff is null && RuntimePublicationCodec.Origin(permission.OriginPayload).Generation >= source.Generation ||
                confirmed.After != InternalRuntimePublication.PermissionState(permission) ||
                confirmed.Outcome != (permission.Status == "Published" ? RuntimePublicationOutcome.Published : RuntimePublicationOutcome.Revoked))
                throw new InvalidDataException("Corrective publication terminal evidence differs.");
            if (permission.Status == "Published")
                publications.Add(new(permission.Id, permission.BindingId, permission.RevisionId, permission.ConcurrencyToken,
                    bindings.Single(binding => binding.Id == permission.BindingId).ConcurrencyToken, permission.LastRequest, receipt.Id, ResourcesReadyCheckpointCodec.Hash(receipt.Payload),
                    ResourcesReadyCheckpointCodec.Hash(permission.OriginPayload)));
            else if (permission.Status != "Revoked") throw new InvalidDataException("Corrective publication state differs.");
        }
        var retainedPublications = new List<WorkloadUpdatePublication>();
        if (retentionCandidates.Count != 0)
        {
            var priorPublications = appliedState!.Completion!.Publications.Select(item => new WorkloadUpdatePublication(item.Permission, item.Binding,
                item.Revision, item.PermissionToken, item.BindingToken, item.Request, item.Receipt, item.ReceiptHash))
                .Concat(appliedState.Graph.WorkloadUpdate?.Document.RetainedPublications ?? []).ToArray();
            for (var index = 0; index < confirmedMembers.Count; index++)
            {
                var member = confirmedMembers[index];
                if (!retentionCandidates.TryGetValue(member.ManagedIdentity, out var candidate)) continue;
                var subject = (ProviderInput.Workload)candidate.Context.Subject;
                var documents = selected[subject];
                if (!candidate.Handler.PreparationDocuments(candidate.Context).ToHashSet().SetEquals(documents) ||
                    !appliedState.Inputs.Configuration!.SameDocuments(inputs.Configuration!, subject.Component, documents, _rendering)) continue;
                var retainsDelivery = false;
                if (documents.Count != 0)
                {
                    var binding = bindings.SingleOrDefault(item => item.ManagedWorkloadId == member.ManagedIdentity)
                        ?? throw new InvalidDataException("Retained delivery binding unavailable.");
                    var identity = objects.SingleOrDefault(item => item.ManagedWorkloadId == member.ManagedIdentity && item.Role == binding.Role)
                        ?? throw new InvalidDataException("Retained delivery identity unavailable.");
                    var prior = priorPublications.Where(item => item.Binding == binding.Id).ToArray();
                    var current = publications.Where(item => item.Binding == binding.Id).ToArray();
                    if (current.Length != prior.Length || !prior.All(item => current.Any(actual => actual == item ||
                        item.OriginHash is null && (actual with { OriginHash = null }) == item)))
                        throw new InvalidDataException("Exact retained delivery publication inventory differs.");
                    var runtime = await InternalRuntimePublication.RetainedRuntimeAsync(db, appliedState.Source,
                        stable.Single(item => item.Id == member.ManagedIdentity), binding, identity, current, documents, token);
                    if (((IInternalWorkloadUpdatePlanner)candidate.Handler).CanRetainDelivery(candidate.Context, inputs, target.ApplicationVersion.Value,
                        candidate.Terminal.Output.Payload, runtime))
                    {
                        await RequireRetainedDeliveryInputsAsync(db, binding, current, inputs.Configuration!, token);
                        retainedPublications.AddRange(current);
                        retainsDelivery = true;
                    }
                }
                var retainsDeployment = candidate.SameDeployment && (documents.Count == 0 || retainsDelivery);
                if (retainsDeployment || retainsDelivery)
                    confirmedMembers[index] = member with
                    {
                        RetainsDeployment = retainsDeployment,
                        WrittenScaleSuperseded = retainsDeployment && candidate.Context.ConfirmedFact!.WrittenScaleSuperseded,
                        RetainedReplicas = retainsDeployment ? candidate.Context.ConfirmedFact!.RetainedReplicas : null,
                        RetainedMaintenanceRequest = retainsDeployment ? candidate.Context.ConfirmedFact!.Maintenance?.Request : null,
                        RetainsDelivery = retainsDelivery && !retainsDeployment,
                        PrepareDocuments = []
                    };
            }
        }
        var inheritedPreparations = inheritedTransition?.Preparations ?? [];
        var liveRevisions = publications.Select(item => item.Revision).ToHashSet();
        var selectedRevisions = liveRevisions.Concat(inheritedPreparations.Select(item => item.Revision)).Distinct().ToArray();
        var preparations = await db.WorkloadConfigurationRecipients.AsNoTracking().Where(row => row.DeploymentId == owner.Id &&
            (row.Generation == source.Generation || selectedRevisions.Contains(row.RevisionId)))
            .OrderBy(row => row.Generation).ThenBy(row => row.Component).ThenBy(row => row.Workload).ThenBy(row => row.Document).Take(2049).ToArrayAsync(token);
        var frozenPreparations = preparations.Select(row => new CorrectivePreparation(row.Generation, row.Component, row.Workload,
            row.Document, row.RevisionId, row.CheckpointId, row.InputFingerprint)).ToArray();
        if (preparations.Length > 2048 || inheritedPreparations.Any(item => !frozenPreparations.Contains(item)) ||
            frozenPreparations.Any(item => item.Generation > (owner.AppliedGeneration ?? 0) && item.Checkpoint != proof.Id ||
                item.Generation != source.Generation && !liveRevisions.Contains(item.Revision) && !inheritedPreparations.Contains(item)))
            throw new InvalidDataException("Exact unresolved corrective preparation inventory differs.");
        var directOrdinary = (currentGraph.WorkloadUpdate is not null || resourceOnly is not null) && ResourceContinuity.IsOrdinaryResourceUpdate(currentGraph);
        if (directOrdinary && (proof.Resources.Count != currentGraph.ReusedResources.Count ||
            proof.Resources.Any(resource => resource.Retained || resource.Reintroduced)))
            throw new InvalidDataException("Current ordinary corrective Resource membership differs.");
        var useDirectEvidence = directOrdinary || currentGraph.HasIncompleteSupersession;
        var reuse = new List<ResourceReuse>();
        foreach (var resource in proof.Resources)
        {
            var managed = await db.CurrentResourceManagement.AsNoTracking().SingleOrDefaultAsync(x => x.Id == resource.ManagementId && x.Deployment == owner.Id, token)
                ?? throw new InvalidDataException("Original Resource management unavailable.");
            if (managed.Environment != source.EnvironmentRecordId || managed.Application != source.ApplicationRecordId)
                throw new InvalidDataException("Current corrective Resource scope differs.");
            var evidence = useDirectEvidence
                ? (await (await DirectResourceAdmission.ReadAsync(db, managed, token)).ReadTerminalAsync(db, resource, token))?.EvidenceFingerprint
                : await ResourceContinuity.CorrectiveEvidenceAsync(db, managed, proof, token);
            if (evidence is null || useDirectEvidence && !currentGraph.ReusedResources.Any(item =>
                item.ManagementId == managed.Id && item.Resource.Value == managed.Resource && item.SourceGeneration == managed.SourceGeneration &&
                item.EvidenceFingerprint == evidence)) throw new InvalidDataException("Original Resource evidence unavailable.");
            reuse.Add(new(ManifestLocalId.Create(resource.Resource), resource.ManagementId, resource.SourceGeneration, evidence));
        }
        var targetGraph = new DurableOperationGraph([], reuse, new(ApplicationDeploymentId.Parse(owner.Id.ToString()), source.Generation, source.Fingerprint))
        { Acquisitions = previous.Acquisitions };
        var checkpoint = await DurableAggregateCompletion.ReadExactResourceCheckpointAsync(db, proof, token)
            ?? throw new InvalidDataException("Exact original ResourcesReady checkpoint unavailable.");
        var selectedBindings = bindings.Select(item => new WorkloadUpdateBinding(item.Id, item.ManagedWorkloadId, item.ConcurrencyToken, item.Contract, item.Format, item.ValidationPayload)).ToArray();
        var unified = new WorkloadUpdateDocument(2, owner.Id, checked(source.Generation + 1), resourceOnly ?? (appliedRoster is not null || inheritedTransition is not null ? updateBaseline!.Applied : null), confirmedMembers.ToArray(), physicalObjects, selectedBindings, retainedPublications.ToArray(), publications.Except(retainedPublications).ToArray())
        {
            ReplacedDesiredGeneration = source.Generation,
            SupersededIncomplete = new(source.PlanId, source.Fingerprint, proof.Id, checkpoint.EvidenceFingerprint, proof.Generation, proof.InputFingerprint, initialMembers.ToArray(), frozenPreparations, handoff)
        };
        if (inheritedTransition is not null && handoff is null && (!unified.RetainedObjects.SequenceEqual(updateBaseline!.RetainedObjects) ||
            !unified.RetainedBindings.SequenceEqual(updateBaseline.RetainedBindings) || !unified.ObsoletePublications.SequenceEqual(updateBaseline.ObsoletePublications) ||
            !frozenPreparations.SequenceEqual(inheritedTransition.Preparations)))
            throw new InvalidDataException("Inherited incomplete obligations differ.");
        if (handoff is not null && (!await UnusedWorkloadReplacement.MatchesCurrentHandoffMembersAsync(db, source, handoff, confirmedMembers, initialMembers, token) ||
            !updateBaseline!.ObsoletePublications.All(item => unified.ObsoletePublications.Concat(unified.RetainedPublications).Any(actual => actual == item ||
                appliedRoster is not null && (actual with { OriginHash = null }) == item)) || !updateBaseline.RetainedBindings.All(unified.RetainedBindings.Contains)))
            throw new InvalidDataException("Current handoff member or outstanding obligation evidence differs.");
        return (inputs, targetGraph.WithWorkloadUpdate(new(unified)));
    }

    // CaptureCorrectiveAsync already verifies the exact current accepted stage.
    // The existing frozen obligation is positive authority for an undispatched
    // initial target, and the member's current effect checks are independent.
    private static bool HasOriginalInitialTarget(DeploymentGenerationRow source, ProviderInput.Workload subject)
    {
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        return graph.Retirement?.Document.Targets.Any(target => target.Subject == "Workload/" + subject.Component.Value + "/" + subject.Id.Value) == true;
    }
}
