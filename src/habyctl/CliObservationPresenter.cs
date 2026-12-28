using Google.Protobuf;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliReadinessMember(string Subject, string? AttemptId, string? DeadlineUtc, string Budget, string Outcome, string Code, bool Temporary);
internal sealed record CliReadinessData(string RequestId, bool CurrentReady, bool OriginalRequestReady, bool Replayed,
    string? SubmittedId, string? SavedReadyId, string? Stop, CliReadinessMember[] Members, int Total, bool CurrentApplied, bool OriginalRequestApplied, string? RetirementId, long? AppliedGeneration, string CompletionReason, string NextAction, bool RetirementCompleted, int RetainedWorkloads);
internal static class ObservationPresentation
{
    internal static int Exit(bool resume, GenerationReadinessReply value)
    {
        if (value.RetirementCompleted != value.HasRetirementId) throw new InvalidDataException("Invalid retirement result.");
        GenerationCompletionWire.Validate(value.CurrentReady, value.Replayed, value.CurrentApplied, value.OriginalRequestApplied,
            value.HasRetirementId ? value.RetirementId : null, value.HasAppliedGeneration ? value.AppliedGeneration : null, value.CompletionReason);
        if (value.CurrentApplied && value.Outcome != "observed" ||
            (value.CurrentReady || value.CurrentApplied) && (value.Stop != "Complete" || resume || value.OriginalRequestReady != value.CurrentReady ||
                !value.HasSubmittedId || !value.HasSavedReadyId) ||
            value.HasSubmittedId && (!Guid.TryParseExact(value.SubmittedId, "D", out var submitted) || submitted == Guid.Empty) ||
            value.HasSavedReadyId && (!Guid.TryParseExact(value.SavedReadyId, "D", out var saved) || saved == Guid.Empty) || value.CalculateSize() > 2097152 || value.RetainedWorkloads < 0 || value.Members.Count + (long)value.RetainedWorkloads > 512 || value.Total != value.Members.Count ||
            value.Members.Select(x => x.Subject).Distinct(StringComparer.Ordinal).Count() != value.Members.Count ||
            value.Members.Any(x => x.Budget is not ("Active" or "Expired") || x.Outcome is not ("Ready" or "Suspended" or "Pending" or "Conflict" or "Unavailable" or "Refused" or "NotSubmitted" or "NotObserved") ||
                x.Code.Length is < 1 or > 128 || x.Code.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '.')) || x.Temporary && x.Outcome != "Unavailable") ||
            value.CompletionReason == "applied-suspended" && (value.RetainedWorkloads == 0 && !value.Members.Any(member => member.Outcome == "Suspended") || value.Members.Any(member => member.Outcome is not ("Ready" or "Suspended") || !member.HasAttemptId || !member.HasDeadlineUtc)) ||
            value.CompletionReason == "applied-with-inactive-workload" && (value.RetainedWorkloads == 0 || value.Members.Any(member => member.Outcome is not ("Ready" or "Suspended") || !member.HasAttemptId || !member.HasDeadlineUtc)) ||
            value.Replayed && value.CurrentReady || value.CurrentReady && (value.Members.Count + value.RetainedWorkloads == 0 ||
                value.Members.Any(x => x.Outcome != "Ready" || !x.HasAttemptId || !x.HasDeadlineUtc)))
            throw new InvalidDataException("Invalid whole-set readiness result.");
        return value.Outcome switch
        {
            "resumed" when resume => CliApplication.Success,
            "observed" when !resume && value.CurrentApplied => CliApplication.Success,
            "observed" when !resume && value.Stop is "Canceled" or "RequestDeadline" => CliApplication.TransportError,
            "observed" when !resume && value.Members.Any(x => x.Outcome == "Unavailable") => CliApplication.TransportError,
            "observed" when !resume => CliApplication.Rejected,
            "invalidRequest" => CliApplication.UsageError,
            "canceled" or "deadline" or "unavailable" => CliApplication.TransportError,
            "notFound" or "unsupportedShape" or "unknown" or "conflict" or "refused" => CliApplication.Rejected,
            _ => throw new InvalidDataException("Unknown readiness result.")
        };
    }
    internal static CliReadinessData Data(GenerationReadinessReply value) => new(value.RequestId, value.CurrentReady, value.OriginalRequestReady,
        value.Replayed, value.HasSubmittedId ? value.SubmittedId : null, value.HasSavedReadyId ? value.SavedReadyId : null,
        value.HasStop ? value.Stop : null, value.Members.Select(x => new CliReadinessMember(x.Subject, x.HasAttemptId ? x.AttemptId : null,
            x.HasDeadlineUtc ? x.DeadlineUtc : null, x.Budget, x.Outcome, x.Code, x.Temporary)).ToArray(), value.Total, value.CurrentApplied, value.OriginalRequestApplied,
        value.HasRetirementId ? value.RetirementId : null, value.HasAppliedGeneration ? value.AppliedGeneration : null, value.CompletionReason, GenerationCompletionWire.NextAction(value.CompletionReason), value.RetirementCompleted, value.RetainedWorkloads);
}
internal sealed partial class CliJsonPresenter
{
    internal int PrintObservation(bool resume, GenerationReadinessReply reply)
    {
        var exit = ObservationPresentation.Exit(resume, reply);
        Write("deployment generation " + (resume ? "resume" : "wait"), reply.Outcome, ObservationPresentation.Data(reply),
            NoDiagnostics, CliOutputJsonContext.Default.CliEnvelopeCliReadinessData);
        return exit;
    }
}
internal sealed partial class CliTextPresenter
{
    internal int PrintObservation(bool resume, GenerationReadinessReply reply)
    {
        var exit = ObservationPresentation.Exit(resume, reply);
        _output.WriteLine($"{reply.Outcome}; RequestId: {reply.RequestId}; replayed: {reply.Replayed}; current Ready: {reply.CurrentReady}; original request Ready: {reply.OriginalRequestReady}; stop: {reply.Stop}");
        _output.WriteLine($"Historical Submitted: {reply.SubmittedId}; historical SavedReady: {reply.SavedReadyId}");
        foreach (var member in reply.Members)
            _output.WriteLine($"{member.Subject}; attempt: {member.AttemptId}; deadline: {member.DeadlineUtc}; budget: {member.Budget}; {member.Outcome}; {member.Code}; temporary: {member.Temporary}");
        if (resume && reply.Outcome == "resumed") _output.WriteLine(reply.Replayed ? "Historical renewal replayed; no attempt renewed again." : "Expired observation renewed. Use a separate wait to observe readiness.");
        _output.WriteLine($"RetirementCompleted: {reply.HasRetirementId}; proof: {reply.RetirementId}; current Applied: {reply.CurrentApplied}; original request Applied: {reply.OriginalRequestApplied}; AppliedGeneration: {(reply.HasAppliedGeneration ? reply.AppliedGeneration : null)}; reason: {reply.CompletionReason}");
        _output.WriteLine(GenerationCompletionWire.NextAction(reply.CompletionReason));
        return exit;
    }
}
