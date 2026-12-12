using System.Text.Json.Serialization;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliCorrectionIntent(string DeploymentId, long ExpectedIncompleteDesiredGeneration);
internal sealed record CliCorrectiveMember(string ComponentId, string WorkloadId, string State,
    string? ManagedIdentity, long? OriginGeneration, string? OperationId, string? AttemptId,
    string PreviousImage, string TargetImage, string[] Documents, string? ConfirmedObjectIdentity, string? ConfirmedImage,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PreviousReplicas,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TargetReplicas,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PreviousMinReadySeconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TargetMinReadySeconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? PreviousRolloutSeconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? TargetRolloutSeconds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CliCorrectiveDocumentDelta? DocumentDelta,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CliCorrectiveSelectionRemoval? SelectionRemoval,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CliCorrectiveSelectionAddition? SelectionAddition);
internal sealed record CliCorrectiveSelectionAddition(string AddedDocumentId, string[] Before, string[] After);
internal sealed record CliCorrectiveSelectionRemoval(string RemovedDocumentId, string[] Before, string[] After);
internal sealed record CliCorrectiveDocumentDelta(string DocumentId, string PropertyFingerprint, string PreviousFingerprint,
    string TargetFingerprint,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CliCorrectiveProfileDocumentDelta? Profile = null);
internal sealed record CliCorrectiveProfileDocumentDelta(string ProfileId, int PreviousRevision, int TargetRevision);
internal sealed record CliCorrectivePublication(string PermissionId, string BindingId, string RevisionId, bool Revoked);
internal sealed record CliCorrectivePlan(string DeploymentId, long ExpectedIncompleteDesiredGeneration, long? LastAppliedGeneration,
    string OriginalPlanId, string OriginalChangeSetId, string ResourcesReadyCheckpointId, string ResourcesReadyFingerprint,
    CliCorrectiveMember[] Members, CliCorrectivePublication[] InheritedPublications, int ConfirmedObjectCount,
    int PreparationCount, string InventoryFingerprint);

internal static partial class PlanningPresentation
{
    private static CliCorrectionIntent? Correction(DurableChangeSetSummary change)
    {
        if (change.Correction is not { } intent) return null;
        if (!Id(intent.DeploymentId) || intent.ExpectedIncompleteDesiredGeneration <= 0 ||
            change.Precondition != PlanningPrecondition.ExpectedGeneration || !change.HasExpectedGeneration ||
            change.ExpectedGeneration != intent.ExpectedIncompleteDesiredGeneration)
            throw InvalidCorrection();
        return new(intent.DeploymentId, intent.ExpectedIncompleteDesiredGeneration);
    }

    private static CliCorrectivePlan? Correction(CorrectivePlanReview? correction)
    {
        if (correction is null) return null;
        var generation = correction.ExpectedIncompleteDesiredGeneration;
        if (!Id(correction.DeploymentId) || generation <= 0 ||
            correction.HasLastAppliedGeneration && (correction.LastAppliedGeneration <= 0 || correction.LastAppliedGeneration >= generation) ||
            !Id(correction.OriginalPlanId) || !Id(correction.OriginalChangeSetId) || !Id(correction.ResourcesReadyCheckpointId) ||
            !Hash(correction.ResourcesReadyFingerprint) || !Hash(correction.InventoryFingerprint) ||
            correction.ConfirmedObjectCount is < 0 or > 1024 || correction.PreparationCount is < 0 or > 2048 ||
            correction.Members.Count is < 1 or > 512 || correction.InheritedPublications.Count > 1024 ||
            correction.Members.Select(x => (x.ComponentId, x.WorkloadId)).Distinct().Count() != correction.Members.Count ||
            correction.Members.Sum(x => (x.DocumentDelta is null ? 0 : 1) + (x.SelectionRemoval is null ? 0 : 1) + (x.SelectionAddition is null ? 0 : 1)) > 1 ||
            correction.InheritedPublications.Select(x => x.PermissionId).Distinct(StringComparer.Ordinal).Count() != correction.InheritedPublications.Count)
            throw InvalidCorrection();

        return new(correction.DeploymentId, generation, correction.HasLastAppliedGeneration ? correction.LastAppliedGeneration : null,
            correction.OriginalPlanId, correction.OriginalChangeSetId, correction.ResourcesReadyCheckpointId, correction.ResourcesReadyFingerprint,
            correction.Members.Select(Member).ToArray(), correction.InheritedPublications.Select(Publication).ToArray(),
            correction.ConfirmedObjectCount, correction.PreparationCount, correction.InventoryFingerprint);
    }

