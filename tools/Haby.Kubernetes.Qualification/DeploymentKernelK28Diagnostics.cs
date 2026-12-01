using System.Globalization;
using Haby.Kubernetes;

internal static class DeploymentKernelK28Diagnostics
{
    internal const int MaximumLineLength = 160;

    // Fixed positions: lost outcome/code, recovery outcome/code, physical attempts, accepted/rejected
    // responses, lost/recovery/observed writes, accepted/recovery UID matches. u = unknown count.
    internal static string Format(KernelOutcome lostOutcome, string? lostCode, KernelOutcome recoveredOutcome, string? recoveredCode,
        int physical, int accepted, int rejected, int lostWrites, int recoveredWrites, int observedWrites, bool acceptedUidMatches, bool recoveredUidMatches) =>
        $"Q243 kernel k28 {Outcome(lostOutcome)} {Code(lostCode)} {Outcome(recoveredOutcome)} {Code(recoveredCode)} " +
        $"{Count(physical)} {Count(accepted)} {Count(rejected)} {Count(lostWrites)} {Count(recoveredWrites)} {Count(observedWrites)} " +
        $"{(acceptedUidMatches ? "true" : "false")} {(recoveredUidMatches ? "true" : "false")}";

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
