using Grpc.Core;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliReconfigureResult(string Application, string Environment, string Status, string Reason,
    string? PlanId, string? DeploymentId, long? Generation, string[] AffectedWorkloads, int RetainedWorkloads);

internal sealed record CliReconfigureExecution(CliReconfigureResult Result, int Exit, bool AwaitingReadiness = false, bool SuppressOutput = false);

internal sealed partial class CliCommandContext
{
    internal Task<int> ReconfigureAsync(string application, CancellationToken token,
        string? importedLogin = null, long? expectedApplied = null, bool stdin = false)
    {
        if (!ProfilePresentation.ValidProfileId(application))
        {
            error.WriteLine("Choose one valid installed Application.");
            return Task.FromResult(CliApplication.UsageError);
        }

        if (importedLogin is null ? expectedApplied is not null || stdin :
            !ProfilePresentation.ValidVariant(importedLogin) || expectedApplied is null or < 1)
        {
            error.WriteLine("Credential replacement requires a valid referenced Resource ID and an exact Applied generation.");
            return Task.FromResult(CliApplication.UsageError);
        }

        return ExecutePlanningAsync(async (client, environment, ct) =>
        {
            var execution = await ExecuteReconfigureAsync(client, environment, application, ct, importedLogin, expectedApplied, stdin);
            if (!execution.SuppressOutput)
            {
                if (jsonOutput()) jsonPresenter.PrintReconfigure(execution.Result);
                else presenter.PrintReconfigure(execution.Result);
            }
            return execution.Exit;
        }, token);
    }

    private async Task<CliReconfigureExecution> ExecuteReconfigureAsync(IRegistryClient client, string environment, string application,
        CancellationToken ct, string? importedLogin = null, long? expectedApplied = null, bool stdin = false,
        ReconfigurePlanExpectation? expectation = null, bool batch = false, ReconfigureApplicationImpact? pending = null)
    {
        string? planId = null;
        GenerationRequest? target = null;
        var stage = "plan";
        string[] affected = [];
        var retained = 0;
        try
        {
            if (pending is not null) return await ResumeAsync(pending);
            var request = new CreatePlanRequest { EnvironmentId = environment, InstalledApplicationId = application, ReconfigureExpectation = expectation };
            PlanningReply proposed;
            if (importedLogin is null) proposed = await client.CreatePlanAsync(request, ct);
            else
            {
                byte[] material;
                try { material = await SecretInput.ReadAsync(secretTerminal, stdin, error, ct); }
                catch (InvalidDataException)
                {
                    error.WriteLine("Secret input requires 1..65,536 bytes; redirected input requires --stdin.");
                    return Report("blocked", "invalid-protected-input", CliApplication.UsageError, suppressOutput: true);
                }
                try
                {
                    request.CredentialReplacement = new()
                    {
                        ExpectedAppliedGeneration = expectedApplied!.Value,
                        Resource = importedLogin,
                        ProtectedMaterial = Google.Protobuf.ByteString.CopyFrom(material)
                    };
                    proposed = await client.CreatePlanAsync(request, ct);
                }
                finally { request.CredentialReplacement = null; Array.Clear(material); }
            }
            if (proposed.Status != PlanningStatus.Planned)
                return Report(proposed.Status == PlanningStatus.DeploymentPending ? "pending" : batch && proposed.Status == PlanningStatus.PlanStale ? "stale" : "blocked", PlanningPresentation.Outcome(proposed.Status));
            var plan = proposed.Plan;
            if (plan is null || plan.EnvironmentId != environment || !ExactId(plan.PlanId) ||
                plan.Precondition != PlanningPrecondition.ExpectedGeneration || !plan.HasExpectedGeneration || plan.ExpectedGeneration < 1 ||
                expectedApplied is { } exact && plan.ExpectedGeneration != exact ||
                expectation is not null && (plan.ExpectedGeneration != expectation.AppliedGeneration || !expectation.Revision.Equals(plan.Reference)) ||
                plan.Reference is not { RevisionNumber: > 0 } revision || !ExactId(revision.ApplicationRecordId))
                return Report("blocked", "invalid-reply", CliApplication.TransportError);
            planId = plan.PlanId;

            stage = "commit";
            var accepted = await client.CommitPlanAsync(new() { PlanId = plan.PlanId }, ct);
            if (accepted.Status != CommitStatus.Committed)
                return Report(accepted.Status == CommitStatus.ExecutionInProgress ? "pending" : batch && accepted.Status is CommitStatus.PlanStale or CommitStatus.Expired ? "stale" : "blocked",
                    Enum.IsDefined(accepted.Status) ? accepted.Status.ToString() : "invalid-reply");
            var commit = accepted.Commit;
            if (commit is null || commit.PlanId != plan.PlanId || !ExactId(commit.DeploymentId) ||
                commit.Generation < plan.ExpectedGeneration || commit.Generation - plan.ExpectedGeneration > 1 ||
                importedLogin is not null && commit.Generation == plan.ExpectedGeneration ||
                expectation is not null && commit.DeploymentId != expectation.DeploymentId)
                return Report("unknown", "invalid-reply", CliApplication.TransportError);
            target = new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation };
            if (target.Generation == plan.ExpectedGeneration) return Report(batch ? "unchanged" : "current", "unchanged", CliApplication.Success);
            return await AdvanceAsync();
        }
        catch (Exception exception) when (exception is RpcException or HttpRequestException or InvalidDataException ||
            exception is OperationCanceledException && ct.IsCancellationRequested)
        {
            return Report("unknown", "response-unavailable-" + stage, CliApplication.TransportError);
        }

