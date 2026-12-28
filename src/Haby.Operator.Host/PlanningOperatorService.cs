using Google.Protobuf;
using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    private static DurableActionPayload? Payload(AcquisitionPayload? value) => value is null ? null : new(value.Format, value.Json);

    public override async Task<PlanningReply> CreatePlan(CreatePlanRequest request, ServerCallContext context)
    {
        var token = context.CancellationToken;
        token.ThrowIfCancellationRequested();
        var groups = new List<(PreparedResourceAcquisitionGroup Binding, SecretMaterial? Material)>();
        try
        {
            if (!KnownPlanFields(request)) return Result(PlanningStatus.InvalidRequest);
            var key = EnvironmentId.Create(request.EnvironmentId);
            if (request.RevisionSelectorCase == CreatePlanRequest.RevisionSelectorOneofCase.InstalledApplicationId)
            {
                if (request.Precondition != PlanningPrecondition.Unspecified || request.HasExpectedGeneration ||
                    request.Supersede)
                    return Result(PlanningStatus.InvalidRequest);
                var application = Haby.Domain.ApplicationId.Create(request.InstalledApplicationId);
                var installedEnvironment = await environments.FindAsync(key, token);
                if (installedEnvironment is null) return Result(PlanningStatus.EnvironmentNotFound);
                Haby.Application.ReconfigurePlanExpectation? expectation = null;
                if (request.ReconfigureExpectation is { } suppliedExpectation)
                {
                    if (request.Acquisitions is not null || suppliedExpectation.AppliedGeneration < 1 ||
                        suppliedExpectation.Revision is not { RevisionNumber: > 0 } expectedRevision || suppliedExpectation.SelectionToken.Length != 64 ||
                        suppliedExpectation.SelectionToken.Any(value => !Uri.IsHexDigit(value)) || suppliedExpectation.Owners.Count > 256)
                        return Result(PlanningStatus.InvalidRequest);
                    var owners = suppliedExpectation.Owners.Select(owner => new ReconfigureOwner(Haby.Domain.ApplicationId.Create(owner.ApplicationId),
                        ApplicationDeploymentId.Parse(owner.DeploymentId), owner.AppliedGeneration, owner.RequiresRefresh)).ToArray();
                    if (owners.Any(owner => owner.AppliedGeneration < 1 || owner.RequiresRefresh || owner.Application == application) ||
                        owners.Select(owner => owner.Application).Distinct().Count() != owners.Length) return Result(PlanningStatus.InvalidRequest);
                    expectation = new(ApplicationDeploymentId.Parse(suppliedExpectation.DeploymentId), suppliedExpectation.AppliedGeneration,
                        ManifestRevisionRef.Create(ApplicationRecordId.Parse(expectedRevision.ApplicationRecordId), ManifestRevisionNumber.Create(expectedRevision.RevisionNumber)),
                        suppliedExpectation.SelectionToken, owners);
                }
                if (request.Acquisitions is not { } replacement)
                    return await PlanReplyAsync(await deploymentAdmission.CreateInstalledPlanAsync(installedEnvironment, application, Actor, token, expectation: expectation), token);
                if (!KnownAcquisitionFields(replacement) || replacement.ReferenceGroups.Count != 1 || replacement.ProtectedInputs.Count != 1 ||
                    replacement.Provisions.Count != 0 || replacement.References.Count != 0 || replacement.AdoptGroups.Count != 0 || replacement.Workloads is not null)
                    return Result(PlanningStatus.InvalidRequest);
                var group = replacement.ReferenceGroups[0];
                var protectedInput = replacement.ProtectedInputs[0];
                if (group.Input is null || group.Resources.Count is < 1 or > 256 || group.Credential is not { } credential ||
                    protectedInput.Name != credential.InputName || protectedInput.Material.Length is < 1 or > SecretAdministration.MaxBytes ||
                    !new AcquisitionPayload { Format = group.Input.Format, Json = group.Input.Json }.Equals(group.Input) ||
                    !new PlanAcquisitionCredential { Slot = credential.Slot, InputName = credential.InputName }.Equals(credential) ||
                    !new PlanProtectedInput { Name = protectedInput.Name, Material = protectedInput.Material }.Equals(protectedInput))
                    return Result(PlanningStatus.InvalidRequest);
                _ = ManifestLocalId.Create(credential.InputName);
                var members = group.Resources.Select(ManifestLocalId.Create).ToArray();
                if (members.Distinct().Count() != members.Length) return Result(PlanningStatus.InvalidRequest);
                var slot = ManifestLocalId.Create(credential.Slot).Value;
                var bytes = protectedInput.Material.ToByteArray();
                try
                {
                    using var material = new SecretMaterial(bytes);
                    var intake = new InstalledCredentialSelection(members, Payload(group.Input)!, slot, material);
                    return await PlanReplyAsync(await deploymentAdmission.CreateInstalledPlanAsync(installedEnvironment, application, Actor, token, intake), token);
                }
                finally { Array.Clear(bytes); }
            }
            if (request.ReconfigureExpectation is not null) return Result(PlanningStatus.InvalidRequest);
            DeploymentPrecondition? precondition;
            if (request.Supersede && request.Precondition == PlanningPrecondition.Unspecified && !request.HasExpectedGeneration)
                precondition = null;
            else if (!request.Supersede && request.Precondition == PlanningPrecondition.ExpectedAbsence && !request.HasExpectedGeneration)
                precondition = new DeploymentPrecondition.ExpectedAbsence();
            else if (!request.Supersede && request.Precondition == PlanningPrecondition.ExpectedGeneration && request.HasExpectedGeneration && request.ExpectedGeneration > 0)
                precondition = new DeploymentPrecondition.ExpectedGeneration(DeploymentGeneration.Create(request.ExpectedGeneration));
            else return Result(PlanningStatus.InvalidRequest);

            var environment = await environments.FindAsync(key, token);
            if (environment is null) return Result(PlanningStatus.EnvironmentNotFound);
            ManifestRevisionRef revision;
            if (request.Reference is { } exact)
                revision = ManifestRevisionRef.Create(ApplicationRecordId.Parse(exact.ApplicationRecordId), ManifestRevisionNumber.Create(exact.RevisionNumber));
            else if (request.Version is { } version)
            {
                var current = await revisions.FindVersionAsync(Haby.Domain.ApplicationId.Create(version.ApplicationId), ApplicationVersion.Create(version.ApplicationVersion), token);
                if (current is null) return Result(PlanningStatus.RevisionNotFound);
                revision = current.Reference;
            }
            else return Result(PlanningStatus.InvalidRequest);
            ResourceAcquisitionIntent? acquisitions = null;
            ProviderInput.Workload[]? replacements = null;
            Haby.Application.WorkloadAcquisitionMode? workloadMode = null;
            if (request.Acquisitions is { } supplied)
            {
                if (request.Supersede ||
                    supplied.Provisions.Count + supplied.References.Count > 256 ||
                    supplied.ReferenceGroups.Count + supplied.AdoptGroups.Count > 256 || supplied.ProtectedInputs.Count > 256 ||
                    !KnownAcquisitionFields(supplied)) return Result(PlanningStatus.InvalidRequest);
                workloadMode = supplied.Workloads?.Mode switch
                {
                    null => null,
                    Haby.Operator.Contracts.WorkloadAcquisitionMode.Create => Haby.Application.WorkloadAcquisitionMode.Create,
                    Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate => Haby.Application.WorkloadAcquisitionMode.AdoptOrCreate,
                    _ => throw new ArgumentException("Invalid Workload acquisition mode.")
                };
                if (supplied.Workloads is { ReplaceDeployments.Count: > 0 } candidates)
                {
                    if (workloadMode != Haby.Application.WorkloadAcquisitionMode.AdoptOrCreate ||
                        precondition is not DeploymentPrecondition.ExpectedAbsence || candidates.ReplaceDeployments.Count > 32)
                        return Result(PlanningStatus.InvalidRequest);
                    replacements = candidates.ReplaceDeployments.Select(item => new ProviderInput.Workload(
                        ManifestLocalId.Create(item.Component), ManifestLocalId.Create(item.Workload))).ToArray();
                    if (replacements.Distinct().Count() != replacements.Length) return Result(PlanningStatus.InvalidRequest);
                }
                acquisitions = new(supplied.Provisions.Select(x => new ResourceAcquisitionRequest(ManifestLocalId.Create(x), ResourceAcquisitionMode.Provision))
                    .Concat(supplied.References.Select(x => new ResourceAcquisitionRequest(ManifestLocalId.Create(x.Resource),
                        ResourceAcquisitionMode.Reference, Payload(x.Input))
                    { SharingRequest = Payload(x.SharingRequest) })));
                var members = acquisitions.Resources.Select(x => x.Resource).ToHashSet();
                var protectedInputs = new Dictionary<ManifestLocalId, Google.Protobuf.ByteString>();
                foreach (var input in supplied.ProtectedInputs)
                    if (input.Material.Length is < 1 or > 65536 || !protectedInputs.TryAdd(ManifestLocalId.Create(input.Name), input.Material))
                        return Result(PlanningStatus.InvalidRequest);
                var prepared = new List<(ResourceAcquisitionPreparationRequest Request, Google.Protobuf.ByteString? Material)>();
                foreach (var (group, mode) in supplied.ReferenceGroups.Select(group => (group, ResourceAcquisitionMode.Reference))
                    .Concat(supplied.AdoptGroups.Select(group => (group, ResourceAcquisitionMode.Adopt))))
                {
                    if (group.Input is null || group.Resources.Count is < 1 or > 256) return Result(PlanningStatus.InvalidRequest);
                    var selected = group.Resources.Select(ManifestLocalId.Create).ToArray();
                    if (selected.Any(resource => !members.Add(resource)) || members.Count > 256) return Result(PlanningStatus.InvalidRequest);
                    string? slot = null;
                    Google.Protobuf.ByteString? bytes = null;
                    var credentialless = group.CredentialModeCase == PlanAcquisitionGroup.CredentialModeOneofCase.Credentialless && group.Credentialless;
                    if (!credentialless)
                    {
                        if (group.Credential is not { } credential || !protectedInputs.Remove(ManifestLocalId.Create(credential.InputName), out bytes))
                            return Result(PlanningStatus.InvalidRequest);
                        slot = ManifestLocalId.Create(credential.Slot).Value;
                    }
                    prepared.Add((new(Guid.CreateVersion7(), environment, revision, Payload(group.Input)!)
                    { SelectedResources = selected, CredentialSlot = slot, Credentialless = credentialless, Mode = mode }, bytes));
                }
                if (protectedInputs.Count != 0) return Result(PlanningStatus.InvalidRequest);
                if (prepared.Count > 0)
                {
                    if (prepared.Any(x => !PrepareResourceAcquisition.Valid(x.Request))) return Result(PlanningStatus.InvalidRequest);
                    if (prepared.FirstOrDefault(x => !directAcquisitionPreparation.Supports(x.Request)).Request is { } unsupported)
                        return Result(unsupported.Mode == ResourceAcquisitionMode.Adopt ? PlanningStatus.AdoptNotSupported : PlanningStatus.ReferenceNotSupported);
                    var importMembers = prepared.SelectMany(x => x.Request.SelectedResources!).ToHashSet();
                    var importPlan = await deploymentAdmission.CreateDirectPreparedAcquisitionPlanAsync(environment, revision, precondition!, acquisitions,
                        importMembers, PrepareAsync, groups, Actor, token, workloadMode, replacements);
                    return await PlanReplyAsync(importPlan, token);
                }

                async ValueTask<DurablePlanStatus> PrepareAsync(ManifestRevision exactRevision, CancellationToken cancellationToken)
                {
                    foreach (var group in prepared)
                    {
                        var binding = await directAcquisitionPreparation.ExecuteAsync(group.Request, exactRevision, cancellationToken);
                        if (binding is not { Status: ResourceAcquisitionPreparationStatus.Prepared, Binding: { } accepted })
                            return binding.Status switch
                            {
                                ResourceAcquisitionPreparationStatus.InvalidInput => DurablePlanStatus.InvalidInput,
                                ResourceAcquisitionPreparationStatus.UnsupportedMode => group.Request.Mode == ResourceAcquisitionMode.Adopt ? DurablePlanStatus.AdoptNotSupported : DurablePlanStatus.ReferenceNotSupported,
                                _ => DurablePlanStatus.PlanInputUnavailable
                            };
                        var bytes = group.Material?.ToByteArray();
                        try { groups.Add((accepted, bytes is null ? null : new SecretMaterial(bytes))); }
                        finally { if (bytes is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
                    }
                    return DurablePlanStatus.Planned;
                }
            }
            if (workloadMode is not null && acquisitions is { Resources.Count: 0 } && groups.Count == 0)
                acquisitions = null;
            var result = await deploymentAdmission.CreateDirectPlanAsync(environment, revision, precondition, acquisitions, groups,
                request.Supersede, Actor, token, workloadMode, replacements);
            return await PlanReplyAsync(result, token);
        }
        catch (Exception error) when (error is ArgumentException or InvalidDataException)
        { return Result(PlanningStatus.InvalidRequest); }
        finally
        {
            foreach (var group in groups) group.Material?.Dispose();
        }
    }

    private static bool KnownPlanFields(CreatePlanRequest request)
    {
        // Never reinterpret a removed protected replacement field as an ordinary reconfiguration.
        var known = new CreatePlanRequest
        {
            EnvironmentId = request.EnvironmentId,
            Precondition = request.Precondition,
            Acquisitions = request.Acquisitions,
            ReconfigureExpectation = request.ReconfigureExpectation,
            Supersede = request.Supersede
        };
        if (request.Reference is not null) known.Reference = request.Reference;
        else if (request.Version is not null) known.Version = request.Version;
        else if (request.RevisionSelectorCase == CreatePlanRequest.RevisionSelectorOneofCase.InstalledApplicationId)
            known.InstalledApplicationId = request.InstalledApplicationId;
        if (request.HasExpectedGeneration) known.ExpectedGeneration = request.ExpectedGeneration;
        if (known.Equals(request)) return true;
        if (request.RevisionSelectorCase == CreatePlanRequest.RevisionSelectorOneofCase.InstalledApplicationId) return false;
        // Direct revision callers historically ignore unrelated unknown fields. Only the removed replacement tag is unsafe there.
        var bytes = request.ToByteArray();
        try
        {
            using var wire = new CodedInputStream(bytes);
            for (var tag = wire.ReadTag(); tag != 0; tag = wire.ReadTag())
            {
                if (WireFormat.GetTagFieldNumber(tag) is 6 or 9) return false;
                wire.SkipLastField();
            }
            return true;
        }
        finally { Array.Clear(bytes); }
    }
    private static bool KnownAcquisitionFields(DirectPlanAcquisitions supplied)
    {
        // An older acquisition field must never disappear into the Provision defaults.
        var known = new DirectPlanAcquisitions
        {
            Provisions = { supplied.Provisions },
            References = { supplied.References },
            ReferenceGroups = { supplied.ReferenceGroups },
            AdoptGroups = { supplied.AdoptGroups },
            ProtectedInputs = { supplied.ProtectedInputs },
            Workloads = supplied.Workloads
        };
        if (!known.Equals(supplied)) return false;
        if (supplied.Workloads is { } workloads && (workloads.ReplaceDeployments.Count > 32 ||
            !workloads.Equals(new PlanWorkloads { Mode = workloads.Mode, ReplaceDeployments = { workloads.ReplaceDeployments } }) ||
            workloads.ReplaceDeployments.Any(item => !item.Equals(new ReplacementCandidate
            { Component = item.Component, Workload = item.Workload })))) return false;
        foreach (var group in supplied.ReferenceGroups.Concat(supplied.AdoptGroups))
        {
            var closed = new PlanAcquisitionGroup { Resources = { group.Resources }, Input = group.Input };
            if (group.CredentialModeCase == PlanAcquisitionGroup.CredentialModeOneofCase.Credential) closed.Credential = group.Credential;
            else if (group.CredentialModeCase == PlanAcquisitionGroup.CredentialModeOneofCase.Credentialless) closed.Credentialless = group.Credentialless;
            if (!closed.Equals(group)) return false;
        }
        return true;
    }

    private async Task<PlanningReply> PlanReplyAsync(DurablePlanResult result, CancellationToken token)
    {
        var reply = new PlanningReply
        {
            Status = result.Status switch
            {
                DurablePlanStatus.Planned => PlanningStatus.Planned,
                DurablePlanStatus.InvalidInput => PlanningStatus.InvalidRequest,
                DurablePlanStatus.EnvironmentNotFound => PlanningStatus.EnvironmentNotFound,
                DurablePlanStatus.PlanStale => PlanningStatus.PlanStale,
                DurablePlanStatus.RevisionNotFound => PlanningStatus.RevisionNotFound,
                DurablePlanStatus.AliasNotResolved => PlanningStatus.AliasNotResolved,
                DurablePlanStatus.ProviderRevisionUnavailable => PlanningStatus.ProviderRevisionUnavailable,
                DurablePlanStatus.ProviderCapabilityMismatch => PlanningStatus.ProviderCapabilityMismatch,
                DurablePlanStatus.UnsupportedShape => PlanningStatus.UnsupportedShape,
                DurablePlanStatus.ConfigurationRefused => PlanningStatus.ConfigurationRefused,
                DurablePlanStatus.PlanInputUnavailable => PlanningStatus.PlanInputUnavailable,
                DurablePlanStatus.AdoptNotSupported => PlanningStatus.AdoptNotSupported,
                DurablePlanStatus.ReferenceNotSupported => PlanningStatus.ReferenceNotSupported,
                DurablePlanStatus.DeploymentPending => PlanningStatus.DeploymentPending,
                DurablePlanStatus.NoAppliedDeployment => PlanningStatus.NoAppliedDeployment,
                _ => throw new InvalidOperationException("Unknown Plan outcome.")
            },
            Plan = result.Plan is null ? null : await PlanSummaryAsync(
                await deploymentAdmission.FindPlanAsync(result.Plan.Id, token)
                    ?? throw new InvalidOperationException("Committed Plan was not found."), token)
        };
        if (result.ReplacementInput is { } difference)
            reply.ReplacementInput = new()
            {
                Component = difference.Subject.Component.Value,
                Workload = difference.Subject.Id.Value,
                Container = difference.Container,
                Field = difference.Field,
                Category = difference.Category
            };
        if (result.UpdateRefusal == WorkloadUpdateRefusal.ImmutableSelectorMismatch)
            reply.Reason = PlanningReason.ImmutableSelectorMismatch;
        if (result.AcquisitionRefusal is { } refusal)
            reply.AcquisitionModeRefusal = new() { ResourceId = refusal.Resource.Value, ReferenceAvailable = refusal.ReferenceAvailable };
        if (result.ConfigurationReport is { } report)
            reply.ConfigurationErrorCodes.AddRange(report.Diagnostics.Select(x => x.Code).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));
        return reply;
    }

    public override Task<PlanningReply> GetPlan(PlanRequest request, ServerCallContext context) =>
        ReadPlan(request, context);

    public override Task<PlanningReply> CheckPlan(PlanRequest request, ServerCallContext context) =>
        ReadPlan(request, context);

    private async Task<PlanningReply> ReadPlan(PlanRequest request, ServerCallContext context)
    {
        context.CancellationToken.ThrowIfCancellationRequested();
        if (request.HasReplacementApproval) return Result(PlanningStatus.InvalidRequest);
        DeploymentPlanId id;
        try { id = DeploymentPlanId.Parse(request.PlanId); }
        catch (ArgumentException) { return Result(PlanningStatus.InvalidRequest); }
        // Refuse unreadable saved state before checking it. A typed unavailable result
        // must not be followed by another decode of the same unsupported Plan.
        DurablePlan? plan;
        try { plan = await deploymentAdmission.FindPlanAsync(id, context.CancellationToken); }
        catch (InvalidDataException) { return Result(PlanningStatus.PlanInputUnavailable); }
        var status = (await deploymentAdmission.CheckPlanAsync(id, context.CancellationToken)) switch
        {
            DurablePlanCurrentStatus.Current => PlanningStatus.Current,
            DurablePlanCurrentStatus.PlanNotFound => PlanningStatus.PlanNotFound,
            DurablePlanCurrentStatus.Expired => PlanningStatus.Expired,
            DurablePlanCurrentStatus.PlanStale => PlanningStatus.PlanStale,
            DurablePlanCurrentStatus.PlanInputUnavailable => PlanningStatus.PlanInputUnavailable,
            _ => throw new InvalidOperationException("Unknown Plan status.")
        };
        return new PlanningReply { Status = status, Plan = plan is null ? null : await PlanSummaryAsync(plan, context.CancellationToken) };
    }

    private static PlanningReply Result(PlanningStatus status) => new() { Status = status };

    private async Task<DurablePlanSummary> PlanSummaryAsync(DurablePlan plan, CancellationToken cancellationToken)
    {
        var summary = Summary(plan);
        summary.WorkloadDescription = await WorkloadSummaryAsync(plan.Inputs, plan.Graph, cancellationToken);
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
            EnvironmentRecordId = value.Inputs.Environment.ToString(),
            EnvironmentId = value.Inputs.EnvironmentKey.Value,
            Reference = Reference(value.Inputs.Revision),
            Fingerprint = value.Fingerprint,
            CreatedAtUtc = Utc(value.CreatedAt),
            ExpiresAtUtc = Utc(value.ExpiresAt),
            TechnicalActorId = value.ActorId,
            RequiresSeparateWorkloadAdvance = InternalResourceStage.IsInitialObservedAcquisition(value.Inputs, value.Graph)
        };
        if (value.Inputs.Configuration is { } configuration)
            result.ApplicationExports.AddRange(configuration.Exports.Select(source => new PlanApplicationExport
            {
                OwnerApplicationId = source.Owner.Value,
                ExportId = source.Export.Value,
                Contract = source.Contract.Value,
                Access = "shared"
            }));
        if (value.Precondition is DeploymentPrecondition.ExpectedAbsence) result.Precondition = PlanningPrecondition.ExpectedAbsence;
        else if (value.Precondition is DeploymentPrecondition.ExpectedGeneration generation)
        {
            result.Precondition = PlanningPrecondition.ExpectedGeneration;
            result.ExpectedGeneration = generation.Generation.Value;
        }
        if (value.Graph.WorkloadUpdate is { } update && update.Document is { SupersededIncomplete: { } pending } transition)
        {
            var review = new CorrectivePlanReview
            {
                DeploymentId = transition.Deployment.ToString(),
                ExpectedIncompleteDesiredGeneration = transition.ReplacedDesiredGeneration!.Value,
                OriginalPlanId = pending.Plan.ToString(),
                ResourcesReadyCheckpointId = pending.Checkpoint.ToString(),
                ResourcesReadyFingerprint = pending.CheckpointHash,
                ConfirmedObjectCount = transition.RetainedObjects.Length,
                PreparationCount = pending.Preparations.Length,
                InventoryFingerprint = update.Fingerprint
            };
            if (transition.Applied is { } applied) review.LastAppliedGeneration = applied.Generation;
            review.Members.AddRange(transition.Members.Select(member => ReviewCorrectiveMember(member.Component, member.Workload,
                CorrectiveMemberState.ConfirmedOwned, member.ConfirmedExisting!.DesiredDelta!, member.PrepareDocuments, member.ManagedIdentity,
                member.OriginGeneration, member.Operation, member.Attempt, member.ConfirmedExisting.Confirmation))
                .Concat(pending.InitialMembers.Select(member => ReviewCorrectiveMember(member.Component, member.Workload,
                    CorrectiveMemberState.NeverConfirmedInitialCreate, member.DesiredDelta, member.Documents, member.ManagedIdentity,
                    member.AdmittedGeneration, member.Operation, null, null)))
                .OrderBy(member => member.ComponentId, StringComparer.Ordinal).ThenBy(member => member.WorkloadId, StringComparer.Ordinal));
            review.InheritedPublications.AddRange(transition.ObsoletePublications.Select(item => new CorrectivePublicationReview
            { PermissionId = item.Permission.ToString(), BindingId = item.Binding.ToString(), RevisionId = item.Revision.ToString(), Revoked = false }));
            result.Correction = review;
        }
        if (value.Graph.ReplacementApproval(value.Id, value.Fingerprint) is { } approval)
            result.ReplacementApproval = approval;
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
        result.RetiringReferences.AddRange((value.Graph.WorkloadUpdate?.Document.ReferenceRetirements ?? []).Select(x => new ReusedResourceSummary
        { ResourceId = x.Resource, ManagementId = x.Association.ToString(), SourceGeneration = x.SourceGeneration }));
        foreach (var member in value.Graph.WorkloadUpdate?.Document.Members ?? [])
            foreach (var change in member.CompanionUpdates ?? [])
            {
                var item = new WorkloadCompanionReview
                {
                    Component = member.Component,
                    Workload = member.Workload,
                    Member = change.Member,
                    Action = change.Transition switch
                    {
                        Haby.Application.WorkloadCompanionTransition.Acquire => change.RequiresHandoff ? "Adopt" : "Create",
                        Haby.Application.WorkloadCompanionTransition.Update => "Update",
                        Haby.Application.WorkloadCompanionTransition.Retire => "Retire",
                        _ => throw new InvalidDataException("Unknown Workload companion transition.")
                    },
                    TargetName = change.TargetName
                };
                if (change.TargetIdentity is { } identity) item.TargetIdentity = identity;
                result.WorkloadCompanions.Add(item);
            }
        return result;
    }

    private static CorrectiveMemberReview ReviewCorrectiveMember(string component, string workload, CorrectiveMemberState state,
        CorrectiveImageDelta image, string[] documents, Guid? managedIdentity, long? originGeneration, string? operationId, Guid? attemptId, CorrectiveConfirmedObject? confirmedObject)
    {
        var item = new CorrectiveMemberReview
        {
            ComponentId = component,
            WorkloadId = workload,
            State = state,
            PreviousImage = image.PreviousImage,
            TargetImage = image.TargetImage
        };
        if (image.Replicas is { } replicas)
        {
            item.PreviousReplicas = replicas.Previous;
            item.TargetReplicas = replicas.Target;
        }
        if (image.MinReadySeconds is { } minReady)
        {
            item.PreviousMinReadySeconds = minReady.Previous;
            item.TargetMinReadySeconds = minReady.Target;
        }
        if (image.RolloutSeconds is { } rollout)
        {
            item.PreviousRolloutSeconds = rollout.Previous;
            item.TargetRolloutSeconds = rollout.Target;
        }
        if (image.Document is { } delta)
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
        if (image.Selection is { Removed: { } removed } selection)
        {
            item.SelectionRemoval = new() { RemovedDocumentId = removed };
            item.SelectionRemoval.Before.AddRange(selection.Before);
            item.SelectionRemoval.After.AddRange(selection.After);
        }
        if (image.Selection is { Added: { } added } addition)
        {
            item.SelectionAddition = new() { AddedDocumentId = added };
            item.SelectionAddition.Before.AddRange(addition.Before);
            item.SelectionAddition.After.AddRange(addition.After);
        }
        if (managedIdentity is { } managed) item.ManagedIdentity = managed.ToString();
        if (originGeneration is { } origin) item.OriginGeneration = origin;
        if (operationId is { } operation) item.OperationId = operation;
        if (attemptId is { } attempt) item.AttemptId = attempt.ToString();
        if (confirmedObject is { } confirmation) { item.ConfirmedObjectIdentity = confirmation.Identity; item.ConfirmedImage = confirmation.Image; }
        item.Documents.AddRange(documents);
        return item;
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
