using Grpc.Core;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliReconfigureResult(string Application, string Environment, string Status, string Reason,
    string? PlanId, string? DeploymentId, long? Generation, string[] AffectedWorkloads, int RetainedWorkloads,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] int? RemovedWorkloads = null);

internal sealed record CliReconfigureExecution(CliReconfigureResult Result, int Exit, bool AwaitingReadiness = false, bool SuppressOutput = false);

internal sealed partial class CliCommandContext
{
    internal Task<int> ReconfigureAsync(string application, CancellationToken token,
        string? acquisitionPath = null, bool stdin = false)
    {
        if (!ProfilePresentation.ValidProfileId(application))
        {
            error.WriteLine("Choose one valid installed Application.");
            return Task.FromResult(CliApplication.UsageError);
        }

        if (acquisitionPath is null && stdin)
        {
            error.WriteLine("--stdin requires --acquisitions for one protected Reference group.");
            return Task.FromResult(CliApplication.UsageError);
        }

        return ExecutePlanningAsync(async (client, environment, ct) =>
        {
            var acquisitions = acquisitionPath is null ? null : await CliResourceAcquisitions.ReadDirectAsync(acquisitionPath, ct);
            if (acquisitions is not null && (acquisitions.ReferenceGroups.Count != 1 || acquisitions.ReferenceGroups[0].Credential is null ||
                acquisitions.Provisions.Count != 0 || acquisitions.References.Count != 0 || acquisitions.AdoptGroups.Count != 0 || acquisitions.Workloads is not null))
                throw new InvalidDataException("Reconfiguration requires one existing protected Reference group.");
            var execution = await RunApplicationAsync(client, environment, application, ct, acquisitions, stdin);
            if (!execution.SuppressOutput)
            {
                if (jsonOutput()) jsonPresenter.PrintReconfigure(execution.Result);
                else presenter.PrintReconfigure(execution.Result);
            }
            return execution.Exit;
        }, token);
    }

