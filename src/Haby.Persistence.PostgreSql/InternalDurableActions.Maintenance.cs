using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

internal sealed partial class InternalDurableActions
{
    private sealed record MaintenanceOrigin(Loaded Loaded, string Receipt, IInternalWorkloadMaintenance Adapter, DeploymentGenerationRow Applied);

    internal static string MaintenanceFingerprint(Guid[] members)
    {
        if (members.Length is 0 or > 128 || members.Contains(Guid.Empty) || members.Distinct().Count() != members.Length)
            throw new InvalidDataException("Exact maintenance membership required.");
        return ResourcesReadyCheckpointCodec.Hash(string.Join(",", members.Select(id => id.ToString("N")).Order(StringComparer.Ordinal)));
    }

    internal async ValueTask<WorkloadMaintenanceReply> MaintainWorkloadsAsync(WorkloadMaintenanceSelection selection, string actor, CancellationToken token)
    {
        await using var catalog = await contexts.CreateDbContextAsync(token);
        var deployment = await (from owner in catalog.ApplicationDeployments.AsNoTracking()
                                join app in catalog.Applications.AsNoTracking() on owner.ApplicationRecordId equals app.Id
                                join env in catalog.Environments.AsNoTracking() on owner.EnvironmentRecordId equals env.Id
                                where app.ApplicationId == selection.Application.Value && env.EnvironmentId == selection.Environment.Value
                                select owner.Id).SingleOrDefaultAsync(token);
        if (deployment == Guid.Empty) return new(selection.Request, "scope-unavailable");
        return await serialization.RunDeploymentAsync<WorkloadMaintenanceReply>(ApplicationDeploymentId.Parse(deployment.ToString()), async () =>
        {
            var request = await ReserveMaintenanceAsync(deployment, selection, actor, token);
            if (request is null) return new(selection.Request, "refused", deployment);
            await using var db = await contexts.CreateDbContextAsync(token);
            var members = await db.WorkloadMaintenanceMembers.AsNoTracking().Where(row => row.RequestId == request.Id).OrderBy(row => row.ManagedWorkloadId).Take(129).ToArrayAsync(token);
            if (members.Length is 0 or > 128 || members.Any(row => row.DeploymentId != deployment) ||
                MaintenanceFingerprint(members.Select(row => row.ManagedWorkloadId).ToArray()) != request.MemberFingerprint)
                return new(selection.Request, "refused", deployment);
            foreach (var member in members.Where(row => row.State is not ("Completed" or "Refused")))
                await AdvanceMaintenanceAsync(request, member.ManagedWorkloadId, token);
            var results = await (from member in db.WorkloadMaintenanceMembers.AsNoTracking().Where(row => row.RequestId == request.Id)
                                 join workload in db.ManagedWorkloads.AsNoTracking() on member.ManagedWorkloadId equals workload.Id
                                 orderby workload.Component, workload.Workload
                                 select new WorkloadMaintenanceMemberResult(workload.Component, workload.Workload, member.State, member.Code,
                                     member.StopReference, member.SavedReplicas, member.Uid)).ToArrayAsync(token);
            if (results.Length != members.Length) return new(selection.Request, "refused", deployment);
            var status = results.All(member => member.State == "Completed") ? "completed" : results.All(member => member.State == "Refused") ? "refused" :
                results.Any(member => member.State is not ("Completed" or "Refused")) ? "pending" : "partial";
            return new(selection.Request, status, deployment, request.Generation, results);
        }, token);
    }