    private static CliCorrectiveMember Member(CorrectiveMemberReview member)
    {
        var state = member.State switch
        {
            CorrectiveMemberState.ConfirmedOwned when member.HasManagedIdentity && member.HasOriginGeneration &&
                member.HasOperationId && member.HasAttemptId && member.HasConfirmedObjectIdentity && member.HasConfirmedImage => "confirmedOwned",
            CorrectiveMemberState.NeverConfirmedInitialCreate when !member.HasAttemptId &&
                !member.HasConfirmedObjectIdentity && !member.HasConfirmedImage => "neverConfirmedInitialCreate",
            _ => throw InvalidCorrection()
        };
        if (!Text(member.ComponentId, 63) || !Text(member.WorkloadId, 63) ||
            !Text(member.PreviousImage, 2048) || !Text(member.TargetImage, 2048) ||
            member.Documents.Count > 256 || member.Documents.Any(x => !Text(x, 63)) ||
            member.HasManagedIdentity && !Id(member.ManagedIdentity) || member.HasAttemptId && !Id(member.AttemptId) ||
            member.HasOriginGeneration && member.OriginGeneration <= 0 || member.HasOperationId && !Text(member.OperationId, 256) ||
            member.HasConfirmedObjectIdentity && !Text(member.ConfirmedObjectIdentity, 256) ||
            member.HasConfirmedImage && !Text(member.ConfirmedImage, 2048) ||
            member.HasPreviousReplicas != member.HasTargetReplicas ||
            member.HasPreviousReplicas && (member.PreviousReplicas is < 1 or > 10000 ||
                member.TargetReplicas is < 1 or > 10000 || member.PreviousReplicas == member.TargetReplicas) ||
            member.HasPreviousMinReadySeconds != member.HasTargetMinReadySeconds ||
            member.HasPreviousMinReadySeconds && (member.PreviousMinReadySeconds is < 0 or > 3600 ||
                member.TargetMinReadySeconds is < 0 or > 3600 || member.PreviousMinReadySeconds == member.TargetMinReadySeconds) ||
            member.HasPreviousRolloutSeconds != member.HasTargetRolloutSeconds ||
            member.HasPreviousRolloutSeconds && (member.PreviousRolloutSeconds is < 1 or > 86400 ||
                member.TargetRolloutSeconds is < 1 or > 86400 || member.PreviousRolloutSeconds == member.TargetRolloutSeconds ||
                member.HasPreviousMinReadySeconds && (member.PreviousRolloutSeconds <= member.PreviousMinReadySeconds ||
                    member.TargetRolloutSeconds <= member.TargetMinReadySeconds)))
            throw InvalidCorrection();
        var delta = member.DocumentDelta;
        if (delta is not null && (state != "confirmedOwned" || !member.Documents.Contains(delta.DocumentId) ||
            !Hash(delta.PropertyFingerprint) || !Hash(delta.PreviousFingerprint) || !Hash(delta.TargetFingerprint) ||
            delta.PreviousFingerprint == delta.TargetFingerprint || member.PreviousImage != member.TargetImage ||
            member.HasPreviousReplicas || member.HasPreviousMinReadySeconds || member.HasPreviousRolloutSeconds))
            throw InvalidCorrection();
        var profile = delta?.Profile;
        if (profile is not null && (!Text(profile.ProfileId, 63) || profile.PreviousRevision <= 0 ||
            profile.TargetRevision <= 0 || profile.PreviousRevision == profile.TargetRevision))
            throw InvalidCorrection();
        var selection = member.SelectionRemoval;
        if (selection is not null && (state != "confirmedOwned" || !Text(selection.RemovedDocumentId, 63) ||
            member.PreviousImage != member.TargetImage || member.HasPreviousReplicas || member.HasPreviousMinReadySeconds ||
            member.HasPreviousRolloutSeconds || selection.Before.Count is < 2 or > 256 ||
            selection.Before.Any(x => !Text(x, 63)) ||
            !selection.Before.SequenceEqual(selection.Before.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) ||
            !selection.Before.Contains(selection.RemovedDocumentId) ||
            !selection.After.SequenceEqual(selection.Before.Where(x => x != selection.RemovedDocumentId)) ||
            !selection.After.SequenceEqual(member.Documents)))
            throw InvalidCorrection();
        var addition = member.SelectionAddition;
        if (addition is not null && (state != "confirmedOwned" || !Text(addition.AddedDocumentId, 63) ||
            member.PreviousImage != member.TargetImage || member.HasPreviousReplicas || member.HasPreviousMinReadySeconds ||
            member.HasPreviousRolloutSeconds || addition.Before.Count is < 1 or > 255 ||
            addition.After.Any(x => !Text(x, 63)) ||
            !addition.After.SequenceEqual(addition.After.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal)) ||
            !addition.After.Contains(addition.AddedDocumentId) ||
            !addition.Before.SequenceEqual(addition.After.Where(x => x != addition.AddedDocumentId)) ||
            !addition.After.SequenceEqual(member.Documents)))
            throw InvalidCorrection();
        return new(member.ComponentId, member.WorkloadId, state, member.HasManagedIdentity ? member.ManagedIdentity : null,
            member.HasOriginGeneration ? member.OriginGeneration : null, member.HasOperationId ? member.OperationId : null,
            member.HasAttemptId ? member.AttemptId : null, member.PreviousImage, member.TargetImage, member.Documents.ToArray(),
            member.HasConfirmedObjectIdentity ? member.ConfirmedObjectIdentity : null, member.HasConfirmedImage ? member.ConfirmedImage : null,
            member.HasPreviousReplicas ? member.PreviousReplicas : null, member.HasTargetReplicas ? member.TargetReplicas : null,
            member.HasPreviousMinReadySeconds ? member.PreviousMinReadySeconds : null,
            member.HasTargetMinReadySeconds ? member.TargetMinReadySeconds : null,
            member.HasPreviousRolloutSeconds ? member.PreviousRolloutSeconds : null,
            member.HasTargetRolloutSeconds ? member.TargetRolloutSeconds : null,
            delta is null ? null : new(delta.DocumentId, delta.PropertyFingerprint, delta.PreviousFingerprint, delta.TargetFingerprint,
                profile is null ? null : new(profile.ProfileId, profile.PreviousRevision, profile.TargetRevision)),
            selection is null ? null : new(selection.RemovedDocumentId, selection.Before.ToArray(), selection.After.ToArray()),
            addition is null ? null : new(addition.AddedDocumentId, addition.Before.ToArray(), addition.After.ToArray()));
    }

    private static CliCorrectivePublication Publication(CorrectivePublicationReview publication) =>
        Id(publication.PermissionId) && Id(publication.BindingId) && Id(publication.RevisionId)
            ? new(publication.PermissionId, publication.BindingId, publication.RevisionId, publication.Revoked)
            : throw InvalidCorrection();

    private static bool Id(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;
    private static bool Hash(string value) => value.Length == 64 && value.All(char.IsAsciiHexDigit);
    private static bool Text(string value, int maximum) => value.Length > 0 && value.Length <= maximum && !value.Any(char.IsControl);
    private static InvalidDataException InvalidCorrection() => new("Invalid corrective review metadata.");
}