    private async Task<CliReconfigureExecution> RunApplicationAsync(IRegistryClient client, string environment, string application,
        CancellationToken ct, DirectPlanAcquisitions? acquisitions = null, bool stdin = false,
        ReconfigurePlanExpectation? expectation = null, bool batch = false, ReconfigureApplicationImpact? pending = null, ApplicationTargetReply? selected = null)
    {
        string? planId = null;
        GenerationRequest? target = null;
        var stage = "plan";
        string[] affected = [];
        var retained = 0;
        int? removed = null;
        WorkloadSubmissionProgress? inspected = null;
        try
        {
            if (selected is not null)
            {
                var desired = selected.Desired ?? throw new InvalidDataException();
                return await ResumeAsync(desired.DeploymentId, desired.Generation,
                    new() { ApplicationRecordId = selected.ApplicationRecordId, RevisionNumber = desired.RevisionNumber },
                    desired.HasAppliedGeneration ? desired.AppliedGeneration : null);
            }
            if (pending is not null) return await ResumeAsync(pending.DeploymentId, pending.DesiredGeneration,
                pending.TargetRevision, pending.HasAppliedGeneration ? pending.AppliedGeneration : null);
            var request = new CreatePlanRequest { EnvironmentId = environment, InstalledApplicationId = application, ReconfigureExpectation = expectation };
            request.Acquisitions = acquisitions;
            PlanningReply proposed;
            try { proposed = await CreateDirectPlanAsync(client, request, null, stdin, ct); }
            catch (InvalidDataException) when (acquisitions is not null)
            {
                error.WriteLine("Secret input requires 1..65,536 bytes; redirected input requires --stdin.");
                return Report("blocked", "invalid-protected-input", CliApplication.UsageError, suppressOutput: true);
            }
            if (proposed.ReplacementInput is not null) return Report("blocked", "invalid-reply", CliApplication.TransportError);
            if (proposed.HasReason)
            {
                try { _ = PlanningPresentation.Exit("plan create", proposed); }
                catch (InvalidDataException) { return Report("blocked", "invalid-reply", CliApplication.TransportError); }
                return Report("blocked", PlanningPresentation.SelectorReason);
            }
            if (proposed.Status != PlanningStatus.Planned)
                return Report(proposed.Status == PlanningStatus.DeploymentPending ? "pending" : batch && proposed.Status == PlanningStatus.PlanStale ? "stale" : "blocked", PlanningPresentation.Outcome(proposed.Status));
            var plan = proposed.Plan;
            if (plan is null || plan.HasReplacementApproval || plan.EnvironmentId != environment || !ExactId(plan.PlanId) ||
                plan.Precondition != PlanningPrecondition.ExpectedGeneration || !plan.HasExpectedGeneration || plan.ExpectedGeneration < 1 ||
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
                acquisitions is not null && commit.Generation == plan.ExpectedGeneration ||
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
            if (selected is not null) _ = GenerationPresentation.Exit(executed);
            var progress = executed.Progress;
            if (progress is null || progress.DeploymentId != target.DeploymentId || progress.Generation != target.Generation ||
                progress.DesiredGeneration != target.Generation)
                return Report("unknown", "invalid-reply", CliApplication.TransportError);
            if (executed.Status == GenerationExecutionStatus.Succeeded && !progress.RequiresSeparateWorkloadAdvance &&
                progress.HasAppliedGeneration && progress.AppliedGeneration == target.Generation)
                return Report("applied", "applied", CliApplication.Success);
            if (executed.Status != GenerationExecutionStatus.ResourcesReady || !progress.RequiresSeparateWorkloadAdvance)
                return Report("unknown", "invalid-reply", CliApplication.TransportError);

            return await SubmitAsync(progress.ResourcesReady?.CheckpointId);
        }

        async Task<CliReconfigureExecution> SubmitAsync(string? checkpoint)
        {
            if (target is null) throw new InvalidDataException();
            stage = "submit";
            var submitted = await client.SubmitGenerationAsync(target, ct);
            var submitExit = SubmissionPresentation.Exit(submitted);
            if (submitted.Reason == "release-readiness-pending")
            {
                if (submitted is not
                    {
                        Outcome: "stopped", Stage: "Deployment", RequiresInspection: false,
                        Progress: { HasRemovedWorkloads: true, Submission: "partial" } waiting
                    } ||
                    !ValidWorkloadProgress(waiting) || waiting.DeploymentId != target.DeploymentId ||
                    waiting.Generation != target.Generation || waiting.DesiredGeneration != target.Generation ||
                    waiting.Total == 0 || waiting.Completed != waiting.Total || !waiting.HasAppliedGeneration ||
                    waiting.AppliedGeneration < 1 || waiting.AppliedGeneration >= waiting.Generation ||
                    selected is not null && waiting.ResourcesReadyId != checkpoint ||
                    inspected is not null && (inspected.RemovedWorkloads != waiting.RemovedWorkloads ||
                        inspected.AppliedGeneration != waiting.AppliedGeneration || inspected.RetainedWorkloads != waiting.RetainedWorkloads ||
                        !waiting.Members.Select(item => (item.Component, item.Workload)).ToHashSet()
                            .SetEquals(inspected.Members.Select(item => (item.Component, item.Workload)))))
                    return Report("unknown", "invalid-reply", CliApplication.TransportError);
                removed = waiting.RemovedWorkloads;
                return Report("pending", submitted.Reason, submitExit);
            }
            if (submitExit != CliApplication.Success)
                return Report(submitted.RequiresInspection ? "unknown" : "blocked",
                    submitted.Reason is "adoption-manager-handoff-required" or "replacement-vacancy-unconfirmed" or
                        "replacement-proof-unavailable" or "dispatch-pending" ? submitted.Reason : submitted.Outcome, submitExit);
            if (submitted.Progress is not { } workloads || workloads.DeploymentId != target.DeploymentId ||
                workloads.Generation != target.Generation || workloads.DesiredGeneration != target.Generation ||
                selected is not null && workloads.ResourcesReadyId != checkpoint ||
                inspected is not null && (inspected.RemovedWorkloads != workloads.RemovedWorkloads ||
                    inspected.HasRemovedWorkloads != workloads.HasRemovedWorkloads) ||
                workloads.Members.Any(member => !ProfilePresentation.ValidVariant(member.Component) || !ProfilePresentation.ValidVariant(member.Workload)))
                return Report("unknown", "invalid-reply", CliApplication.TransportError);
            return await WaitAsync(workloads);
        }

        async Task<CliReconfigureExecution> WaitAsync(WorkloadSubmissionProgress workloads)
        {
            if (target is null) throw new InvalidDataException();
            affected = [.. workloads.Members.Select(member => member.Component + "/" + member.Workload)];
            retained = workloads.RetainedWorkloads;
            removed = workloads.HasRemovedWorkloads ? workloads.RemovedWorkloads : null;
            if (batch) return Report("pending", "awaiting-readiness", CliApplication.Rejected, awaitingReadiness: true);

            stage = "wait";
            var requestId = (selected is null ? "reconfigure-" : "execute-") + Guid.NewGuid().ToString("N");
            var ready = await client.WaitGenerationAsync(new()
            { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = requestId }, ct);
            var waitExit = ObservationPresentation.Exit(false, ready);
            if (ready.RequestId != requestId ||
                ready.Outcome == "observed" && (ready.HasRemovedWorkloads != workloads.HasRemovedWorkloads ||
                    ready.RemovedWorkloads != workloads.RemovedWorkloads ||
                    ready.HasRemovedWorkloads && (ready.RetainedWorkloads != retained || ready.SubmittedId != workloads.SubmittedId ||
                        !ready.Members.Select(member => member.Subject).ToHashSet(StringComparer.Ordinal)
                            .SetEquals(affected.Select(workload => "Workload/" + workload)))) ||
                ready.CurrentApplied && (ready.AppliedGeneration != target.Generation || ready.RetainedWorkloads != retained ||
                    selected is not null && ready.SubmittedId != workloads.SubmittedId ||
                    !ready.Members.Select(member => member.Subject).ToHashSet(StringComparer.Ordinal)
                        .SetEquals(affected.Select(workload => "Workload/" + workload))))
                return Report("unknown", "invalid-reply", CliApplication.TransportError);
            return ready.CurrentApplied
                ? Report("applied", "applied", CliApplication.Success)
                : Report("pending", ready.CompletionReason, waitExit);
        }
        async Task<CliReconfigureExecution> ResumeAsync(string deployment, long number, RevisionReference revision, long? applied)
        {
            stage = "inspect";
            target = new() { DeploymentId = deployment, Generation = number };
            var saved = await client.GetGenerationAsync(target, ct);
            var progress = saved.Progress;
            var generation = saved.DesiredGeneration;
            var workload = saved.WorkloadSubmission;
            if (saved.Status != CommitStatus.Found || generation is null || generation.DeploymentId != deployment ||
                generation.Generation != number || generation.EnvironmentId != environment || !ExactId(generation.PlanId) ||
                generation.Reference is null || !generation.Reference.Equals(revision) || generation.DesiredPresence != "Present" ||
                selected is not null && (generation.EnvironmentRecordId != selected.EnvironmentRecordId ||
                    generation.PlanId != selected.Desired.PlanId) ||
                progress is not null && (progress.DeploymentId != deployment || progress.Generation != number ||
                    progress.DesiredGeneration != number || progress.HasSupersededByGeneration))
                return Report("pending", "inspection-required");
            planId = generation.PlanId;

            // GetGeneration can omit Resource progress when there are no new Resource operations.
            // In that case the exact Workload journal is the positive owner and checkpoint evidence.
            if (selected is not null && workload is not null)
            {
                if (workload.DeploymentId != deployment || workload.Generation != number ||
                    workload.DesiredGeneration != number || workload.Submission != saved.WorkloadStage?.Submission ||
                    workload.HasAppliedGeneration != saved.WorkloadStage.HasAppliedGeneration ||
                    workload.AppliedGeneration != saved.WorkloadStage.AppliedGeneration ||
                    !ValidWorkloadProgress(workload) ||
                    progress is null && (generation.Operations.Count != 0 || generation.ReusedResources.Any(resource =>
                        !ExactId(resource.ManagementId) || resource.SourceGeneration < 1 || resource.SourceGeneration >= number)) ||
                    progress is not null && (workload.HasAppliedGeneration != progress.HasAppliedGeneration ||
                        workload.AppliedGeneration != progress.AppliedGeneration ||
                        (workload.HasResourcesReadyId ? workload.ResourcesReadyId : null) != progress.ResourcesReady?.CheckpointId))
                    return Report("pending", "inspection-required");
            }
            else if (progress is null || selected is not null && saved.WorkloadStage is not null)
                return Report("pending", "inspection-required");
            if (workload is not null)
            {
                if (workload.HasRemovedWorkloads && (workload.DeploymentId != deployment || workload.Generation != number ||
                    workload.DesiredGeneration != number || !ValidWorkloadProgress(workload)))
                    return Report("pending", "inspection-required");
                inspected = workload;
                removed = workload.HasRemovedWorkloads ? workload.RemovedWorkloads : null;
            }
            var actual = progress?.HasAppliedGeneration == true ? progress.AppliedGeneration :
                selected is not null && workload?.HasAppliedGeneration == true ? workload.AppliedGeneration : (long?)null;
            if (actual == number)
            {
                if (selected is not null && (workload is null ? progress?.ResourcesReady is null : workload.Submission != "submitted"))
                    return Report("pending", "inspection-required");
                return Report("unchanged", "already-applied", CliApplication.Success);
            }
            if (actual != applied) return Report("pending", "inspection-required");
            if (selected is null ? progress?.RequiresSeparateWorkloadAdvance == true && progress.ResourcesReady is not null :
                workload?.HasResourcesReadyId == true)
            {
                if (workload is null || workload.DeploymentId != deployment || workload.Generation != number ||
                    workload.DesiredGeneration != number || !ExactId(workload.ResourcesReadyId) ||
                    progress is not null && workload.ResourcesReadyId != progress.ResourcesReady?.CheckpointId ||
                    saved.WorkloadStage?.Submission != workload.Submission)
                    return Report("pending", "inspection-required");
                if (workload.Submission == "submitted" && workload.Members.All(member =>
                    ProfilePresentation.ValidVariant(member.Component) && ProfilePresentation.ValidVariant(member.Workload)))
                {
                    if (SubmissionPresentation.Exit(new() { Outcome = "submitted", Progress = workload }) != CliApplication.Success)
                        return Report("pending", "inspection-required");
                    return await WaitAsync(workload);
                }
                if (!workload.HasSubmittedId && (workload.Submission == "notSubmitted" && workload.Completed == 0 ||
                    selected is not null && workload.Submission == "partial"))
                    return await SubmitAsync(workload.ResourcesReadyId);
                return Report("pending", "inspection-required");
            }
            if (selected is not null && workload is not null &&
                (workload.Submission != "notSubmitted" || workload.Completed != 0 || workload.HasSubmittedId))
                return Report("pending", "inspection-required");
            if (progress is null) return await AdvanceAsync();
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
                reason, planId, target?.DeploymentId, target?.Generation, affected, retained, removed);
            return new(result, exit, awaitingReadiness, suppressOutput);
        }
    }

