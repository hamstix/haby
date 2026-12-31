using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal static partial class AppliedMemberFacts
{
    internal const string PrimaryRole = "primary-action";
    private sealed record ObjectReference(Guid Managed, string Role, long Generation, string Operation, string Contract, int Format, string Payload);

    internal static void RequireReleaseRoster(WorkloadUpdateDocument update, Guid[] prior, Guid[] pending,
        (Guid Managed, string Component, string Workload)[] current)
    {
        var release = update.Release ?? throw Invalid();
        var retained = update.Members.Select(item => item.ManagedIdentity).ToHashSet();
        var expected = retained.Concat(release.Removed.Select(item => item.ManagedIdentity)).ToHashSet();
        if (expected.Contains(Guid.Empty) || expected.Count != update.Members.Length + release.Removed.Length ||
            prior.Length != expected.Count || !expected.SetEquals(prior) ||
            pending.Length != release.Added.Length || pending.Contains(Guid.Empty) || pending.Any(expected.Contains) ||
            pending.Distinct().Count() != pending.Length || current.Length != retained.Count + pending.Length ||
            current.Select(row => row.Managed).Distinct().Count() != current.Length ||
            !current.Select(row => (row.Component, row.Workload)).ToHashSet().SetEquals(
                update.Members.Select(item => (item.Component, item.Workload)).Concat(
                    release.Added.Select(item => (item.Member.Component, item.Member.Workload)))) ||
            update.Members.Any(item => !current.Contains((item.ManagedIdentity, item.Component, item.Workload))) ||
            !pending.ToHashSet().SetEquals(current.Where(row => !retained.Contains(row.Managed)).Select(row => row.Managed)))
            throw Invalid();

        static InvalidDataException Invalid() => new("Release result differs from the accepted membership.");
    }

    internal static async Task<int> PublishAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, long? priorApplied, IReadOnlyList<RolloutOrigin> submitted, CancellationToken token,
        InternalDurableActions.WithdrawalBoundary? withdrawal = null, Guid? resourceCheckpoint = null)
    {
        if (db.Database.CurrentTransaction is null) throw new InvalidDataException("Applied membership requires the completion transaction.");
        var owned = await db.OwnedObjects.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId).Take(1025).ToArrayAsync(token);
        var progress = await db.ManagedObjectStates.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId).Take(1025).ToArrayAsync(token);
        if (owned.Length > 1024 || progress.Length > 1024) throw new InvalidDataException("Applied member bound exceeded.");
        var objects = owned.ToDictionary(row => (row.ManagedWorkloadId, row.Role),
            row => new ObjectReference(row.ManagedWorkloadId, row.Role, row.Generation, row.OperationId, row.Contract, row.Format, row.Payload));
        var progressByRole = progress.ToDictionary(row => (row.ManagedWorkloadId, row.Role));
        foreach (var row in progressByRole.Values)
            objects[(row.ManagedWorkloadId, row.Role)] = new(row.ManagedWorkloadId, row.Role, row.Generation, row.OperationId, row.Contract, row.Format, row.Payload);
        var inputs = source.Inputs();
        var graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        var subjects = inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>()
            .Select(subject => (subject.Component.Value, subject.Id.Value)).ToHashSet();
        var managed = await db.ManagedWorkloads.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId).Take(513).ToArrayAsync(token);
        var expectedSubmission = (graph.Retirement?.Document.Targets ?? InitialRetirementCompletion.CompletionTargets(inputs, graph))
            .Select(target => target.Subject).ToHashSet(StringComparer.Ordinal);
        if (!expectedSubmission.SetEquals(submitted.Select(origin => origin.Subject)) || managed.Length != subjects.Count || managed.Length > 512 ||
            !subjects.SetEquals(managed.Select(row => (row.Component, row.Workload))) || managed.Any(row => row.EnvironmentId != source.EnvironmentRecordId || row.ApplicationId != source.ApplicationRecordId) ||
            objects.Keys.Any(key => key.Role == PrimaryRole) || submitted.Select(origin => origin.Managed).Distinct().Count() != submitted.Count)
            throw new InvalidDataException("Applied member roster differs from the accepted target.");
        var transition = graph.WorkloadUpdate?.Document;
        if ((transition?.Release is { Removed.Length: > 0 }) != (withdrawal is not null) ||
            transition?.Release is not null && (priorApplied is null || priorApplied != transition.BaselineGeneration))
            throw new InvalidDataException("Release requires its exact prior roster.");
        AppliedMemberFactRow[] previous = [];
        if (priorApplied is { } baseline)
        {
            var anchor = graph.Retirement?.Document.ResourceOnly ?? graph.WorkloadUpdate?.Document.Applied;
            if (anchor is { Kind: WorkloadAppliedBaselineKind.ResourceOnly })
            {
                var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == source.DeploymentId, token);
                if (owner.EnvironmentRecordId != source.EnvironmentRecordId || owner.ApplicationRecordId != source.ApplicationRecordId ||
                    anchor.Generation != baseline || graph.Retirement is not null &&
                    (graph.Baseline?.Generation != baseline || graph.Baseline.Fingerprint != anchor.Fingerprint) ||
                    await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, token) != anchor)
                    throw new InvalidDataException("Prior Resource-only completion differs from the accepted Workload baseline.");
            }
            else
            {
                var prior = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == baseline, token);
                if (!prior.InternalEffects) throw new InvalidDataException("Prior Workload completion required.");
                if (transition?.Release is not null)
                {
                    if (withdrawal is not null) _ = withdrawal.Require(db, source);
                    var roster = withdrawal?.Prior ?? await ReadRosterAsync(db, prior, token, source);
                    RequireReleaseRoster(transition, roster.Managed.Select(row => row.Id).ToArray(), roster.PendingIds,
                        managed.Select(row => (row.Id, row.Component, row.Workload)).ToArray());
                    previous = roster.Facts;
                }
                else previous = await ReadAsync(db, prior, token);
            }
        }
        var submittedByManaged = submitted.ToDictionary(origin => origin.Managed);
        var previousByRole = previous.ToDictionary(fact => (fact.ManagedWorkloadId, fact.Role));
        var primary = managed.Select(member =>
        {
            var current = submittedByManaged.GetValueOrDefault(member.Id);
            var retained = previousByRole.GetValueOrDefault((member.Id, PrimaryRole));
            var key = current is not null ? (source.Generation, current.Operation) :
                retained is not null ? (retained.FactGeneration, retained.OperationId) :
                throw new InvalidDataException("Applied Workload confirmation missing.");
            return (Member: member, Current: current, Retained: retained, Key: key);
        }).ToArray();
        var keys = primary.Select(item => item.Key).Concat(objects.Values.Select(obj => (obj.Generation, obj.Operation))).Distinct().ToArray();
        var changedMembers = transition?.Members.ToDictionary(member => member.ManagedIdentity);
        var terminalActions = await ReadSelectedActionsAsync(db, source.DeploymentId, keys, token);
        foreach (var item in primary)
        {
            var member = item.Member;
            var action = terminalActions[item.Key];
            if (item.Current is { } current)
            {
                if (action.Intent.ManagedIdentity != member.Id || action.Output.Contract != current.ReceiptContract ||
                    current.Subject != "Workload/" + member.Component + "/" + member.Workload ||
                    current.DispatchAttempt != action.Attempt.AttemptId || current.Confirmation != action.Confirmation?.Id ||
                    current.ReceiptHash != ResourcesReadyCheckpointCodec.Hash(action.Output.Payload))
                    throw new InvalidDataException("Submitted primary fact differs.");
            }
            else
            {
                RequireFact(item.Retained!, action);
                if (transition is not null)
                    RequireRetainedOrigin(transition, changedMembers!.GetValueOrDefault(member.Id), action);
            }
            objects.Add((member.Id, PrimaryRole), new(member.Id, PrimaryRole, action.Intent.Generation, action.Intent.OperationId, action.Output.Contract, 0, action.Output.Payload));
        }
        if (!managed.Select(row => row.Id).ToHashSet().SetEquals(objects.Keys.Select(key => key.ManagedWorkloadId)) || objects.Count > 1536 ||
            objects.Count == 0 && !WorkloadUpdateDocument.EmptyAfterWithdrawal(transition))
            throw new InvalidDataException("Applied member roster differs from the accepted target.");
        var facts = new List<AppliedMemberFactRow>();
        var retainedObjects = graph.HasIncompleteSupersession ? transition!.RetainedObjects.ToDictionary(item => (item.ManagedIdentity, item.Role)) : null;
        foreach (var obj in objects.Values)
        {
            bool retired;
            if (obj.Generation != source.Generation)
            {
                var retained = previousByRole.GetValueOrDefault((obj.Managed, obj.Role));
                var matchesPrior = retained is not null && retained.FactGeneration == obj.Generation && retained.OperationId == obj.Operation &&
                    retained.OutputContract == obj.Contract && retained.ObjectFormat == obj.Format;
                if (graph.HasIncompleteSupersession && obj.Role == PrimaryRole)
                {
                    var member = changedMembers?.GetValueOrDefault(obj.Managed);
                    if (!matchesPrior || retained!.Retired || member is not { RetainsDeployment: true } ||
                        member.OriginGeneration != retained.FactGeneration || member.Operation != retained.OperationId ||
                        member.Attempt != retained.AttemptId || member.Observation != retained.ConfirmationId)
                        throw new InvalidDataException("Retained Applied primary fact differs from the confirmed baseline.");
                    retired = false;
                }
                else if (graph.HasIncompleteSupersession)
                {
                    var role = progressByRole.ContainsKey((obj.Managed, obj.Role)) ? "Current/" + obj.Role : obj.Role;
                    var frozen = retainedObjects!.GetValueOrDefault((obj.Managed, role));
                    if (frozen is null || frozen.OriginGeneration != obj.Generation || frozen.OriginOperation != obj.Operation ||
                        frozen.Contract != obj.Contract || frozen.Format != obj.Format || frozen.Payload != obj.Payload ||
                        obj.Role.StartsWith("adopted-", StringComparison.Ordinal) && !matchesPrior)
                        throw new InvalidDataException("Retained Applied fact differs from the confirmed baseline.");
                    retired = matchesPrior && retained!.Retired;
                }
                else
                {
                    if (!matchesPrior) throw new InvalidDataException("Retained Applied fact differs from the confirmed baseline.");
                    retired = retained!.Retired;
                }
            }
            else
            {
                var change = changedMembers?.GetValueOrDefault(obj.Managed)?.CompanionUpdates
                    ?.SingleOrDefault(item => "adopted-" + item.Member == obj.Role);
                retired = change?.Transition == WorkloadCompanionTransition.Retire;
                if (transition is not null && obj.Role.StartsWith("adopted-", StringComparison.Ordinal) && change is null &&
                    !IsIntroducedCompanion(transition, managed, obj.Managed, obj.Role))
                    throw new InvalidDataException("Applied companion transition is unavailable.");
            }
            var action = terminalActions[(obj.Generation, obj.Operation)];
            if (action.Intent.ManagedIdentity != obj.Managed || action.Output.Contract != obj.Contract || action.Output.Payload != obj.Payload) throw new InvalidDataException("Applied member terminal fact differs.");
            facts.Add(new()
            {
                DeploymentId = source.DeploymentId,
                Generation = source.Generation,
                ManagedWorkloadId = obj.Managed,
                Role = obj.Role,
                FactGeneration = obj.Generation,
                OperationId = obj.Operation,
                OutputContract = obj.Contract,
                AttemptId = action.Attempt.AttemptId,
                ConfirmationId = action.Confirmation?.Id,
                Retired = retired,
                ObjectFormat = obj.Format
            });
        }
        if (transition?.Release is { Added.Length: > 0 } release)
            InternalDurableActions.RequireIntroducedOrigins(source, managed, facts, release.Added,
                facts.ToDictionary(item => (item.ManagedWorkloadId, item.Role),
                    item => terminalActions[(item.FactGeneration, item.OperationId)]),
                resourceCheckpoint ?? throw new InvalidDataException("Release Resource checkpoint missing."));
        db.AppliedMemberFacts.AddRange(facts);
        // The anchor FK is deferred. Close the roster by adding the completion checkpoint
        // only after these exact references have been written in this transaction.
        await db.SaveChangesAsync(token);
        return facts.Count;
    }

    private static bool IsIntroducedCompanion(WorkloadUpdateDocument update, ManagedWorkloadRow[] rows, Guid managed, string role)
    {
        var row = rows.Single(item => item.Id == managed);
        return update.Release?.Added.Any(item => item.Member.Component == row.Component && item.Member.Workload == row.Workload &&
            item.Member.Objects.Any(obj => obj.Role == role[8..])) == true;
    }

    internal sealed record AppliedRoster(GenerationStageCheckpointRow Anchor, AppliedMemberFactRow[] Facts, ManagedWorkloadRow[] Managed)
    {
        internal Guid[] PendingIds { get; init; } = [];
    }

    internal static async Task<AppliedMemberFactRow[]> ReadAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token) =>
        (await ReadRosterAsync(db, source, token)).Facts;

    internal static async Task<AppliedRoster> ReadRosterAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token,
        DeploymentGenerationRow? pendingRelease = null)
    {
        var anchor = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation && row.Stage == InitialRetirementCompletion.Stage, token)
            ?? throw new InvalidDataException("Applied completion anchor unavailable.");
        var facts = await db.AppliedMemberFacts.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation).Take(1537).ToArrayAsync(token);
        var managed = await db.ManagedWorkloads.AsNoTracking().Where(row => row.DeploymentId == source.DeploymentId).Take(1025).ToArrayAsync(token);
        var inputs = source.Inputs();
        if (pendingRelease is null && managed.Length <= inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>().Count())
            return ReadRoster(source, inputs, anchor, facts, managed);
        if (db.Database.CurrentTransaction is null)
            return await InternalGenerationAuthority.WithReleaseSnapshotAsync(db, () =>
                ReadRosterAsync(db, source, token, pendingRelease), token);
        var prior = await SelectPriorAsync(db, source, anchor, facts, managed, pendingRelease, token);
        return ReadRoster(source, inputs, anchor, facts, prior) with
        {
            PendingIds = managed.Select(row => row.Id).Except(prior.Select(row => row.Id)).ToArray()
        };
    }

    internal static AppliedRoster ReadRoster(DeploymentGenerationRow source, DurablePlanningInputs inputs, GenerationStageCheckpointRow anchor,
        AppliedMemberFactRow[] facts, ManagedWorkloadRow[] managed)
    {
        var subjects = inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>().ToArray();
        if (anchor.DeploymentId != source.DeploymentId || anchor.Generation != source.Generation || anchor.Stage != InitialRetirementCompletion.Stage ||
            facts.Any(row => row.DeploymentId != source.DeploymentId || row.Generation != source.Generation) ||
            managed.Any(row => row.DeploymentId != source.DeploymentId) || anchor.FormatVersion != 2 || anchor.InputFingerprint != source.Fingerprint || anchor.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(anchor.EvidenceJson) ||
            anchor.AppliedMemberCount != facts.Length || facts.Length > 1536 || managed.Length != subjects.Length ||
            facts.Length == 0 && !WorkloadUpdateDocument.EmptyAfterWithdrawal(DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document) ||
            managed.Any(row => row.EnvironmentId != source.EnvironmentRecordId || row.ApplicationId != source.ApplicationRecordId ||
                !subjects.Any(subject => subject.Component.Value == row.Component && subject.Id.Value == row.Workload)) ||
            !managed.Select(row => row.Id).ToHashSet().SetEquals(facts.Where(fact => fact.Role == PrimaryRole).Select(fact => fact.ManagedWorkloadId)) ||
            facts.Any(fact => !managed.Any(member => member.Id == fact.ManagedWorkloadId) || fact.Retired && !fact.Role.StartsWith("adopted-", StringComparison.Ordinal)))
            throw new InvalidDataException("Complete Applied membership required.");
        return new(anchor, facts, managed);
    }

    internal static async Task<CompletedActionEvidence> ReadActionAsync(ManifestCatalogDbContext db, AppliedMemberFactRow fact, CancellationToken token)
    {
        var action = await ReadActionAsync(db, fact.DeploymentId, fact.FactGeneration, fact.OperationId, fact.ManagedWorkloadId, fact.OutputContract, token);
        RequireFact(fact, action);
        return action;
    }

    internal static async Task<Dictionary<(Guid Managed, string Role), CompletedActionEvidence>> ReadActionsAsync(ManifestCatalogDbContext db,
        IReadOnlyList<AppliedMemberFactRow> facts, CancellationToken token)
    {
        if (facts.Count == 0) return [];
        var deployment = facts[0].DeploymentId;
        if (facts.Count > 1536 || facts.Any(fact => fact.DeploymentId != deployment) ||
            facts.Select(fact => (fact.ManagedWorkloadId, fact.Role)).Distinct().Count() != facts.Count)
            throw new InvalidDataException("Invalid selected Applied fact inventory.");
        var keys = facts.Select(fact => (fact.FactGeneration, fact.OperationId)).Distinct().ToArray();
        var actions = await ReadSelectedActionsAsync(db, deployment, keys, token);
        var result = new Dictionary<(Guid, string), CompletedActionEvidence>();
        foreach (var fact in facts)
        {
            if (!actions.TryGetValue((fact.FactGeneration, fact.OperationId), out var action))
                throw new InvalidDataException("Selected Applied terminal fact unavailable.");
            RequireFact(fact, action);
            result.Add((fact.ManagedWorkloadId, fact.Role), action);
        }
        return result;
    }

    internal static async Task<Dictionary<(long Generation, string Operation), CompletedActionEvidence>> ReadSelectedActionsAsync(
        ManifestCatalogDbContext db, Guid deployment, (long Generation, string Operation)[] keys, CancellationToken token)
    {
        if (keys.Length == 0) return [];
        if (keys.Length > 1536 || keys.Distinct().Count() != keys.Length)
            throw new InvalidDataException("Invalid selected terminal action inventory.");
        var generations = keys.Select(key => key.Generation).ToArray();
        var operations = keys.Select(key => key.Operation).ToArray();
        var intents = db.ActionIntents.FromSqlInterpolated($"""
            SELECT intent.* FROM unnest({generations}, {operations}) AS selected(generation, operation_id)
            JOIN durable_action_intents AS intent ON intent.deployment_id = {deployment}
                AND intent.generation = selected.generation AND intent.operation_id = selected.operation_id
            """).AsNoTracking();
        return (await ReadTerminalActionsAsync(db, intents, keys.Length, token))
            .ToDictionary(action => (action.Intent.Generation, action.Intent.OperationId));
    }

    internal static async Task<CompletedActionEvidence> ReadConfirmedExistingAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        WorkloadUpdateMember member, long expectedOrigin, string sourceFingerprint, string contract, CancellationToken token)
    {
        var confirmed = member.ConfirmedExisting ?? throw new InvalidDataException("Confirmed existing member required.");
        if (member.OriginGeneration is not { } generation || generation != expectedOrigin || generation >= source.Generation)
            throw new InvalidDataException("Confirmed existing member origin differs.");
        if (confirmed.Contract != contract) throw new InvalidDataException("Confirmed existing output contract differs.");
        var action = await ReadActionAsync(db, source.DeploymentId, generation, member.Operation, member.ManagedIdentity, contract, token);
        return RequireConfirmedExisting(source, source.Inputs(), member, expectedOrigin, sourceFingerprint, contract, action);
    }

    internal static CompletedActionEvidence RequireConfirmedExisting(DeploymentGenerationRow source, DurablePlanningInputs inputs,
        WorkloadUpdateMember member, long expectedOrigin, string sourceFingerprint, string contract, CompletedActionEvidence action)
    {
        var confirmed = member.ConfirmedExisting ?? throw new InvalidDataException("Confirmed existing member required.");
        if (member.OriginGeneration != expectedOrigin || expectedOrigin >= source.Generation || confirmed.Contract != contract ||
            action.Intent.DeploymentId != source.DeploymentId || action.Intent.Generation != expectedOrigin || action.Intent.OperationId != member.Operation ||
            action.Intent.ManagedIdentity != member.ManagedIdentity || action.Output.Contract != contract)
            throw new InvalidDataException("Confirmed existing member origin differs.");
        var provider = inputs.Providers.Entries[new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload))];
        if (action.Intent.InputFingerprint != sourceFingerprint || action.Intent.ActionContract != confirmed.Action || action.Intent.Component != member.Component || action.Intent.LocalId != member.Workload || action.Intent.SubjectKind != "Workload" || action.Intent.ActionMember.Length != 0 ||
            action.Intent.ProviderId.ToString() != provider.Instance.ToString() || action.Intent.ConfigurationRevision != provider.Configuration.Value ||
            confirmed.InitialTarget is { } pin && (!pin.MatchesCurrent(inputs, member.Component, member.Workload) || action.Intent.SubjectContract != pin.Contract ||
                action.Intent.PlacementId != InternalPlacementInput.Decode(provider.Placement!).Id) ||
            action.Attempt.AttemptId != member.Attempt || action.Confirmation?.Id != member.Observation ||
            ResourcesReadyCheckpointCodec.Hash(action.Intent.Payload) != confirmed.IntentHash || ResourcesReadyCheckpointCodec.Hash(action.Output.Payload) != confirmed.ReceiptHash)
            throw new InvalidDataException("Confirmed existing member terminal evidence differs.");
        return action;
    }

    internal static void RequireCorrectivePhysicalMember(IReadOnlyList<WorkloadUpdateObject> objects, Guid managed,
        CompletedActionEvidence terminal, InternalObjectConfirmation? confirmation)
    {
        if (confirmation is null)
        {
            if (objects.Any(item => item.ManagedIdentity == managed && item.Contract == terminal.Output.Contract))
                throw new InvalidDataException("Unexpected corrective physical object.");
            return;
        }
        var actual = objects.SingleOrDefault(item => item.ManagedIdentity == managed && item.Role == "Current/" + confirmation.Role) ??
            objects.SingleOrDefault(item => item.ManagedIdentity == managed && item.Role == confirmation.Role);
        if (actual is null || actual.OriginGeneration != terminal.Intent.Generation || actual.OriginOperation != terminal.Intent.OperationId ||
            actual.Contract != confirmation.Contract || actual.Format != confirmation.Format || actual.Payload != confirmation.Payload)
            throw new InvalidDataException("Corrective physical object evidence differs.");
    }
    internal static void RequireRetainedOrigin(WorkloadUpdateDocument update, WorkloadUpdateMember? member, CompletedActionEvidence action)
    {
        if (member is not { RetainsDeployment: true })
            throw new InvalidDataException("Retained Workload member required.");
        var intent = action.Intent;
        var expected = member.ConfirmedExisting is { } confirmed
            ? confirmed.OriginFingerprint ?? update.SupersededIncomplete?.CheckpointFingerprint
            : member.OriginGeneration is null ? update.Fingerprint : member.RetainedOriginFingerprint;
        if (expected is null || intent.InputFingerprint != expected || intent.DeploymentId != update.Deployment ||
            (member.OriginGeneration ?? update.BaselineGeneration) != intent.Generation ||
            member.ManagedIdentity != intent.ManagedIdentity || member.Component != intent.Component || member.Workload != intent.LocalId ||
            member.Operation != intent.OperationId || intent.OperationId != "effect-" + intent.RequestId ||
            member.Attempt != action.Attempt.AttemptId || member.Observation != action.Confirmation?.Id ||
            update.Applied is { } prior && prior.Generation == intent.Generation && prior.Fingerprint != intent.InputFingerprint)
            throw new InvalidDataException("Retained action origin differs.");
    }

    internal static async Task<ConfirmedWorkloadFact> PrimaryFactAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurableOperationKey key, CompletedActionEvidence action, WorkloadUpdateDocument? applied, CancellationToken token)
    {
        var intent = action.Intent;
        var member = applied?.Members.SingleOrDefault(item => item.ManagedIdentity == intent.ManagedIdentity);
        var retained = intent.Generation < source.Generation;
        if (intent.DeploymentId != source.DeploymentId || intent.Generation > source.Generation ||
            intent.DeploymentId.ToString() != key.DeploymentId.ToString() || intent.Generation != key.Generation.Value ||
            intent.OperationId != key.OperationId.Value || intent.ActionMember.Length != 0 ||
            applied is not null && (applied.Deployment != source.DeploymentId || applied.TargetGeneration != source.Generation) ||
            member is not null && (member.Component != intent.Component || member.Workload != intent.LocalId) ||
            retained != (member?.RetainsDeployment == true) || !WorkloadUpdateInventory.ValidFingerprint(intent.InputFingerprint) ||
            !retained && intent.InputFingerprint != source.Fingerprint)
            throw new InvalidDataException("Applied action member differs.");
        var maintenance = member?.Maintenance;
        if (retained)
        {
            RequireRetainedOrigin(applied!, member, action);
            if (member!.ConfirmedExisting is { } confirmed)
            {
                var incomplete = applied!.SupersededIncomplete ?? throw new InvalidDataException("Incomplete source required.");
                RequireConfirmedExisting(source, source.Inputs(), member, intent.Generation,
                    confirmed.OriginFingerprint ?? incomplete.CheckpointFingerprint, action.Output.Contract, action);
            }
            maintenance = member.RetainedMaintenanceRequest is { } request
                ? await InternalDurableActions.ReadWrittenMaintenanceAsync(db, intent, request, token) : null;
        }
        else if (maintenance is not null &&
            await InternalDurableActions.ReadWrittenMaintenanceAsync(db, intent, maintenance.Request, token) != maintenance)
            throw new InvalidDataException("Written Workload maintenance authority differs.");
        // A later physical writer may already have incorporated the same
        // request. Otherwise verify its link directly to the retained action.
        WorkloadMaintenanceBaseline? retainedScale = null;
        if (member?.RetainedReplicas is { } bridge)
            retainedScale = bridge.Request == maintenance?.Request && !member.WrittenScaleSuperseded ? maintenance
                : await InternalDurableActions.ReadRetainedScaleAsync(db, intent, bridge.Request, source.Generation, token);
        return new(key, intent.ManagedIdentity, intent.Marker, intent.Payload, action.Output.Payload)
        {
            Maintenance = maintenance,
            WrittenScaleSuperseded = member?.WrittenScaleSuperseded ?? false,
            RetainedReplicas = member?.RetainedReplicas,
            RetainedScale = retainedScale
        };
    }

    internal static void RequireFact(AppliedMemberFactRow fact, CompletedActionEvidence action)
    {
        if (fact.DeploymentId != action.Intent.DeploymentId || fact.FactGeneration != action.Intent.Generation || fact.OperationId != action.Intent.OperationId ||
            fact.ManagedWorkloadId != action.Intent.ManagedIdentity || fact.OutputContract != action.Output.Contract || fact.AttemptId != action.Attempt.AttemptId ||
            fact.ConfirmationId != action.Confirmation?.Id)
            throw new InvalidDataException("Applied terminal fact reference differs.");
    }

    internal static async Task<CompletedActionEvidence> ReadActionAsync(ManifestCatalogDbContext db, Guid deployment, long generation, string operationId,
        Guid managed, string contract, CancellationToken token)
    {
        var intents = db.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == deployment && row.Generation == generation && row.OperationId == operationId);
        var action = (await ReadTerminalActionsAsync(db, intents, 1, token)).Single();
        if (action.Intent.ManagedIdentity != managed || action.Output.Contract != contract)
            throw new InvalidDataException("Applied member terminal fact differs.");
        return action;
    }

    // Only the already selected operation keys enter this bounded join. Optional
    // confirmation is left joined, and a duplicate or missing member fails closed.
    private static async Task<CompletedActionEvidence[]> ReadTerminalActionsAsync(ManifestCatalogDbContext db,
        IQueryable<DurableActionIntentRow> intents, int count, CancellationToken token)
    {
        var rows = await (from intent in intents
                          join operation in db.DurableOperations.AsNoTracking() on new { intent.DeploymentId, intent.Generation, intent.OperationId }
                              equals new { operation.DeploymentId, operation.Generation, operation.OperationId }
                          join attempt in db.DurableOperationAttempts.AsNoTracking() on operation.CurrentAttemptId equals (Guid?)attempt.AttemptId
                          join output in db.OperationOutputs.AsNoTracking() on new { intent.DeploymentId, intent.Generation, intent.OperationId }
                              equals new { output.DeploymentId, output.Generation, output.OperationId }
                          join confirmation in db.ActionObservations.AsNoTracking().Where(row => row.Confirmed)
                              on new { intent.DeploymentId, intent.Generation, intent.OperationId }
                              equals new { confirmation.DeploymentId, confirmation.Generation, confirmation.OperationId } into confirmations
                          from confirmation in confirmations.DefaultIfEmpty()
                          select new { Intent = intent, Operation = operation, Attempt = attempt, Output = output, Confirmation = confirmation })
            .Take(count + 1).ToArrayAsync(token);
        if (rows.Length != count || rows.Select(row => (row.Intent.DeploymentId, row.Intent.Generation, row.Intent.OperationId)).Distinct().Count() != count)
            throw new InvalidDataException("Complete selected Applied terminal actions required.");
        return rows.Select(row =>
        {
            var (intent, operation, attempt, output, confirmation) = (row.Intent, row.Operation, row.Attempt, row.Output, row.Confirmation);
            var terminal = attempt.Outcome == nameof(DurableAttemptOutcome.Succeeded)
                ? confirmation is null && attempt.FinishedAt == operation.FinalizedAt
                : attempt.Outcome == nameof(DurableAttemptOutcome.Uncertain) && confirmation is { FormatVersion: 1, Outcome: nameof(InternalActionOutcome.Confirmed) } &&
                    confirmation.AttemptId == attempt.AttemptId && confirmation.Receipt == output.Payload && confirmation.At == operation.FinalizedAt && attempt.FinishedAt <= confirmation.At;
            if (intent.SubjectKind != "Workload" || output.Contract != intent.OutputContract || output.Key != "receipt" ||
                operation.State != nameof(DurableOperationState.Succeeded) ||
                attempt.DeploymentId != intent.DeploymentId || attempt.Generation != intent.Generation || attempt.OperationId != intent.OperationId ||
                attempt.AttemptNumber != operation.AttemptNumber || attempt.DispatchedAt != operation.DispatchedAt || attempt.DispatchedAt is null || attempt.FinishedAt is null || !terminal)
                throw new InvalidDataException("Applied member terminal fact differs.");
            return new CompletedActionEvidence(intent, operation, attempt, confirmation, output, intent.ActionMember.Length == 0 ? null : intent.ActionMember);
        }).ToArray();
    }
}
