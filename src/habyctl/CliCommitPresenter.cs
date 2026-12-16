using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliCommit(string PlanId, string DeploymentId, long Generation,
    string CommittedAtUtc, string TechnicalActorId);
internal sealed record CliDesiredGeneration(string DeploymentId, long Generation, string DesiredPresence,
    string PlanId, string AcceptedAtUtc, string TechnicalActorId,
    string EnvironmentRecordId, string EnvironmentId, CliReference Reference, CliProviderInput[] ProviderInputs, CliPlannedOperation[] Operations)
{
    public CliWorkloadReview? WorkloadDescription { get; init; }
    public CliReusedResource[] ReusedResources { get; init; } = [];
    public CliReusedResource[] RetainedResources { get; init; } = [];
}
internal sealed record CliCommitData(string StateMeaning, CliCommit? Commit,
    CliDesiredGeneration? DesiredGeneration, CliGenerationProgress? Progress)
{
    public CliWorkloadStage? WorkloadStage { get; init; }
    public CliSubmissionProgress? WorkloadSubmission { get; init; }
    public string? StaleReason { get; init; }
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string[]? AffectedConsumers { get; init; }
}
internal sealed record CliWorkloadStage(string Submission, long? AppliedGeneration);

internal static class CommitPresentation
{
    internal static string Outcome(CommitStatus status) => status switch
    {
        CommitStatus.Committed => "committed",
        CommitStatus.Found => "found",
        CommitStatus.InvalidRequest => "invalidRequest",
        CommitStatus.PlanNotFound => "planNotFound",
        CommitStatus.Expired => "expired",
        CommitStatus.ExecutionInProgress => "executionInProgress",
        CommitStatus.ExportInUse => "exportInUse",
        CommitStatus.PlanStale => "planStale",
        CommitStatus.PlanInputUnavailable => "planInputUnavailable",
        CommitStatus.UnsupportedPrecondition => "unsupportedPrecondition",
        CommitStatus.UnsupportedShape => "unsupportedShape",
        CommitStatus.CommitNotFound => "commitNotFound",
        CommitStatus.GenerationNotFound => "generationNotFound",
        _ => throw new InvalidDataException("Unknown server outcome.")
    };

    internal static int Exit(CommitReply reply)
    {
        _ = Outcome(reply.Status);
        if ((reply.Status == CommitStatus.ExportInUse) != (reply.AffectedConsumers.Count > 0) ||
            reply.AffectedConsumers.Any(x => !ProfilePresentation.ValidProfileId(x)))
            throw new InvalidDataException("Invalid export dependency report.");
        if (reply.Status == CommitStatus.Committed && reply.Commit is null ||
            reply.Status == CommitStatus.Found && reply.Commit is null && reply.DesiredGeneration is null)
            throw new InvalidDataException("Missing server snapshot.");
        return reply.Status is CommitStatus.Committed or CommitStatus.Found ? CliApplication.Success : CliApplication.Rejected;
    }

    private static string? StaleReason(CommitReply reply) => (reply.Status, reply.StaleReason) switch
    {
        (CommitStatus.PlanStale, CommitPlanStaleReason.DeploymentPreconditionChanged) => "deploymentPreconditionChanged",
        (CommitStatus.PlanStale, CommitPlanStaleReason.FrozenInputsChanged) => "frozenInputsChanged",
        (not CommitStatus.PlanStale, CommitPlanStaleReason.Unspecified) => null,
        _ => throw new InvalidDataException("Invalid stale Plan reason.")
    };