    private static bool ValidWorkloadProgress(WorkloadSubmissionProgress progress)
    {
        if (progress.Total != progress.Members.Count ||
            !SubmissionPresentation.ValidRoster(progress.Total, progress.RetainedWorkloads,
                progress.HasRemovedWorkloads ? progress.RemovedWorkloads : null) ||
            progress.Completed != progress.Members.Count(x => x.Submission == "confirmed") ||
            progress.Members.Any(x => !ProfilePresentation.ValidVariant(x.Component) || !ProfilePresentation.ValidVariant(x.Workload) ||
                x.Submission is not ("notAttempted" or "pending" or "uncertain" or "confirmed")) ||
            progress.Members.Select(x => (x.Component, x.Workload)).Distinct().Count() != progress.Total ||
            progress.HasResourcesReadyId && !ExactId(progress.ResourcesReadyId)) return false;
        return progress.Submission switch
        {
            "submitted" => progress.Completed == progress.Total && progress.HasResourcesReadyId && ExactId(progress.SubmittedId),
            "partial" => progress.HasResourcesReadyId && !progress.HasSubmittedId,
            "notSubmitted" => !progress.HasSubmittedId && progress.Completed == 0,
            _ => false
        };
    }

    private static bool ExactId(string value) => Guid.TryParseExact(value, "D", out var id) && id != Guid.Empty;
}