        async Task<CliReconfigureExecution> AdvanceAsync()
        {
            if (target is null) throw new InvalidDataException();
            stage = "execute";
            var executed = await client.ExecuteGenerationAsync(target, ct);
            if (executed.Status is not (GenerationExecutionStatus.Succeeded or GenerationExecutionStatus.ResourcesReady))
                return Report(executed.Status is GenerationExecutionStatus.ExecutionInProgress or GenerationExecutionStatus.AlreadyAdmitted ? "pending" :
                    batch && executed.Status is GenerationExecutionStatus.Failed or GenerationExecutionStatus.RetryableFailure ? "failed" : "blocked",
                    Enum.IsDefined(executed.Status) ? executed.Status.ToString() : "invalid-reply");
            var progress = executed.Progress;
            if (progress is null || progress.DeploymentId != target.DeploymentId || progress.Generation != target.Generation ||
                progress.DesiredGeneration != target.Generation)
                return Report("unknown", "invalid-reply", CliApplication.TransportError);
            if (executed.Status == GenerationExecutionStatus.Succeeded && !progress.RequiresSeparateWorkloadAdvance &&
                progress.HasAppliedGeneration && progress.AppliedGeneration == target.Generation)
                return Report("applied", "applied", CliApplication.Success);
            if (executed.Status != GenerationExecutionStatus.ResourcesReady || !progress.RequiresSeparateWorkloadAdvance)
                return Report("unknown", "invalid-reply", CliApplication.TransportError);

            return await SubmitAsync();
        }

        async Task<CliReconfigureExecution> SubmitAsync()
        {
            if (target is null) throw new InvalidDataException();
            stage = "submit";
            var submitted = await client.SubmitGenerationAsync(target, ct);
            var submitExit = SubmissionPresentation.Exit(submitted);
            if (submitExit != CliApplication.Success)
                return Report(submitted.RequiresInspection ? "unknown" : "blocked", submitted.Outcome, submitExit);
            if (submitted.Progress is not { } workloads || workloads.DeploymentId != target.DeploymentId ||
                workloads.Generation != target.Generation || workloads.DesiredGeneration != target.Generation ||
                workloads.Members.Any(member => !ProfilePresentation.ValidVariant(member.Component) || !ProfilePresentation.ValidVariant(member.Workload)))
                return Report("unknown", "invalid-reply", CliApplication.TransportError);
            return await WaitAsync(workloads);
        }

