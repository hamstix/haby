using Grpc.Core;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliReconfigureResult(string Application, string Environment, string Status, string Reason,
    string? PlanId, string? DeploymentId, long? Generation, string[] AffectedWorkloads, int RetainedWorkloads);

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
            error.WriteLine("Credential replacement requires a valid imported Resource ID and an exact Applied generation.");
            return Task.FromResult(CliApplication.UsageError);
        }

        return ExecutePlanningAsync(async (client, environment, ct) =>
        {
            string? planId = null;
            GenerationRequest? target = null;
            var stage = "plan";
            string[] affected = [];
            var retained = 0;
            try
            {
                var request = new CreatePlanRequest { EnvironmentId = environment, InstalledApplicationId = application };
                PlanningReply proposed;
                if (importedLogin is null) proposed = await client.CreatePlanAsync(request, ct);
                else
                {
                    byte[] material;
                    try { material = await SecretInput.ReadAsync(secretTerminal, stdin, error, ct); }
                    catch (InvalidDataException)
                    {
                        error.WriteLine("Secret input requires 1..65,536 bytes; redirected input requires --stdin.");
                        return CliApplication.UsageError;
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
                    return Report(proposed.Status == PlanningStatus.DeploymentPending ? "pending" : "blocked", PlanningPresentation.Outcome(proposed.Status));
                var plan = proposed.Plan;
                if (plan is null || plan.EnvironmentId != environment || !ExactId(plan.PlanId) ||
                    plan.Precondition != PlanningPrecondition.ExpectedGeneration || !plan.HasExpectedGeneration || plan.ExpectedGeneration < 1 ||
                    expectedApplied is { } exact && plan.ExpectedGeneration != exact ||
                    plan.Reference is not { RevisionNumber: > 0 } revision || !ExactId(revision.ApplicationRecordId))
                    return Report("blocked", "invalid-reply", CliApplication.TransportError);
                planId = plan.PlanId;

                stage = "commit";
                var accepted = await client.CommitPlanAsync(new() { PlanId = plan.PlanId }, ct);
                if (accepted.Status != CommitStatus.Committed)
                    return Report(accepted.Status == CommitStatus.ExecutionInProgress ? "pending" : "blocked",
                        Enum.IsDefined(accepted.Status) ? accepted.Status.ToString() : "invalid-reply");
                var commit = accepted.Commit;
                if (commit is null || commit.PlanId != plan.PlanId || !ExactId(commit.DeploymentId) ||
                    commit.Generation < plan.ExpectedGeneration || commit.Generation - plan.ExpectedGeneration > 1 ||
                    importedLogin is not null && commit.Generation == plan.ExpectedGeneration)
                    return Report("unknown", "invalid-reply", CliApplication.TransportError);
                target = new() { DeploymentId = commit.DeploymentId, Generation = commit.Generation };
                if (target.Generation == plan.ExpectedGeneration) return Report("current", "unchanged", CliApplication.Success);

                stage = "execute";
                var executed = await client.ExecuteGenerationAsync(target, ct);
                if (executed.Status is not (GenerationExecutionStatus.Succeeded or GenerationExecutionStatus.ResourcesReady))
                    return Report(executed.Status is GenerationExecutionStatus.ExecutionInProgress or GenerationExecutionStatus.AlreadyAdmitted ? "pending" : "blocked",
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

                stage = "submit";
                var submitted = await client.SubmitGenerationAsync(target, ct);
                var submitExit = SubmissionPresentation.Exit(submitted);
                if (submitExit != CliApplication.Success)
                    return Report(submitted.RequiresInspection ? "unknown" : "blocked", submitted.Outcome, submitExit);
                if (submitted.Progress is not { } workloads || workloads.DeploymentId != target.DeploymentId ||
                    workloads.Generation != target.Generation || workloads.DesiredGeneration != target.Generation ||
                    workloads.Members.Any(member => !ProfilePresentation.ValidVariant(member.Component) || !ProfilePresentation.ValidVariant(member.Workload)))
                    return Report("unknown", "invalid-reply", CliApplication.TransportError);
                affected = [.. workloads.Members.Select(member => member.Component + "/" + member.Workload)];
                retained = workloads.RetainedWorkloads;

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
            catch (Exception exception) when (exception is RpcException or HttpRequestException or InvalidDataException ||
                exception is OperationCanceledException && ct.IsCancellationRequested)
            {
                return Report("unknown", "response-unavailable-" + stage, CliApplication.TransportError);
            }

            int Report(string status, string reason, int exit = CliApplication.Rejected)
            {
                var result = new CliReconfigureResult(application, environment, status, reason, planId, target?.DeploymentId,
                    target?.Generation, affected, retained);
                if (jsonOutput()) jsonPresenter.PrintReconfigure(result);
                else presenter.PrintReconfigure(result);
                return exit;
            }
        }, token);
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
