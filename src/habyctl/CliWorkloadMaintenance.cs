using Haby.Operator.Contracts;
using System.Diagnostics;

namespace Haby.Cli;

internal sealed record CliMaintenanceMember(string Component, string Workload, string State, string Code, string? StopReference, int? SavedReplicas);
internal sealed record CliMaintenanceResult(string RequestId, string Status, string? DeploymentId, long? Generation, CliMaintenanceMember[] Members);

internal sealed partial class CliCommandContext
{
    internal async Task<int> MaintainWorkloadsAsync(WorkloadMaintenanceAction action, string? application, string? component, string? workload,
        string? requestId, long? expectedGeneration, string? stopReference, int? replicas, CancellationToken token)
    {
        var id = Guid.CreateVersion7();
        if (!ProfilePresentation.ValidProfileId(application ?? "") || component is not null && !ProfilePresentation.ValidProfileId(component) ||
            workload is not null && !ProfilePresentation.ValidProfileId(workload) || requestId is not null && (!Guid.TryParseExact(requestId, "D", out id) || id == Guid.Empty) ||
            expectedGeneration is <= 0 || action == WorkloadMaintenanceAction.Start && (stopReference is null) != (expectedGeneration is null) ||
            stopReference is not null && (!Guid.TryParseExact(stopReference, "D", out var stop) || stop == Guid.Empty) ||
            (action == WorkloadMaintenanceAction.Scale) != replicas.HasValue || replicas is < 0 or > 10000)
        {
            error.WriteLine("Select a valid installed Application, Workload and maintenance request identity.");
            return CliApplication.UsageError;
        }
        var command = action.ToString().ToLowerInvariant();
        var exit = await ExecutePlanningAsync(async (client, environment, ct) =>
        {
            var request = new WorkloadMaintenanceRequest
            {
                Environment = environment,
                ApplicationId = application!,
                Component = component ?? "",
                Workload = workload ?? "",
                Action = action,
                RequestId = id.ToString("D")
            };
            if (expectedGeneration is { } generation) request.ExpectedGeneration = generation;
            if (stopReference is not null) request.StopReference = stopReference;
            if (replicas is { } count) request.Replicas = count;
            var reply = await client.MaintainWorkloadsAsync(request, ct);
            var wait = Stopwatch.StartNew();
            while (true)
            {
                if (!ValidMaintenanceReply(request, reply))
                {
                    error.WriteLine("Invalid maintenance response.");
                    return CliApplication.TransportError;
                }
                var remaining = TimeSpan.FromSeconds(30) - wait.Elapsed;
                if (remaining <= TimeSpan.FromSeconds(1) || !CanObserveMaintenance(reply)) break;
                await Task.Delay(TimeSpan.FromSeconds(1), ct);
                using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
                remaining = TimeSpan.FromSeconds(30) - wait.Elapsed;
                if (remaining <= TimeSpan.Zero) break;
                budget.CancelAfter(remaining);
                try { reply = await client.MaintainWorkloadsAsync(request, budget.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested && budget.IsCancellationRequested)
                { return CliApplication.TransportError; }
            }
            var result = new CliMaintenanceResult(id.ToString("D"), reply.Status, reply.HasDeploymentId ? reply.DeploymentId : null,
                reply.HasGeneration ? reply.Generation : null, reply.Members.Select(member => new CliMaintenanceMember(member.Component,
                    member.Workload, member.State, member.Code, member.HasStopReference ? member.StopReference : null,
                    member.HasSavedReplicas ? member.SavedReplicas : null)).ToArray());
            if (jsonOutput()) jsonPresenter.PrintMaintenance(command, result);
            else presenter.PrintMaintenance(result);
            return reply.Status switch
            {
                "completed" => CliApplication.Success,
                "invalid-request" => CliApplication.UsageError,
                "unavailable" => CliApplication.TransportError,
                _ => CliApplication.Rejected
            };
        }, token);
        if (exit == CliApplication.TransportError)
            error.WriteLine($"Maintenance response unavailable. Repeat the same request using --request-id {id:D}.");
        return exit;
    }

    private static bool CanObserveMaintenance(WorkloadMaintenanceReply reply) => reply.Status == "pending" &&
        reply.Members.Where(member => member.State is not ("Completed" or "Refused"))
            .All(member => member.Code is "maintenance-rollout-pending" or "maintenance-recipients-pending");

    private static bool ValidMaintenanceReply(WorkloadMaintenanceRequest request, WorkloadMaintenanceReply reply)
    {
        if (reply.Status == "invalid-request") return reply.RequestId.Length == 0 && !reply.HasDeploymentId && !reply.HasGeneration && reply.Members.Count == 0;
        if (reply.RequestId != request.RequestId || reply.Status is not ("completed" or "partial" or "refused" or "pending" or "scope-unavailable" or "unavailable") ||
            reply.HasDeploymentId && (!Guid.TryParseExact(reply.DeploymentId, "D", out var deployment) || deployment == Guid.Empty) || reply.HasGeneration && (!reply.HasDeploymentId || reply.Generation <= 0) ||
            reply.Members.Count > 128 || reply.CalculateSize() > 262144 || reply.Members.Select(member => (member.Component, member.Workload)).Distinct().Count() != reply.Members.Count ||
            reply.Members.Any(member => !ProfilePresentation.ValidProfileId(member.Component) || !ProfilePresentation.ValidProfileId(member.Workload) ||
                request.Component.Length != 0 && member.Component != request.Component || request.Workload.Length != 0 && member.Workload != request.Workload ||
                member.State is not ("Accepted" or "Prepared" or "Dispatched" or "Completed" or "Refused") ||
                member.Code is not ("maintenance-accepted" or "maintenance-prepared" or "maintenance-dispatched" or "maintenance-confirmed" or "maintenance-capture-refused" or
                    "maintenance-conflict" or "maintenance-runtime-authority-unavailable" or "maintenance-rollout-pending" or "maintenance-recipients-pending" or
                    "maintenance-observation-required" or "maintenance-effect-not-confirmed" or "maintenance-authority-unavailable" or "maintenance-response-unconfirmed" or
                    "maintenance-target-changed" or "maintenance-observation-unavailable" or "maintenance-dispatch-uncertain" or "maintenance-api-conflict" or "maintenance-unavailable" or "existing-stop-reference") ||
                member.HasStopReference != member.HasSavedReplicas || member.HasStopReference && (!Guid.TryParseExact(member.StopReference, "D", out var stop) || stop == Guid.Empty || member.SavedReplicas is < 0 or > 10000)))
            return false;
        if (reply.Members.Count == 0) return reply.Status is "refused" or "scope-unavailable" or "unavailable";
        if (!reply.HasGeneration || request.Workload.Length != 0 && reply.Members.Count != 1) return false;
        return reply.Status switch
        {
            "completed" => reply.Members.All(member => member.State == "Completed"),
            "refused" => reply.Members.All(member => member.State == "Refused"),
            "pending" => reply.Members.Any(member => member.State is not ("Completed" or "Refused")),
            "partial" => reply.Members.Any(member => member.State == "Completed") && reply.Members.Any(member => member.State == "Refused") &&
                reply.Members.All(member => member.State is "Completed" or "Refused"),
            _ => false
        };
    }
}

internal sealed partial class CliJsonPresenter
{
    internal void PrintMaintenance(string command, CliMaintenanceResult result) =>
        Write(command, result.Status, result, NoDiagnostics, CliOutputJsonContext.Default.CliEnvelopeCliMaintenanceResult);
}

internal sealed partial class CliTextPresenter
{
    internal void PrintMaintenance(CliMaintenanceResult result)
    {
        _output.WriteLine($"Request {result.RequestId}: {result.Status}");
        if (result.DeploymentId is not null) _output.WriteLine($"Deployment {result.DeploymentId}, generation {result.Generation}");
        foreach (var member in result.Members)
        {
            _output.WriteLine($"{member.Component}/{member.Workload} {member.State} ({member.Code})");
            if (member.StopReference is not null) _output.WriteLine($"Stop reference {member.StopReference}, saved replicas {member.SavedReplicas}");
        }
    }
}