    private async Task<WorkloadMaintenanceRequestRow?> ReserveMaintenanceAsync(Guid deployment, WorkloadMaintenanceSelection selection, string actor, CancellationToken token)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        await DurableAggregateCompletion.LockAsync(db, deployment, token);
        var existing = await db.WorkloadMaintenanceRequests.AsNoTracking().SingleOrDefaultAsync(row => row.Id == selection.Request, token);
        if (existing is not null)
            return existing.DeploymentId == deployment && existing.Kind == selection.Kind.ToString() && existing.Component == selection.Component?.Value &&
                existing.Workload == selection.Workload?.Value && existing.ExpectedStopReference == selection.ExpectedStopReference && existing.ExpectedGeneration == selection.ExpectedGeneration && existing.TargetReplicas == selection.Replicas && existing.Actor == actor ? existing : null;
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == deployment, token);
        if (owner.AppliedGeneration != owner.DesiredGeneration || selection.ExpectedGeneration is { } expected && owner.AppliedGeneration != expected) return null;
        var applied = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
        if (applied?.Roster is not { } roster) return null;
        var component = selection.Component?.Value;
        var workloadName = selection.Workload?.Value;
        var selected = roster.Managed.Where(row => (component == null || row.Component == component) &&
            (workloadName == null || row.Workload == workloadName))
            .OrderBy(row => row.Component, StringComparer.Ordinal).ThenBy(row => row.Workload, StringComparer.Ordinal).ToArray();
        if (selected.Length is 0 or > 128 || selection.Workload is not null && selected.Length != 1 || selection.ExpectedStopReference is not null && selected.Length != 1 ||
            selected.Any(row => row.EnvironmentId != owner.EnvironmentRecordId || row.ApplicationId != owner.ApplicationRecordId)) return null;
        var request = new WorkloadMaintenanceRequestRow
        {
            Id = selection.Request,
            DeploymentId = deployment,
            Generation = owner.DesiredGeneration,
            Kind = selection.Kind.ToString(),
            MemberFingerprint = MaintenanceFingerprint(selected.Select(row => row.Id).ToArray()),
            Component = selection.Component?.Value,
            Workload = selection.Workload?.Value,
            ExpectedStopReference = selection.ExpectedStopReference,
            ExpectedGeneration = selection.ExpectedGeneration,
            TargetReplicas = selection.Replicas,
            Actor = actor,
            AcceptedAt = Now()
        };
        var kind = EffectiveKind(request);
        var ids = selected.Select(row => row.Id).ToArray();
        var open = await db.WorkloadMaintenanceMembers.AsNoTracking().Where(row => ids.Contains(row.ManagedWorkloadId) &&
            (row.ActiveHold || row.State == "Accepted" || row.State == "Prepared" || row.State == "Dispatched")).ToArrayAsync(token);
        var origins = await ReadMaintenanceOriginsAsync(db, applied, selected, token);
        db.WorkloadMaintenanceRequests.Add(request);
        foreach (var workload in selected)
        {
            var origin = origins[workload.Id];
            var member = new WorkloadMaintenanceMemberRow
            {
                RequestId = request.Id,
                DeploymentId = deployment,
                ManagedWorkloadId = workload.Id,
                OriginGeneration = origin.Loaded.Intent.Generation,
                OriginOperation = origin.Loaded.Intent.OperationId,
                State = "Accepted",
                Code = "maintenance-accepted"
            };
            var hold = open.SingleOrDefault(row => row.ManagedWorkloadId == workload.Id && row.ActiveHold);
            var pending = open.Any(row => row.ManagedWorkloadId == workload.Id && row.State is "Accepted" or "Prepared" or "Dispatched");
            if (kind == WorkloadMaintenanceKind.Stop && hold is not null) CopyHold(member, hold);
            if (kind == WorkloadMaintenanceKind.Stop && hold is { State: "Completed" } && !pending)
            {
                member.State = "Completed"; member.Code = "existing-stop-reference"; member.CompletedAt = Now();
            }
            else if (pending || kind is WorkloadMaintenanceKind.Restart or WorkloadMaintenanceKind.Scale && hold is not null ||
                kind == WorkloadMaintenanceKind.Stop && hold is not null ||
                kind == WorkloadMaintenanceKind.Start && (hold is not { State: "Completed" } ||
                    selection.ExpectedStopReference is { } stop && hold.StopReference != stop))
            {
                member.State = "Refused"; member.Code = "maintenance-conflict"; member.CompletedAt = Now();
            }
            else if (kind == WorkloadMaintenanceKind.Start) CopyHold(member, hold!);
            db.WorkloadMaintenanceMembers.Add(member);
        }
        await db.SaveChangesAsync(token);
        await tx.CommitAsync(token);
        return request;
    }

    internal static Task<bool> HasPendingMaintenanceAsync(ManifestCatalogDbContext db, Guid deployment, CancellationToken token) =>
        db.WorkloadMaintenanceMembers.AsNoTracking().AnyAsync(row => row.DeploymentId == deployment &&
            (row.State == "Accepted" || row.State == "Prepared" || row.State == "Dispatched"), token);

    internal static async Task<Dictionary<Guid, WorkloadMaintenanceBaseline>> CaptureMaintenanceBaselinesAsync(ManifestCatalogDbContext db, Guid deployment, long generation, CancellationToken token, bool allowPending = false,
        Dictionary<Guid, int>? starts = null)
    {
        if (!allowPending && await HasPendingMaintenanceAsync(db, deployment, token))
            throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.BaselineUnavailable);
        var rows = await (from member in db.WorkloadMaintenanceMembers.AsNoTracking()
                          join request in db.WorkloadMaintenanceRequests.AsNoTracking() on member.RequestId equals request.Id
                          where member.DeploymentId == deployment && (member.CurrentReplicaBaseline || member.ActiveHold && member.State == "Completed")
                          select new { Member = member, Request = request }).ToArrayAsync(token);
        var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Generation == generation, token);
        var update = DurableOperationGraphCodec.Decode(source.GraphJson).WorkloadUpdate?.Document;
        var result = new Dictionary<Guid, WorkloadMaintenanceBaseline>();
        foreach (var item in rows)
        {
            var member = item.Member;
            if (!member.CurrentReplicaBaseline || item.Request.Generation > generation ||
                CompletedMaintenance(item.Request, member) is not { } baseline || member.ActiveHold != (baseline.StopReference is not null))
                throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
            if (item.Request.Generation != generation && update?.Members.SingleOrDefault(value => value.ManagedIdentity == member.ManagedWorkloadId)?.Maintenance != baseline)
            {
                if (member.ActiveHold) throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
                continue;
            }
            if (member.ActiveHold && starts is not null)
            {
                var target = item.Request.Generation == generation ? member.SavedReplicas :
                    update?.Members.Single(value => value.ManagedIdentity == member.ManagedWorkloadId).StartReplicas;
                if (target is not (>= 0 and <= 10000) || !starts.TryAdd(member.ManagedWorkloadId, target.Value))
                    throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
            }
            if (!result.TryAdd(member.ManagedWorkloadId, baseline)) throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
        }
        return result;
    }

    // CurrentReplicaBaseline and ActiveHold rotate. They authorize the next target
    // separately and cannot identify the maintenance that authorized an older write.
    internal static async Task<WorkloadMaintenanceBaseline> ReadWrittenMaintenanceAsync(ManifestCatalogDbContext db,
        DurableActionIntentRow intent, Guid requestId, CancellationToken token)
    {
        var row = await (from member in db.WorkloadMaintenanceMembers.AsNoTracking()
                         join request in db.WorkloadMaintenanceRequests.AsNoTracking() on member.RequestId equals request.Id
                         where member.RequestId == requestId && member.ManagedWorkloadId == intent.ManagedIdentity &&
                               member.DeploymentId == intent.DeploymentId && request.Generation < intent.Generation &&
                               (request.Component == null || request.Component == intent.Component) &&
                               (request.Workload == null || request.Workload == intent.LocalId)
                         select new { Member = member, Request = request }).SingleOrDefaultAsync(token);
        if (row is null || CompletedMaintenance(row.Request, row.Member) is not { } baseline)
            throw new InvalidDataException("Retained Workload maintenance origin differs.");
        return baseline;
    }

    internal static async Task<WorkloadMaintenanceBaseline> ReadRetainedScaleAsync(ManifestCatalogDbContext db,
        DurableActionIntentRow intent, Guid requestId, long retainedGeneration, CancellationToken token)
    {
        var row = await (from member in db.WorkloadMaintenanceMembers.AsNoTracking()
                         join request in db.WorkloadMaintenanceRequests.AsNoTracking() on member.RequestId equals request.Id
                         where member.RequestId == requestId && member.ManagedWorkloadId == intent.ManagedIdentity &&
                               member.DeploymentId == intent.DeploymentId && member.OriginGeneration == intent.Generation &&
                               member.OriginOperation == intent.OperationId && request.Generation < retainedGeneration &&
                               (request.Component == null || request.Component == intent.Component) &&
                               (request.Workload == null || request.Workload == intent.LocalId)
                         select new { Member = member, Request = request }).SingleOrDefaultAsync(token);
        if (row is null || CompletedMaintenance(row.Request, row.Member) is not { } baseline ||
            baseline is { StopReference: null, EffectiveReplicas: 0 })
            throw new InvalidDataException("Retained replica declaration origin differs.");
        return baseline;
    }

    private static WorkloadMaintenanceBaseline? CompletedMaintenance(WorkloadMaintenanceRequestRow request, WorkloadMaintenanceMemberRow member)
    {
        if (request.DeploymentId != member.DeploymentId || request.Id != member.RequestId ||
            request.ExpectedGeneration is { } expected && expected != request.Generation ||
            member.OriginGeneration < 1 || member.OriginGeneration > request.Generation ||
            member.State != "Completed" || member.CompletedAt is null || member.Uid is null ||
            member.Observation is null || member.Effect is null) return null;
        var kind = EffectiveKind(request);
        if (JsonSerializer.Deserialize(member.Observation, MaintenanceMetadata.Default.WorkloadMaintenanceResult) is not
            { Outcome: WorkloadMaintenanceOutcome.Completed, Observation: { } observed, Recipients: not null } || observed.Uid != member.Uid ||
            JsonSerializer.Deserialize(member.Effect, MaintenanceMetadata.Default.WorkloadMaintenanceEffect) is not { Before: { } before } effect ||
            effect.Request != member.RequestId || effect.Kind != kind || before.Uid != member.Uid || effect.TargetReplicas != observed.Replicas ||
            kind == WorkloadMaintenanceKind.Stop && (member.StopReference is null || member.SavedReplicas != before.Replicas || observed.Replicas != 0) ||
            kind == WorkloadMaintenanceKind.Start && (member.StopReference is null || member.SavedReplicas is not (>= 0 and <= 10000) || before.Replicas != 0 ||
                request.ExpectedStopReference is { } stop && stop != member.StopReference) ||
            kind == WorkloadMaintenanceKind.Scale && (request.TargetReplicas != observed.Replicas || observed.Replicas <= 0) ||
            kind == WorkloadMaintenanceKind.Restart && (before.Replicas != observed.Replicas || observed.Replicas <= 0)) return null;
        var baseline = new WorkloadMaintenanceBaseline(request.Id, kind == WorkloadMaintenanceKind.Stop ? member.StopReference : null,
            member.Uid, request.Generation, observed.Replicas);
        return baseline.Valid ? baseline : null;
    }

    internal static async Task RequireMaintenanceBaselinesAsync(ManifestCatalogDbContext db, Guid deployment, long applied,
        WorkloadUpdateMember[] members, CancellationToken token, Dictionary<Guid, int>? starts = null, WorkloadRelease? release = null)
    {
        Dictionary<Guid, WorkloadMaintenanceBaseline> current;
        try { current = await CaptureMaintenanceBaselinesAsync(db, deployment, applied, token, starts: starts); }
        catch (WorkloadUpdateRefusedException) { throw new InvalidDataException("Workload maintenance authority unavailable."); }
        RequireMaintenanceRoster(members, release, current);
    }

    internal static void RequireMaintenanceRoster(WorkloadUpdateMember[] members, WorkloadRelease? release,
        Dictionary<Guid, WorkloadMaintenanceBaseline> current)
    {
        var removed = release?.Removed ?? [];
        if (current.Count != members.Count(member => member.Maintenance is not null) + removed.Count(item => item.Maintenance is not null) ||
            members.Any(member => member.Maintenance != current.GetValueOrDefault(member.ManagedIdentity)) ||
            removed.Any(item => item.Maintenance != current.GetValueOrDefault(item.ManagedIdentity)))
            throw new InvalidDataException("Workload maintenance authority changed.");
    }

    private static WorkloadMaintenanceKind EffectiveKind(WorkloadMaintenanceRequestRow request) =>
        request.Kind == nameof(WorkloadMaintenanceKind.Scale) && request.TargetReplicas == 0 ? WorkloadMaintenanceKind.Stop : Enum.Parse<WorkloadMaintenanceKind>(request.Kind);

    private static void CopyHold(WorkloadMaintenanceMemberRow member, WorkloadMaintenanceMemberRow hold)
    {
        member.StopReference = hold.StopReference; member.SavedReplicas = hold.SavedReplicas; member.Uid = hold.Uid;
    }

    private async Task<MaintenanceOrigin> CurrentMaintenanceOriginAsync(ManifestCatalogDbContext db, Guid deployment, Guid managed, CancellationToken token,
        ApplicationDeploymentRow? owner = null)
    {
        owner ??= await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == deployment, token);
        var applied = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
        if (applied?.Roster is not { } roster || applied.Source.DeploymentId != deployment)
            throw new InvalidDataException("Current Applied maintenance authority unavailable.");
        var workload = roster.Managed.Single(row => row.Id == managed);
        return (await ReadMaintenanceOriginsAsync(db, applied, [workload], token))[managed];
    }

    private async Task<Dictionary<Guid, MaintenanceOrigin>> ReadMaintenanceOriginsAsync(ManifestCatalogDbContext db, AppliedResourceState applied,
        IReadOnlyList<ManagedWorkloadRow> workloads, CancellationToken token)
    {
        var roster = applied.Roster ?? throw new InvalidDataException("Applied Workload membership required.");
        var source = applied.Source;
        var deployment = source.DeploymentId;
        var update = applied.Graph.WorkloadUpdate?.Document;
        var (verified, completion) = await InternalGenerationAuthority.RequireCompletedBaselineAsync(db, source, token);
        if (completion.Id != roster.Anchor.Id || completion.ResourcesReady != applied.Proof.Id)
            throw new InvalidDataException("Applied maintenance completion differs.");
        var ids = workloads.Select(workload => workload.Id).ToHashSet();
        var facts = roster.Facts.Where(row => row.Role == AppliedMemberFacts.PrimaryRole && ids.Contains(row.ManagedWorkloadId)).ToArray();
        if (facts.Length != workloads.Count || facts.Any(row => row.Retired))
            throw new InvalidDataException("Complete current maintenance membership required.");
        var actions = await AppliedMemberFacts.ReadActionsAsync(db, facts, token);
        var acquisition = PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(roster.Managed);
        var states = await db.ManagedObjectStates.AsNoTracking().Where(row => ids.Contains(row.ManagedWorkloadId) && row.Role == "deployment" && row.DeploymentId == deployment).ToArrayAsync(token);
        var owned = await db.OwnedObjects.AsNoTracking().Where(row => ids.Contains(row.ManagedWorkloadId) && row.Role == "deployment" && row.DeploymentId == deployment).ToArrayAsync(token);
        var result = new Dictionary<Guid, MaintenanceOrigin>();
        foreach (var workload in workloads)
        {
            var managed = workload.Id;
            var terminal = actions[(managed, AppliedMemberFacts.PrimaryRole)];
            var intent = terminal.Intent;
            var member = update?.Members.SingleOrDefault(item => item.ManagedIdentity == managed);
            var retained = member is { RetainsDeployment: true };
            if (intent.Component != workload.Component || intent.LocalId != workload.Workload || intent.ProviderId != workload.ProviderId)
                throw new InvalidDataException("Exact maintenance member unavailable.");
            if (retained) RequireActionIntentShape(intent);
            else RequireActionIntent(intent, verified, applied.Proof.Id);
            var key = new DurableOperationKey(ApplicationDeploymentId.Parse(deployment.ToString()), DeploymentGeneration.Create(intent.Generation), OperationId.Create(intent.OperationId));
            var subject = (ProviderInput.Workload)Subject(intent);
            var fact = await AppliedMemberFacts.PrimaryFactAsync(db, source, key, terminal, update, token);
            var (context, handler) = await ReadActionContextPinsAsync(db, verified, key, subject, intent.ActionContract,
                intent.Marker, managed, applied.Inputs, applied.Graph, token, true, requireInstallation: true, retainedPrimary: retained ? fact : null);
            if (handler is not IInternalWorkloadMaintenance adapter || handler.EstablishesIdentity ||
                (await ManagedAsync(db, verified, subject, context, handler, false, token)).Id != managed)
                throw new InvalidDataException("Exact maintenance handler required.");
            if (update is null)
                context = await AdoptionContextAsync(db, verified, applied.Graph, context, handler, token, historical: true, adoptionCheckpoint: applied.Proof.Id);
            else
            {
                context = context with { ConfirmedFact = fact, RetainedAdoption = acquisition?.MemberFor(subject) };
                if (handler is IInternalWorkloadUpdatePlanner planner && planner.UsesCompanionTransitions(context))
                    context = context with { ConfirmedFact = fact with { CurrentCompanions = await PostgreSqlDurableDeploymentPlanner.ReadConfirmedNamedCompanionsAsync(db, applied, context, update, token) } };
                else if (context.RetainedAdoption is not null)
                    context = context with { AdoptionReceipts = await ReadLegacyDependencyReceiptsAsync(db, context, roster.Facts, token) };
            }
            var runtime = await RuntimeContextAsync(db, verified, context, handler, token, completedRead: true);
            context = runtime.Context;
            if (context.Runtime is null)
            {
                if (handler.RequiresPreparedConfiguration)
                    await (configurationPreparation ?? throw new InvalidDataException("Configuration authority required.")).RequireCompleteAsync(db, verified, token, true);
                else await DurableAggregateCompletion.RequireConfigurationEvidenceAsync(db, verified, resourceOutputs, typedCodecs, resourceAdmission, token, true);
            }
            if (retained) RequireActionRegistration(intent, context, handler);
            else RequireActionContract(intent, context, handler);
            var output = terminal.Output;
            var state = states.SingleOrDefault(row => row.ManagedWorkloadId == managed);
            var ownership = owned.SingleOrDefault(row => row.ManagedWorkloadId == managed);
            if (!handler.ValidateReceipt(context, intent.Payload, output.Payload, terminal.Confirmation is not null) ||
                state is not null && (state.Generation != intent.Generation || state.OperationId != intent.OperationId || state.Payload != output.Payload) ||
                state is null && ownership is not null && (ownership.Generation != intent.Generation || ownership.OperationId != intent.OperationId || ownership.Payload != output.Payload))
                throw new InvalidDataException("Exact maintenance origin unavailable.");
            result.Add(managed, new(new(intent, terminal.Operation, context, handler), output.Payload, adapter, verified));
        }
        return result;
    }

    private async Task<bool> VerifyRetainedMaintenanceAsync(DeploymentGenerationRow source, WorkloadUpdateMember member,
        IReadinessReadAdmission admission, CancellationToken token)
    {
        if (!member.RetainsDeployment || member.Maintenance is not { } baseline ||
            baseline.EffectiveReplicas > 0 && member.RetainedReplicas?.Request != baseline.Request) return false;
        await using var db = await contexts.CreateDbContextAsync(token);
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == source.DeploymentId, token);
        if (owner.DesiredGeneration != source.Generation || owner.AppliedGeneration is not { } applied) return false;
        var retired = applied == source.Generation && baseline.EffectiveReplicas > 0;
        var active = (await CaptureMaintenanceBaselinesAsync(db, owner.Id, applied, token)).GetValueOrDefault(member.ManagedIdentity);
        if (retired ? active is not null : active != baseline) return false;
        var saved = await db.WorkloadMaintenanceMembers.AsNoTracking().SingleOrDefaultAsync(row => row.RequestId == baseline.Request &&
            row.ManagedWorkloadId == member.ManagedIdentity && row.CurrentReplicaBaseline != retired && row.ActiveHold == (baseline.StopReference != null) && row.State == "Completed", token);
        if (saved?.Effect is null || JsonSerializer.Deserialize(saved.Effect, MaintenanceMetadata.Default.WorkloadMaintenanceEffect) is not
            { } effect || effect.Request != baseline.Request || effect.TargetReplicas != baseline.EffectiveReplicas ||
            baseline.StopReference is not null && effect.Kind != WorkloadMaintenanceKind.Stop ||
            baseline is { StopReference: null, EffectiveReplicas: 0 } && effect is not { Kind: WorkloadMaintenanceKind.Start, RequiresWrite: false } ||
            effect.Before.Uid != baseline.Uid) return false;
        var origin = await CurrentMaintenanceOriginAsync(db, owner.Id, member.ManagedIdentity, token);
        if (origin.Loaded.Intent.OperationId != member.Operation ||
            retired && origin.Loaded.Context.ConfirmedFact?.RetainedScale != baseline) return false;
        // An intervening image write may have incorporated this very scale.
        // Its confirmed template, not the pre-image of the old Scale, is current.
        var incorporated = origin.Loaded.Context.ConfirmedFact is
        { WrittenScaleSuperseded: false, Maintenance: { } written } && written == baseline;
        if (!incorporated && (origin.Loaded.Intent.Generation != saved.OriginGeneration || origin.Loaded.Intent.OperationId != saved.OriginOperation))
            return false;
        var observed = await origin.Adapter.ObserveMaintenanceAsync(origin.Loaded.Context, origin.Loaded.Intent.Payload, origin.Receipt, effect, token, admission);
        return observed is { Outcome: WorkloadMaintenanceOutcome.Completed, Observation: { } snapshot, Recipients: not null } &&
            snapshot.Replicas == baseline.EffectiveReplicas && snapshot.Uid == baseline.Uid;
    }
    private async Task AdvanceMaintenanceAsync(WorkloadMaintenanceRequestRow request, Guid managed, CancellationToken token)
    {
        var kind = EffectiveKind(request);
        WorkloadMaintenanceMemberRow member;
        MaintenanceOrigin origin;
        await using (var read = await contexts.CreateDbContextAsync(token))
        {
            member = await read.WorkloadMaintenanceMembers.AsNoTracking().SingleAsync(row => row.RequestId == request.Id && row.ManagedWorkloadId == managed, token);
            if (member.State is "Completed" or "Refused") return;
            origin = await CurrentMaintenanceOriginAsync(read, request.DeploymentId, managed, token);
            if (origin.Loaded.Intent.Generation != member.OriginGeneration || origin.Loaded.Intent.OperationId != member.OriginOperation)
                throw new InvalidDataException("Maintenance origin changed.");
        }
        if (member.State == "Accepted")
        {
            if (kind != WorkloadMaintenanceKind.Stop)
            {
                await using var catalog = await contexts.CreateDbContextAsync(token);
                if (!await CanAuthorizeMaintenanceRecipientsAsync(catalog, origin, token))
                {
                    await using var refused = await contexts.CreateDbContextAsync(token);
                    await using var refusalTransaction = await refused.Database.BeginTransactionAsync(token);
                    await DurableAggregateCompletion.LockAsync(refused, request.DeploymentId, token);
                    var record = await refused.WorkloadMaintenanceMembers.SingleAsync(row => row.RequestId == request.Id && row.ManagedWorkloadId == managed, token);
                    if (record.State == "Accepted")
                    {
                        record.State = "Refused"; record.Code = "maintenance-runtime-authority-unavailable"; record.CompletedAt = Now();
                        await refused.SaveChangesAsync(token); await refusalTransaction.CommitAsync(token);
                    }
                    return;
                }
            }
            var before = await origin.Adapter.CaptureMaintenanceAsync(origin.Loaded.Context, origin.Loaded.Intent.Payload, origin.Receipt, token);
            await using var db = await contexts.CreateDbContextAsync(token);
            await using var tx = await db.Database.BeginTransactionAsync(token);
            var (row, currentOrigin) = await ValidateMaintenanceCurrentAsync(db, request, managed, token);
            if (row.State != "Accepted") return;
            var starts = new Dictionary<Guid, int>();
            var baseline = (await CaptureMaintenanceBaselinesAsync(db, request.DeploymentId, request.Generation, token, allowPending: true, starts: starts)).GetValueOrDefault(managed);
            if (before is null || baseline is not null && (baseline.Uid != before.Uid || baseline.EffectiveReplicas != before.Replicas) || kind == WorkloadMaintenanceKind.Start && (row.Uid != before.Uid || before.Replicas != 0) ||
                kind == WorkloadMaintenanceKind.Restart && before.Replicas == 0)
            {
                row.State = "Refused"; row.Code = "maintenance-capture-refused"; row.CompletedAt = Now();
                await db.SaveChangesAsync(token); await tx.CommitAsync(token); return;
            }
            if (kind == WorkloadMaintenanceKind.Stop)
            {
                row.StopReference = Guid.CreateVersion7(); row.SavedReplicas = before.Replicas; row.ActiveHold = true;
            }
            row.Uid = before.Uid;
            var replicas = kind == WorkloadMaintenanceKind.Stop ? 0 : kind == WorkloadMaintenanceKind.Start ? starts[managed] : kind == WorkloadMaintenanceKind.Scale ? request.TargetReplicas!.Value : before.Replicas;
            row.Effect = JsonSerializer.Serialize(currentOrigin.Adapter.PrepareMaintenance(currentOrigin.Loaded.Context, currentOrigin.Loaded.Intent.Payload, currentOrigin.Receipt,
                request.Id, kind, before, replicas), MaintenanceMetadata.Default.WorkloadMaintenanceEffect);
            row.State = "Prepared"; row.Code = "maintenance-prepared";
            await db.SaveChangesAsync(token); await tx.CommitAsync(token);
            member = row;
        }
        var effect = JsonSerializer.Deserialize(member.Effect ?? throw new InvalidDataException("Maintenance effect unavailable."), MaintenanceMetadata.Default.WorkloadMaintenanceEffect)
            ?? throw new InvalidDataException("Maintenance effect unavailable.");
        if (effect.Request != request.Id || effect.Kind != kind || effect.Before.Uid != member.Uid) throw new InvalidDataException("Maintenance effect mismatch.");
        if (member.State == "Dispatched")
        {
            var observed = await origin.Adapter.ObserveMaintenanceAsync(origin.Loaded.Context, origin.Loaded.Intent.Payload, origin.Receipt, effect, token);
            if (observed.Outcome != WorkloadMaintenanceOutcome.NotConfirmed)
            {
                await SaveMaintenanceResultAsync(request, managed, observed, token); return;
            }
            // Exact unchanged captured resourceVersion proves no prior effect. A repeated
            // explicit request may send the same immutable CAS; no new marker or count.
        }
        await using (var db = await contexts.CreateDbContextAsync(token))
        await using (var tx = await db.Database.BeginTransactionAsync(token))
        {
            var (row, currentOrigin) = await ValidateMaintenanceCurrentAsync(db, request, managed, token);
            if (row.State != member.State || row.Effect != member.Effect) return;
            if (kind != WorkloadMaintenanceKind.Stop && !await CanAuthorizeMaintenanceRecipientsAsync(db, currentOrigin, token))
            {
                if (row.State == "Prepared")
                {
                    row.State = "Refused"; row.Code = "maintenance-runtime-authority-unavailable"; row.CompletedAt = Now();
                    await db.SaveChangesAsync(token); await tx.CommitAsync(token);
                }
                return;
            }
            if (effect.RequiresWrite)
            {
                row.State = "Dispatched"; row.Code = "maintenance-dispatched"; row.DispatchedAt ??= Now();
            }
            await db.SaveChangesAsync(token); token.ThrowIfCancellationRequested(); await tx.CommitAsync(CancellationToken.None);
        }
        var result = effect.RequiresWrite
            ? await origin.Adapter.ExecuteMaintenanceAsync(origin.Loaded.Context, origin.Loaded.Intent.Payload, origin.Receipt, effect, token)
            : await origin.Adapter.ObserveMaintenanceAsync(origin.Loaded.Context, origin.Loaded.Intent.Payload, origin.Receipt, effect, token);
        // Execution reports Conflict/Unavailable only for a proven no-effect refusal.
        // An observation after a possible effect cannot release a pending obligation.
        var noEffect = result.Outcome is WorkloadMaintenanceOutcome.Conflict or WorkloadMaintenanceOutcome.Unavailable;
        if (effect.RequiresWrite && result.Outcome == WorkloadMaintenanceOutcome.Pending)
            result = await origin.Adapter.ObserveMaintenanceAsync(origin.Loaded.Context, origin.Loaded.Intent.Payload, origin.Receipt, effect, token);
        await SaveMaintenanceResultAsync(request, managed, result, token, noEffect);
    }

    private async Task<bool> CanAuthorizeMaintenanceRecipientsAsync(ManifestCatalogDbContext db, MaintenanceOrigin origin, CancellationToken token)
    {
        try
        {
            var context = origin.Loaded.Context;
            await RequireRuntimePermissionsAsync(db, context, token, origin.Applied);
            if (context.Runtime is not { } runtime) return true;
            var binding = await db.RuntimeIdentityBindings.AsNoTracking().SingleAsync(row => row.Id == runtime.Binding, token);
            await RequireIdentityOriginAsync(db, binding, token);
            var documents = runtime.Documents.Values.Select(value => Guid.Parse(value.ToString())).ToArray();
            var uses = await db.ConfigurationSharedUses.AsNoTracking().Where(row => documents.Contains(row.Document)).ToArrayAsync(token);
            var scopes = uses.Select(row => new SharedCredentialScope(EnvironmentRecordId.Parse(row.Environment.ToString()),
                ProviderInstanceId.Parse(row.Provider.ToString()), ProviderConfigurationRevisionNumber.Create(row.Revision), row.Slot, SharedCredentialUse.ApplicationDelivery,
                new SecretRef(SecretId.Parse(row.Secret.ToString()), SecretVersionId.Parse(row.Version.ToString()))));
            return await PostgreSqlConfigurationApplicationAuthorization.HasExactUsesAsync(db, context.Inputs.Environment, scopes, token);
        }
        catch (Exception error) when (error is InvalidDataException or InvalidOperationException) { return false; }
    }

    private async Task<(WorkloadMaintenanceMemberRow Member, MaintenanceOrigin Origin)> ValidateMaintenanceCurrentAsync(ManifestCatalogDbContext db, WorkloadMaintenanceRequestRow request, Guid managed, CancellationToken token)
    {
        await DurableAggregateCompletion.LockAsync(db, request.DeploymentId, token);
        var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == request.DeploymentId, token);
        var member = await db.WorkloadMaintenanceMembers.SingleAsync(row => row.RequestId == request.Id && row.ManagedWorkloadId == managed, token);
        var origin = await CurrentMaintenanceOriginAsync(db, request.DeploymentId, managed, token, owner);
        if (owner.AppliedGeneration != request.Generation || owner.DesiredGeneration != request.Generation ||
            origin.Loaded.Intent.Generation != member.OriginGeneration || origin.Loaded.Intent.OperationId != member.OriginOperation)
            throw new InvalidDataException("Current maintenance authority changed.");
        if (EffectiveKind(request) == WorkloadMaintenanceKind.Start && !await db.WorkloadMaintenanceMembers.AsNoTracking().AnyAsync(row =>
                row.ManagedWorkloadId == managed && row.ActiveHold && row.State == "Completed" && row.StopReference == member.StopReference && row.Uid == member.Uid && row.SavedReplicas == member.SavedReplicas, token))
            throw new InvalidDataException("Active stop changed.");
        if (EffectiveKind(request) == WorkloadMaintenanceKind.Start && member.Effect is { } stored)
        {
            var starts = new Dictionary<Guid, int>();
            var baseline = (await CaptureMaintenanceBaselinesAsync(db, request.DeploymentId, request.Generation, token, allowPending: true, starts: starts)).GetValueOrDefault(managed);
            if (baseline?.StopReference != member.StopReference || baseline?.Uid != member.Uid ||
                !starts.TryGetValue(managed, out var target) ||
                JsonSerializer.Deserialize(stored, MaintenanceMetadata.Default.WorkloadMaintenanceEffect)?.TargetReplicas != target)
                throw new InvalidDataException("Applied Start target differs.");
        }
        return (member, origin);
    }

    private async Task SaveMaintenanceResultAsync(WorkloadMaintenanceRequestRow request, Guid managed, WorkloadMaintenanceResult result, CancellationToken token, bool noEffect = false)
    {
        await using var db = await contexts.CreateDbContextAsync(token);
        await using var tx = await db.Database.BeginTransactionAsync(token);
        var (row, origin) = await ValidateMaintenanceCurrentAsync(db, request, managed, token);
        var effect = JsonSerializer.Deserialize(row.Effect ?? throw new InvalidDataException("Maintenance effect unavailable."), MaintenanceMetadata.Default.WorkloadMaintenanceEffect)
            ?? throw new InvalidDataException("Maintenance effect unavailable.");
        if (row.State != "Dispatched" && (row.State != "Prepared" || effect.RequiresWrite)) return;
        row.Code = result.Code;
        if (noEffect)
        {
            row.State = "Refused"; row.CompletedAt = Now();
            row.ActiveHold = false;
        }
        else if (result.Outcome == WorkloadMaintenanceOutcome.Completed && result.Observation is { } observation && result.Recipients is not null && observation.Uid == row.Uid && observation.Replicas == effect.TargetReplicas &&
            (EffectiveKind(request) == WorkloadMaintenanceKind.Stop || await CanAuthorizeMaintenanceRecipientsAsync(db, origin, token)))
        {
            var previous = await db.WorkloadMaintenanceMembers.SingleOrDefaultAsync(value => value.ManagedWorkloadId == managed && value.CurrentReplicaBaseline, token);
            if (previous is not null)
            {
                previous.CurrentReplicaBaseline = false;
                await db.SaveChangesAsync(token);
            }
            row.CurrentReplicaBaseline = true;
            row.State = "Completed"; row.CompletedAt = Now();
            row.Observation = JsonSerializer.Serialize(result, MaintenanceMetadata.Default.WorkloadMaintenanceResult);
            if (EffectiveKind(request) == WorkloadMaintenanceKind.Start)
            {
                var hold = await db.WorkloadMaintenanceMembers.SingleAsync(value => value.ManagedWorkloadId == managed && value.ActiveHold && value.StopReference == row.StopReference, token);
                hold.ActiveHold = false; hold.ReleasedBy = request.Id;
            }
        }
        await db.SaveChangesAsync(token); await tx.CommitAsync(CancellationToken.None);
    }
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow, RespectRequiredConstructorParameters = true)]
[JsonSerializable(typeof(WorkloadMaintenanceEffect))]
[JsonSerializable(typeof(WorkloadMaintenanceResult))]
internal partial class MaintenanceMetadata : JsonSerializerContext;