internal sealed partial class CliJsonPresenter
{
    internal void PrintReconfigure(CliReconfigureResult result, string command = "reconfigure") =>
        Write(command, result.Status, result, NoDiagnostics, CliOutputJsonContext.Default.CliEnvelopeCliReconfigureResult);
}

internal sealed partial class CliTextPresenter
{
    internal void PrintReconfigure(CliReconfigureResult result)
    {
        _output.WriteLine($"{result.Application} in {result.Environment} {result.Status} ({result.Reason})");
        if (result.Reason == PlanningPresentation.SelectorReason) _output.WriteLine(PlanningPresentation.UpdateAdvice);
        if (result.Reason is "replacement-vacancy-unconfirmed" or "replacement-proof-unavailable" or "dispatch-pending")
            _output.WriteLine("Inspect the generation, operation and live ownership before resuming the same target with execute. Never repeat an uncertain deletion.");
        if (result.RemovedWorkloads is { } count)
            _output.WriteLine($"{(result.Status == "applied" ? "Completed" : "Planned")} Workload removals: {count}");
        if (result.AffectedWorkloads.Length > 0) _output.WriteLine(string.Join(", ", result.AffectedWorkloads));
        if (result.DeploymentId is not null) _output.WriteLine($"Deployment {result.DeploymentId}, generation {result.Generation}");
        else if (result.PlanId is not null) _output.WriteLine($"Plan {result.PlanId}");
    }
}