        async Task<CliReconfigureExecution> WaitAsync(WorkloadSubmissionProgress workloads)
        {
            if (target is null) throw new InvalidDataException();
            affected = [.. workloads.Members.Select(member => member.Component + "/" + member.Workload)];
            retained = workloads.RetainedWorkloads;
            if (batch) return Report("pending", "awaiting-readiness", CliApplication.Rejected, awaitingReadiness: true);

            stage = "wait";
            var requestId = "reconfigure-" + Guid.NewGuid().ToString("N");
            var ready = await client.WaitGenerationAsync(new()
            { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = requestId }, ct);
            var waitExit = ObservationPresentation.Exit(false, ready);
            if (ready.RequestId != requestId ||
                ready.CurrentApplied && (ready.AppliedGeneration != target.Generation || ready.RetainedWorkloads != retained ||
                    !ready.Members.Select(member => member.Subject).ToHashSet(StringComparer.Ordinal)
                        .SetEquals(affected.Select(workload => "Workload/" + workload))))
                return Report("unknown", "invalid-reply", CliApplication.TransportError);
            return ready.CurrentApplied
                ? Report("applied", "applied", CliApplication.Success)
                : Report("pending", ready.CompletionReason, waitExit);
        }
        async Task<CliReconfigureExecution> ResumeAsync(ReconfigureApplicationImpact source)
        {
            stage = "inspect";
            target = new() { DeploymentId = source.DeploymentId, Generation = source.DesiredGeneration };
            var saved = await client.GetGenerationAsync(target, ct);
            var progress = saved.Progress;
            var generation = saved.DesiredGeneration;
            if (saved.Status != CommitStatus.Found || generation is null || generation.DeploymentId != target.DeploymentId ||
                generation.Generation != target.Generation || generation.EnvironmentId != environment || !ExactId(generation.PlanId) || generation.Reference is null ||
                !generation.Reference.Equals(source.TargetRevision) || generation.DesiredPresence != "Present" || progress is null ||
                progress.DeploymentId != target.DeploymentId || progress.Generation != target.Generation || progress.DesiredGeneration != target.Generation ||
                progress.HasSupersededByGeneration) return Report("pending", "inspection-required");
            planId = generation.PlanId;
            if (progress.HasAppliedGeneration && progress.AppliedGeneration == target.Generation)
                return Report("unchanged", "already-applied", CliApplication.Success);
            if (progress.HasAppliedGeneration != source.HasAppliedGeneration || progress.HasAppliedGeneration && progress.AppliedGeneration != source.AppliedGeneration)
                return Report("pending", "inspection-required");
            if (progress.RequiresSeparateWorkloadAdvance && progress.ResourcesReady is { } resources)
            {
                var workload = saved.WorkloadSubmission;
                if (workload is null || workload.DeploymentId != target.DeploymentId || workload.Generation != target.Generation ||
                    workload.DesiredGeneration != target.Generation || !workload.HasResourcesReadyId || workload.ResourcesReadyId != resources.CheckpointId ||
                    !ExactId(resources.CheckpointId) || saved.WorkloadStage?.Submission != workload.Submission)
                    return Report("pending", "inspection-required");
                if (workload.Submission == "submitted" && workload.Members.All(member =>
                    ProfilePresentation.ValidVariant(member.Component) && ProfilePresentation.ValidVariant(member.Workload)))
                {
                    if (SubmissionPresentation.Exit(new() { Outcome = "submitted", Progress = workload }) != CliApplication.Success)
                        return Report("pending", "inspection-required");
                    return await WaitAsync(workload);
                }
                if (workload.Submission == "notSubmitted" && !workload.HasSubmittedId && workload.Completed == 0)
                    return await SubmitAsync();
                return Report("pending", "inspection-required");
            }
            if (progress.HasStoppedOperationId || progress.Nodes.Count != progress.Total || progress.Nodes.Any(node =>
                node.Operation?.Key is not { } key || key.DeploymentId != target.DeploymentId || key.Generation != target.Generation ||
                node.Operation.State != OperationState.Succeeded &&
                    (node.Operation.State != OperationState.Pending || node.Operation.HasAttemptId || node.Operation.AttemptNumber != 0)))
                return Report("pending", "inspection-required");
            return await AdvanceAsync();
        }

        CliReconfigureExecution Report(string status, string reason, int exit = CliApplication.Rejected, bool awaitingReadiness = false, bool suppressOutput = false)
        {
            var result = new CliReconfigureResult(application, environment, batch && status == "unknown" ? "failed" : status,
                reason, planId, target?.DeploymentId, target?.Generation, affected, retained);
            return new(result, exit, awaitingReadiness, suppressOutput);
        }
    }

    private static bool ExactId(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;
}

internal sealed partial class CliJsonPresenter
{
    internal void PrintReconfigure(CliReconfigureResult result) =>
        Write("reconfigure", result.Status, result, NoDiagnostics, CliOutputJsonContext.Default.CliEnvelopeCliReconfigureResult);
}

internal sealed partial class CliTextPresenter
{
    internal void PrintReconfigure(CliReconfigureResult result)
    {
        _output.WriteLine($"{result.Application} in {result.Environment} {result.Status} ({result.Reason})");
        if (result.AffectedWorkloads.Length > 0) _output.WriteLine(string.Join(", ", result.AffectedWorkloads));
        if (result.DeploymentId is not null) _output.WriteLine($"Deployment {result.DeploymentId}, generation {result.Generation}");
        else if (result.PlanId is not null) _output.WriteLine($"Plan {result.PlanId}");
    }
}
