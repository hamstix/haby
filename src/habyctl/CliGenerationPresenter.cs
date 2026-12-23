using System.Text.Json.Serialization;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliGenerationNode(CliOperation Operation, string[] BlockingDependencies, string? LastAttemptOutcome);
internal sealed record CliResourceCheckpoint(string CheckpointId, int FormatVersion, string InputFingerprint,
    string ConfirmedAtUtc, int ActiveResources, int RetainedResources, int OriginalResults);
internal sealed record CliGenerationProgress(string DeploymentId, long Generation, long DesiredGeneration,
    long? AppliedGeneration, int Completed, int Total, CliGenerationNode[] Nodes, string? StoppedOperationId)
{
    public int ReusedResources { get; init; }
    public int RetainedResources { get; init; }
    public int ReintroducedResources { get; init; }
    public CliResourceCheckpoint? ResourcesReady { get; init; }
    public long? SupersededByGeneration { get; init; }
    public bool RequiresSeparateWorkloadAdvance { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ConfigurationOnly { get; init; }
}
internal sealed record CliGenerationExecutionData(CliGenerationProgress? Progress, string? StoppedOperationId, string? StopOutcome,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ExecutionId);

internal static class GenerationPresentation
{
    internal static string Outcome(GenerationExecutionStatus status) => status switch
    {
        GenerationExecutionStatus.Succeeded => "succeeded",
        GenerationExecutionStatus.ResourcesReady => "resourcesReady",
        GenerationExecutionStatus.AlreadyAdmitted => "alreadyAdmitted",
        GenerationExecutionStatus.ExecutionInProgress => "executionInProgress",
        GenerationExecutionStatus.InvalidRequest => "invalidRequest",
        GenerationExecutionStatus.UnsupportedGeneration => "unsupportedGeneration",
        GenerationExecutionStatus.NotFound => "notFound",
        GenerationExecutionStatus.Blocked => "blocked",
        GenerationExecutionStatus.Failed => "failed",
        GenerationExecutionStatus.RetryableFailure => "retryableFailure",
        GenerationExecutionStatus.NeedsAttention => "needsAttention",
        GenerationExecutionStatus.DispatchUncertain => "dispatchUncertain",
        GenerationExecutionStatus.InputUnavailable => "inputUnavailable",
        GenerationExecutionStatus.HandlerUnavailable => "handlerUnavailable",
        GenerationExecutionStatus.Canceled => "canceled",
        _ => throw new InvalidDataException("Unknown server outcome.")
    };

    internal static int Exit(GenerationExecutionReply reply)
    {
        _ = Outcome(reply.Status);
        if (reply.Progress is { } snapshot) ValidateSupersession(snapshot);
        if (reply.HasExecutionId && (!Guid.TryParse(reply.ExecutionId, out var executionId) || executionId == Guid.Empty))
            throw new InvalidDataException("Invalid execution identity.");
        if (reply.Status == GenerationExecutionStatus.AlreadyAdmitted)
        {
            if (!reply.HasExecutionId || reply.HasStopOutcome || reply.HasStoppedOperationId)
                throw new InvalidDataException("Incomplete execution admission response.");
            return CliApplication.Success;
        }
        if (reply.Status is GenerationExecutionStatus.Succeeded or GenerationExecutionStatus.ResourcesReady)
        {
            var emptyWorkloadStage = reply.Status == GenerationExecutionStatus.ResourcesReady && reply.HasExecutionId &&
                reply.Progress is { Total: 0, ReusedResources: 0, ResourcesReady: { ActiveResources: 0, OriginalResults: 0 } };
            var configurationOnly = reply.Status == GenerationExecutionStatus.Succeeded && reply.HasExecutionId &&
                reply.Progress is
                {
                    ConfigurationOnly: true, RequiresSeparateWorkloadAdvance: false,
                    Generation: > 0, Total: 0, ReusedResources: 0, RetainedResources: >= 0, ReintroducedResources: 0,
                    ResourcesReady: { ActiveResources: 0 } resourceProof
                } emptyProgress &&
                resourceProof.RetainedResources == emptyProgress.RetainedResources &&
                (emptyProgress.RetainedResources == 0 ? resourceProof.OriginalResults == 0 :
                    resourceProof.OriginalResults >= emptyProgress.RetainedResources);
            var emptyStage = emptyWorkloadStage || configurationOnly;
            if (reply.Progress is not { } p || p.ConfigurationOnly != configurationOnly ||
                !emptyStage && p.Total <= 0 && p.ReusedResources <= 0 || p.Completed != p.Total ||
                p.HasSupersededByGeneration ||
                p.ResourcesReady is not { FormatVersion: 2 } ready ||
                !emptyStage && (ready.ActiveResources <= 0 || ready.OriginalResults <= 0) ||
                !Guid.TryParse(p.ResourcesReady.CheckpointId, out var checkpointId) || checkpointId == Guid.Empty ||
                p.Nodes.Count != p.Total || p.Nodes.Any(n => n.Operation?.State != OperationState.Succeeded) ||
                reply.HasStopOutcome || reply.HasStoppedOperationId)
                throw new InvalidDataException("Incomplete generation success snapshot.");
            if (reply.Status == GenerationExecutionStatus.ResourcesReady
                ? !p.RequiresSeparateWorkloadAdvance || p.Generation <= 0 || p.DesiredGeneration != p.Generation ||
                    p.HasAppliedGeneration && (p.AppliedGeneration <= 0 || p.AppliedGeneration >= p.Generation)
                : !p.HasAppliedGeneration || p.AppliedGeneration < p.Generation)
                throw new InvalidDataException("Generation stage disagrees with its Applied state.");
            return CliApplication.Success;
        }
        return reply.Status switch
        {
            GenerationExecutionStatus.HandlerUnavailable => CliApplication.UsageError,
            GenerationExecutionStatus.Canceled => CliApplication.TransportError,
            _ => CliApplication.Rejected
        };
    }

    private static void ValidateSupersession(GenerationProgress p)
    {
        if (!p.HasSupersededByGeneration) return;
        // A Workload handoff can supersede an exact completed Resource stage before Applied.
        if (p.Generation <= 0 || p.SupersededByGeneration <= p.Generation || p.SupersededByGeneration > p.DesiredGeneration ||
            p.ResourcesReady is { } ready && (!Guid.TryParseExact(p.DeploymentId, "D", out var deployment) || deployment == Guid.Empty || p.ConfigurationOnly ||
                p.Completed != p.Total || p.Nodes.Count != p.Total || p.HasStoppedOperationId ||
                p.Nodes.Any(n => n.Operation?.State != OperationState.Succeeded || n.Operation.Key is not { } key ||
                    key.DeploymentId != p.DeploymentId || key.Generation != p.Generation) ||
                ready.FormatVersion != 2 || !Guid.TryParseExact(ready.CheckpointId, "D", out var id) || id == Guid.Empty ||
                string.IsNullOrEmpty(ready.InputFingerprint) || !DateTimeOffset.TryParse(ready.ConfirmedAtUtc, out _) ||
                ready.ActiveResources < 0 || ready.ActiveResources > (long)p.Total + p.ReusedResources ||
                ready.RetainedResources != p.RetainedResources || ready.RetainedResources < 0 ||
                ready.OriginalResults < 0 || ready.ActiveResources > 0 && ready.OriginalResults == 0))
            throw new InvalidDataException("Invalid superseded generation snapshot.");
    }

    internal static CliGenerationProgress? Progress(GenerationProgress? p)
    {
        if (p is null) return null;
        ValidateSupersession(p);
        return new(
        p.DeploymentId, p.Generation, p.DesiredGeneration, p.HasAppliedGeneration ? p.AppliedGeneration : null,
        p.Completed, p.Total, [.. p.Nodes.Select(n => new CliGenerationNode(
            OperationPresentation.Data(new OperationReply { Operation = n.Operation }).Operation
                ?? throw new InvalidDataException("Missing operation snapshot."),
            [.. n.BlockingDependencies], n.HasLastAttemptOutcome ? OperationPresentation.AttemptOutcome(n.LastAttemptOutcome) : null))],
        p.HasStoppedOperationId ? p.StoppedOperationId : null)
        {
            RequiresSeparateWorkloadAdvance = p.RequiresSeparateWorkloadAdvance,
            ConfigurationOnly = p.ConfigurationOnly,
            ReusedResources = p.ReusedResources,
            RetainedResources = p.RetainedResources,
            ReintroducedResources = p.ReintroducedResources,
            SupersededByGeneration = p.HasSupersededByGeneration ? p.SupersededByGeneration : null,
            ResourcesReady = p.ResourcesReady is { } ready ? new(ready.CheckpointId, ready.FormatVersion, ready.InputFingerprint,
            ready.ConfirmedAtUtc, ready.ActiveResources, ready.RetainedResources, ready.OriginalResults) : null
        };
    }
}

internal sealed partial class CliJsonPresenter
{
    internal int PrintGeneration(GenerationExecutionReply reply)
    {
        var exit = GenerationPresentation.Exit(reply);
        Write("deployment generation execute", GenerationPresentation.Outcome(reply.Status),
            new CliGenerationExecutionData(GenerationPresentation.Progress(reply.Progress),
                reply.HasStoppedOperationId ? reply.StoppedOperationId : null,
                reply.HasStopOutcome ? OperationPresentation.Outcome(reply.StopOutcome) : null,
                reply.HasExecutionId ? reply.ExecutionId : null), NoDiagnostics,
            CliOutputJsonContext.Default.CliEnvelopeCliGenerationExecutionData);
        return exit;
    }
}

internal sealed partial class CliTextPresenter
{
    internal void PrintProgress(CliGenerationProgress? p)
    {
        if (p is null) return;
        _output.WriteLine($"Deployment: {p.DeploymentId}; generation: {p.Generation}; desired: {p.DesiredGeneration}; applied: {p.AppliedGeneration?.ToString() ?? "(none)"}; completed: {p.Completed}/{p.Total}");
        if (p.SupersededByGeneration is { } superseded)
            _output.WriteLine($"Superseded by generation: {superseded}; the selected generation was not Applied.");
        if (p.ReusedResources > 0) _output.WriteLine($"Reused Resources: {p.ReusedResources}; external operations: {p.Total}");
        if (p.RetainedResources > 0) _output.WriteLine($"Retained Resources: {p.RetainedResources}; no external deletion or drift check");
        if (p.ReintroducedResources > 0) _output.WriteLine($"Reintroduced Resources: {p.ReintroducedResources}; original evidence reused");
        if (p.RequiresSeparateWorkloadAdvance) _output.WriteLine("Workload advance requires a separate authorized Submit for this exact generation.");
        if (p.ResourcesReady is { } ready)
            _output.WriteLine($"ResourcesReady: {ready.CheckpointId}; confirmed UTC: {ready.ConfirmedAtUtc}; active Resources: {ready.ActiveResources}; retained: {ready.RetainedResources}; original results: {ready.OriginalResults}. No Workload readiness is asserted.");
        foreach (var n in p.Nodes)
            _output.WriteLine($"Operation: {n.Operation.Key.OperationId}; Resource: {n.Operation.ResourceId}; action: {n.Operation.ActionContract}; state: {n.Operation.State}; reason: {n.Operation.Reason ?? "(none)"}; last attempt: {n.LastAttemptOutcome ?? "(none)"}; blocking dependencies: {string.Join(", ", n.BlockingDependencies)}");
        if (p.StoppedOperationId is { } stopped) _output.WriteLine($"Persisted stop: {stopped}");
    }

    internal int PrintGeneration(GenerationExecutionReply reply)
    {
        var exit = GenerationPresentation.Exit(reply);
        _output.WriteLine(GenerationPresentation.Outcome(reply.Status));
        if (reply.HasExecutionId) _output.WriteLine($"Execution: {reply.ExecutionId}");
        PrintProgress(GenerationPresentation.Progress(reply.Progress));
        if (reply.HasStoppedOperationId) _output.WriteLine($"Stopped operation: {reply.StoppedOperationId}");
        if (reply.HasStopOutcome) _output.WriteLine($"Stop outcome: {OperationPresentation.Outcome(reply.StopOutcome)}");
        if (exit != CliApplication.Success)
        {
            _output.WriteLine("Execution incomplete. Stop and inspect persisted progress before any explicit repeat; uncertainty does not authorize retry or recovery.");
            if (reply.Progress is { } p)
                _output.WriteLine($"Inspect: {CommandPrefix} deployment generation get {p.DeploymentId} {p.Generation}");
        }
        return exit;
    }
}
