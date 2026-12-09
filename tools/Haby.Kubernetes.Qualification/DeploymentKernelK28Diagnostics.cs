using System.Globalization;
using Haby.Kubernetes;

internal static class DeploymentKernelK28Diagnostics
{
    internal const int MaximumLineLength = 160;
    internal enum RejectedPatchStatus { Unknown, S400 = 400, S401 = 401, S403 = 403, S404 = 404, S409 = 409, S422 = 422 }

    // Fixed positions: lost outcome/code, recovery outcome/code, physical attempts, accepted/rejected
    // responses, lost/recovery/observed writes, accepted/recovery UID matches, last rejected PATCH
    // status and reason. u = unknown count. Only the closed shape of the already-read API exception is retained.
    internal static string Format(KernelOutcome lostOutcome, string? lostCode, KernelOutcome recoveredOutcome, string? recoveredCode,
        int physical, int accepted, int rejected, int lostWrites, int recoveredWrites, int observedWrites,
        bool acceptedUidMatches, bool recoveredUidMatches, RejectedPatchStatus lastRejectedStatus = RejectedPatchStatus.Unknown,
        DeploymentKernel.PatchRejectionShape shape = DeploymentKernel.PatchRejectionShape.Unknown) =>
        $"Q243 kernel k28 {Outcome(lostOutcome)} {Code(lostCode)} {Outcome(recoveredOutcome)} {Code(recoveredCode)} " +
        $"{Count(physical)} {Count(accepted)} {Count(rejected)} {Count(lostWrites)} {Count(recoveredWrites)} {Count(observedWrites)} " +
        $"{(acceptedUidMatches ? "true" : "false")} {(recoveredUidMatches ? "true" : "false")} Reject {Status(rejected, lastRejectedStatus)} {Shape(rejected, lastRejectedStatus, shape)}";

    internal static string K04Rejection(RejectedPatchStatus status, DeploymentKernel.PatchRejectionShape shape) =>
        $"Q243 kernel k04 Reject {Status(1, status)} {Shape(1, status, shape)}";

    private static string Status(int rejected, RejectedPatchStatus value) =>
        rejected is >= 1 and <= 3 && value is not RejectedPatchStatus.Unknown && Enum.IsDefined(value) ? value.ToString() : "unknown";

    private static string Shape(int rejected, RejectedPatchStatus status, DeploymentKernel.PatchRejectionShape value) =>
        rejected is >= 1 and <= 3 && status == RejectedPatchStatus.S422 ? value switch
        {
            DeploymentKernel.PatchRejectionShape.ResourceVersionTest => "rv-test",
            DeploymentKernel.PatchRejectionShape.InvalidPatch => "invalid-patch",
            DeploymentKernel.PatchRejectionShape.InvalidOther => "invalid-other",
            DeploymentKernel.PatchRejectionShape.Other422 => "other-422",
            _ => "unknown"
        } : "unknown";

    private static string Count(int value) => value is >= 0 and <= 3 ? value.ToString(CultureInfo.InvariantCulture) : "u";
    private static string Outcome(KernelOutcome value) => value switch
    {
        KernelOutcome.Confirmed => "Confirmed",
        KernelOutcome.Refused => "Refused",
        KernelOutcome.Conflict => "Conflict",
        KernelOutcome.Uncertain => "Uncertain",
        KernelOutcome.CanceledBeforeDispatch => "CanceledBeforeDispatch",
        KernelOutcome.ObservationUnavailable => "ObservationUnavailable",
        KernelOutcome.NotConfirmed => "NotConfirmed",
        _ => "unknown"
    };
    private static string Code(string? value) => value switch
    {
        "response-confirmed" or "observation-confirmed" or "evidence-not-confirmed" or "response-unconfirmed" or "invalid-input" or
        "connection-unavailable" or "dispatch-uncertain" or "occupied-name" or "owned-state-conflict" or "uid-conflict" or "api-conflict" or
        "api-access-denied" or "action-canceled" or "managed-object-missing" or "action-budget" or "precondition-limit" or "object-absent" or
        "observation-unavailable" => value,
        _ => "unknown"
    };
}
