using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Domain;

namespace Haby.Application;

// Planning capability only. Implementing this interface confers no dispatch authority.
internal interface IInternalWorkloadUpdatePlanner
{
    DurableActionPayload CaptureUpdate(InternalActionContext previous, DurablePlanningInputs target, string targetVersion, string intent, string receipt);
    DurableActionPayload CaptureUpdate(InternalActionContext previous, DurablePlanningInputs target, string targetVersion, string intent, string receipt, DurablePlanningInputs? applied) =>
        applied is null ? CaptureUpdate(previous, target, targetVersion, intent, receipt) : throw new InvalidDataException("Retained companion baseline unavailable.");
    CorrectiveReplicaDelta? SupersedingReplicas(DurableActionPayload delta, WorkloadMaintenanceBaseline scale) => null;
    bool SameDeploymentSettings(InternalActionContext previous, DurablePlanningInputs target, string targetVersion) => false;
    bool CanRetainDelivery(InternalActionContext previous, DurablePlanningInputs target, string targetVersion,
        string receipt, InternalPreparedRuntime runtime) => false;
    bool ChangesLabels(InternalActionContext deployment, DurablePlanningInputs target, string targetVersion) => false;
    bool UsesCompanionTransitions(InternalActionContext deployment) => false;
    WorkloadCompanionUpdate[]? CaptureCompanionUpdates(InternalActionContext deployment, DurablePlanningInputs previous,
        string previousVersion, DurablePlanningInputs target, string targetVersion, string deploymentReceipt,
        IReadOnlyList<WorkloadUpdateObject> objects, IReadOnlyList<WorkloadCompanionUpdate>? frozen = null) => null;
    ValueTask<WorkloadCompanionUpdate[]> ObserveCompanionUpdatesAsync(InternalActionContext deployment, DurablePlanningInputs target,
        string targetVersion, WorkloadCompanionUpdate[] updates, WorkloadAcquisitionMode mode, CancellationToken token) =>
        throw new InvalidDataException("Companion observation unavailable.");
}

internal enum WorkloadUpdateRefusal { BaselineUnavailable, InputChanged, EvidenceUnavailable, UnsupportedWorkload, ImmutableSelectorMismatch }
internal sealed class WorkloadUpdateRefusedException(WorkloadUpdateRefusal reason) : Exception("Workload update planning refused.")
{
    internal WorkloadUpdateRefusal Reason { get; } = reason;
}