    internal static CliCommitData Data(CommitReply reply) => new("desiredStateOnly",
        reply.Commit is not { } c ? null : new(c.PlanId, c.DeploymentId, c.Generation,
            c.CommittedAtUtc, c.TechnicalActorId),
        reply.DesiredGeneration is not { } g ? null : new(g.DeploymentId, g.Generation,
            g.DesiredPresence == "Present" ? "present" : throw new InvalidDataException("Unsupported desired presence."),
            g.PlanId, g.AcceptedAtUtc, g.TechnicalActorId, g.EnvironmentRecordId, g.EnvironmentId,
            g.Reference is { } r ? new(r.ApplicationRecordId, r.RevisionNumber) : throw new InvalidDataException("Missing revision."),
            PlanningPresentation.ProviderInputs(g.ProviderInputs), PlanningPresentation.Operations(g.Operations))
        { WorkloadDescription = PlanningPresentation.WorkloadReview(g.WorkloadDescription), ReusedResources = PlanningPresentation.Reuse(g.ReusedResources), RetainedResources = PlanningPresentation.Reuse(g.RetainedResources) },
        GenerationPresentation.Progress(reply.Progress))
    {
        StaleReason = StaleReason(reply),
        AffectedConsumers = reply.Status == CommitStatus.ExportInUse ? reply.AffectedConsumers.ToArray() : null,
        WorkloadSubmission = SubmissionPresentation.Progress(reply.WorkloadSubmission),
        WorkloadStage = reply.WorkloadStage is { } stage ? new(stage.Submission, stage.HasAppliedGeneration ? stage.AppliedGeneration : null) : null
    };
}

internal sealed partial class CliJsonPresenter
{
    internal int PrintCommit(string command, CommitReply reply)
    {
        var exit = CommitPresentation.Exit(reply);
        Write(command, CommitPresentation.Outcome(reply.Status), CommitPresentation.Data(reply), NoDiagnostics,
            CliOutputJsonContext.Default.CliEnvelopeCliCommitData);
        return exit;
    }
}

internal sealed partial class CliTextPresenter
{
    internal int PrintCommit(string command, CommitReply reply)
    {
        var exit = CommitPresentation.Exit(reply);
        var data = CommitPresentation.Data(reply);
        _output.WriteLine(CommitPresentation.Outcome(reply.Status));
        if (data.Commit is { } c)
        {
            _output.WriteLine($"Desired state accepted: deployment {c.DeploymentId}; generation {c.Generation}");
            _output.WriteLine($"Original Plan: {c.PlanId}");
            _output.WriteLine($"Committed UTC: {c.CommittedAtUtc}; technical actor: {c.TechnicalActorId}");
            _output.WriteLine("Commit records Pending work. This snapshot does not confirm applied infrastructure.");
        }
        if (data.DesiredGeneration is { } g)
        {
            _output.WriteLine($"Desired generation: {g.DeploymentId} {g.Generation}; presence: {g.DesiredPresence}");
            _output.WriteLine($"Original Plan: {g.PlanId}");
            _output.WriteLine($"Environment: {g.EnvironmentId}; record: {g.EnvironmentRecordId}");
            _output.WriteLine($"Revision: {g.Reference.ApplicationRecordId} {g.Reference.RevisionNumber}");
            foreach (var node in g.Operations)
                _output.WriteLine($"Operation: {node.OperationId}; Resource: {node.ResourceId}; action: {node.ActionContract}; dependencies: {string.Join(", ", node.Dependencies)}; target: {node.TargetName}");
            foreach (var resource in g.ReusedResources)
                _output.WriteLine($"Reuse Resource: {resource.ResourceId}; reintroduced: {resource.Reintroduced}; management: {resource.ManagementId}; original generation: {resource.SourceGeneration}");
            foreach (var resource in g.RetainedResources)
                _output.WriteLine($"Retain Resource: {resource.ResourceId}; management: {resource.ManagementId}; original generation: {resource.SourceGeneration}; no external deletion or drift check");
            PrintWorkloadReview(g.WorkloadDescription);
            foreach (var provider in g.ProviderInputs) PrintProviderInput(provider);
            _output.WriteLine($"Accepted UTC: {g.AcceptedAtUtc}; technical actor: {g.TechnicalActorId}");
            _output.WriteLine("This immutable desired snapshot does not confirm applied infrastructure.");
        }
        if (data.WorkloadStage is { } stage)
            _output.WriteLine($"Workload submission: {stage.Submission}; AppliedGeneration: {stage.AppliedGeneration?.ToString() ?? "none"}. Readiness is not established by this snapshot; submission does not establish readiness.");
        PrintSubmissionProgress(data.WorkloadSubmission);
        PrintProgress(data.Progress);
        if (data.StaleReason is { } reason) _output.WriteLine($"Stale Plan reason: {reason}");
        if (data.AffectedConsumers is { } consumers)
            foreach (var consumer in consumers) _output.WriteLine($"Affected consumer: {consumer}");
        return exit;
    }
}
