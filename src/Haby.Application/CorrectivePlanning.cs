using System.Text.Json.Serialization;
using Haby.Domain;

namespace Haby.Application;

/// <summary>Explicit exact incomplete-generation intent; never an execution capability.</summary>
public sealed record CorrectivePlanningIntent(ApplicationDeploymentId Deployment, DeploymentGeneration ExpectedIncompleteDesiredGeneration);

internal interface IInternalWorkloadCorrectionPlanner
{
    CorrectiveConfirmedObject CaptureConfirmedObject(InternalActionContext previous, string intent, string receipt);
    CorrectiveImageDelta CaptureCorrection(DurablePlanningInputs previous, string previousVersion,
        DurablePlanningInputs target, string targetVersion, ProviderInput.Workload subject, WorkloadAdoptionMember? retainedAdoption = null);

    CorrectivePhysicalUpdate CapturePhysicalCorrection(InternalActionContext current, DurablePlanningInputs target,
        string targetVersion, CorrectivePhysicalWorkloadFact physical, CorrectiveDocumentDelta? document = null,
        CorrectiveSelectionDelta? selection = null) =>
        throw new InvalidDataException("Direct corrective physical evidence is unavailable.");
}
// Catalog-selected terminal facts of the current incomplete correction. Unlike
// an Applied member, this fact grants no completed or runtime delivery authority.
internal sealed record CorrectivePhysicalWorkloadFact(DurableOperationKey Operation, Guid ManagedIdentity, Guid Marker,
    string Intent, string Receipt);
internal sealed record CorrectivePhysicalUpdate(CorrectiveConfirmedObject Confirmation, DurableActionPayload Delta,
    InternalObjectConfirmation? Object);
internal sealed record CorrectiveConfirmedObject(string Identity, string Image);
internal sealed record CorrectiveReplicaDelta(int Previous, int Target)
{
    internal static bool IsValid(int previous, int target) => previous is >= 1 and <= 10000 &&
        target is >= 1 and <= 10000 && previous != target;
}
internal sealed record CorrectiveMinReadySecondsDelta(int Previous, int Target)
{
    internal static bool IsValid(int previous, int target) =>
        previous is >= 0 and <= 3600 && target is >= 0 and <= 3600 && previous != target;
}

internal sealed record CorrectiveRolloutSecondsDelta(int Previous, int Target)
{
    internal static bool IsValid(int previous, int target) =>
        previous is >= 1 and <= 86400 && target is >= 1 and <= 86400 && previous != target;
}

internal sealed record CorrectiveProfileDocumentDelta(string ProfileId, int PreviousRevision, int TargetRevision,
    string PreviousAssignmentFingerprint, string TargetAssignmentFingerprint);

internal sealed record CorrectiveDocumentDelta(string Component, string Workload, string Document, string PropertyFingerprint,
    string PreviousFingerprint, string TargetFingerprint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveProfileDocumentDelta? Profile = null)
{
    internal static bool IsValid(CorrectiveDocumentDelta value) =>
        LocalId(value.Component) && LocalId(value.Workload) && LocalId(value.Document) && Hash(value.PropertyFingerprint) &&
        Hash(value.PreviousFingerprint) && Hash(value.TargetFingerprint) && value.PreviousFingerprint != value.TargetFingerprint &&
        (value.Profile is not { } profile || LocalId(profile.ProfileId) &&
            profile.PreviousRevision > 0 && profile.TargetRevision > 0 && profile.PreviousRevision != profile.TargetRevision &&
            Hash(profile.PreviousAssignmentFingerprint) && Hash(profile.TargetAssignmentFingerprint) &&
            profile.PreviousAssignmentFingerprint != profile.TargetAssignmentFingerprint);

    private static bool LocalId(string value)
    {
        try { _ = ManifestLocalId.Create(value); return true; }
        catch (ArgumentException) { return false; }
    }

    private static bool Hash(string? value) => value is { Length: 64 } && value.All(char.IsAsciiHexDigit);
}

internal sealed record CorrectiveSelectionDelta(
    [property: JsonPropertyOrder(-3)] string Component,
    [property: JsonPropertyOrder(-2)] string Workload, string[] Before, string[] After,
    [property: JsonPropertyOrder(-1), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Removed = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Added = null)
{
    internal static bool IsValid(CorrectiveSelectionDelta value) =>
        LocalId(value.Component) && LocalId(value.Workload) &&
        Canonical(value.Before) && Canonical(value.After) &&
        ((value.Removed is { } removed && value.Added is null && IsOneAdded(value.After, value.Before, removed)) ||
         (value.Added is { } added && value.Removed is null && IsOneAdded(value.Before, value.After, added)));

    private static bool Canonical(string[] selection) =>
        selection is { Length: >= 1 and <= 256 } && selection.All(LocalId) &&
        selection.SequenceEqual(selection.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    private static bool IsOneAdded(string[] before, string[] after, string id) =>
        after.Length == before.Length + 1 && after.Contains(id, StringComparer.Ordinal) &&
        before.SequenceEqual(after.Where(x => x != id));

    internal bool Matches(CorrectiveSelectionDelta? other) => other is not null &&
        Component == other.Component && Workload == other.Workload && Removed == other.Removed && Added == other.Added &&
        Before.SequenceEqual(other.Before) && After.SequenceEqual(other.After);

    private static bool LocalId(string value)
    {
        try { _ = ManifestLocalId.Create(value); return true; }
        catch (ArgumentException) { return false; }
    }
}

internal sealed record CorrectiveImageDelta(string PreviousImage, string TargetImage,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveReplicaDelta? Replicas = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveMinReadySecondsDelta? MinReadySeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveRolloutSecondsDelta? RolloutSeconds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveDocumentDelta? Document = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CorrectiveSelectionDelta? Selection = null);
internal sealed record CorrectivePreparation(long Generation, string Component, string Workload, string Document,
    Guid Revision, Guid Checkpoint, string InputFingerprint);