// Generic persisted authority: adapter data remains in typed, versioned payloads.
// Target documents are obligations, never invented revision IDs or permissions.
internal sealed record WorkloadUpdateMember(string Component, string Workload, Guid ManagedIdentity,
    string TargetContract, int TargetFormat, string TargetPayload, string Operation, Guid Attempt,
    Guid? Observation, DurableActionPayload Delta, string[] PrepareDocuments)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RetainsDeployment { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RetainsDelivery { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? OriginGeneration { get; init; }

    // Only when neither the direct Applied baseline nor a correction pins the retained writer.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RetainedOriginFingerprint { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadConfirmedExisting? ConfirmedExisting { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadCompanionUpdate[]? CompanionUpdates { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadUpdateObject[]? CurrentCompanions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadMaintenanceBaseline? Maintenance { get; init; }

    // Only the protected Applied member can change the next explicit Start.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? StartReplicas { get; init; }

    // Only the request that authorized the original physical write, independent
    // of the current target above. Retaining delivery alone never carries it.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Guid? RetainedMaintenanceRequest { get; init; }

    // Only the original write can establish that it superseded its preimage's scale.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool WrittenScaleSuperseded { get; init; }

    // A changed declaration can already match live replicas. Preserve the link
    // to that separate observation without changing the prior action's receipt.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RetainedReplicaDeclaration? RetainedReplicas { get; init; }
}
internal sealed record RetainedReplicaDeclaration(Guid Request, int OriginalDeclared);
internal enum WorkloadCompanionTransition { Update, Acquire, Retire }
internal sealed record WorkloadCompanionUpdate(string Member, WorkloadUpdateObject? Previous, DurableActionPayload Delta)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public WorkloadCompanionTransition Transition { get; init; }
    public required string TargetName { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetIdentity { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool RequiresHandoff { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadCompanionDependency[]? Dependencies { get; init; }

    internal static bool Same(WorkloadCompanionUpdate? left, WorkloadCompanionUpdate? right) =>
        left is null || right is null ? left == right : left with { Dependencies = null } == right with { Dependencies = null } &&
        (left.Dependencies ?? []).SequenceEqual(right.Dependencies ?? []);
}
internal sealed record WorkloadCompanionDependency(string Member, WorkloadUpdateObject? Previous);
internal sealed record WorkloadUpdateObject(Guid ManagedIdentity, string Role, string Contract, int Format,
    string Payload, long OriginGeneration, string OriginOperation)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Retired { get; init; }
}
internal sealed record WorkloadUpdateBinding(Guid Id, Guid ManagedIdentity, Guid Token, string Contract, int Format, string Payload);
internal sealed record WorkloadUpdatePublication(Guid Permission, Guid Binding, Guid Revision, Guid PermissionToken,
    Guid BindingToken, string Request, Guid Receipt, string ReceiptHash,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OriginHash = null);
internal sealed record WorkloadReferenceRetirement(string Resource, Guid Association, long SourceGeneration, string EvidenceFingerprint);
internal sealed record WorkloadConfirmedExisting(string IntentHash, string ReceiptHash, CorrectiveConfirmedObject Confirmation, string Action,
    string? Role, string Contract, int? Format, long? PreviousGeneration, string? PreviousOperation,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveImageDelta? DesiredDelta = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkloadInitialOriginTarget? InitialTarget = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? OriginFingerprint = null);
internal sealed record WorkloadInitialOriginTarget(string Subject, string Contract, Guid Provider, long Configuration, string PlacementHash)
{
    internal static WorkloadInitialOriginTarget From(InitialRetirementTarget value) => new(value.Subject, value.Contract, value.Provider, value.Configuration, value.PlacementHash);
    internal bool MatchesSubject(string component, string workload) => Subject == "Workload/" + component + "/" + workload &&
        Contract is { Length: > 0 and <= 128 } && Provider != Guid.Empty && Configuration > 0 && InitialRetirementInventory.Hash(PlacementHash);
    internal bool MatchesCurrent(DurablePlanningInputs inputs, string component, string workload)
    {
        var subject = new ProviderInput.Workload(ManifestLocalId.Create(component), ManifestLocalId.Create(workload));
        return MatchesSubject(component, workload) && inputs.Providers.Entries.TryGetValue(subject, out var exact) &&
            Provider.ToString() == exact.Instance.ToString() && Configuration == exact.Configuration.Value &&
            Contract == inputs.Providers.Declaration.Spec.Components[subject.Component].Workloads[subject.Id].Type.Value &&
            exact.Placement is { } placement && PlacementHash == ResourcesReadyCheckpointCodec.Hash(InternalPlacementInput.Decode(placement).Declaration.Payload);
    }
}
internal enum WorkloadAppliedBaselineKind { Workload = 1, ResourceOnly = 2 }
internal sealed record WorkloadAppliedBaseline(long Generation, Guid Plan, string Fingerprint, Guid Completion, string CompletionHash, WorkloadAppliedBaselineKind Kind,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? Revision = null)
{
    internal bool IsValid() => Generation > 0 && Plan != Guid.Empty && Completion != Guid.Empty &&
        InitialRetirementInventory.Hash(CompletionHash) && Fingerprint is { Length: 67 } &&
        (Kind == WorkloadAppliedBaselineKind.ResourceOnly && Revision > 0 || Kind == WorkloadAppliedBaselineKind.Workload && Revision is null);
}
internal sealed record PositiveNeverDispatchedInitial(string Component, string Workload, string Action, string OutputContract, Guid? ManagedIdentity, long? AdmittedGeneration,
    string? Operation, string? IntentHash, CorrectiveImageDelta DesiredDelta, string[] Documents, WorkloadInitialOriginTarget InitialTarget);
internal sealed record WorkloadHandoffBoundary(Guid? Execution, DateTimeOffset? ReleasedAt, Guid? Submitted, string? SubmittedHash,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? ObservedReady = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ObservedReadyHash = null);
internal sealed record WorkloadIncompleteSupersession(Guid Plan, string Fingerprint, Guid Checkpoint, string CheckpointHash,
    long CheckpointGeneration, string CheckpointFingerprint, PositiveNeverDispatchedInitial[] InitialMembers, CorrectivePreparation[] Preparations,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] WorkloadHandoffBoundary? Handoff = null);
internal sealed record WorkloadUpdateDocument(int Version, Guid Deployment, long TargetGeneration, WorkloadAppliedBaseline? Applied, WorkloadUpdateMember[] Members,
    WorkloadUpdateObject[] RetainedObjects, WorkloadUpdateBinding[] RetainedBindings,
    WorkloadUpdatePublication[] RetainedPublications, WorkloadUpdatePublication[] ObsoletePublications)
{
    [JsonIgnore] public long BaselineGeneration => Applied?.Generation ?? throw new InvalidDataException("Applied Workload baseline unavailable.");
    [JsonIgnore] public Guid Plan => Applied?.Plan ?? throw new InvalidDataException("Applied Workload baseline unavailable.");
    [JsonIgnore] public string Fingerprint => Applied?.Fingerprint ?? throw new InvalidDataException("Applied Workload baseline unavailable.");
    [JsonIgnore] public Guid Completion => Applied?.Completion ?? throw new InvalidDataException("Applied Workload baseline unavailable.");
    [JsonIgnore] public string CompletionHash => Applied?.CompletionHash ?? throw new InvalidDataException("Applied Workload baseline unavailable.");
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadIncompleteSupersession? SupersededIncomplete { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ReplacedDesiredGeneration { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadReferenceRetirement[]? ReferenceRetirements { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadReferenceRetirement[]? ReferenceReintroductions { get; init; }
}

internal sealed class WorkloadUpdateInventory
{
    private readonly string json;
    private static bool InvalidCombinedDelta(IEnumerable<CorrectiveImageDelta> deltas)
    {
        var values = deltas.ToArray();
        return values.Sum(delta => (delta.Document is null ? 0 : 1) + (delta.Selection is null ? 0 : 1)) > 1 ||
            values.Any(delta => delta.Document is not null || delta.Selection is not null) && values.Any(delta =>
                delta.PreviousImage != delta.TargetImage || delta.Replicas is not null || delta.MinReadySeconds is not null || delta.RolloutSeconds is not null);
    }
    private static bool InvalidDelta(CorrectiveImageDelta image, string component, string workload, string[] documents, bool confirmed) =>
        image.PreviousImage is not { Length: > 0 and <= 2048 } || image.TargetImage is not { Length: > 0 and <= 2048 } ||
        image.Replicas is { } replicas && !CorrectiveReplicaDelta.IsValid(replicas.Previous, replicas.Target) ||
        image.MinReadySeconds is { } minReady && !CorrectiveMinReadySecondsDelta.IsValid(minReady.Previous, minReady.Target) ||
        image.RolloutSeconds is { } rollout && (!CorrectiveRolloutSecondsDelta.IsValid(rollout.Previous, rollout.Target) ||
            image.MinReadySeconds is { } ready && (rollout.Previous <= ready.Previous || rollout.Target <= ready.Target)) ||
        image.Document is { } document && (!CorrectiveDocumentDelta.IsValid(document) || !confirmed ||
            document.Component != component || document.Workload != workload ||
            !documents.Contains(document.Document, StringComparer.Ordinal)) ||
        image.Selection is { } selection && (!CorrectiveSelectionDelta.IsValid(selection) || !confirmed ||
            selection.Component != component || selection.Workload != workload || !selection.After.SequenceEqual(documents));
    internal WorkloadUpdateInventory(WorkloadUpdateDocument document)
    {
        if (document.Version != 2 || document.Deployment == Guid.Empty || document.TargetGeneration < 1 ||
            (document.Applied is { } applied ? !applied.IsValid() || document.TargetGeneration < applied.Generation ||
                (document.ReplacedDesiredGeneration is null ? document.TargetGeneration > applied.Generation + 1 :
                    document.ReplacedDesiredGeneration <= applied.Generation || document.TargetGeneration != document.ReplacedDesiredGeneration + 1) ||
                applied.Kind == WorkloadAppliedBaselineKind.ResourceOnly && document.SupersededIncomplete is null : document.SupersededIncomplete is null) ||
            document.Members is not { Length: <= 512 } || document.Members.Length == 0 && document.SupersededIncomplete is null ||
            document.RetainedObjects is not { Length: <= 1024 } ||
            document.RetainedBindings is not { Length: <= 512 } || document.RetainedPublications is not { Length: <= 512 } || document.ObsoletePublications is null || document.ObsoletePublications.Length > (document.SupersededIncomplete is null ? 512 : 1024) ||
            document.Members.Any(x => x.ManagedIdentity == Guid.Empty || x.Attempt == Guid.Empty || x.Delta is null || x.PrepareDocuments is null ||
                (x.RetainsDeployment || x.RetainsDelivery) && x.PrepareDocuments.Length != 0 ||
                x.RetainsDeployment && x.RetainsDelivery ||
                (x.RetainsDeployment && x.OriginGeneration is not null && x.ConfirmedExisting is null
                    ? !ValidFingerprint(x.RetainedOriginFingerprint!) : x.RetainedOriginFingerprint is not null) ||
                x.WrittenScaleSuperseded && (x.RetainsDeployment ? x.RetainedMaintenanceRequest is null :
                    x.Maintenance is not { StopReference: null, EffectiveReplicas: > 0 } || document.ReplacedDesiredGeneration is not null) ||
                x.RetainedReplicas is { } bridge && (!x.RetainsDeployment || bridge.Request == Guid.Empty || bridge.OriginalDeclared is < 1 or > 10000) ||
                x.RetainedMaintenanceRequest is { } request && (request == Guid.Empty || !x.RetainsDeployment) ||
                (x.StartReplicas is not null) != (x.Maintenance?.StopReference is not null) ||
                x.StartReplicas is < 0 or > 10000 ||
                x.Maintenance is { } maintenance && (!maintenance.Valid || document.Applied is not { Kind: WorkloadAppliedBaselineKind.Workload } || maintenance.Generation > document.BaselineGeneration) ||
                x.CurrentCompanions is { } current && (x.RetainsDeployment || current.Length > 16 ||
                    current.Any(item => item.ManagedIdentity != x.ManagedIdentity || item.Retired || !item.Role.StartsWith("adopted-", StringComparison.Ordinal) ||
                        WorkloadAdoptionAction.Member(item.Role[8..]).Length == 0 || item.OriginGeneration < 1 || item.OriginGeneration > document.BaselineGeneration) ||
                    current.Select(item => item.Role).Distinct(StringComparer.Ordinal).Count() != current.Length) ||
                x.OriginGeneration is { } origin && (origin < 1 || x.ConfirmedExisting is null && (document.Applied is null || origin >= document.BaselineGeneration)) ||
                x.ConfirmedExisting is { } confirmed && (document.SupersededIncomplete is not { } incompleteOrigin || x.OriginGeneration is not { } exactOrigin || exactOrigin > document.ReplacedDesiredGeneration ||
                        (exactOrigin == incompleteOrigin.CheckpointGeneration ? confirmed.OriginFingerprint is not null : !ValidFingerprint(confirmed.OriginFingerprint!)) ||
                    !InitialRetirementInventory.Hash(confirmed.IntentHash) || !InitialRetirementInventory.Hash(confirmed.ReceiptHash) ||
                    confirmed.Confirmation is null || confirmed.Confirmation.Identity is not { Length: > 0 and <= 256 } ||
                    confirmed.Confirmation.Image is not { Length: > 0 and <= 2048 } || confirmed.Action is not { Length: > 0 and <= 256 } || confirmed.Contract is not { Length: > 0 and <= 256 } ||
                    (confirmed.Role is null ? confirmed.Format is not null : confirmed.Role.Length is < 1 or > 256 || confirmed.Format is not > 0) ||
                    (confirmed.PreviousGeneration is null ? confirmed.PreviousOperation is not null : confirmed.PreviousGeneration < 1 ||
                        confirmed.PreviousGeneration >= x.OriginGeneration || confirmed.PreviousOperation is not { Length: > 0 and <= 256 } || confirmed.Role is null) || confirmed.DesiredDelta is null || confirmed.InitialTarget?.MatchesSubject(x.Component, x.Workload) != true ||
                    (x.RetainsDeployment || x.RetainsDelivery) && (
                        document.Applied is not { Kind: WorkloadAppliedBaselineKind.Workload } retainedBaseline || x.OriginGeneration > retainedBaseline.Generation) ||
                    x.CompanionUpdates is not null || x.CurrentCompanions is not null) ||
                x.CompanionUpdates is { } companions && (!x.RetainsDeployment || companions.Length > 16 ||
                    companions.Any(item => item.Delta is null || !Enum.IsDefined(item.Transition) || item.TargetName is not { Length: > 0 and <= 253 } ||
                        item.TargetIdentity is { Length: 0 or > 128 } || item.Dependencies is { } dependencies &&
                        (dependencies.Length > 16 || dependencies.Any(dependency => dependency.Member == item.Member || !WorkloadAdoptionAction.ValidRole(dependency.Member) ||
                            dependency.Previous is { } dependencyOrigin && (dependencyOrigin.ManagedIdentity != x.ManagedIdentity || dependencyOrigin.Retired || dependencyOrigin.Role != "adopted-" + dependency.Member || dependencyOrigin.OriginGeneration < 1 || dependencyOrigin.OriginGeneration > document.BaselineGeneration) ||
                            dependency.Previous is null && !companions.TakeWhile(candidate => candidate.Member != item.Member).Any(candidate => candidate.Member == dependency.Member && candidate.Transition != WorkloadCompanionTransition.Retire)) ||
                            dependencies.Select(dependency => dependency.Member).Distinct(StringComparer.Ordinal).Count() != dependencies.Length) || item.Transition != WorkloadCompanionTransition.Acquire && (item.TargetIdentity is null || item.RequiresHandoff) ||
                        item.Transition == WorkloadCompanionTransition.Acquire && item.RequiresHandoff != (item.TargetIdentity is not null) ||
                        (item.Transition == WorkloadCompanionTransition.Acquire ? item.Previous is { Retired: false } : item.Previous is null or { Retired: true }) ||
                        item.Previous is { } prior && (prior.ManagedIdentity != x.ManagedIdentity || prior.Role != "adopted-" + item.Member || prior.OriginGeneration < 1 || prior.OriginGeneration > document.BaselineGeneration) ||
                        !WorkloadAdoptionAction.ValidRole(item.Member) || WorkloadAdoptionAction.Member(item.Member) != item.Member) ||
                    companions.Select(item => item.Member).Distinct(StringComparer.Ordinal).Count() != companions.Length)) ||
            document.Members.Select(x => (x.Component, x.Workload)).Distinct().Count() != document.Members.Length)
            throw new InvalidDataException("Invalid Workload update inventory.");
        if (document.SupersededIncomplete is { } pending && (document.ReplacedDesiredGeneration is not > 0 ||
            document.TargetGeneration != document.ReplacedDesiredGeneration + 1 ||
            pending.Plan == Guid.Empty || !ValidFingerprint(pending.Fingerprint) || pending.Checkpoint == Guid.Empty || !InitialRetirementInventory.Hash(pending.CheckpointHash) ||
            pending.CheckpointGeneration < 1 || pending.CheckpointGeneration > document.ReplacedDesiredGeneration || !ValidFingerprint(pending.CheckpointFingerprint) ||
            pending.CheckpointGeneration == document.ReplacedDesiredGeneration && pending.CheckpointFingerprint != pending.Fingerprint ||
            pending.Handoff is { } handoff && (handoff.Execution == Guid.Empty || handoff.Execution is null && handoff.ReleasedAt is not null ||
                handoff.Submitted == Guid.Empty || (handoff.Submitted is null ? handoff.SubmittedHash is not null : !InitialRetirementInventory.Hash(handoff.SubmittedHash!)) ||
                handoff.ObservedReady == Guid.Empty || (handoff.ObservedReady is null ? handoff.ObservedReadyHash is not null : handoff.Submitted is null || !InitialRetirementInventory.Hash(handoff.ObservedReadyHash!))) ||
            pending.InitialMembers is null || document.Applied is { Kind: WorkloadAppliedBaselineKind.Workload } && pending.InitialMembers.Length != 0 || document.Members.Length + pending.InitialMembers.Length is < 1 or > 512 ||
            document.Members.Any(member => member.ConfirmedExisting is not { DesiredDelta: { } delta } confirmed || member.PrepareDocuments.Length > 256 ||
                InvalidDelta(delta, member.Component, member.Workload, member.PrepareDocuments, true) ||
                (confirmed.Role is null ? document.RetainedObjects.Any(item => item.ManagedIdentity == member.ManagedIdentity && item.Contract == confirmed.Contract) :
                    !document.RetainedObjects.Any(item => item.ManagedIdentity == member.ManagedIdentity && item.Role == (confirmed.PreviousGeneration is null ? confirmed.Role : "Current/" + confirmed.Role) && item.Contract == confirmed.Contract &&
                        item.Format == confirmed.Format && item.OriginGeneration == member.OriginGeneration && item.OriginOperation == member.Operation &&
                        ResourcesReadyCheckpointCodec.Hash(item.Payload) == confirmed.ReceiptHash))) ||
            pending.InitialMembers.Any(member => member.Documents is not { Length: <= 256 } || member.DesiredDelta is null ||
                InvalidDelta(member.DesiredDelta, member.Component, member.Workload, member.Documents, false) || member.ManagedIdentity == Guid.Empty ||
                member.Action is not { Length: > 0 and <= 256 } || member.OutputContract is not { Length: > 0 and <= 256 } || member.InitialTarget?.MatchesSubject(member.Component, member.Workload) != true ||
                (member.AdmittedGeneration is null ? member.Operation is not null || member.IntentHash is not null :
                    member.ManagedIdentity is null || member.AdmittedGeneration != pending.CheckpointGeneration || member.Operation is null || !InitialRetirementInventory.Hash(member.IntentHash!))) ||
            InvalidCombinedDelta(document.Members.Select(member => member.ConfirmedExisting!.DesiredDelta!).Concat(pending.InitialMembers.Select(member => member.DesiredDelta))) ||
            document.Members.Select(member => (member.Component, member.Workload)).Concat(pending.InitialMembers.Select(member => (member.Component, member.Workload))).Distinct().Count() != document.Members.Length + pending.InitialMembers.Length ||
            document.Members.Select(member => member.ManagedIdentity).Concat(pending.InitialMembers.Where(member => member.ManagedIdentity is not null).Select(member => member.ManagedIdentity!.Value)).Distinct().Count() != document.Members.Length + pending.InitialMembers.Count(member => member.ManagedIdentity is not null) ||
            pending.Preparations is not { Length: <= 2048 } || pending.Preparations.Any(item => item.Generation < 1 || item.Generation > document.ReplacedDesiredGeneration || item.Revision == Guid.Empty || item.Checkpoint == Guid.Empty || !ValidFingerprint(item.InputFingerprint)) ||
            pending.Preparations.Select(item => (item.Generation, item.Component, item.Workload, item.Document)).Distinct().Count() != pending.Preparations.Length ||
            document.RetainedPublications.Any(item => !document.RetainedBindings.Any(binding => binding.Id == item.Binding &&
                document.Members.Any(member => member.ManagedIdentity == binding.ManagedIdentity && (member.RetainsDeployment || member.RetainsDelivery)))) ||
            document.RetainedPublications.Concat(document.ObsoletePublications).Any(item => item.Permission == Guid.Empty || item.Binding == Guid.Empty || item.Revision == Guid.Empty ||
                item.PermissionToken == Guid.Empty || item.BindingToken == Guid.Empty || item.Receipt == Guid.Empty || !InitialRetirementInventory.Hash(item.ReceiptHash) || !InitialRetirementInventory.Hash(item.OriginHash!)) ||
            document.RetainedPublications.Concat(document.ObsoletePublications).Select(item => item.Permission).Distinct().Count() != document.RetainedPublications.Length + document.ObsoletePublications.Length ||
            document.ReferenceRetirements is not null || document.ReferenceReintroductions is not null))
            throw new InvalidDataException("Invalid incomplete Workload supersession evidence.");
        if (document.ReferenceRetirements is not null && document.ReferenceReintroductions is not null ||
            (document.ReferenceRetirements ?? document.ReferenceReintroductions) is { } references &&
            (references.Length is < 1 or > 256 || document.ReplacedDesiredGeneration is not null ||
                document.TargetGeneration != document.BaselineGeneration + 1 ||
                references.Any(x => x is null || x.Association == Guid.Empty || x.SourceGeneration < 1 ||
                    x.SourceGeneration > document.BaselineGeneration || !InitialRetirementInventory.Hash(x.EvidenceFingerprint) ||
                    x.Resource != ManifestLocalId.Create(x.Resource).Value) ||
                references.Select(x => x.Association).Distinct().Count() != references.Length ||
                !references.Select(x => x.Resource).SequenceEqual(references.Select(x => x.Resource).Distinct().Order(StringComparer.Ordinal))))
            throw new InvalidDataException("Invalid Reference retirement inventory.");
        json = JsonSerializer.Serialize(document, WorkloadUpdateMetadata.Default.WorkloadUpdateDocument);
        if (Encoding.UTF8.GetByteCount(json) > 1_048_576) throw new InvalidDataException("Workload update inventory exceeds bound.");
    }
    internal static bool ValidFingerprint(string value) => value is { Length: 67 } && value.StartsWith("v6:", StringComparison.Ordinal) && InitialRetirementInventory.Hash(value[3..]);
    internal WorkloadUpdateDocument Document => JsonSerializer.Deserialize(json, WorkloadUpdateMetadata.Default.WorkloadUpdateDocument)!;
    internal string Fingerprint => ResourcesReadyCheckpointCodec.Hash(json);
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(WorkloadUpdateDocument))]
internal partial class WorkloadUpdateMetadata : JsonSerializerContext;
