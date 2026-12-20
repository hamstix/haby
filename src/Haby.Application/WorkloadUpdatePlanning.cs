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
    bool UsesCompanionTransitions(InternalActionContext deployment) => false;
    WorkloadCompanionUpdate[]? CaptureCompanionUpdates(InternalActionContext deployment, DurablePlanningInputs previous,
        string previousVersion, DurablePlanningInputs target, string targetVersion, string deploymentReceipt,
        IReadOnlyList<WorkloadUpdateObject> objects, IReadOnlyList<WorkloadCompanionUpdate>? frozen = null) => null;
    ValueTask<WorkloadCompanionUpdate[]> ObserveCompanionUpdatesAsync(InternalActionContext deployment, DurablePlanningInputs target,
        string targetVersion, WorkloadCompanionUpdate[] updates, WorkloadAcquisitionMode mode, CancellationToken token) =>
        throw new InvalidDataException("Companion observation unavailable.");
}

internal enum WorkloadUpdateRefusal { BaselineUnavailable, InputChanged, EvidenceUnavailable, UnsupportedWorkload }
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

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? OriginGeneration { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadCompanionUpdate[]? CompanionUpdates { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadUpdateObject[]? CurrentCompanions { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public WorkloadMaintenanceBaseline? Maintenance { get; init; }
}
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
    Guid BindingToken, string Request, Guid Receipt, string ReceiptHash);
internal sealed record WorkloadReferenceRetirement(string Resource, Guid Association, long SourceGeneration, string EvidenceFingerprint);
internal sealed record WorkloadUpdateDocument(int Version, Guid Deployment, long BaselineGeneration, long TargetGeneration, Guid Plan,
    string Fingerprint, Guid Completion, string CompletionHash, WorkloadUpdateMember[] Members,
    WorkloadUpdateObject[] RetainedObjects, WorkloadUpdateBinding[] RetainedBindings,
    WorkloadUpdatePublication[] RetainedPublications, WorkloadUpdatePublication[] ObsoletePublications)
{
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
    internal WorkloadUpdateInventory(WorkloadUpdateDocument document)
    {
        if (document.Version != 1 || document.Deployment == Guid.Empty || document.BaselineGeneration < 1 ||
            document.TargetGeneration < document.BaselineGeneration ||
            (document.ReplacedDesiredGeneration is null ? document.TargetGeneration > document.BaselineGeneration + 1 :
                document.ReplacedDesiredGeneration != document.BaselineGeneration + 1 ||
                document.TargetGeneration != document.ReplacedDesiredGeneration + 1) ||
            document.Plan == Guid.Empty || document.Completion == Guid.Empty ||
            !InitialRetirementInventory.Hash(document.CompletionHash) || document.Fingerprint is not { Length: 67 } ||
            document.Members is not { Length: > 0 and <= 512 } || document.RetainedObjects is not { Length: <= 1024 } ||
            document.RetainedBindings is not { Length: <= 512 } || document.RetainedPublications is not { Length: <= 512 } || document.ObsoletePublications is not { Length: <= 512 } ||
            document.Members.Any(x => x.ManagedIdentity == Guid.Empty || x.Attempt == Guid.Empty || x.Delta is null || x.PrepareDocuments is null ||
                x.RetainsDeployment && x.PrepareDocuments.Length != 0 ||
                x.Maintenance is { } maintenance && (!maintenance.Valid || maintenance.Generation > document.BaselineGeneration) ||
                x.CurrentCompanions is { } current && (x.RetainsDeployment || current.Length > 16 ||
                    current.Any(item => item.ManagedIdentity != x.ManagedIdentity || item.Retired || !item.Role.StartsWith("adopted-", StringComparison.Ordinal) ||
                        WorkloadAdoptionAction.Member(item.Role[8..]).Length == 0 || item.OriginGeneration < 1 || item.OriginGeneration > document.BaselineGeneration) ||
                    current.Select(item => item.Role).Distinct(StringComparer.Ordinal).Count() != current.Length) ||
                x.OriginGeneration is { } origin && (origin < 1 || origin >= document.BaselineGeneration) ||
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
    internal WorkloadUpdateDocument Document => JsonSerializer.Deserialize(json, WorkloadUpdateMetadata.Default.WorkloadUpdateDocument)!;
    internal string Fingerprint => ResourcesReadyCheckpointCodec.Hash(json);
}

[JsonSourceGenerationOptions(UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    AllowDuplicateProperties = false, RespectRequiredConstructorParameters = true, RespectNullableAnnotations = true)]
[JsonSerializable(typeof(WorkloadUpdateDocument))]
internal partial class WorkloadUpdateMetadata : JsonSerializerContext;
