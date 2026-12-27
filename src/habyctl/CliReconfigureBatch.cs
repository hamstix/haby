using Grpc.Core;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliReconfigureBatch(string Environment, CliReconfigureBatchApplication[] Applications, int Applied, int Unchanged, int Outstanding);
internal sealed record CliReconfigureBatchApplication(string Application, string Action, string Status, string Reason,
    string? PlanId, string? DeploymentId, long? Generation, string[] AffectedWorkloads, int RetainedWorkloads);

internal sealed partial class CliCommandContext
{
    private const int ReconfigureConcurrency = 4;

    private async Task<int> ExecuteReconfigureBatchAsync(IRegistryClient client, string environment, PreviewReconfigureRequest request,
        PreviewReconfigureReply reply, CancellationToken token)
    {
        var selected = new Dictionary<string, ReconfigureApplicationImpact>(StringComparer.Ordinal);
        var completed = new Dictionary<string, CliReconfigureExecution>(StringComparer.Ordinal);
        try
        {
            var deployments = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in reply.Applications)
            {
                _ = Action(item.Action);
                _ = Reasons(item.Reasons);
                if (!ProfilePresentation.ValidProfileId(item.ApplicationId) || BatchObservationKeys.CanonicalDeployment(item.DeploymentId) != item.DeploymentId || item.DesiredGeneration < 1 ||
                    item.HasAppliedGeneration && (item.AppliedGeneration < 1 || item.AppliedGeneration > item.DesiredGeneration) ||
                    item.Action != ReconfigureImpactAction.Pending && (!item.HasAppliedGeneration || item.AppliedGeneration != item.DesiredGeneration) ||
                    (item.TargetRevision is null ? item.Action != ReconfigureImpactAction.Pending :
                        item.TargetRevision.RevisionNumber < 1 || !ExactId(item.TargetRevision.ApplicationRecordId)) ||
                    request.Applications.Count != 0 && !request.Applications.Contains(item.ApplicationId) ||
                    item.Owners.Count > 256 || item.Owners.Select(owner => owner.ApplicationId).Distinct(StringComparer.Ordinal).Count() != item.Owners.Count ||
                    item.Owners.Any(owner => !ProfilePresentation.ValidProfileId(owner.ApplicationId) || owner.ApplicationId == item.ApplicationId ||
                        BatchObservationKeys.CanonicalDeployment(owner.DeploymentId) != owner.DeploymentId || owner.AppliedGeneration < 1) ||
                    item.Action is not (ReconfigureImpactAction.Pending or ReconfigureImpactAction.Blocked) &&
                        (item.SelectionToken.Length != 64 || item.SelectionToken.Any(value => !Uri.IsHexDigit(value))) ||
                    !deployments.Add(item.DeploymentId) || !selected.TryAdd(item.ApplicationId, item)) throw new InvalidDataException();
            }
            foreach (var item in selected.Values)
                if (item.Owners.Any(owner => selected.TryGetValue(owner.ApplicationId, out var selectedOwner) &&
                    (selectedOwner.DeploymentId != owner.DeploymentId || item.Action != ReconfigureImpactAction.Pending &&
                        (!selectedOwner.HasAppliedGeneration || selectedOwner.AppliedGeneration != owner.AppliedGeneration)))) throw new InvalidDataException();
        }
        catch (Exception exception) when (exception is InvalidDataException or ArgumentException)
        {
            error.WriteLine("Invalid impact reply.");
            return CliApplication.TransportError;
        }
        var outstanding = selected.Keys.ToHashSet(StringComparer.Ordinal);
        foreach (var name in request.Applications.Where(name => !selected.ContainsKey(name)))
            completed.Add(name, Result(name, "blocked", "installed-application-not-found"));
        while (outstanding.Count != 0)
        {
            if (token.IsCancellationRequested)
            {
                foreach (var name in outstanding) completed.Add(name, Result(name, "pending", "canceled"));
                break;
            }
            var ready = outstanding.Where(name => selected[name].Owners.All(owner => !outstanding.Contains(owner.ApplicationId)))
                .Order(StringComparer.Ordinal).ToArray();
            if (ready.Length == 0)
            {
                foreach (var name in outstanding) completed.Add(name, Result(name, "blocked", "dependency-cycle"));
                break;
            }
            foreach (var layer in ready.Chunk(ReconfigureConcurrency))
            {
                var executions = await Task.WhenAll(layer.Select(name => RunAsync(selected[name])));
                var waiting = executions.Where(item => item.AwaitingReadiness).ToArray();
                var afterWait = waiting.Length == 0 ? [] : await WaitBatchAsync(waiting);
                foreach (var execution in executions.Where(item => !item.AwaitingReadiness).Concat(afterWait))
                {
                    completed.Add(execution.Result.Application, execution);
                    outstanding.Remove(execution.Result.Application);
                }
            }
        }
        var results = completed.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair =>
        {
            var result = pair.Value.Result;
            return new CliReconfigureBatchApplication(result.Application, selected.TryGetValue(result.Application, out var item) ? Action(item.Action) : "unknown",
                result.Status, result.Reason, result.PlanId, result.DeploymentId, result.Generation, result.AffectedWorkloads, result.RetainedWorkloads);
        }).ToArray();
        var summary = new CliReconfigureBatch(environment, results, results.Count(result => result.Status == "applied"),
            results.Count(result => result.Status == "unchanged"), results.Count(result => result.Status is not ("applied" or "unchanged")));
        if (jsonOutput()) jsonPresenter.PrintReconfigureBatch(summary);
        else presenter.PrintReconfigureBatch(summary);
        return completed.Values.Any(item => item.Exit == CliApplication.TransportError) ? CliApplication.TransportError :
            summary.Outstanding == 0 ? CliApplication.Success : CliApplication.Rejected;

        async Task<CliReconfigureExecution> RunAsync(ReconfigureApplicationImpact item)
        {
            var name = item.ApplicationId;
            if (token.IsCancellationRequested) return Result(name, "pending", "canceled", item);
            var owners = new List<ReconfigureOwnerExpectation>();
            var ownerAdvanced = false;
            foreach (var owner in item.Owners)
            {
                var expected = owner.Clone();
                if (completed.TryGetValue(owner.ApplicationId, out var ownerExecution))
                {
                    var result = ownerExecution.Result;
                    if (result.Status is not ("applied" or "unchanged") || result.DeploymentId != owner.DeploymentId ||
                        result.Generation is not { } generation || generation < owner.AppliedGeneration)
                        return Result(name, "blocked", "owner-not-applied", item);
                    ownerAdvanced |= generation != owner.AppliedGeneration;
                    if (item.Action == ReconfigureImpactAction.Pending && generation != owner.AppliedGeneration)
                        return Result(name, "pending", "inspection-required", item);
                    expected.AppliedGeneration = generation;
                }
                else if (owner.RequiresRefresh) return Result(name, "blocked", "owner-outside-selection", item);
                expected.RequiresRefresh = false;
                owners.Add(expected);
            }
            if (item.Action == ReconfigureImpactAction.Blocked && !(ownerAdvanced && item.Reasons.Count != 0 &&
                item.Reasons.All(reason => reason is "export-authority-unavailable" or "export-owner-refresh-required")))
                return Result(name, "blocked", item.Reasons.FirstOrDefault() ?? "input-unavailable", item);
            if (item.Action == ReconfigureImpactAction.Current && !ownerAdvanced)
                return Result(name, "unchanged", "current", item, CliApplication.Success);
            if (item.Action == ReconfigureImpactAction.Pending)
                return item.TargetRevision is null ? Result(name, "pending", "inspection-required", item) :
                    await RunApplicationAsync(client, environment, name, token, batch: true, pending: item);
            if (item.SelectionToken.Length != 64) return Result(name, "blocked", "input-unavailable", item);
            var expectation = new ReconfigurePlanExpectation
            {
                DeploymentId = item.DeploymentId,
                AppliedGeneration = item.AppliedGeneration,
                Revision = item.TargetRevision.Clone(),
                SelectionToken = item.SelectionToken
            };
            expectation.Owners.AddRange(owners);
            return await RunApplicationAsync(client, environment, name, token, expectation: expectation, batch: true);
        }

        async Task<CliReconfigureExecution[]> WaitBatchAsync(CliReconfigureExecution[] awaiting)
        {
            var key = "reconfigure-" + Guid.NewGuid().ToString("N");
            var wait = new GenerationBatchWaitRequest { RequestId = key };
            wait.Members.AddRange(awaiting.Select(item => new GenerationBatchMember
            {
                DeploymentId = item.Result.DeploymentId!,
                Generation = item.Result.Generation!.Value,
                RequestId = BatchObservationKeys.Member(key, item.Result.DeploymentId!, item.Result.Generation!.Value)
            }));
            try
            {
                BatchObservationWire.Validate(wait);
                var response = await client.WaitGenerationBatchAsync(wait, token);
                _ = BatchObservationPresentation.Exit(wait, response);
                if (response.InvalidRequest) throw new InvalidDataException();
                return awaiting.Zip(response.Members).Select(pair =>
                {
                    var member = pair.Second;
                    var applied = member.CurrentApplied && !member.Replayed && member.AppliedGeneration == pair.First.Result.Generation;
                    var status = applied ? "applied" : member.Outcome is BatchReadinessOutcome.Conflict or BatchReadinessOutcome.Refused ? "blocked" : "pending";
                    return new CliReconfigureExecution(pair.First.Result with { Status = status, Reason = member.CompletionReason },
                        applied ? CliApplication.Success : CliApplication.Rejected);
                }).ToArray();
            }
            catch (Exception exception) when (exception is RpcException or HttpRequestException or InvalidDataException ||
                exception is OperationCanceledException && token.IsCancellationRequested)
            {
                return awaiting.Select(item => new CliReconfigureExecution(item.Result with { Status = "failed", Reason = "response-unavailable-wait" },
                    CliApplication.TransportError)).ToArray();
            }
        }

        CliReconfigureExecution Result(string name, string status, string reason, ReconfigureApplicationImpact? item = null, int exit = CliApplication.Rejected) =>
            new(new(name, environment, status, reason, null, item?.DeploymentId, item?.DesiredGeneration, [], 0), exit);
    }
}

internal sealed partial class CliJsonPresenter
{
    internal void PrintReconfigureBatch(CliReconfigureBatch result) => Write("reconfigure", result.Outstanding == 0 ? "complete" : "incomplete",
        result, NoDiagnostics, CliOutputJsonContext.Default.CliEnvelopeCliReconfigureBatch);
}

internal sealed partial class CliTextPresenter
{
    internal void PrintReconfigureBatch(CliReconfigureBatch result)
    {
        foreach (var app in result.Applications)
        {
            _output.WriteLine($"{app.Application} in {result.Environment} {app.Action}: {app.Status} ({app.Reason})");
            if (app.Reason == PlanningPresentation.SelectorReason) _output.WriteLine(PlanningPresentation.UpdateAdvice);
            if (app.AffectedWorkloads.Length != 0) _output.WriteLine(string.Join(", ", app.AffectedWorkloads));
        }
        _output.WriteLine($"{result.Applied} applied, {result.Unchanged} unchanged, {result.Outstanding} outstanding");
    }
}
