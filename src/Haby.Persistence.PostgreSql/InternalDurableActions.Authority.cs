using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    internal sealed record Loaded(DurableActionIntentRow Intent, DurableOperationRow Operation,
        InternalActionContext Context, IInternalActionHandler Handler);
    private static ProviderInput Subject(DurableActionIntentRow row) => row.SubjectKind switch
    {
        "Workload" => new ProviderInput.Workload(ManifestLocalId.Create(row.Component), ManifestLocalId.Create(row.LocalId)),
        "Resource" when row.Component == "" => new ProviderInput.Resource(ManifestLocalId.Create(row.LocalId)),
        _ => throw new InvalidDataException("Invalid saved action subject.")
    };

    private async Task<(InternalActionContext Context, IInternalActionHandler Handler, WorkloadConfigurationCompletion? Configuration)> ContextAsync(ManifestCatalogDbContext db,
        DeploymentGenerationRow source, DurableOperationKey key, ProviderInput subject, string action, Guid marker, Guid managed, CancellationToken token, bool completedRead = false, bool joinFrozen = false,
        AdoptedPredecessors? predecessors = null, Guid? adoptionCheckpoint = null,
        IReadOnlyDictionary<string, string>? refreshedConfirmationReceipts = null, WorkloadSubmitInvocation? submission = null,
        IReadOnlyDictionary<string, string>? verifiedDependencies = null, SubmitDependencySource? dependencySource = null, string actionMember = "",
        DurableAggregateCompletion.VerifiedEmptyStage? verifiedStage = null)
    {
        var inputs = dependencySource?.Inputs ?? submission?.Inputs ?? source.Inputs();
        var stageGraph = dependencySource?.Graph ?? submission?.Graph ?? DurableOperationGraphCodec.Decode(source.GraphJson);
        var (context, handler) = await ReadActionContextPinsAsync(db, source, key, subject, action, marker, managed,
            inputs, stageGraph, token, joinFrozen, actionMember: actionMember);
        context = context with { ActionMember = actionMember };
        if (context.CompanionUpdate is not null) await RequireCompanionOriginAsync(db, source, context, token);
        context = await AdoptionContextAsync(db, source, stageGraph, context, handler, token, historical: completedRead, predecessors: predecessors, adoptionCheckpoint: adoptionCheckpoint, refreshedConfirmationReceipts: refreshedConfirmationReceipts,
            submission: submission, verifiedDependencies: verifiedDependencies, dependencySource: dependencySource);
        if (completedRead && handler.UpdatesObject && stageGraph.WorkloadUpdate is not null &&
            (stageGraph.WorkloadUpdate.Document.Release is not null ||
                PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(await db.ManagedWorkloads.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId).Take(513).ToArrayAsync(token)) is null) &&
            await db.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == source.DeploymentId && row.AppliedGeneration == source.Generation, token))
        {
            var roster = await AppliedMemberFacts.ReadRosterAsync(db, source, token);
            var fact = roster.Facts.Single(row => row.ManagedWorkloadId == managed && row.Role == AppliedMemberFacts.PrimaryRole);
            var verified = await AppliedMemberFacts.ReadActionAsync(db, fact, token);
            if (fact.FactGeneration != key.Generation.Value || fact.OperationId != key.OperationId.Value || verified.Intent.Marker != marker || verified.Intent.ActionContract != action)
                throw new InvalidDataException("Current confirmed Workload fact differs.");
            var primary = await AppliedMemberFacts.PrimaryFactAsync(db, source, key, verified, stageGraph.WorkloadUpdate.Document, token);
            context = context with { ConfirmedFact = primary };
            // Once Applied, the previous release roster no longer describes the installed dependencies.
            if (stageGraph.WorkloadUpdate.Document.Release is not null &&
                PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(roster.Managed)?.MemberFor(subject) is { } dependency)
            {
                context = context with { RetainedAdoption = dependency };
                if (handler is IInternalWorkloadUpdatePlanner planner && planner.UsesCompanionTransitions(context))
                {
                    var current = await PostgreSqlDurableDeploymentPlanner.ReadAppliedNamedCompanionsAsync(db, source, roster, context, null, token);
                    context = context with { ConfirmedFact = primary with { CurrentCompanions = current } };
                }
                else context = context with { AdoptionReceipts = await ReadLegacyDependencyReceiptsAsync(db, context, roster.Facts, token) };
            }
        }
        else
        {
            context = await UpdateContextAsync(db, source, context, handler, token, completedRead);
            if (handler is IInternalReadinessHandler && handler.UpdatesObject)
                context = await RetainedDeploymentDependenciesAsync(db, context, token, submission);
        }
        var runtime = await RuntimeContextAsync(db, source, context, handler, token, completedRead, verifiedStage);
        return (runtime.Context, handler, runtime.Configuration);
    }

    // These are current catalog rows, even when the generation and typed predecessor
    // proofs are already known. Confirmation reads them without rebuilding the action graph.
    internal Task<(InternalActionContext Context, IInternalActionHandler Handler)> ReadActionContextPinsAsync(
        ManifestCatalogDbContext db, DeploymentGenerationRow source, DurableOperationKey key, ProviderInput subject, string action,
        Guid marker, Guid managed, DurablePlanningInputs inputs, DurableOperationGraph stageGraph, CancellationToken token, bool joinFrozen,
        bool requireInstallation = false, string actionMember = "", ConfirmedWorkloadFact? confirmedIdentity = null, ConfirmedWorkloadFact? retainedPrimary = null) =>
        ReadActionContextPinsCoreAsync(handlers, typedCodecs, db, source, key, subject, action, marker, managed,
            inputs, stageGraph, token, joinFrozen, requireInstallation, actionMember, confirmedIdentity, retainedPrimary);

    private static async Task<(InternalActionContext Context, IInternalActionHandler Handler)> ReadActionContextPinsCoreAsync(
        IReadOnlyList<IInternalActionHandler> handlers, IReadOnlyList<IProviderConfigurationCodec> typedCodecs,
        ManifestCatalogDbContext db, DeploymentGenerationRow source, DurableOperationKey key, ProviderInput subject, string action,
        Guid marker, Guid managed, DurablePlanningInputs inputs, DurableOperationGraph stageGraph, CancellationToken token, bool joinFrozen,
        bool requireInstallation = false, string actionMember = "", ConfirmedWorkloadFact? confirmedIdentity = null, ConfirmedWorkloadFact? retainedPrimary = null)
    {
        if (!inputs.Providers.Entries.TryGetValue(subject, out var exact)) throw new InvalidDataException("Subject is not declared in this generation.");
        var contract = subject switch
        {
            ProviderInput.Workload w => inputs.Configuration!.Manifest.Spec.Components[w.Component].Workloads[w.Id].Type.Value,
            ProviderInput.Resource r => inputs.Configuration!.Manifest.Spec.Resources[r.Id].Type.Value,
            _ => throw new InvalidDataException("Subject contract unavailable.")
        };
        var provider = Guid.Parse(exact.Instance.ToString());
        var pinnedProvider = joinFrozen
            ? await ResourceProviderDispatch.ReadPinnedProviderAsync(db, provider, source.EnvironmentRecordId, exact.Configuration.Value, token)
            : null;
        var instance = (joinFrozen ? pinnedProvider?.Owner : await db.ProviderInstances.AsNoTracking().SingleOrDefaultAsync(
            x => x.Id == provider && x.EnvironmentRecordId == source.EnvironmentRecordId, token))
            ?? throw new InvalidDataException("Exact Provider owner unavailable.");
        var revision = (joinFrozen ? pinnedProvider?.Revision : await db.ProviderConfigurationRevisions.AsNoTracking().SingleOrDefaultAsync(
            x => x.ProviderInstanceId == provider && x.EnvironmentRecordId == source.EnvironmentRecordId && x.RevisionNumber == exact.Configuration.Value && x.IsSealed, token))
            ?? throw new InvalidDataException("Exact Provider revision unavailable.");
        if (revision.ImplementationId != exact.Implementation.Value) throw new InvalidDataException("Exact implementation mismatch.");
        // Exact handler selection precedes codec decode and all material reads.
        var matches = handlers.Where(x => x.Contract.Subject == contract && x.Contract.ProviderKind == instance.ProviderKindId &&
            x.Contract.Configuration == revision.ConfigurationShapeId && x.Contract.Implementation == revision.ImplementationId && x.Contract.Action == action).ToArray();
        if (matches is not [var handler]) throw new InvalidDataException("Exact action handler unavailable or ambiguous.");
        WorkloadAddition? addition = null;
        if (subject is ProviderInput.Workload added && stageGraph.WorkloadUpdate?.Document.Release?.Addition(added) is { } approved)
        {
            addition = approved;
            if (key.DeploymentId.ToString() != source.DeploymentId.ToString() || key.Generation.Value != source.Generation ||
                marker == Guid.Empty || managed == Guid.Empty || exact.Instance.ToString() != addition.Member.Provider.ToString() ||
                exact.Configuration.Value != addition.Member.Configuration ||
                addition.Member.Objects.Where(item => "effect-" + AdditionRequest(added, item.Role) == key.OperationId.Value)
                    .ToArray() is not [var selected] || WorkloadAdoptionAction.Member(selected.Role) != actionMember)
                throw new InvalidDataException("Action is outside the accepted addition.");
            addition.RequireHandler(selected.Role, handler);
        }
        var companion = addition is not null || actionMember.Length == 0 || subject is not ProviderInput.Workload companionSubject ? null : stageGraph.WorkloadUpdate?.Document.Members
            .Single(item => item.Component == companionSubject.Component.Value && item.Workload == companionSubject.Id.Value).CompanionUpdates?
            .SingleOrDefault(item => item.Member == actionMember);
        if (companion is not null && (handler.AdoptionEffectRole != WorkloadAdoptionAction.Kind(actionMember) || handler.UpdatesObject || handler.EstablishesIdentity))
            throw new InvalidDataException("Exact companion action handler unavailable.");
        var updatesObject = stageGraph.IncompleteSupersession is not null && subject is ProviderInput.Workload pendingSubject
            ? !handler.EstablishesIdentity && stageGraph.WorkloadUpdate!.Document.Members.Any(member => member.Component == pendingSubject.Component.Value && member.Workload == pendingSubject.Id.Value)
            : stageGraph.WorkloadUpdate is not null && addition is null;
        var exactIdentityRead = confirmedIdentity is not null && handler.EstablishesIdentity && confirmedIdentity.Operation == key &&
            confirmedIdentity.ManagedIdentity == managed && confirmedIdentity.Marker == marker;
        if (!handler.EstablishesIdentity && subject is ProviderInput.Workload initialSubject && stageGraph.IncompleteSupersession?.InitialMembers.SingleOrDefault(member =>
                member.Component == initialSubject.Component.Value && member.Workload == initialSubject.Id.Value) is { } initial &&
            (handler.Contract.Action != initial.Action || handler.Contract.OutputContract != initial.OutputContract))
            throw new InvalidDataException("Frozen initial action contract differs.");
        var retainedRead = retainedPrimary is not null && handler is IInternalWorkloadMaintenance &&
            retainedPrimary.Operation == key && retainedPrimary.ManagedIdentity == managed && retainedPrimary.Marker == marker &&
            key.Generation.Value < source.Generation && stageGraph.WorkloadUpdate?.Document.Members.Any(member =>
                member.RetainsDeployment && member.ManagedIdentity == managed && member.Operation == key.OperationId.Value) == true;
        if (updatesObject != handler.UpdatesObject && companion is null && !exactIdentityRead && !retainedRead)
            throw new InvalidDataException("Action is not authorized for this generation stage.");
        var readers = typedCodecs.Where(x => x.ProviderKindId == instance.ProviderKindId && x.ShapeId == revision.ConfigurationShapeId && x.PayloadFormatVersion == revision.PayloadFormatVersion).ToArray();
        if (readers is not [var codec]) throw new InvalidDataException("Exact action configuration codec unavailable.");
        var prepared = codec.Encode(codec.Decode(revision.PayloadJson));
        if (prepared.PayloadJson != revision.PayloadJson || prepared.ProviderKindId != instance.ProviderKindId || prepared.ShapeId != revision.ConfigurationShapeId ||
            prepared.ImplementationId != revision.ImplementationId || prepared.TargetIdentity.Value != instance.TargetIdentity || prepared.TargetIdentity.FormatVersion != instance.TargetFormatVersion)
            throw new InvalidDataException("Exact Provider configuration mismatch.");
        var refs = await db.ProviderRevisionSecretRefs.AsNoTracking().Where(x => x.ProviderInstanceId == provider && x.RevisionNumber == exact.Configuration.Value).ToArrayAsync(token);
        if (refs.Length != prepared.SecretReferences.Count || prepared.SecretReferences.Any(x => !refs.Any(r => r.Slot == x.Slot &&
            r.SecretId == Guid.Parse(x.Reference.SecretId.ToString()) && r.SecretVersionId == Guid.Parse(x.Reference.SecretVersionId.ToString()))))
            throw new InvalidDataException("Exact SecretRef metadata mismatch.");
        var inputSubject = subject switch { ProviderInput.Workload w => "Workload/" + w.Component.Value + "/" + w.Id.Value, ProviderInput.Resource r => "Resource/" + r.Id.Value, _ => throw new InvalidDataException() };
        if (!await db.InternalPlanInputs.AsNoTracking().AnyAsync(x => x.PlanId == source.PlanId && x.Subject == inputSubject && x.ProviderId == provider && x.ConfigurationRevision == exact.Configuration.Value, token))
            throw new InvalidDataException("Exact administrative input pin unavailable.");
        PlacementDeclaration? placement = null;
        if (exact.Placement is { } frozen)
        {
            var pin = InternalPlacementInput.Decode(frozen);
            var row = await db.PlacementRevisions.AsNoTracking().SingleOrDefaultAsync(x => x.Id == pin.Id && x.EnvironmentRecordId == source.EnvironmentRecordId && x.ProviderAlias == exact.Alias.Value, token);
            var logical = subject is ProviderInput.Workload w ? "Workload/" + w.Component.Value + "/" + w.Id.Value : throw new InvalidDataException("Placement subject mismatch.");
            if (row is null || row.Name != pin.Declaration.Name.Value || row.Revision != pin.Declaration.Revision || row.Contract != pin.Declaration.Contract ||
                row.FormatVersion != pin.Declaration.FormatVersion || row.Payload != pin.Declaration.Payload ||
                !await db.InternalPlanInputs.AsNoTracking().AnyAsync(x => x.PlanId == source.PlanId && x.Subject == logical && x.PlacementId == pin.Id, token))
                throw new InvalidDataException("Exact Placement mismatch.");
            placement = pin.Declaration;
        }
        var manifestRow = await db.Revisions.AsNoTracking().SingleAsync(x => x.ApplicationRecordId == source.ApplicationRecordId && x.LocalRevisionNumber == source.RevisionNumber, token);
        var installation = handler.RequiresInstallationIdentity
            ? await db.InstallationIdentities.AsNoTracking().Where(x => x.Singleton == 1).Select(x => x.Id).SingleOrDefaultAsync(token) : Guid.Empty;
        if (requireInstallation && handler.RequiresInstallationIdentity && installation == Guid.Empty)
            throw new InvalidDataException("Exact installation identity unavailable.");
        // Pure pre-acceptance shape validation has no installation authority; the final acceptance replaces this placeholder.
        var context = new InternalActionContext(key, inputs, subject, exact, prepared, manifestRow.ApplicationVersion, marker, managed, placement,
            installation == Guid.Empty && handler.RequiresInstallationIdentity ? managed : installation)
        { ActionMember = actionMember, CompanionUpdate = companion };
        return (context, handler);
    }

    internal enum OriginPurpose { CompleteConfiguration, AuthenticationIdentity, HistoricalRead }
    private Task<Loaded> LoadAsync(ManifestCatalogDbContext db, DurableOperationKey key, CancellationToken token,
        AdoptedPredecessors? predecessors = null) =>
        LoadProofAsync(db, key, OriginPurpose.CompleteConfiguration, token, predecessors);
    private Task<Loaded> LoadReadAsync(ManifestCatalogDbContext db, DurableOperationKey key, CancellationToken token) =>
        LoadProofAsync(db, key, OriginPurpose.HistoricalRead, token);
    private Task<Loaded> LoadAuthenticationIdentityAsync(ManifestCatalogDbContext db, DurableOperationKey key, CancellationToken token) =>
        LoadProofAsync(db, key, OriginPurpose.AuthenticationIdentity, token);

    private async Task<Loaded> LoadProofAsync(ManifestCatalogDbContext db, DurableOperationKey key, OriginPurpose purpose, CancellationToken token,
        AdoptedPredecessors? predecessors = null)
    {
        await db.Database.OpenConnectionAsync(token);
        try { return await LoadProofCoreAsync(db, key, purpose, token, predecessors); }
        finally { await db.Database.CloseConnectionAsync(); }
    }

    private async Task<Loaded> LoadProofCoreAsync(ManifestCatalogDbContext db, DurableOperationKey key, OriginPurpose purpose, CancellationToken token,
        AdoptedPredecessors? predecessors)
    {
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        var execution = DeploymentExecutionScope.Current;
        var currentExecutionLoad = purpose == OriginPurpose.CompleteConfiguration && execution is { Generation: 1 } &&
            execution.DeploymentId == deployment && execution.Generation == key.Generation.Value;
        var joinFrozen = currentExecutionLoad && execution?.ResourceHistory is not null;
        DurableActionIntentRow intent;
        DeploymentGenerationRow generation;
        DeploymentPlanCommitRow accepted;
        if (joinFrozen)
        {
            var linked = await (
                from action in db.ActionIntents.AsNoTracking()
                where action.DeploymentId == deployment && action.Generation == key.Generation.Value && action.OperationId == key.OperationId.Value
                join source in db.DeploymentGenerations.AsNoTracking()
                    on new { action.DeploymentId, action.Generation } equals new { source.DeploymentId, source.Generation } into sources
                from source in sources.DefaultIfEmpty()
                join commit in db.DeploymentPlanCommits.AsNoTracking()
                    on source.PlanId equals commit.PlanId into commits
                from commit in commits.DefaultIfEmpty()
                select new { Intent = action, Generation = source, Commit = commit }).SingleOrDefaultAsync(token);
            intent = linked?.Intent ?? throw new InvalidDataException("Immutable action intent unavailable.");
            generation = linked?.Generation ?? throw new InvalidDataException("Accepted action generation unavailable.");
            accepted = linked?.Commit ?? throw new InvalidDataException("Accepted action commit unavailable.");
        }
        else
        {
            intent = await db.ActionIntents.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == key.Generation.Value && x.OperationId == key.OperationId.Value, token)
                ?? throw new InvalidDataException("Immutable action intent unavailable.");
            generation = await db.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == deployment && x.Generation == key.Generation.Value, token)
                ?? throw new InvalidDataException("Accepted action generation unavailable.");
            accepted = await db.DeploymentPlanCommits.AsNoTracking().SingleOrDefaultAsync(x => x.PlanId == generation.PlanId, token)
                ?? throw new InvalidDataException("Accepted action commit unavailable.");
        }
        var receipt = new DurablePlanCommit(DeploymentPlanId.Parse(accepted.PlanId.ToString()),
            key.DeploymentId, key.Generation, accepted.CommittedAt, accepted.ActorId);
        var completedRead = purpose != OriginPurpose.CompleteConfiguration;
        var referenceHistory = purpose == OriginPurpose.AuthenticationIdentity &&
            generation.Inputs().Acquisitions.Resources.Any(x => x.Mode == ResourceAcquisitionMode.Reference);
        if (accepted.DeploymentId != deployment || accepted.Generation != key.Generation.Value || generation.PlanId != accepted.PlanId ||
            generation.ActorId != accepted.ActorId || generation.AcceptedAt != accepted.CommittedAt)
            throw new InvalidDataException("Accepted action receipt differs from the frozen source.");
        var verifiedStage = referenceHistory ? null : await DurableAggregateCompletion.VerifiedEmptyStage.ReadAsync(db, generation, resourceAdmission, token, completedRead);
        ResourcesReadyCheckpoint? proof;
        if (verifiedStage is not null)
        {
            generation = verifiedStage.Source;
            proof = verifiedStage.Proof;
        }
        else
        {
            generation = referenceHistory ? await InternalGenerationAuthority.RequireAuthenticationStageAsync(db, receipt, token) : completedRead ? await InternalGenerationAuthority.RequireStageReadAsync(db, receipt, token) : await InternalGenerationAuthority.RequireStageAsync(db, receipt, token);
            proof = await DurableAggregateCompletion.ReadAsync(db, generation, token, true, completedRead, referenceHistory);
        }
        return await BindVerifiedActionAsync(db, key, generation, intent, proof, purpose, joinFrozen, referenceHistory, token, predecessors, verifiedStage);
    }

    private async Task<Loaded> LoadVerifiedWaitActionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurableOperationKey key, DurableActionIntentRow intent,
        DurableAggregateCompletion.VerifiedEmptyStage? stage, CancellationToken token)
    {
        if (stage is not null && !stage.Matches(db, source, historical: true) || intent.DeploymentId != source.DeploymentId || intent.Generation != source.Generation ||
            intent.DeploymentId.ToString() != key.DeploymentId.ToString() || intent.Generation != key.Generation.Value || intent.OperationId != key.OperationId.Value)
            throw new InvalidDataException("Verified Wait action source differs.");
        var proof = stage?.Proof ?? await DurableAggregateCompletion.ReadAsync(db, source, token, internalResourceStage: true, completedRead: true);
        return await BindVerifiedActionAsync(db, key, source, intent, proof, OriginPurpose.HistoricalRead, false, false, token, null, stage);
    }

    private async Task<Loaded> BindVerifiedActionAsync(ManifestCatalogDbContext db, DurableOperationKey key, DeploymentGenerationRow generation,
        DurableActionIntentRow intent, ResourcesReadyCheckpoint? proof, OriginPurpose purpose, bool joinFrozen, bool referenceHistory, CancellationToken token,
        AdoptedPredecessors? predecessors, DurableAggregateCompletion.VerifiedEmptyStage? verifiedStage)
    {
        var completedRead = purpose != OriginPurpose.CompleteConfiguration;
        RequireActionIntent(intent, generation, proof?.Id);
        var adoptionCheckpoint = purpose == OriginPurpose.HistoricalRead ? proof?.Id : null;
        var selected = await ContextAsync(db, generation, key, Subject(intent), intent.ActionContract, intent.Marker, intent.ManagedIdentity,
            token, completedRead, joinFrozen, predecessors, adoptionCheckpoint, actionMember: intent.ActionMember, verifiedStage: verifiedStage);
        if (Subject(intent) is ProviderInput.Workload workload)
        {
            var stable = await ManagedAsync(db, generation, workload, selected.Context, selected.Handler, false, token);
            if (stable.Id != intent.ManagedIdentity) throw new InvalidDataException("Superseded Workload identity requires an explicitly initialized fresh catalog.");
            if (purpose != OriginPurpose.AuthenticationIdentity && selected.Handler.RequiresPreparedConfiguration && selected.Configuration is null)
                await (configurationPreparation ?? throw new InvalidDataException("Configuration authority required.")).RequireCompleteAsync(db, generation, token, completedRead, verifiedStage);
        }
        if (verifiedStage?.Matches(db, generation, completedRead) != true)
        {
            var metadata = await DurableAggregateCompletion.InspectMetadataAsync(db, generation.DeploymentId, key.Generation.Value, resourceOutputs, typedCodecs, token, resourceAdmission, internalResourceStage: true, completedRead: completedRead, referenceHistory: referenceHistory, joinFrozen: joinFrozen, origin: purpose);
            var credentialsValid = metadata is not null && (purpose == OriginPurpose.AuthenticationIdentity
                ? await DurableAggregateCompletion.CheckAuthenticationOriginCredentialMetadataAsync(db, metadata, token)
                : await DurableAggregateCompletion.CheckCredentialMetadataAsync(db, metadata, token));
            if (!credentialsValid) throw new InvalidDataException("Current Resource evidence metadata unavailable.");
        }
        RequireActionContract(intent, selected.Context, selected.Handler);
        return new(intent, await ReadActionStateAsync(db, key, token), selected.Context, selected.Handler);
    }

    private static void RequireActionIntent(DurableActionIntentRow intent, DeploymentGenerationRow generation, Guid? checkpoint)
    {
        RequireActionIntentShape(intent);
        if (intent.InputFingerprint != generation.Fingerprint || checkpoint != intent.CheckpointId)
            throw new InvalidDataException("Immutable action authority mismatch.");
    }

    private static void RequireActionIntentShape(DurableActionIntentRow intent)
    {
        if (intent.Payload.Length is 0 or > 1_048_576 || System.Text.Encoding.UTF8.GetByteCount(intent.Payload) > 1_048_576)
            throw new InvalidDataException("Immutable action authority mismatch.");
        RequireActionHeader(intent);
    }

    private static void RequireActionHeader(DurableActionIntentRow intent)
    {
        if (intent.FormatVersion != 1 || intent.Marker == Guid.Empty || intent.ManagedIdentity == Guid.Empty ||
            intent.CheckpointId == Guid.Empty || string.IsNullOrEmpty(intent.InputFingerprint) ||
            intent.OperationId != "effect-" + intent.RequestId ||
            intent.ActionMember.Length != 0 && (Subject(intent) is not ProviderInput.Workload memberSubject ||
                !WorkloadAdoptionAction.ValidRole(intent.ActionMember) || WorkloadAdoptionAction.Member(intent.ActionMember) != intent.ActionMember ||
                WorkloadAdoptionAction.Request(memberSubject, intent.ActionMember) != intent.RequestId)) throw new InvalidDataException("Immutable action authority mismatch.");
    }

    private static void RequireActionContract(DurableActionIntentRow intent, InternalActionContext context, IInternalActionHandler handler)
    {
        RequireActionRegistration(intent, context, handler);
        if ((context.ConfirmedFact is null || !handler.UpdatesObject) && handler.Prepare(context) != intent.Payload)
            throw new InvalidDataException("Immutable action payload or handler mismatch.");
    }

    private static void RequireActionRegistration(DurableActionIntentRow intent, InternalActionContext context, IInternalActionHandler handler)
    {
        var contract = handler.Contract;
        if (contract != new InternalActionContract(intent.SubjectContract, intent.ProviderKind, intent.ConfigurationContract, intent.Implementation,
                intent.ActionContract, intent.InputFormat, intent.OutputContract) || handler.ObservationRecovery != intent.ObservationRecovery ||
            context.ActionMember != intent.ActionMember || context.Provider.Instance.ToString() != intent.ProviderId.ToString() || context.Provider.Configuration.Value != intent.ConfigurationRevision ||
            (context.Provider.Placement is { } placement ? InternalPlacementInput.Decode(placement).Id : (Guid?)null) != intent.PlacementId ||
            !handler.Validate(context, intent.Payload))
            throw new InvalidDataException("Immutable action payload or handler mismatch.");
    }

    private static async Task<DurableOperationRow> ReadActionStateAsync(ManifestCatalogDbContext db, DurableOperationKey key, CancellationToken token)
    {
        var deployment = Guid.Parse(key.DeploymentId.ToString());
        var operation = await DurableOperationTransitions.Operation(db, key).AsNoTracking().SingleOrDefaultAsync(token)
            ?? throw new InvalidDataException("Shared action state unavailable.");
        if (operation.State == nameof(DurableOperationState.Pending))
        {
            if (operation.CurrentAttemptId is not null || operation.AttemptNumber != 0 || operation.DispatchedAt is not null || operation.FinalizedAt is not null)
                throw new InvalidDataException("Invalid pending action state.");
        }
        else
        {
            var attempt = await db.DurableOperationAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.AttemptId == operation.CurrentAttemptId &&
                x.DeploymentId == deployment && x.Generation == key.Generation.Value && x.OperationId == key.OperationId.Value && x.AttemptNumber == operation.AttemptNumber, token);
            if (attempt is null || attempt.DispatchedAt != operation.DispatchedAt) throw new InvalidDataException("Invalid current action attempt.");
            var consistent = operation.State switch
            {
                nameof(DurableOperationState.Preparing) => attempt.Outcome is null && attempt.FinishedAt is null && attempt.DispatchedAt is null && operation.FinalizedAt is null,
                nameof(DurableOperationState.Dispatching) => attempt.Outcome is null && attempt.FinishedAt is null && attempt.DispatchedAt is not null && operation.FinalizedAt is null,
                nameof(DurableOperationState.NeedsAttention) => operation.ReasonCode == nameof(DurableOperationReason.UncertainAfterDispatch) && attempt.Outcome == nameof(DurableAttemptOutcome.Uncertain) && attempt.FinishedAt is not null && attempt.DispatchedAt is not null && operation.FinalizedAt is not null,
                nameof(DurableOperationState.Succeeded) => (attempt.Outcome is nameof(DurableAttemptOutcome.Succeeded) or nameof(DurableAttemptOutcome.Uncertain)) && attempt.FinishedAt is not null && attempt.DispatchedAt is not null && operation.FinalizedAt is not null,
                _ => false
            };
            if (!consistent) throw new InvalidDataException("Inconsistent retained action state.");
        }
        return operation;
    }
}
