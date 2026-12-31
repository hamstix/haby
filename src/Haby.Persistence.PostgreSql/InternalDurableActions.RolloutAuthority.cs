using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using System.Data;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    private sealed record SubmittedMember(string Subject, Loaded Loaded, string Receipt, RolloutOrigin Origin,
        GenerationObservationAttemptRow Attempt, bool Expired = false);
    private sealed record SubmittedSet(DeploymentGenerationRow Source, string[] Targets, SubmittedMember[] Members, Guid? Checkpoint, int RetainedWorkloads, int? RemovedWorkloads = null);
    private sealed record WaitReadinessProof(SubmittedSet Set, OwnedObjectRow[] Objects, WaitDependency[] Dependencies, RuntimeIdentityBindingRow? Binding);
    private sealed record WaitDependency(long Generation, string Operation, Guid Marker, Guid Managed, Guid Checkpoint, string Action, string Intent, Guid? Attempt, long Number,
        DateTimeOffset? Dispatched, DateTimeOffset? Finalized, string? Reason, string? Outcome, DateTimeOffset? AttemptFinished,
        Guid? Observation, Guid? ObservationAttempt, string? ObservationReceipt, string Contract, string Output, string Payload);

    private async Task<WaitReadinessProof?> CaptureWaitReadinessAsync(SubmittedSet sampled, CancellationToken token)
    {
        var target = sampled.Source;
        var graph = DurableOperationGraphCodec.Decode(target.GraphJson);
        var update = graph.WorkloadUpdate?.Document ?? throw new InvalidDataException("Wait readiness requires an exact update.");
        if (update.Release is not null) return null;
        await using var catalog = await contexts.CreateDbContextAsync(token);
        // The adapter sample and Provider work are over. The detached proof lives only
        // until this sample's RC publication, which independently fences current state.
        await using var snapshot = await catalog.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await catalog.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", token);
        var validations = new ResourceObservationReceiptIntegrity.WaitReadinessCapture(snapshot.TransactionId, target.DeploymentId);
        catalog.WaitReadinessReceipts = validations;
        var baseline = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == target.DeploymentId && row.Generation == update.BaselineGeneration, token);
        if (baseline.Inputs().Acquisitions.WorkloadDependencies is null ||
            baseline.PlanId != update.Plan ||
            baseline.Fingerprint != update.Fingerprint || baseline.EnvironmentRecordId != target.EnvironmentRecordId ||
            baseline.ApplicationRecordId != target.ApplicationRecordId)
            throw new InvalidDataException("Wait Reference baseline differs.");
        var originGraph = DurableOperationGraphCodec.Decode(baseline.GraphJson);
        foreach (var reuse in graph.ReusedResources)
        {
            var nodes = originGraph.Nodes.Where(node => node.ResourceId == reuse.Resource &&
                node.Action.Admission.Mode == ResourceAcquisitionMode.Reference).ToArray();
            if (nodes.Length == 0) continue;
            if (reuse.SourceGeneration != baseline.Generation ||
                !await catalog.CurrentResourceManagement.AsNoTracking().AnyAsync(row => row.Id == reuse.ManagementId &&
                    row.Deployment == target.DeploymentId && row.SourceGeneration == baseline.Generation &&
                    row.Environment == target.EnvironmentRecordId && row.Application == target.ApplicationRecordId &&
                    row.Resource == reuse.Resource.Value && row.Origin == ResourceOrigin.Referenced &&
                    row.Authority == ResourceLifecycleAuthority.ConsumptionOnly, token))
                throw new InvalidDataException("Wait Reference association differs.");
            foreach (var node in nodes)
            {
                var key = new DurableOperationKey(ApplicationDeploymentId.Parse(target.DeploymentId.ToString()),
                    DeploymentGeneration.Create(baseline.Generation), node.Id);
                var receipt = await ResourceObservationReceiptIntegrity.ReadAsync(catalog, key, token, knownSource: baseline);
                if (receipt is null || !await ResourceObservationReceiptIntegrity.HasActiveAssociationAsync(catalog, receipt, token, reuse.Resource) ||
                    !await PostgreSqlReuseVerificationScopes.HasCurrentReferenceAuthorityAsync(catalog, baseline, node, typedCodecs, token))
                    throw new InvalidDataException("Wait Reference authority unavailable.");
            }
        }
        var captured = await InspectSubmittedAsync(catalog, target, persist: false, token, completedRead: true);
        if (captured.Checkpoint != sampled.Checkpoint || captured.Members is not [var member] ||
            sampled.Members is not [var original] || member.Origin != original.Origin || member.Attempt.Id != original.Attempt.Id ||
            member.Attempt.Deadline != original.Attempt.Deadline || !captured.Targets.SequenceEqual(sampled.Targets))
            throw new InvalidDataException("Wait readiness capture differs from the observed set.");
        var objects = await WaitOwnedObjectsAsync(catalog, member.Origin.Managed, token);
        var dependencyKeys = validations.Dependencies.Concat(objects.Select(row => (row.Generation, row.OperationId))).Distinct();
        var dependencies = await ReadWaitDependenciesAsync(catalog, target.DeploymentId, dependencyKeys, token);
        return new(captured, objects, dependencies, await WaitIdentityBindingAsync(catalog, member.Origin.Managed, token));
    }

    private async Task<SubmittedSet?> RebindWaitReadinessAsync(ManifestCatalogDbContext db, ObservationCall call,
        WaitReadinessProof proof, Dictionary<string, Guid> samples, Dictionary<string, RolloutObservation> observations, CancellationToken token)
    {
        var captured = proof.Set;
        var target = captured.Source;
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == target.DeploymentId, token);
        if (owner.DesiredGeneration != target.Generation || owner.EnvironmentRecordId != target.EnvironmentRecordId ||
            owner.ApplicationRecordId != target.ApplicationRecordId) return null;
        var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == target.DeploymentId &&
            row.Generation == target.Generation, token);
        if (!SameConfirmationSource(target, source)) return null;
        var member = captured.Members.Single();
        var intents = await SubmittedIntentsAsync(db, source, token);
        var candidate = SelectSubmittedAction(intents, member.Subject);
        if (candidate is null || !SameConfirmationIntent(member.Loaded.Intent, candidate)) return null;
        var loaded = member.Loaded with { Intent = candidate, Operation = await ReadActionStateAsync(db, member.Loaded.Context.Key, token) };
        if (loaded.Operation.State != nameof(DurableOperationState.Succeeded) || loaded.Operation.CurrentAttemptId != member.Origin.DispatchAttempt ||
            loaded.Operation.AttemptNumber != member.Loaded.Operation.AttemptNumber || loaded.Operation.FinalizedAt != member.Loaded.Operation.FinalizedAt)
            return null;
        if ((await ManagedAsync(db, source, (ProviderInput.Workload)loaded.Context.Subject, loaded.Context, loaded.Handler, false, token)).Id != candidate.ManagedIdentity)
            return null;
        var currentObjects = await WaitOwnedObjectsAsync(db, member.Origin.Managed, token);
        var currentBinding = await WaitIdentityBindingAsync(db, member.Origin.Managed, token);
        if (!currentObjects.Select(WaitObjectIdentity).SequenceEqual(proof.Objects.Select(WaitObjectIdentity)) ||
            WaitBindingIdentity(currentBinding) != WaitBindingIdentity(proof.Binding)) return null;
        var dependencyKeys = proof.Dependencies.Select(row => (row.Generation, row.Operation));
        if (!(await ReadWaitDependenciesAsync(db, target.DeploymentId, dependencyKeys, token)).SequenceEqual(proof.Dependencies)) return null;
        var terminal = await TerminalAsync(db, loaded, token);
        if (terminal.Receipt != member.Receipt ||
            !((IInternalReadinessHandler)loaded.Handler).ValidateObservation(candidate.Payload, member.Receipt, observations[member.Subject])) return null;
        var observation = await db.ActionObservations.AsNoTracking().Where(row => row.DeploymentId == target.DeploymentId &&
            row.Generation == target.Generation && row.OperationId == candidate.OperationId && row.Confirmed).Select(row => (Guid?)row.Id).SingleOrDefaultAsync(token);
        if (observation != member.Origin.Confirmation) return null;
        var attempts = db.ObservationAttempts.AsNoTracking().Where(row => row.DeploymentId == target.DeploymentId &&
            row.Generation == target.Generation && row.Subject == member.Subject);
        var first = await attempts.SingleAsync(row => row.Ordinal == 1, token);
        var latest = await attempts.OrderByDescending(row => row.Ordinal).FirstAsync(token);
        var origin = RolloutJson.Encode(member.Origin);
        ValidateAttempt(first, source, candidate.OperationId, origin, member.Attempt.BudgetSeconds);
        ValidateAttempt(latest, source, candidate.OperationId, origin, member.Attempt.BudgetSeconds);
        if (first.StartedAt != loaded.Operation.FinalizedAt || first.Previous is not null ||
            latest.Id != member.Attempt.Id || latest.Deadline != member.Attempt.Deadline || latest.Ordinal != member.Attempt.Ordinal ||
            latest.Previous != member.Attempt.Previous || latest.StartedAt != member.Attempt.StartedAt || latest.Actor != member.Attempt.Actor) return null;
        var sample = await db.ObservationRecords.AsNoTracking().SingleAsync(row => row.Id == samples[member.Subject], token);
        if (sample.Kind != "Read" || sample.Request != call.Request.Request || sample.Subject != member.Subject ||
            sample.DeploymentId != target.DeploymentId || sample.Generation != target.Generation || sample.AttemptId != latest.Id ||
            sample.FinishedAt is null || sample.Payload != RolloutJson.Encode(observations[member.Subject])) return null;
        var checkpoint = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(row => row.DeploymentId == target.DeploymentId &&
            row.Generation == target.Generation && row.Stage == "WorkloadsSubmitted", token);
        var evidence = RolloutJson.Encode(new SubmittedProof(1, "WorkloadsSubmitted", target.DeploymentId, target.Generation,
            target.Fingerprint, [member.Origin]));
        if (checkpoint is null || checkpoint.Id != captured.Checkpoint || checkpoint.FormatVersion != 1 ||
            checkpoint.InputFingerprint != source.Fingerprint || checkpoint.EvidenceJson != evidence ||
            checkpoint.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(evidence)) return null;
        var expired = await ReadExpiryAsync(db, latest, source, member.Subject, token) is not null;
        await PostgreSqlDeploymentExecutionAdmission.ReleaseAsync(db, target.DeploymentId, target.Generation, Now(), token);
        return captured with { Source = source, Members = [member with { Loaded = loaded, Attempt = latest, Expired = expired }] };
    }

    private static async Task<WaitDependency[]> ReadWaitDependenciesAsync(ManifestCatalogDbContext db, Guid deployment,
        IEnumerable<(long Generation, string Operation)> keys, CancellationToken token)
    {
        var dependencies = new List<WaitDependency>();
        foreach (var group in keys.GroupBy(row => row.Generation).OrderBy(group => group.Key))
        {
            var generation = group.Key;
            var ids = group.Select(row => row.Operation).ToArray();
            var rows = await (from operation in db.DurableOperations.AsNoTracking()
                              join intent in db.ActionIntents.AsNoTracking()
                                  on new { operation.DeploymentId, operation.Generation, operation.OperationId }
                                  equals new { intent.DeploymentId, intent.Generation, intent.OperationId }
                              join output in db.OperationOutputs.AsNoTracking()
                                  on new { operation.DeploymentId, operation.Generation, operation.OperationId }
                                  equals new { output.DeploymentId, output.Generation, output.OperationId }
                              join attempt in db.DurableOperationAttempts.AsNoTracking()
                                  on new { operation.DeploymentId, operation.Generation, operation.OperationId, Attempt = operation.CurrentAttemptId, Number = operation.AttemptNumber }
                                  equals new { attempt.DeploymentId, attempt.Generation, attempt.OperationId, Attempt = (Guid?)attempt.AttemptId, Number = attempt.AttemptNumber }
                              join observation in db.ActionObservations.AsNoTracking().Where(row => row.Confirmed)
                                  on new { operation.DeploymentId, operation.Generation, operation.OperationId }
                                  equals new { observation.DeploymentId, observation.Generation, observation.OperationId } into confirmations
                              from observation in confirmations.DefaultIfEmpty()
                              where operation.DeploymentId == deployment && operation.Generation == generation && ids.Contains(operation.OperationId) &&
                                  operation.State == nameof(DurableOperationState.Succeeded) && attempt.DispatchedAt == operation.DispatchedAt && attempt.FinishedAt != null
                              select new WaitDependency(operation.Generation, operation.OperationId, intent.Marker, intent.ManagedIdentity, intent.CheckpointId,
                                  intent.ActionContract, intent.Payload, operation.CurrentAttemptId, operation.AttemptNumber,
                                  operation.DispatchedAt, operation.FinalizedAt, operation.ReasonCode, attempt.Outcome, attempt.FinishedAt,
                                  (Guid?)observation.Id, (Guid?)observation.AttemptId, observation.Receipt, output.Contract, output.Key, output.Payload)).ToArrayAsync(token);
            if (rows.Length != ids.Length || rows.Select(row => row.Operation).Distinct(StringComparer.Ordinal).Count() != ids.Length)
                throw new InvalidDataException("Wait readiness dependency receipt differs.");
            dependencies.AddRange(rows.OrderBy(row => row.Operation, StringComparer.Ordinal));
        }
        return dependencies.ToArray();
    }

    private static Task<OwnedObjectRow[]> WaitOwnedObjectsAsync(ManifestCatalogDbContext db, Guid managed, CancellationToken token) =>
        db.OwnedObjects.AsNoTracking().Where(row => row.ManagedWorkloadId == managed).OrderBy(row => row.Role).ToArrayAsync(token);

    private static (Guid, long, string, string, string, int, string) WaitObjectIdentity(OwnedObjectRow row) =>
        (row.DeploymentId, row.Generation, row.OperationId, row.Role, row.Contract, row.Format, row.Payload);

    private static Task<RuntimeIdentityBindingRow?> WaitIdentityBindingAsync(ManifestCatalogDbContext db, Guid managed, CancellationToken token) =>
        db.RuntimeIdentityBindings.AsNoTracking().SingleOrDefaultAsync(row => row.ManagedWorkloadId == managed, token);

    private static (Guid, Guid, Guid, Guid, long, string, string, string, string, int, string)? WaitBindingIdentity(RuntimeIdentityBindingRow? row) =>
        row is null ? null : (row.Id, row.InstallationId, row.EnvironmentId, row.ProviderId, row.ConfigurationRevision,
            row.Authenticator, row.Audience, row.Role, row.Contract, row.Format, row.ValidationPayload);

    private static string Logical(ProviderInput.Workload value) => "Workload/" + value.Component.Value + "/" + value.Id.Value;
    private static string[] Targets(DeploymentGenerationRow source, out int retainedWorkloads, out DurableOperationGraph graph)
    {
        var inputs = source.Inputs();
        var targets = inputs.Configuration!.Manifest.Spec.Components.SelectMany(c => c.Value.Workloads.Keys.Select(w =>
            Logical(new(c.Key, w)))).Order(StringComparer.Ordinal).ToArray();
        // Retain the accepted configuration-preparation recipient bound; never silently truncate a set.
        graph = DurableOperationGraphCodec.Decode(source.GraphJson);
        if ((targets.Length == 0) != WorkloadUpdateDocument.EmptyAfterWithdrawal(graph.WorkloadUpdate?.Document) ||
            targets.Length > 512 || !targets.SequenceEqual(inputs.Providers.Entries.Keys.OfType<ProviderInput.Workload>()
            .Select(Logical).Order(StringComparer.Ordinal))) throw new InvalidDataException("Unsupported observation target set.");
        var members = graph.WorkloadUpdate?.Document.Members;
        var retained = members?.Where(x => x.RetainsDeployment).Select(x => "Workload/" + x.Component + "/" + x.Workload)
            .ToHashSet(StringComparer.Ordinal);
        retainedWorkloads = retained?.Count ?? 0;
        return retainedWorkloads == 0 ? targets : targets.Where(x => !retained!.Contains(x)).ToArray();
    }
    private Task<SubmittedSet> CaptureSubmittedAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token, bool completedRead = false) =>
        InspectSubmittedAsync(db, source, true, token, completedRead);

    private Task<SubmittedSet> CaptureWaitSubmittedAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        WaitSubmissionProof? proof, CancellationToken token, DurableAggregateCompletion.VerifiedEmptyStage? verifiedStage = null) =>
        InspectSubmittedAsync(db, source, true, token, completedRead: true, waitProof: proof, verifiedStage: verifiedStage);

    private async Task<SubmittedSet> InspectSubmittedAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, bool persist, CancellationToken token,
        bool completedRead = false, WaitSubmissionProof? waitProof = null, WorkloadSubmitInvocation? submission = null, Loaded? provisional = null, bool authorizeRetained = false,
        DurableAggregateCompletion.VerifiedEmptyStage? verifiedStage = null)
    {
        var verified = completedRead && verifiedStage?.Matches(db, source, historical: true) == true;
        if (!verified)
            source = submission is null ? await InternalGenerationAuthority.RequireStageReadAsync(db, source, token) : await submission.RequireSourceAsync(db, token);
        var targets = Targets(source, out var retainedWorkloads, out var graph);
        // The locked Wait decision just verified this source. With one target no
        // earlier member can have crossed a write or an authorization boundary.
        var singleUpdate = completedRead && persist && submission is null && waitProof is null && targets.Length == 1 &&
            db.Database.CurrentTransaction is not null && !graph.HasIncompleteSupersession &&
            graph.WorkloadUpdate?.Document is { Release: null, Applied: not null, ObsoletePublications.Length: 0 } &&
            ResourceContinuity.IsOrdinaryResourceUpdate(graph);
        var confirmed = new List<SubmittedMember>();
        var intents = await SubmittedIntentsAsync(db, source, token);
        var release = graph.WorkloadUpdate?.Document.Release;
        if (release is not { Removed.Length: > 0 } && intents.Any(intent => intent.ActionMember.StartsWith("retire:", StringComparison.Ordinal)))
            throw new InvalidDataException("Unexpected release deletion intent.");
        foreach (var subject in targets)
        {
            var candidate = SelectSubmittedAction(intents, subject);
            if (candidate is null) continue;
            var key = new DurableOperationKey(ApplicationDeploymentId.Parse(source.DeploymentId.ToString()),
                DeploymentGeneration.Create(source.Generation), OperationId.Create(candidate.OperationId));
            Loaded? loaded;
            if (submission is not null)
                loaded = await ReadSubmitTargetAsync(db, submission, source, key, candidate, provisional, token);
            else
            {
                loaded = waitProof is not null ? await RebindWaitSubmittedActionAsync(db, source, key, candidate, waitProof, token) : null;
                loaded ??= verified || singleUpdate ? await LoadVerifiedWaitActionAsync(db, source, key, candidate, verified ? verifiedStage : null, token) :
                    completedRead ? await LoadReadAsync(db, key, token) : await LoadAsync(db, key, token);
            }
            if (loaded is null || loaded.Operation.State != nameof(DurableOperationState.Succeeded)) continue;
            var (result, confirmation) = await ReadTerminalAsync(db, loaded, token); // Catalog-only proof; no terminal replay I/O.
            var origin = new RolloutOrigin(subject, candidate.ManagedIdentity, candidate.OperationId, loaded.Operation.CurrentAttemptId!.Value,
                confirmation, candidate.OutputContract, ResourcesReadyCheckpointCodec.Hash(result.Receipt!));
            var handler = (IInternalReadinessHandler)loaded.Handler;
            var seconds = handler.ObservationSeconds(candidate.Payload, result.Receipt!);
            if (seconds is < 1 or > 86400 || loaded.Operation.FinalizedAt is null) throw new InvalidDataException("Invalid submitted observation budget.");
            var initial = await db.ObservationAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
                x.Generation == source.Generation && x.Subject == subject && x.Ordinal == 1, token);
            var originJson = RolloutJson.Encode(origin);
            if (initial is null)
            {
                initial = NewObservationAttempt(source, subject, candidate.OperationId, originJson, 1, null,
                    loaded.Operation.FinalizedAt.Value, seconds, source.ActorId);
                if (persist) db.ObservationAttempts.Add(initial);
            }
            ValidateAttempt(initial, source, candidate.OperationId, originJson, seconds);
            if (initial.StartedAt != loaded.Operation.FinalizedAt || initial.Previous is not null) throw new InvalidDataException("Initial deadline anchor mismatch.");
            var latest = await db.ObservationAttempts.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation &&
                x.Subject == subject).OrderByDescending(x => x.Ordinal).FirstOrDefaultAsync(token) ?? initial;
            ValidateAttempt(latest, source, candidate.OperationId, originJson, seconds);
            var expiry = await ReadExpiryAsync(db, latest, source, subject, token);
            confirmed.Add(new(subject, loaded, result.Receipt!, origin, latest, expiry is not null));
        }
        Guid? checkpoint = null;
        var complete = confirmed.Count == targets.Length && await CompanionsConfirmedAsync(db, source, token, submission);
        RolloutOrigin[]? deletions = null;
        if (release is { Removed.Length: > 0 })
        {
            if (complete) deletions = await ReadDeletionOriginsAsync(db, source, release, intents, token);
            complete = deletions is not null;
            if (!complete && await db.GenerationStageCheckpoints.AsNoTracking().AnyAsync(row => row.DeploymentId == source.DeploymentId &&
                row.Generation == source.Generation && row.Stage == "WorkloadsSubmitted", token))
                throw new InvalidDataException("Submitted release lost its terminal inventory.");
        }
        if (complete)
        {
            var evidence = RolloutJson.Encode(new SubmittedProof(1, "WorkloadsSubmitted", source.DeploymentId, source.Generation,
                source.Fingerprint, confirmed.Select(x => x.Origin).ToArray())
            { Deletions = deletions });
            if (persist && (targets.Length != 0 || authorizeRetained))
            {
                checkpoint = await CheckpointAsync(db, source, "WorkloadsSubmitted", evidence, token);
                await PostgreSqlDeploymentExecutionAdmission.ReleaseAsync(db, source.DeploymentId, source.Generation,
                    clock.GetUtcNow(), token);
            }
            else
            {
                var saved = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
                    x.Generation == source.Generation && x.Stage == "WorkloadsSubmitted", token);
                if (saved is not null)
                {
                    if (saved.FormatVersion != 1 || saved.InputFingerprint != source.Fingerprint || saved.EvidenceJson != evidence ||
                        saved.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(evidence)) throw new InvalidDataException("Submission proof conflict.");
                    checkpoint = saved.Id;
                }
            }
        }
        return new(source, targets, confirmed.ToArray(), checkpoint, retainedWorkloads, release?.RemovedWorkloads);
    }
    private sealed record WaitSubmissionProof(DeploymentGenerationRow Source, Loaded Target,
        OwnedObjectRow[] Objects, WaitDependency[] Dependencies, RuntimeIdentityBindingRow? Binding);

    private async Task<WaitSubmissionProof?> CaptureWaitProofAsync(DurablePlanCommit accepted, string? replayRequest, CancellationToken token)
    {
        if (accepted.Generation.Value != 1) return null;
        var id = Guid.Parse(accepted.DeploymentId.ToString());
        // Dispose the snapshot before taking the write lock. Even a one-connection
        // pool must be able to advance a Wait call.
        await using var catalog = await contexts.CreateDbContextAsync(token);
        await using var tx = await catalog.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token);
        await catalog.Database.ExecuteSqlRawAsync("SET TRANSACTION READ ONLY", token);
        // An early read cannot decide the result of a later locked check.
        try
        {
            var source = await catalog.DeploymentGenerations.AsNoTracking().SingleOrDefaultAsync(row =>
                row.DeploymentId == id && row.Generation == accepted.Generation.Value, token);
            if (source is null || source.PlanId.ToString() != accepted.PlanId.ToString() ||
                source.ActorId != accepted.ActorId || source.AcceptedAt != accepted.CommittedAt ||
                DurableOperationGraphCodec.Decode(source.GraphJson).Acquisitions.WorkloadDependencies is not { Members: [var member] } ||
                !IsDirectConfirmationRoster(member) || Targets(source, out _, out _) is not [var subject])
                return null;
            if (replayRequest is not null && await catalog.ObservationRecords.AsNoTracking().AnyAsync(row => row.DeploymentId == id &&
                row.Generation == source.Generation && row.Kind == "Request" && row.Request == replayRequest, token))
                return null;
            var intent = SelectSubmittedAction(await SubmittedIntentsAsync(catalog, source, token), subject);
            if (intent is null) return null;
            var key = new DurableOperationKey(accepted.DeploymentId, accepted.Generation, OperationId.Create(intent.OperationId));
            var dependencies = new ResourceObservationReceiptIntegrity.WaitReadinessCapture(tx.TransactionId, id);
            catalog.WaitReadinessReceipts = dependencies;
            var target = await LoadReadAsync(catalog, key, token);
            if (target.Operation.State != nameof(DurableOperationState.Succeeded)) return null;
            var objects = await WaitOwnedObjectsAsync(catalog, intent.ManagedIdentity, token);
            return new(source, target, objects, await ReadWaitDependenciesAsync(catalog, id,
                dependencies.Dependencies.Concat(objects.Select(row => (row.Generation, row.OperationId))).Distinct(), token),
                await WaitIdentityBindingAsync(catalog, intent.ManagedIdentity, token));
        }
        catch (InvalidDataException) { return null; }
    }

    private async Task<Loaded?> RebindWaitSubmittedActionAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source,
        DurableOperationKey key, DurableActionIntentRow intent, WaitSubmissionProof proof, CancellationToken token)
    {
        if (!SameConfirmationSource(source, proof.Source) || source.ActorId != proof.Source.ActorId ||
            source.AcceptedAt != proof.Source.AcceptedAt || !SameConfirmationIntent(intent, proof.Target.Intent))
            return null;
        var current = await ReadActionStateAsync(db, key, token);
        var observed = proof.Target.Operation;
        if (current.State != observed.State || current.CurrentAttemptId != observed.CurrentAttemptId ||
            current.AttemptNumber != observed.AttemptNumber || current.DispatchedAt != observed.DispatchedAt ||
            current.FinalizedAt != observed.FinalizedAt || current.ReasonCode != observed.ReasonCode)
            return null;
        if (!(await WaitOwnedObjectsAsync(db, intent.ManagedIdentity, token)).Select(WaitObjectIdentity).SequenceEqual(proof.Objects.Select(WaitObjectIdentity)) ||
            WaitBindingIdentity(await WaitIdentityBindingAsync(db, intent.ManagedIdentity, token)) != WaitBindingIdentity(proof.Binding) ||
            !(await ReadWaitDependenciesAsync(db, source.DeploymentId,
                proof.Dependencies.Select(row => (row.Generation, row.Operation)), token)).SequenceEqual(proof.Dependencies))
            return null;
        var target = await RefreshBoundActionContextAsync(db, source, proof.Target with { Intent = intent, Operation = current },
            proof.Target.Context.AdoptionReceipts, token, completedRead: true);
        var metadata = await DurableAggregateCompletion.InspectMetadataAsync(db, source.DeploymentId, source.Generation,
            resourceOutputs, typedCodecs, token, resourceAdmission, internalResourceStage: true, completedRead: true);
        if (metadata is null || !await DurableAggregateCompletion.CheckCredentialMetadataAsync(db, metadata, token))
            throw new InvalidDataException("Current Resource evidence metadata unavailable.");
        return target;
    }

    private static async Task<GenerationObservationRecordRow?> ReadExpiryAsync(ManifestCatalogDbContext db, GenerationObservationAttemptRow latest,
        DeploymentGenerationRow source, string subject, CancellationToken token)
    {
        var expiry = db.ObservationRecords.Local.SingleOrDefault(x => x.AttemptId == latest.Id && x.Kind == "Expired") ??
            await db.ObservationRecords.AsNoTracking().SingleOrDefaultAsync(x => x.AttemptId == latest.Id && x.Kind == "Expired", token);
        if (expiry is not null && (expiry.FinishedAt is null || expiry.Payload != "expired" || expiry.Subject != subject ||
            expiry.DeploymentId != source.DeploymentId || expiry.Generation != source.Generation || expiry.ReservedAt != latest.Deadline))
            throw new InvalidDataException("Retained observation expiry mismatch.");
        return expiry;
    }

    private static Task<DurableActionIntentRow[]> SubmittedIntentsAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, CancellationToken token) =>
        db.ActionIntents.AsNoTracking().Where(x => x.DeploymentId == source.DeploymentId && x.Generation == source.Generation && x.SubjectKind == "Workload").ToArrayAsync(token);

    private DurableActionIntentRow? SelectSubmittedAction(DurableActionIntentRow[] intents, string subject)
    {
        var candidates = intents.Where(x => Logical((ProviderInput.Workload)Subject(x)) == subject).Select(x => (Intent: x,
            Contract: new InternalActionContract(x.SubjectContract, x.ProviderKind, x.ConfigurationContract, x.Implementation, x.ActionContract, x.InputFormat, x.OutputContract))).ToArray();
        if (candidates.Any(x => !handlers.Any(h => h.Contract == x.Contract)))
            throw new InvalidDataException("Exact submitted action handler unavailable.");
        var matches = candidates.Where(x => handlers.Any(h => h is IInternalReadinessHandler && h.Contract == x.Contract)).ToArray();
        return matches.Length > 1 ? throw new InvalidDataException("Ambiguous submitted action.") : matches.SingleOrDefault().Intent;
    }

    private static GenerationObservationAttemptRow NewObservationAttempt(DeploymentGenerationRow source, string subject, string operation,
        string origin, int ordinal, Guid? previous, DateTimeOffset start, int seconds, string actor) => new()
        {
            Id = Guid.CreateVersion7(),
            DeploymentId = source.DeploymentId,
            Generation = source.Generation,
            Subject = subject,
            OperationId = operation,
            OriginJson = origin,
            Ordinal = ordinal,
            Previous = previous,
            StartedAt = start,
            BudgetSeconds = seconds,
            Deadline = start.AddSeconds(seconds),
            Actor = actor
        };
    private static void ValidateAttempt(GenerationObservationAttemptRow attempt, DeploymentGenerationRow source, string operation, string origin, int seconds)
    {
        if (attempt.Id == Guid.Empty || attempt.DeploymentId != source.DeploymentId || attempt.Generation != source.Generation || attempt.OperationId != operation ||
            attempt.OriginJson != origin || attempt.Ordinal < 1 || attempt.BudgetSeconds != seconds || attempt.Deadline != attempt.StartedAt.AddSeconds(seconds))
            throw new InvalidDataException("Immutable observation authority mismatch.");
    }
    private async Task<Guid> CheckpointAsync(ManifestCatalogDbContext db, DeploymentGenerationRow source, string stage, string evidence, CancellationToken token)
    {
        if (System.Text.Encoding.UTF8.GetByteCount(evidence) > 2097152) throw new InvalidDataException("Checkpoint evidence bound exceeded.");
        var saved = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == source.DeploymentId &&
            x.Generation == source.Generation && x.Stage == stage, token);
        if (saved is not null)
        {
            if (saved.FormatVersion != 1 || saved.InputFingerprint != source.Fingerprint || saved.EvidenceJson != evidence ||
                saved.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(evidence)) throw new InvalidDataException("Checkpoint origin conflict.");
            return saved.Id;
        }
        var row = new GenerationStageCheckpointRow
        {
            Id = Guid.CreateVersion7(),
            DeploymentId = source.DeploymentId,
            Generation = source.Generation,
            Stage = stage,
            FormatVersion = 1,
            InputFingerprint = source.Fingerprint,
            EvidenceJson = evidence,
            EvidenceFingerprint = ResourcesReadyCheckpointCodec.Hash(evidence),
            ConfirmedAt = Now()
        };
        db.GenerationStageCheckpoints.Add(row); return row.Id;
    }
    private static async Task<GenerationStageCheckpointRow?> SavedReadyAsync(ManifestCatalogDbContext db, SubmittedSet set, CancellationToken token)
    {
        var saved = await db.GenerationStageCheckpoints.AsNoTracking().SingleOrDefaultAsync(x => x.DeploymentId == set.Source.DeploymentId &&
            x.Generation == set.Source.Generation && x.Stage == "RolloutReady", token);
        if (saved is null) return null;
        if (saved.FormatVersion != 1 || saved.InputFingerprint != set.Source.Fingerprint ||
            saved.EvidenceFingerprint != ResourcesReadyCheckpointCodec.Hash(saved.EvidenceJson)) throw new InvalidDataException("Readiness checkpoint corrupt.");
        var proof = JsonSerializer.Deserialize(saved.EvidenceJson, RolloutMetadata.Default.ReadyProof)
            ?? throw new InvalidDataException("Readiness checkpoint unavailable.");
        if (proof.Format != 1 || proof.Stage != "RolloutReady" || proof.Deployment != set.Source.DeploymentId || proof.Generation != set.Source.Generation ||
            proof.InputFingerprint != set.Source.Fingerprint || proof.Submitted != set.Checkpoint || proof.Members.Length != set.Targets.Length ||
            !proof.Members.Select(x => x.Origin.Subject).SequenceEqual(set.Targets)) throw new InvalidDataException("Readiness checkpoint origin mismatch.");
        string? request = null; int? round = null;
        foreach (var member in proof.Members)
        {
            var original = set.Members.Single(x => x.Subject == member.Origin.Subject);
            var sample = await db.ObservationRecords.AsNoTracking().SingleOrDefaultAsync(x => x.Id == member.Observation, token);
            var authority = await db.ObservationAttempts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == member.Attempt, token);
            if (sample is null || sample.Kind != "Read" || sample.AttemptId != member.Attempt || sample.DeploymentId != set.Source.DeploymentId ||
                sample.Generation != set.Source.Generation || sample.Subject != member.Origin.Subject || sample.Payload is null || authority is null ||
                authority.OriginJson != RolloutJson.Encode(original.Origin) || member.Origin != original.Origin ||
                request is not null && sample.Request != request || round is not null && sample.Ordinal != round)
                throw new InvalidDataException("Readiness checkpoint evidence mismatch.");
            var observed = RolloutJson.Observation(sample.Payload);
            if (!observed.Satisfied || !((IInternalReadinessHandler)original.Loaded.Handler).ValidateObservation(
                original.Loaded.Intent.Payload, original.Receipt, observed)) throw new InvalidDataException("Readiness checkpoint evidence invalid.");
            request = sample.Request; round = sample.Ordinal;
        }
        return saved;
    }
}
