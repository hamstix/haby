using System.Data;
using Haby.Application;
using Haby.Domain;
using Microsoft.EntityFrameworkCore;

namespace Haby.Persistence.PostgreSql;

// A read-only observation belongs to one exact proposed or accepted decision.
// The catalog snapshot ends before any external read. Callers independently
// rebind the accepted source and current rights under their existing owner lock.
internal sealed class RetainedWorkloadObservation
{
    private readonly Guid deployment;
    private readonly long desired;
    private readonly long applied;
    private readonly string fingerprint;

    private RetainedWorkloadObservation(Guid deployment, long desired, long applied, string fingerprint)
    {
        this.deployment = deployment;
        this.desired = desired;
        this.applied = applied;
        this.fingerprint = fingerprint;
    }

    internal static bool Required(DurableOperationGraph graph) => graph.HasIncompleteSupersession &&
        graph.WorkloadUpdate!.Document.Members.Any(member => member.RetainsDeployment);

    internal static async Task<RetainedWorkloadObservation?> ObserveAsync(IDbContextFactory<ManifestCatalogDbContext> contexts,
        DurablePlanningInputs inputs, DurableOperationGraph graph, IReadOnlyList<IInternalActionHandler> handlers,
        IReadOnlyList<IProviderConfigurationCodec> codecs, bool accepted, CancellationToken token)
    {
        if (!Required(graph)) return null;
        var update = graph.WorkloadUpdate!.Document;
        var prior = update.Applied ?? throw new InvalidDataException("Retained Workload Applied baseline unavailable.");
        var desired = accepted ? update.TargetGeneration : update.ReplacedDesiredGeneration!.Value;
        var fingerprint = DurableOperationGraphCodec.Fingerprint(inputs, graph);
        var prepared = new List<(IInternalActionHandler Handler, IInternalWorkloadCorrectionPlanner Adapter, InternalActionContext Context,
            CorrectivePhysicalWorkloadFact Physical, CorrectiveConfirmedObject Confirmation)>();
        await using (var db = await contexts.CreateDbContextAsync(token))
        await using (var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, token))
        {
            var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == update.Deployment, token);
            if (accepted && owner.DesiredGeneration == desired && owner.AppliedGeneration == desired) return null;
            if (owner.DesiredGeneration != desired || owner.AppliedGeneration != prior.Generation ||
                owner.EnvironmentRecordId.ToString() != inputs.Environment.ToString() || owner.ApplicationRecordId.ToString() != inputs.Revision.ApplicationRecordId.ToString())
                throw new InvalidDataException("Retained Workload owner changed.");
            var source = await db.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == owner.Id && row.Generation == desired, token);
            source = await InternalGenerationAuthority.RequireStageAsync(db, source, token);
            await InternalGenerationAuthority.RequireCurrentStageRightsAsync(db, source, token);
            if (accepted ? source.Fingerprint != fingerprint || source.GraphJson != DurableOperationGraphCodec.Encode(graph) :
                source.PlanId != update.SupersededIncomplete!.Plan || source.Fingerprint != update.SupersededIncomplete.Fingerprint)
                throw new InvalidDataException("Retained Workload source changed.");
            var baseline = await DirectResourceAdmission.ReadAppliedStateAsync(db, owner, token);
            if (baseline?.Roster is not { } roster || baseline.Source.PlanId != prior.Plan || baseline.Source.Fingerprint != prior.Fingerprint ||
                roster.Anchor.Id != prior.Completion || roster.Anchor.EvidenceFingerprint != prior.CompletionHash)
                throw new InvalidDataException("Retained Workload Applied origin differs.");
            var version = await db.Revisions.AsNoTracking().Where(row => row.ApplicationRecordId == baseline.Source.ApplicationRecordId &&
                row.LocalRevisionNumber == baseline.Source.RevisionNumber).Select(row => row.ApplicationVersion).SingleAsync(token);
            var targetVersion = await db.Revisions.AsNoTracking().Where(row => row.ApplicationRecordId == owner.ApplicationRecordId &&
                row.LocalRevisionNumber == inputs.Revision.RevisionNumber.Value).Select(row => row.ApplicationVersion).SingleAsync(token);
            var acquisitions = PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(roster.Managed);
            foreach (var member in update.Members.Where(member => member.RetainsDeployment))
            {
                var fact = roster.Facts.Single(row => row.ManagedWorkloadId == member.ManagedIdentity && row.Role == AppliedMemberFacts.PrimaryRole);
                var exact = member.ConfirmedExisting ?? throw new InvalidDataException("Retained Workload confirmation unavailable.");
                var terminal = await AppliedMemberFacts.ReadActionAsync(db, fact, token);
                var intent = terminal.Intent;
                if (fact.Retired || fact.FactGeneration != member.OriginGeneration || fact.OperationId != member.Operation ||
                    fact.AttemptId != member.Attempt || fact.ConfirmationId != member.Observation || intent.ActionContract != exact.Action ||
                    intent.InputFingerprint != exact.OriginFingerprint || ResourcesReadyCheckpointCodec.Hash(intent.Payload) != exact.IntentHash ||
                    ResourcesReadyCheckpointCodec.Hash(terminal.Output.Payload) != exact.ReceiptHash)
                    throw new InvalidDataException("Retained Workload terminal differs.");
                var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
                var provider = baseline.Inputs.Providers.Entries[subject];
                if (exact.InitialTarget?.MatchesCurrent(inputs, member.Component, member.Workload) != true ||
                    intent.ProviderId.ToString() != provider.Instance.ToString() || intent.ConfigurationRevision != provider.Configuration.Value)
                    throw new InvalidDataException("Retained Workload target differs.");
                var revision = await db.ProviderConfigurationRevisions.AsNoTracking().SingleAsync(row => row.ProviderInstanceId == intent.ProviderId &&
                    row.EnvironmentRecordId == owner.EnvironmentRecordId && row.RevisionNumber == intent.ConfigurationRevision && row.IsSealed, token);
                var registered = handlers.Where(item => item.Contract == new InternalActionContract(intent.SubjectContract, intent.ProviderKind,
                    intent.ConfigurationContract, intent.Implementation, intent.ActionContract, intent.InputFormat, intent.OutputContract)).ToArray();
                var codec = codecs.SingleOrDefault(item => item.ProviderKindId == intent.ProviderKind && item.ShapeId == revision.ConfigurationShapeId &&
                    item.PayloadFormatVersion == revision.PayloadFormatVersion);
                if (registered is not [var handler] || handler is not IInternalWorkloadCorrectionPlanner adapter || codec is null ||
                    revision.ImplementationId != intent.Implementation)
                    throw new InvalidDataException("Retained Workload observation adapter unavailable.");
                var operation = new DurableOperationKey(ApplicationDeploymentId.Parse(owner.Id.ToString()), DeploymentGeneration.Create(intent.Generation), OperationId.Create(intent.OperationId));
                var physical = new CorrectivePhysicalWorkloadFact(operation, member.ManagedIdentity, intent.Marker, intent.Payload, terminal.Output.Payload);
                var context = new InternalActionContext(operation, baseline.Inputs, subject, provider, codec.Encode(codec.Decode(revision.PayloadJson)),
                    version, intent.Marker, member.ManagedIdentity, InternalPlacementInput.Decode(provider.Placement!).Declaration,
                    RetainedAdoption: acquisitions?.RequireMember(subject).Member)
                {
                    ConfirmedFact = await AppliedMemberFacts.PrimaryFactAsync(db, baseline.Source, operation, terminal, baseline.Graph.WorkloadUpdate?.Document, token),
                    MaintenanceTarget = member.Maintenance
                };
                var delta = adapter.CaptureCorrection(baseline.Inputs, version, inputs, targetVersion, subject, context.RetainedAdoption);
                var captured = adapter.CapturePhysicalCorrection(context, inputs, targetVersion, physical);
                if (member.RetainedMaintenanceRequest != context.ConfirmedFact.Maintenance?.Request ||
                    delta.PreviousImage != delta.TargetImage || delta.Replicas is not null || delta.MinReadySeconds is not null ||
                    delta.RolloutSeconds is not null || delta.Document is not null || delta.Selection is not null ||
                    captured.Confirmation != exact.Confirmation || captured.Delta != member.Delta || !handler.Validate(context, intent.Payload))
                    throw new InvalidDataException("Retained Workload full physical target differs.");
                AppliedMemberFacts.RequireCorrectivePhysicalMember(update.RetainedObjects, member.ManagedIdentity, terminal, captured.Object);
                if (handler is IInternalWorkloadUpdatePlanner named && named.UsesCompanionTransitions(context))
                    context = context with
                    {
                        ConfirmedFact = context.ConfirmedFact! with
                        {
                            CurrentCompanions = await PostgreSqlDurableDeploymentPlanner.ReadConfirmedNamedCompanionsAsync(db, baseline, context, update, token)
                        }
                    };
                else if (context.RetainedAdoption is not null)
                    context = context with { AdoptionReceipts = await InternalDurableActions.ReadLegacyDependencyReceiptsAsync(db, context, roster.Facts, token) };
                var documents = handler.PreparationDocuments(context);
                if (documents.Count != 0)
                {
                    var binding = await db.RuntimeIdentityBindings.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == member.ManagedIdentity, token);
                    InternalRuntimePublication.ValidateBinding(binding);
                    var identity = await db.OwnedObjects.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == member.ManagedIdentity && row.Role == binding.Role, token);
                    var publications = update.RetainedPublications.Where(item => item.Binding == binding.Id).ToArray();
                    context = context with
                    {
                        Runtime = await InternalRuntimePublication.RetainedRuntimeAsync(db, baseline.Source,
                        roster.Managed.Single(row => row.Id == member.ManagedIdentity), binding, identity, publications, documents, token)
                    };
                }
                prepared.Add((handler, adapter, context, physical, exact.Confirmation));
            }
        }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token);
        budget.CancelAfter(TimeSpan.FromSeconds(20));
        foreach (var item in prepared)
        {
            InternalActionResult observed;
            try
            {
                if (item.Context.MaintenanceTarget is { } maintenance)
                {
                    if (item.Handler is not IInternalWorkloadMaintenance adapter ||
                        await adapter.CaptureMaintenanceAsync(item.Context, item.Physical.Intent, item.Physical.Receipt, budget.Token) is not { } current ||
                        current.Uid != item.Confirmation.Identity || current.Uid != maintenance.Uid || current.Replicas != maintenance.EffectiveReplicas)
                        throw new InvalidDataException("Retained Workload maintenance projection differs.");
                    continue;
                }
                observed = await item.Handler.ObserveAsync(item.Context, item.Physical.Intent, budget.Token);
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { throw new InvalidDataException("Retained Workload observation budget expired."); }
            if (observed.Outcome != InternalActionOutcome.Confirmed || observed.Receipt is null ||
                !item.Handler.ValidateReceipt(item.Context, item.Physical.Intent, observed.Receipt, true) ||
                item.Adapter.CapturePhysicalCorrection(item.Context, item.Context.Inputs, item.Context.ApplicationVersion,
                    item.Physical with { Receipt = observed.Receipt }).Confirmation != item.Confirmation)
                throw new InvalidDataException("Retained live Workload projection differs.");
        }
        return new(update.Deployment, desired, prior.Generation, fingerprint);
    }

    internal static async Task RequireRuntimeMatchAsync(ManifestCatalogDbContext db, RetainedWorkloadObservation? observed,
        ApplicationDeploymentRow owner, DurablePlanningInputs inputs, DurableOperationGraph graph, CancellationToken token)
    {
        RequireMatch(observed, owner, inputs, graph);
        if (!Required(graph)) return;
        var update = graph.WorkloadUpdate!.Document;
        var members = update.Members.Where(member => member.RetainsDeployment).ToArray();
        var managed = members.Select(member => member.ManagedIdentity).ToArray();
        var owned = await db.OwnedObjects.AsNoTracking().Where(row => managed.Contains(row.ManagedWorkloadId)).Take(1025).ToArrayAsync(token);
        var states = await db.ManagedObjectStates.AsNoTracking().Where(row => managed.Contains(row.ManagedWorkloadId)).Take(1025).ToArrayAsync(token);
        var actual = owned.Select(row => new WorkloadUpdateObject(row.ManagedWorkloadId, row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId))
            .Concat(states.Select(row => new WorkloadUpdateObject(row.ManagedWorkloadId, "Current/" + row.Role, row.Contract, row.Format, row.Payload, row.Generation, row.OperationId))).ToArray();
        var expected = update.RetainedObjects.Where(item => managed.Contains(item.ManagedIdentity)).ToArray();
        if (owned.Any(row => row.DeploymentId != owner.Id) || states.Any(row => row.DeploymentId != owner.Id) ||
            actual.Length != expected.Length || !actual.ToHashSet().SetEquals(expected))
            throw new InvalidDataException("Retained Workload current physical facts changed.");
    }

    internal static void RequireMatch(RetainedWorkloadObservation? observed, ApplicationDeploymentRow owner, DurablePlanningInputs inputs, DurableOperationGraph graph)
    {
        if (Required(graph) && (observed is null || owner.Id != observed.deployment || owner.DesiredGeneration != observed.desired ||
            owner.AppliedGeneration != observed.applied || DurableOperationGraphCodec.Fingerprint(inputs, graph) != observed.fingerprint))
            throw new InvalidDataException("Retained Workload observation no longer matches the current decision.");
    }
}
