using System.Collections.Immutable;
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
    bool SupportsDisjointResourceRelease(DurablePlanningInputs source, DurablePlanningInputs target,
        WorkloadComposition release, IReadOnlyList<string> removed, IReadOnlyList<string> restored) => false;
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

// A shared declaration key identifies a candidate for comparison only. Ownership, physical
// identity, delivery and the exact operation still require their own proofs.
internal sealed record WorkloadComposition(ImmutableArray<ProviderInput.Workload> Added,
    ImmutableArray<ProviderInput.Workload> Shared, ImmutableArray<ProviderInput.Workload> Removed)
{
    internal bool ProvisionedTransition { get; init; }
    internal static WorkloadComposition Compare(IEnumerable<ProviderInput.Workload> previous, IEnumerable<ProviderInput.Workload> applied,
        IEnumerable<ProviderInput.Workload> proposed, IEnumerable<ProviderInput.Workload> selected)
    {
        var before = Verified(previous, applied);
        var after = Verified(proposed, selected);
        return new(Ordered(after.Except(before)), Ordered(before.Intersect(after)), Ordered(before.Except(after)));

        static HashSet<ProviderInput.Workload> Verified(IEnumerable<ProviderInput.Workload> declared, IEnumerable<ProviderInput.Workload> observed)
        {
            var subjects = Unique(declared);
            if (!subjects.SetEquals(Unique(observed))) throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
            return subjects;
        }

        static HashSet<ProviderInput.Workload> Unique(IEnumerable<ProviderInput.Workload> roster)
        {
            var subjects = new HashSet<ProviderInput.Workload>();
            foreach (var subject in roster)
                if (subject is not { Component: not null, Id: not null } || subjects.Count >= 512 || !subjects.Add(subject))
                    throw new WorkloadUpdateRefusedException(WorkloadUpdateRefusal.EvidenceUnavailable);
            return subjects;
        }

        static ImmutableArray<ProviderInput.Workload> Ordered(IEnumerable<ProviderInput.Workload> values) =>
            [.. values.OrderBy(x => x.Component.Value, StringComparer.Ordinal).ThenBy(x => x.Id.Value, StringComparer.Ordinal)];
    }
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
internal sealed record WorkloadAddition(WorkloadAdoptionMember Member, DurableActionPayload Proof, string[] PrepareDocuments,
    InternalManagedTarget Target, string[] ActionPins)
{
    internal void RequireHandler(string role, IInternalActionHandler handler)
    {
        // The takeover handler calls its Deployment phase "target". The frozen
        // acquisition and its action pin always use the physical object role.
        if (role == "target" && handler.AdoptionEffectRole == "target" && new WorkloadAdoptionIntent([Member]).RequiresDependencies)
            role = "deployment";
        var index = Array.FindIndex(Member.Objects, item => item.Role == role);
        if (index < 0 || ActionPins.Length != Member.Objects.Length || handler.UpdatesObject ||
            handler is IInternalDeletionHandler || ActionPins[index] != Pin(role, handler.Contract, handler.ObservationRecovery))
            throw new InvalidDataException("Action handler differs from the accepted addition.");
    }

    internal static string Pin(string role, InternalActionContract contract, bool observationRecovery) =>
        ResourcesReadyCheckpointCodec.Hash("workload-addition/v1|" + role + "|" + (observationRecovery ? "observe|" : "manual|") +
            JsonSerializer.Serialize(contract, WorkloadUpdateMetadata.Default.InternalActionContract));
}
internal sealed record WorkloadObjectTarget(string Scope, string Kind, string Name, string Identity);
internal sealed record WorkloadRemovalFact(string Role, long OriginGeneration, string Operation, Guid Attempt, Guid? Observation,
    string Contract, int Format, string ReceiptHash, bool Retired)
{
    public WorkloadObjectTarget? Target { get; init; }
}
internal sealed record WorkloadRemoval(string Component, string Workload, Guid ManagedIdentity, Guid Provider, long Configuration,
    InternalManagedTarget Target, CorrectiveConfirmedObject Confirmation, WorkloadRemovalFact[] Facts, WorkloadMaintenanceBaseline? Maintenance)
{
    public required Guid PlacementId { get; init; }
    public required DurableActionPayload Observation { get; init; }
}

internal interface IInternalRemovalPlanner
{
    void ValidateRemovalObservation(ConfirmedWorkloadFact fact, DurableActionPayload observation);
    Task<DurableActionPayload> ObserveRemovalAsync(InternalActionContext context, WorkloadMaintenanceBaseline? maintenance,
        WorkloadObjectTarget[] targets, WorkloadUpdateObject[] active, CancellationToken token);
}
// The operation key is scoped to the new generation. Its member also pins the
// exact original physical action, so reusing the logical name never reuses a key.
internal sealed record WorkloadDeletion(WorkloadRemoval Owner, WorkloadRemovalFact Origin)
{
    internal ProviderInput.Workload Subject => new(ManifestLocalId.Create(Owner.Component), ManifestLocalId.Create(Owner.Workload));
    internal string Member => "retire:" + Origin.Attempt.ToString("N");
    internal string Request => WorkloadAdoptionAction.Request(Subject, Member);
    internal string Operation => "effect-" + Request;
}

internal sealed record WorkloadRelease(WorkloadAddition[] Added, WorkloadRemoval[] Removed)
{
    // Count subjects, never their objects, attempts or retained peer deliveries.
    internal int? RemovedWorkloads => Removed.Length == 0 ? null : Removed.Length;

    internal WorkloadAddition? Addition(ProviderInput.Workload subject) =>
        Added.SingleOrDefault(item => item.Member.Component == subject.Component.Value && item.Member.Workload == subject.Id.Value);

    internal IEnumerable<WorkloadDeletion> Deletions() => Removed.SelectMany(removal =>
        removal.Facts.Where(fact => !fact.Retired && fact.Role != "primary-action")
            .Select(fact => new WorkloadDeletion(removal, fact)));

    internal void Validate(WorkloadUpdateDocument document)
    {
        if (document.Applied is not { Kind: WorkloadAppliedBaselineKind.Workload } applied ||
            document.SupersededIncomplete is not null || document.ReplacedDesiredGeneration is not null ||
            document.TargetGeneration != applied.Generation + 1 || Added is not { Length: <= 512 } || Removed is not { Length: <= 512 } ||
            Added.Length + Removed.Length == 0 || document.Members.Length + Added.Length > 512 || document.Members.Length + Removed.Length > 512)
            throw Invalid();

        var identities = document.Members.Select(item => item.ManagedIdentity).ToHashSet();
        var subjects = document.Members.Select(item => (item.Component, item.Workload)).ToHashSet();
        if (identities.Count != document.Members.Length) throw Invalid();
        foreach (var addition in Added)
        {
            if (addition is not { Member: { } member, PrepareDocuments: { Length: <= 512 } documents } ||
                addition.Target is not { Contract.Length: > 0 and <= 128, Format: > 0, Payload.Length: > 0 and <= 16384 } target ||
                string.IsNullOrWhiteSpace(target.Contract) || Encoding.UTF8.GetByteCount(target.Contract) > 128 ||
                string.IsNullOrWhiteSpace(target.Payload) || Encoding.UTF8.GetByteCount(target.Payload) > 16384 ||
                !subjects.Add((member.Component, member.Workload)) || !ValidPayload(addition.Proof) ||
                member.Objects is null || member.Objects.Any(item => item is null) ||
                addition.ActionPins is not { } pins || pins.Length != member.Objects.Length ||
                pins.Any(pin => !InitialRetirementInventory.Hash(pin)) || pins.Distinct(StringComparer.Ordinal).Count() != pins.Length ||
                !documents.SequenceEqual(documents.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)))
                throw Invalid();
            try
            {
                var checkedMember = new WorkloadAdoptionIntent([member]).Members[0];
                if (!member.Objects.SequenceEqual(checkedMember.Objects) ||
                    !member.Objects.Any(item => item.Role == "deployment") ||
                    member.Objects.Any(item => item.Action is not (AdoptionObjectAction.Create or AdoptionObjectAction.Adopt)))
                    throw Invalid();
                foreach (var documentId in documents) _ = ManifestLocalId.Create(documentId);
            }
            catch (ArgumentException) { throw Invalid(); }
        }
        var factCount = 0;
        var targets = new HashSet<(Guid Provider, string Scope, string Kind, string Name)>();
        var objects = new HashSet<(Guid Provider, string Identity)>();
        var attempts = new HashSet<Guid>();
        var operations = new HashSet<(long, string)>();
        foreach (var removal in Removed)
        {
            if (removal is not { Facts: { Length: > 0 and <= 1536 } facts } || (factCount += facts.Length) > 1536 ||
                !ValidPayload(removal.Observation) ||
                !subjects.Add((removal.Component, removal.Workload)) || !identities.Add(removal.ManagedIdentity) ||
                removal.ManagedIdentity == Guid.Empty || removal.PlacementId == Guid.Empty || removal.Provider == Guid.Empty || removal.Configuration < 1 ||
                removal.Target is not { Contract.Length: > 0 and <= 256, Format: > 0, Payload.Length: > 0 and <= 1048576 } ||
                removal.Confirmation is not { Identity.Length: > 0 and <= 256, Image.Length: > 0 and <= 2048 } ||
                removal.Maintenance is { Valid: false } || removal.Maintenance is { } held &&
                    (held.Uid != removal.Confirmation.Identity || held.Generation > applied.Generation) ||
                facts.FirstOrDefault(item => item?.Role == "primary-action") is not { } primary ||
                facts.FirstOrDefault(item => item?.Role == "deployment") is not { } deployment ||
                deployment with { Role = primary.Role, Format = 0, Target = null } != primary ||
                deployment.Target?.Identity != removal.Confirmation.Identity ||
                facts.Any(item => item is null || item.Role is not { Length: > 0 and <= 128 } || item.OriginGeneration < 1 ||
                    item.OriginGeneration > applied.Generation || item.Operation is not { Length: > 0 and <= 256 } ||
                    item.Attempt == Guid.Empty || item.Observation == Guid.Empty || item.Contract is not { Length: > 0 and <= 256 } ||
                    (item.Role == "primary-action" ? item.Format != 0 : item.Format < 1) ||
                    item.Retired && !item.Role.StartsWith("adopted-", StringComparison.Ordinal) ||
                    !InitialRetirementInventory.Hash(item.ReceiptHash)) ||
                !facts.Select(item => item.Role).SequenceEqual(facts.Select(item => item.Role).Distinct().Order(StringComparer.Ordinal)))
                throw Invalid();
            foreach (var fact in facts)
            {
                if (fact.Role != "primary-action" && (!attempts.Add(fact.Attempt) ||
                    !operations.Add((fact.OriginGeneration, fact.Operation)))) throw Invalid();
                if (fact.Retired || fact.Role == "primary-action")
                {
                    if (fact.Target is not null) throw Invalid();
                    continue;
                }
                if (fact.Target is not { } target || !ValidPart(target.Scope) || !ValidPart(target.Kind) ||
                    !ValidPart(target.Name) || !ValidPart(target.Identity) ||
                    !targets.Add((removal.Provider, target.Scope, target.Kind, target.Name)) ||
                    !objects.Add((removal.Provider, target.Identity))) throw Invalid();
            }
            static bool ValidPart(string value) => value is { Length: > 0 and <= 256 } &&
                !value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));
            try { _ = ManifestLocalId.Create(removal.Component); _ = ManifestLocalId.Create(removal.Workload); }
            catch (ArgumentException) { throw Invalid(); }
        }
        var removed = Removed.ToDictionary(item => item.ManagedIdentity);
        var bindings = new Dictionary<Guid, WorkloadUpdateBinding>();
        var permissions = new HashSet<Guid>();
        var revisions = new HashSet<(Guid Binding, Guid Revision)>();
        var requests = new HashSet<string>(StringComparer.Ordinal);
        var receipts = new HashSet<Guid>();
        foreach (var binding in document.RetainedBindings)
            if (binding is null || binding.Id == Guid.Empty || binding.Token == Guid.Empty ||
                !identities.Contains(binding.ManagedIdentity) || !bindings.TryAdd(binding.Id, binding))
                throw Invalid();
        var bound = bindings.Values.Select(item => item.ManagedIdentity).ToHashSet();
        if (bound.Count != bindings.Count ||
            Removed.Any(member => bound.Contains(member.ManagedIdentity) != member.Facts.Any(fact => fact.Role == "runtime-identity")) ||
            document.RetainedObjects.Any(item => item is null || !identities.Contains(item.ManagedIdentity) ||
                removed.TryGetValue(item.ManagedIdentity, out var owner) && !owner.Facts.Any(fact => fact.Role == item.Role)) ||
            document.RetainedObjects.Select(item => (item.ManagedIdentity, item.Role)).Distinct().Count() != document.RetainedObjects.Length)
            throw Invalid();

        foreach (var item in document.RetainedPublications.Concat(document.ObsoletePublications))
            if (item is null || !bindings.TryGetValue(item.Binding, out var binding) || binding.Token != item.BindingToken ||
                item.Permission == Guid.Empty || item.Revision == Guid.Empty || item.PermissionToken == Guid.Empty ||
                string.IsNullOrWhiteSpace(item.Request) || item.Request.Length > 128 || !requests.Add(item.Request) ||
                item.Receipt == Guid.Empty || !receipts.Add(item.Receipt) || !InitialRetirementInventory.Hash(item.ReceiptHash) ||
                item.OriginHash is not null && !InitialRetirementInventory.Hash(item.OriginHash) ||
                !permissions.Add(item.Permission) || !revisions.Add((item.Binding, item.Revision)))
                throw Invalid();
        if (document.RetainedPublications.Any(item => removed.ContainsKey(bindings[item.Binding].ManagedIdentity)))
            throw Invalid();

        if (!Added.SequenceEqual(Added.OrderBy(x => x.Member.Component, StringComparer.Ordinal).ThenBy(x => x.Member.Workload, StringComparer.Ordinal)) ||
            !Removed.SequenceEqual(Removed.OrderBy(x => x.Component, StringComparer.Ordinal).ThenBy(x => x.Workload, StringComparer.Ordinal)))
            throw Invalid();

        static bool ValidPayload(DurableActionPayload? payload) => payload is { Format.Length: > 0 and <= 256, Json.Length: > 0 and <= 1048576 };
        static InvalidDataException Invalid() => new("Invalid Workload release inventory.");
    }
}

internal sealed record WorkloadUpdateDocument(int Version, Guid Deployment, long TargetGeneration, WorkloadAppliedBaseline? Applied, WorkloadUpdateMember[] Members,
    WorkloadUpdateObject[] RetainedObjects, WorkloadUpdateBinding[] RetainedBindings,
    WorkloadUpdatePublication[] RetainedPublications, WorkloadUpdatePublication[] ObsoletePublications)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadRelease? Release { get; init; }
    internal static bool EmptyAfterWithdrawal(WorkloadUpdateDocument? update) =>
        update is
        {
            Members.Length: 0, Applied.Kind: WorkloadAppliedBaselineKind.Workload,
            Release: { Added.Length: 0, Removed.Length: > 0 }, SupersededIncomplete: null, ReplacedDesiredGeneration: null
        } &&
        update.TargetGeneration == update.BaselineGeneration + 1;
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
            document.Members is not { Length: <= 512 } || document.Members.Length == 0 && document.SupersededIncomplete is null && document.Release is null ||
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
        document.Release?.Validate(document);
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
[JsonSerializable(typeof(InternalActionContract))]
[JsonSerializable(typeof(WorkloadUpdateDocument))]
internal partial class WorkloadUpdateMetadata : JsonSerializerContext;