internal sealed partial class CliTextPresenter
{
    private void PrintCorrection(CliCorrectivePlan correction)
    {
        _output.WriteLine($"Correction: deployment {correction.DeploymentId}; expected incomplete generation {correction.ExpectedIncompleteDesiredGeneration}; last Applied: {correction.LastAppliedGeneration?.ToString() ?? "(none)"}.");
        _output.WriteLine($"Original ChangeSet: {correction.OriginalChangeSetId}; Plan: {correction.OriginalPlanId}; ResourcesReady: {correction.ResourcesReadyCheckpointId}; proof: {correction.ResourcesReadyFingerprint}.");
        foreach (var member in correction.Members)
        {
            _output.WriteLine($"Workload {member.ComponentId}/{member.WorkloadId}; {member.State}; previous image: {member.PreviousImage}; target image: {member.TargetImage}; documents: {string.Join(", ", member.Documents)}");
            if (member.PreviousReplicas is { } previousReplicas)
                _output.WriteLine($"Replicas: {previousReplicas} -> {member.TargetReplicas}.");
            if (member.PreviousMinReadySeconds is { } previousMinReady)
                _output.WriteLine($"Minimum ready seconds: {previousMinReady} -> {member.TargetMinReadySeconds}.");
            if (member.PreviousRolloutSeconds is { } previousRollout)
                _output.WriteLine($"Rollout seconds: {previousRollout} -> {member.TargetRolloutSeconds}.");
            if (member.DocumentDelta is { } document)
                _output.WriteLine($"Document {document.DocumentId}; property fingerprint: {document.PropertyFingerprint}; template: {document.PreviousFingerprint} -> {document.TargetFingerprint}.");
            if (member.DocumentDelta?.Profile is { } profile)
                _output.WriteLine($"Profile {profile.ProfileId} revision {profile.PreviousRevision} -> {profile.TargetRevision}.");
            if (member.SelectionAddition is { } addition)
                _output.WriteLine($"Added selected document: {addition.AddedDocumentId}; previous: {string.Join(", ", addition.Before)}; target: {string.Join(", ", addition.After)}.");
            if (member.SelectionRemoval is { } selection)
                _output.WriteLine($"Removed selected document: {selection.RemovedDocumentId}; previous: {string.Join(", ", selection.Before)}; target: {string.Join(", ", selection.After)}.");
            if (member.ConfirmedObjectIdentity is { } identity)
                _output.WriteLine($"Confirmed object: {identity}; confirmed image: {member.ConfirmedImage}; origin generation: {member.OriginGeneration}; operation: {member.OperationId}; attempt: {member.AttemptId}.");
        }
        foreach (var publication in correction.InheritedPublications)
            _output.WriteLine($"Inherited permission: {publication.PermissionId}; binding: {publication.BindingId}; revision: {publication.RevisionId}; revoked: {publication.Revoked}.");
        _output.WriteLine($"Confirmed objects: {correction.ConfirmedObjectCount}; preparations: {correction.PreparationCount}; inventory: {correction.InventoryFingerprint}.");
    }
}
