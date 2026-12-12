using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    public override async Task<PlanningReply> CreateCorrectiveChangeSet(CreateCorrectiveChangeSetRequest request, ServerCallContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        try
        {
            var key = EnvironmentId.Create(request.EnvironmentId);
            if (request.Reference is null || !Guid.TryParseExact(request.RequestId, "D", out var requestId) || requestId == Guid.Empty)
                return Result(PlanningStatus.InvalidRequest);
            var revision = ManifestRevisionRef.Create(ApplicationRecordId.Parse(request.Reference.ApplicationRecordId), ManifestRevisionNumber.Create(request.Reference.RevisionNumber));
            var intent = new CorrectiveChangeSetIntent(ApplicationDeploymentId.Parse(request.DeploymentId), DeploymentGeneration.Create(request.ExpectedIncompleteDesiredGeneration));
            var environment = await environments.FindAsync(key, context.CancellationToken);
            if (environment is null) return Result(PlanningStatus.EnvironmentNotFound);
            var created = await planner.CreateCorrectiveChangeSetAsync(environment, revision.ApplicationRecordId, revision, intent, requestId, Actor, context.CancellationToken);
            var status = created.Status switch
            {
                DurableChangeSetCreateStatus.Created => PlanningStatus.Created,
                DurableChangeSetCreateStatus.EnvironmentNotFound => PlanningStatus.EnvironmentNotFound,
                DurableChangeSetCreateStatus.RevisionNotFound => PlanningStatus.RevisionNotFound,
                DurableChangeSetCreateStatus.RevisionNotOwnedByApplication => PlanningStatus.RevisionNotOwnedByApplication,
                DurableChangeSetCreateStatus.ExpectedGenerationUnsupported => PlanningStatus.UnsupportedPrecondition,
                DurableChangeSetCreateStatus.UnsupportedShape => PlanningStatus.UnsupportedShape,
                DurableChangeSetCreateStatus.InvalidInput => PlanningStatus.InvalidRequest,
                _ => throw new InvalidOperationException("Unknown corrective intake outcome.")
            };
            return new()
            {
                Status = status,
                ChangeSet = created.ChangeSet is null ? null : Summary(await planner.FindChangeSetAsync(created.ChangeSet.Id, context.CancellationToken)
                ?? throw new InvalidOperationException("Committed corrective ChangeSet unavailable."))
            };
        }
        catch (ArgumentException) { return Result(PlanningStatus.InvalidRequest); }
    }

    public override async Task<PlanningReply> CreateChangeSet(CreateChangeSetRequest request, ServerCallContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        EnvironmentId key;
        ManifestRevisionRef reference;
        try
        {
            key = EnvironmentId.Create(request.EnvironmentId);
            if (request.Reference is null) return Result(PlanningStatus.InvalidRequest);
            reference = ManifestRevisionRef.Create(ApplicationRecordId.Parse(request.Reference.ApplicationRecordId),
                ManifestRevisionNumber.Create(request.Reference.RevisionNumber));
        }
        catch (ArgumentException) { return Result(PlanningStatus.InvalidRequest); }
        DeploymentPrecondition precondition;
        if (request.Precondition == PlanningPrecondition.ExpectedAbsence && !request.HasExpectedGeneration)
            precondition = new DeploymentPrecondition.ExpectedAbsence();
        else if (request.Precondition == PlanningPrecondition.ExpectedGeneration && request.HasExpectedGeneration && request.ExpectedGeneration > 0)
            precondition = new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(request.ExpectedGeneration));
        else return Result(PlanningStatus.InvalidRequest);
        var environment = await environments.FindAsync(key, context.CancellationToken);
        if (environment is null) return Result(PlanningStatus.EnvironmentNotFound);
        ResourceAcquisitionIntent? acquisitions = null;
        if (request.Acquisitions is not null)
        {
            try
            {
                acquisitions = new(request.Acquisitions.Resources.Select(x => new ResourceAcquisitionRequest(
                    ManifestLocalId.Create(x.Resource), x.Mode switch
                    {
                        AcquisitionMode.Provision => ResourceAcquisitionMode.Provision,
                        AcquisitionMode.ImportUseAndRetain when x.Input is null && x.SharingRequest is null && Guid.TryParse(x.ImportRequestId, out var requestId) && requestId != Guid.Empty => ResourceAcquisitionMode.ImportUseAndRetain,
                        AcquisitionMode.Reference => ResourceAcquisitionMode.Reference,
                        _ => throw new ArgumentException("Invalid acquisition mode.")
                    }, Payload(x.Input))
                {
                    SharingRequest = Payload(x.SharingRequest),
                    ImportRequestId = x.ImportRequestId.Length == 0 ? null : Guid.TryParse(x.ImportRequestId, out var importId) && importId != Guid.Empty ? importId : throw new ArgumentException("Invalid durable import request."),
                    ManagementCapability = x.Management is null ? null : OperationContractId.Create(x.Management.Capability)
                }), Adoption(request.Acquisitions.WorkloadAdoption));
                _ = ResourceAcquisitionIntentCodec.Encode(acquisitions);
            }
            catch (Exception error) when (error is ArgumentException or InvalidDataException)
            { return Result(PlanningStatus.InvalidRequest); }
        }
        var result = acquisitions is null
            ? await planner.CreateChangeSetAsync(environment, reference.ApplicationRecordId, reference, precondition, Actor, context.CancellationToken)
            : await planner.CreateAcquisitionChangeSetAsync(environment, reference.ApplicationRecordId, reference, precondition, acquisitions, Actor, context.CancellationToken);
        return new PlanningReply
        {
            Status = result.Status switch
            {
                DurableChangeSetCreateStatus.Created => PlanningStatus.Created,
                DurableChangeSetCreateStatus.EnvironmentNotFound => PlanningStatus.EnvironmentNotFound,
                DurableChangeSetCreateStatus.RevisionNotFound => PlanningStatus.RevisionNotFound,
                DurableChangeSetCreateStatus.RevisionNotOwnedByApplication => PlanningStatus.RevisionNotOwnedByApplication,
                DurableChangeSetCreateStatus.ExpectedGenerationUnsupported => PlanningStatus.UnsupportedPrecondition,
                DurableChangeSetCreateStatus.InvalidInput => PlanningStatus.InvalidRequest,
                DurableChangeSetCreateStatus.ImportNotSupported => PlanningStatus.ImportNotSupported,
                DurableChangeSetCreateStatus.ReferenceNotSupported => PlanningStatus.ReferenceNotSupported,
                DurableChangeSetCreateStatus.AliasNotResolved => PlanningStatus.AliasNotResolved,
                DurableChangeSetCreateStatus.ProviderRevisionUnavailable => PlanningStatus.ProviderRevisionUnavailable,
                DurableChangeSetCreateStatus.ProviderCapabilityMismatch => PlanningStatus.ProviderCapabilityMismatch,
                DurableChangeSetCreateStatus.UnsupportedShape => PlanningStatus.UnsupportedShape,
                _ => throw new InvalidOperationException("Unknown ChangeSet outcome.")
            },
            // Read committed values, including the catalog's timestamp precision.
            ChangeSet = result.ChangeSet is null ? null : Summary(
                await planner.FindChangeSetAsync(result.ChangeSet.Id, context.CancellationToken)
                    ?? throw new InvalidOperationException("Committed ChangeSet was not found."))
        };
    }

    private static WorkloadAdoptionIntent? Adoption(WorkloadAdoptionRequest? request) => request is null ? null :
        new((AdoptionConfigurationSource)request.Source, request.Members.Select(x =>
            new WorkloadAdoptionMember(x.Component, x.Workload,
                Guid.TryParseExact(x.ProviderInstanceId, "D", out var provider) ? provider : throw new ArgumentException("Invalid Provider."),
                x.ProviderConfigurationRevision, x.Scope, x.Objects.Select(o =>
                    new AdoptionObjectIntent(o.Role, (AdoptionObjectAction)o.Action)).ToArray())).ToArray());

    private static DurableActionPayload? Payload(AcquisitionPayload? value) => value is null ? null : new(value.Format, value.Json);

    public override async Task<PlanningReply> GetChangeSet(ChangeSetRequest request, ServerCallContext context)
    {
        DeploymentChangeSetId id;
        try { id = DeploymentChangeSetId.Parse(request.ChangeSetId); }
        catch (ArgumentException) { return Result(PlanningStatus.InvalidRequest); }
        var value = await planner.FindChangeSetAsync(id, context.CancellationToken);
        return value is null ? Result(PlanningStatus.ChangeSetNotFound)
            : new PlanningReply { Status = PlanningStatus.Found, ChangeSet = Summary(value) };
    }

    public override async Task<PlanningReply> CreatePlan(ChangeSetRequest request, ServerCallContext context)
    {
        DeploymentChangeSetId id;
        try { id = DeploymentChangeSetId.Parse(request.ChangeSetId); }
        catch (ArgumentException) { return Result(PlanningStatus.InvalidRequest); }
        var result = await deploymentAdmission.CreatePlanAsync(id, Actor, context.CancellationToken);
        var reply = new PlanningReply
        {
            Status = result.Status switch
            {
                DurablePlanStatus.Planned => PlanningStatus.Planned,
                DurablePlanStatus.ChangeSetNotFound => PlanningStatus.ChangeSetNotFound,
                DurablePlanStatus.ChangeSetStale => PlanningStatus.ChangeSetStale,
                DurablePlanStatus.RevisionNotFound => PlanningStatus.RevisionNotFound,
                DurablePlanStatus.AliasNotResolved => PlanningStatus.AliasNotResolved,
                DurablePlanStatus.ProviderRevisionUnavailable => PlanningStatus.ProviderRevisionUnavailable,
                DurablePlanStatus.ProviderCapabilityMismatch => PlanningStatus.ProviderCapabilityMismatch,
                DurablePlanStatus.UnsupportedShape => PlanningStatus.UnsupportedShape,
                DurablePlanStatus.ConfigurationRefused => PlanningStatus.ConfigurationRefused,
                DurablePlanStatus.PlanInputUnavailable => PlanningStatus.PlanInputUnavailable,
                DurablePlanStatus.ImportNotSupported => PlanningStatus.ImportNotSupported,
                DurablePlanStatus.ReferenceNotSupported => PlanningStatus.ReferenceNotSupported,
                _ => throw new InvalidOperationException("Unknown Plan outcome.")
            },
            Plan = result.Plan is null ? null : await PlanSummaryAsync(
                await planner.FindPlanAsync(result.Plan.Id, context.CancellationToken)
                    ?? throw new InvalidOperationException("Committed Plan was not found."), context.CancellationToken)
        };
        if (result.ConfigurationReport is { } report)
            reply.ConfigurationErrorCodes.AddRange(report.Diagnostics.Select(x => x.Code).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        return reply;
    }

    public override Task<PlanningReply> GetPlan(PlanRequest request, ServerCallContext context) =>
        ReadPlan(request, context, close: false);

    public override Task<PlanningReply> CheckPlan(PlanRequest request, ServerCallContext context) =>
        ReadPlan(request, context, close: false);

    public override Task<PlanningReply> ClosePlan(PlanRequest request, ServerCallContext context) =>
        ReadPlan(request, context, close: true);

    private async Task<PlanningReply> ReadPlan(PlanRequest request, ServerCallContext context, bool close)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        DeploymentPlanId id;
        try { id = DeploymentPlanId.Parse(request.PlanId); }
        catch (ArgumentException) { return Result(PlanningStatus.InvalidRequest); }
        // Refuse unreadable saved state before checking it. A typed unavailable result
        // must not be followed by another decode of the same unsupported Plan.
        DurablePlan? plan;
        try { plan = await planner.FindPlanAsync(id, context.CancellationToken); }
        catch (InvalidDataException) { return Result(PlanningStatus.PlanInputUnavailable); }
        var status = close
            ? (await planner.ClosePlanAsync(id, Actor, context.CancellationToken)) switch
            {
                DurablePlanCloseStatus.Closed => PlanningStatus.Closed,
                DurablePlanCloseStatus.AlreadyClosed => PlanningStatus.AlreadyClosed,
                DurablePlanCloseStatus.PlanNotFound => PlanningStatus.PlanNotFound,
                _ => throw new InvalidOperationException("Unknown closure outcome.")
            }
            : (await deploymentAdmission.CheckPlanAsync(id, context.CancellationToken)) switch
            {
                DurablePlanCurrentStatus.Current => PlanningStatus.Current,
                DurablePlanCurrentStatus.PlanNotFound => PlanningStatus.PlanNotFound,
                DurablePlanCurrentStatus.Closed => PlanningStatus.Closed,
                DurablePlanCurrentStatus.Expired => PlanningStatus.Expired,
                DurablePlanCurrentStatus.ChangeSetStale => PlanningStatus.ChangeSetStale,
                DurablePlanCurrentStatus.PlanStale => PlanningStatus.PlanStale,
                DurablePlanCurrentStatus.PlanInputUnavailable => PlanningStatus.PlanInputUnavailable,
                _ => throw new InvalidOperationException("Unknown Plan status.")
            };
        if (close)
        {
            // Closure is a separate record: return its committed timestamp and actor.
            try { plan = await planner.FindPlanAsync(id, context.CancellationToken); }
            catch (InvalidDataException) { return Result(PlanningStatus.PlanInputUnavailable); }
        }
        return new PlanningReply { Status = status, Plan = plan is null ? null : await PlanSummaryAsync(plan, context.CancellationToken) };
    }

    private static PlanningReply Result(PlanningStatus status) => new() { Status = status };

    private static DurableChangeSetSummary Summary(DeploymentChangeSet value)
    {
        var result = new DurableChangeSetSummary
        {
            ChangeSetId = value.Id.ToString(),
            EnvironmentRecordId = value.EnvironmentRecordId.ToString(),
            Reference = Reference(value.Member.ManifestRevisionRef),
            Precondition = value.Member.Precondition is DeploymentPrecondition.ExpectedAbsence ? PlanningPrecondition.ExpectedAbsence : PlanningPrecondition.ExpectedGeneration,
            CreatedAtUtc = Utc(value.CreatedAt),
            TechnicalActorId = value.ActorId
        };
        if (value.Member.Precondition is DeploymentPrecondition.ExpectedGeneration expected) result.ExpectedGeneration = expected.Generation.Value;
        if (value.Correction is { } correction) result.Correction = new() { DeploymentId = correction.Deployment.ToString(), ExpectedIncompleteDesiredGeneration = correction.ExpectedIncompleteDesiredGeneration.Value };
        return result;
    }

    private async Task<DurablePlanSummary> PlanSummaryAsync(DurablePlan plan, CancellationToken cancellationToken)
    {
        var summary = Summary(plan);
        summary.WorkloadDescription = await WorkloadSummaryAsync(plan.Inputs, cancellationToken);
        var description = await descriptions.ExecuteAsync(plan, cancellationToken);
        summary.IntendedWork = new PlanDescription
        {
            Status = description.Status switch
            {
                Application.PlanDescriptionStatus.Available => Contracts.PlanDescriptionStatus.Available,
                Application.PlanDescriptionStatus.RevisionNotFound => Contracts.PlanDescriptionStatus.RevisionNotFound,
                Application.PlanDescriptionStatus.InputCorrupt => Contracts.PlanDescriptionStatus.InputCorrupt,
                Application.PlanDescriptionStatus.OperationGraph => Contracts.PlanDescriptionStatus.OperationGraph,
                Application.PlanDescriptionStatus.UnsupportedShape => Contracts.PlanDescriptionStatus.UnsupportedShape,
                Application.PlanDescriptionStatus.PinnedInputMismatch => Contracts.PlanDescriptionStatus.PinnedInputMismatch,
                Application.PlanDescriptionStatus.ActionDescriberUnavailable => Contracts.PlanDescriptionStatus.ActionDescriberUnavailable,
                _ => throw new InvalidOperationException("Unknown description outcome.")
            }
        };
        if (description.Action is { } action)
            summary.IntendedWork.Action = new Contracts.IntendedPlanAction
            {
                Kind = action.Kind == Application.IntendedActionKind.Create ? Contracts.IntendedActionKind.Create
                    : throw new InvalidOperationException("Unknown intended action."),
                ResourceId = action.ResourceId.Value,
                ResourceType = action.ResourceType.Value,
                Target = new IntendedActionTarget { Name = action.Target.Name }
            };
        return summary;
    }

    private DurablePlanSummary Summary(DurablePlan value)
    {
        var result = new DurablePlanSummary
        {
            PlanId = value.Id.ToString(),
            ChangeSetId = value.ChangeSetId.ToString(),
            EnvironmentRecordId = value.Inputs.Environment.ToString(),
            EnvironmentId = value.Inputs.EnvironmentKey.Value,
            Reference = Reference(value.Inputs.Revision),
            Fingerprint = value.Fingerprint,
            CreatedAtUtc = Utc(value.CreatedAt),
            ExpiresAtUtc = Utc(value.ExpiresAt),
            TechnicalActorId = value.ActorId,
            RequiresSeparateWorkloadAdvance = InternalResourceStage.IsInitialObservedAcquisition(value.Inputs, value.Graph)
        };
        if (value.Graph.Correction is { } inventory)
        {
            var captured = inventory.Document;
            var review = new CorrectivePlanReview
            {
                DeploymentId = captured.Deployment.ToString(),
                ExpectedIncompleteDesiredGeneration = captured.ExpectedDesired,
                OriginalPlanId = captured.OriginalPlan.ToString(),
                OriginalChangeSetId = captured.OriginalChangeSet.ToString(),
                ResourcesReadyCheckpointId = captured.ResourcesReady.ToString(),
                ResourcesReadyFingerprint = ResourcesReadyCheckpointCodec.Hash(captured.ResourceProof),
                ConfirmedObjectCount = captured.Objects.Length,
                PreparationCount = captured.Preparations.Length,
                InventoryFingerprint = inventory.Fingerprint
            };
            if (captured.LastApplied is { } applied) review.LastAppliedGeneration = applied;
            foreach (var member in captured.Members)
            {
                var item = new CorrectiveMemberReview
                {
                    ComponentId = member.Component,
                    WorkloadId = member.Workload,
                    State = member.State switch
                    {
                        "ConfirmedOwned" => CorrectiveMemberState.ConfirmedOwned,
                        "NeverConfirmedInitialCreate" => CorrectiveMemberState.NeverConfirmedInitialCreate,
                        _ => throw new InvalidDataException("Unknown corrective member state.")
                    },
                    PreviousImage = member.Image.PreviousImage,
                    TargetImage = member.Image.TargetImage
                };
                if (member.Image.Replicas is { } replicas)
                {
                    item.PreviousReplicas = replicas.Previous;
                    item.TargetReplicas = replicas.Target;
                }
                if (member.Image.MinReadySeconds is { } minReady)
                {
                    item.PreviousMinReadySeconds = minReady.Previous;
                    item.TargetMinReadySeconds = minReady.Target;
                }
                if (member.Image.RolloutSeconds is { } rollout)
                {
                    item.PreviousRolloutSeconds = rollout.Previous;
                    item.TargetRolloutSeconds = rollout.Target;
                }
                if (member.Image.Document is { } delta)
                {
                    item.DocumentDelta = new CorrectiveDocumentDeltaReview
                    {
                        DocumentId = delta.Document,
                        PropertyFingerprint = delta.PropertyFingerprint,
                        PreviousFingerprint = delta.PreviousFingerprint,
                        TargetFingerprint = delta.TargetFingerprint
                    };
                    if (delta.Profile is { } profile)
                        item.DocumentDelta.Profile = new()
                        {
                            ProfileId = profile.ProfileId,
                            PreviousRevision = profile.PreviousRevision,
                            TargetRevision = profile.TargetRevision
                        };
                }
                if (member.Image.Selection is { Removed: { } removed } selection)
                {
                    item.SelectionRemoval = new() { RemovedDocumentId = removed };
                    item.SelectionRemoval.Before.AddRange(selection.Before);
                    item.SelectionRemoval.After.AddRange(selection.After);
                }
                if (member.Image.Selection is { Added: { } added } addition)
                {
                    item.SelectionAddition = new() { AddedDocumentId = added };
                    item.SelectionAddition.Before.AddRange(addition.Before);
                    item.SelectionAddition.After.AddRange(addition.After);
                }
                if (member.ManagedIdentity is { } managed) item.ManagedIdentity = managed.ToString();
                if (member.OriginGeneration is { } origin) item.OriginGeneration = origin;
                if (member.Operation is { } operation) item.OperationId = operation;
                if (member.Attempt is { } attempt) item.AttemptId = attempt.ToString();
                if (member.Confirmation is { } confirmation) { item.ConfirmedObjectIdentity = confirmation.Identity; item.ConfirmedImage = confirmation.Image; }
                item.Documents.AddRange(member.Documents); review.Members.Add(item);
            }
            review.InheritedPublications.AddRange(captured.Publications.Select(x => new CorrectivePublicationReview
            { PermissionId = x.Permission.ToString(), BindingId = x.Binding.ToString(), RevisionId = x.Revision.ToString(), Revoked = x.Status == "Revoked" }));
            result.Correction = review;
        }
        result.ResourceManagement.AddRange(value.Inputs.Acquisitions.Resources.Where(x => x.ManagementCapability is not null &&
            value.Graph.Nodes.Any(n => n.ResourceId == x.Resource)).Select(x => new PlannedResourceManagement
            { Resource = x.Resource.Value, Capability = x.ManagementCapability!.Value }));
        result.WorkloadAdoption.AddRange(value.Graph.AdoptionProof.Select(x => new AcquisitionPayload { Format = x.Format, Json = x.Json }));
        result.ProviderInputs.AddRange(ProviderInputSummaries(value.Inputs));
        result.Operations.AddRange(OperationSummaries(value.Graph));
        var names = descriptions.Targets(value);
        foreach (var operation in result.Operations)
            if (names.SingleOrDefault(n => n.Operation.Value == operation.OperationId) is { } name) operation.TargetName = name.Name;
        result.ReusedResources.AddRange(value.Graph.ReusedResources.Select(x => new ReusedResourceSummary
        { ResourceId = x.Resource.Value, ManagementId = x.ManagementId.ToString(), SourceGeneration = x.SourceGeneration, Reintroduced = x.Reintroduced }));
        result.RetainedResources.AddRange(value.Graph.RetainedResources.Select(x => new ReusedResourceSummary
        { ResourceId = x.Resource.Value, ManagementId = x.ManagementId.ToString(), SourceGeneration = x.SourceGeneration }));
        if (value.ClosedAt is { } closed) result.ClosedAtUtc = Utc(closed);
        if (value.ClosedByActorId is { } actor) result.ClosedByTechnicalActorId = actor;
        return result;
    }

    private static IEnumerable<PlannedOperationSummary> OperationSummaries(DurableOperationGraph graph) =>
        graph.Nodes.Select(node =>
        {
            var summary = new PlannedOperationSummary
            {
                OperationId = node.Id.Value,
                ResourceId = node.ResourceId.Value,
                ActionContract = node.Action.ActionContract.Value
            };
            summary.Dependencies.AddRange(node.Dependencies.Select(d => d.Value));
            return summary;
        });

    private static string Utc(DateTimeOffset value) => value.ToUniversalTime().ToString("O",
        System.Globalization.CultureInfo.InvariantCulture);
}
