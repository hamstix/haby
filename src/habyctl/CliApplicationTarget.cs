using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed partial class CliCommandContext
{
    private async Task<ApplicationTargetReply?> ResolveTargetAsync(IRegistryClient client, string environment,
        string application, ApplicationTargetPurpose purpose, CancellationToken token)
    {
        if (!ProfilePresentation.ValidProfileId(application))
        {
            error.WriteLine("Specify one logical Application ID.");
            return null;
        }
        var result = await client.ResolveApplicationTargetAsync(new()
        { EnvironmentId = environment, ApplicationId = application, Purpose = purpose }, token);
        if (result.Status != ApplicationTargetStatus.Found)
        {
            error.WriteLine(result.Status switch
            {
                ApplicationTargetStatus.ScopeUnavailable => "Application or Environment not found.",
                ApplicationTargetStatus.TooManyPlans => "Too many candidate Plans. Review and commit by exact Plan ID.",
                _ => "Application target unavailable."
            });
            return null;
        }
        if (result.ApplicationId != application || result.EnvironmentId != environment ||
            !ExactId(result.ApplicationRecordId) || !ExactId(result.EnvironmentRecordId) ||
            result.Desired is { } current && (!ExactId(current.DeploymentId) || !ExactId(current.PlanId) ||
                current.Generation < 1 || current.RevisionNumber < 1 || !ValidTargetVersion(current.ApplicationVersion) ||
                current.HasAppliedGeneration && (current.AppliedGeneration < 1 || current.AppliedGeneration > current.Generation)) ||
            purpose == ApplicationTargetPurpose.ExecuteDesired && result.Plans.Count != 0)
            throw new InvalidDataException();
        return result;
    }

    private static bool ValidTargetVersion(string version) => version.Length is > 0 and <= 128 &&
        char.IsAsciiLetterOrDigit(version[0]) && version.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '+' or '-');

    internal Task<int> CommitApplicationAsync(string selector, CancellationToken token) =>
        ExecutePlanningAsync(async (client, environment, ct) =>
        {
            if (Guid.TryParseExact(selector, "D", out var exact) && exact != Guid.Empty)
                return await CommitAsync(exact.ToString("D"));

            var input = approvalInput ?? (Console.IsInputRedirected ? null : Console.In);
            if (input is null || jsonOutput())
            {
                error.WriteLine("Unattended approval requires an exact Plan ID.");
                return CliApplication.UsageError;
            }
            var scope = await ResolveTargetAsync(client, environment, selector, ApplicationTargetPurpose.ReviewPlans, ct);
            if (scope is null) return CliApplication.Rejected;
            if (scope.Plans.Count == 0)
            {
                error.WriteLine("No uncommitted, unexpired Plan matches the current deployment. Inspect any lost approval by exact Plan ID.");
                return CliApplication.Rejected;
            }
            if (scope.Plans.Count > 32 || scope.Plans.Select(p => p.PlanId).Distinct(StringComparer.OrdinalIgnoreCase).Count() != scope.Plans.Count ||
                scope.Plans.Any(p => !ExactId(p.PlanId) || !ValidTargetVersion(p.ApplicationVersion) || p.RevisionNumber < 1 ||
                    string.IsNullOrWhiteSpace(p.Fingerprint) || p.Fingerprint.Any(char.IsControl) ||
                    string.IsNullOrWhiteSpace(p.TechnicalActorId) || p.TechnicalActorId.Any(char.IsControl) ||
                    !DateTimeOffset.TryParse(p.CreatedAtUtc, out var created) || !DateTimeOffset.TryParse(p.ExpiresAtUtc, out var expires) ||
                    created >= expires || p.CreatedAtUtc.Any(char.IsControl) || p.ExpiresAtUtc.Any(char.IsControl)))
                throw new InvalidDataException();
            foreach (var option in scope.Plans)
                output.WriteLine($"{option.PlanId}  {selector} {option.ApplicationVersion} in {environment}, revision {option.RevisionNumber}, created {option.CreatedAtUtc} by {option.TechnicalActorId}");
            var selected = scope.Plans[0];
            if (scope.Plans.Count > 1)
            {
                output.WriteLine("Enter the exact Plan ID to review.");
                await output.FlushAsync(ct);
                var choice = await input.ReadLineAsync(ct);
                selected = scope.Plans.SingleOrDefault(p => p.PlanId == choice);
                if (selected is null) return CliApplication.Rejected;
            }
            var review = await client.CheckPlanAsync(new() { PlanId = selected.PlanId }, ct);
            if (PlanningPresentation.Exit("plan check", review) != CliApplication.Success || review.Status != PlanningStatus.Current)
            {
                error.WriteLine($"Plan cannot be approved ({PlanningPresentation.Outcome(review.Status)}).");
                return CliApplication.Rejected;
            }
            if (review.Plan is not { } plan || plan.PlanId != selected.PlanId || plan.EnvironmentId != environment ||
                plan.EnvironmentRecordId != scope.EnvironmentRecordId || plan.Reference?.ApplicationRecordId != scope.ApplicationRecordId ||
                plan.Reference.RevisionNumber != selected.RevisionNumber || plan.Fingerprint != selected.Fingerprint ||
                plan.CreatedAtUtc != selected.CreatedAtUtc || plan.ExpiresAtUtc != selected.ExpiresAtUtc || plan.TechnicalActorId != selected.TechnicalActorId ||
                (scope.Desired is { } current
                    ? plan.Precondition != PlanningPrecondition.ExpectedGeneration || plan.ExpectedGeneration != current.Generation ||
                      plan.Correction is { } correction && (correction.DeploymentId != current.DeploymentId ||
                          correction.ExpectedIncompleteDesiredGeneration != current.Generation || correction.OriginalPlanId != current.PlanId)
                    : plan.Precondition != PlanningPrecondition.ExpectedAbsence || plan.HasExpectedGeneration || plan.Correction is not null))
                throw new InvalidDataException();
            if (PrintPlanning("plan check", review) != CliApplication.Success) return CliApplication.Rejected;
            output.WriteLine($"Commit Plan {plan.PlanId} for {selector} {selected.ApplicationVersion} in {environment}? Type yes to accept.");
            await output.FlushAsync(ct);
            if (await input.ReadLineAsync(ct) != "yes") return CliApplication.Rejected;
            return await CommitAsync(plan.PlanId, scope, plan);

            async Task<int> CommitAsync(string id, ApplicationTargetReply? resolved = null, DurablePlanSummary? reviewed = null)
            {
                try
                {
                    var reply = await client.CommitPlanAsync(new() { PlanId = id }, ct);
                    if (reply.Status == CommitStatus.Found ||
                        reply.Status == CommitStatus.Committed && (reply.Commit?.PlanId != id ||
                            reviewed is not null && !MatchesApproval(reply, resolved!, reviewed))) throw new InvalidDataException();
                    return PrintCommit("plan commit", reply);
                }
                catch (Exception ex) when (ex is Grpc.Core.RpcException or IOException or InvalidDataException or HttpRequestException or OperationCanceledException)
                {
                    error.WriteLine($"Commit result unknown. Reconcile this exact Plan with {commandPrefix?.Invoke() ?? "habyctl"} plan commit {id}.");
                    return CliApplication.TransportError;
                }
            }
        }, token);

    private static bool MatchesApproval(CommitReply reply, ApplicationTargetReply scope, DurablePlanSummary reviewed)
    {
        var receipt = reply.Commit;
        if (reply.DesiredGeneration is not { } desired || !ExactId(receipt.DeploymentId) || desired.DeploymentId != receipt.DeploymentId ||
            desired.Generation != receipt.Generation || desired.EnvironmentId != scope.EnvironmentId ||
            desired.EnvironmentRecordId != scope.EnvironmentRecordId || desired.DesiredPresence != "Present" ||
            !reviewed.Reference.Equals(desired.Reference)) return false;
        if (scope.Desired is not { } prior) return receipt.Generation == 1 && desired.PlanId == receipt.PlanId;
        if (receipt.DeploymentId != prior.DeploymentId) return false;
        // An unchanged commit can acknowledge the original generation under another Plan ID.
        return receipt.Generation == prior.Generation
            ? reviewed.Correction is null && desired.PlanId == prior.PlanId && desired.Reference.RevisionNumber == prior.RevisionNumber
            : receipt.Generation > prior.Generation && receipt.Generation - prior.Generation == 1 && desired.PlanId == receipt.PlanId;
    }

    internal Task<int> ExecuteApplicationAsync(string application, CancellationToken token) =>
        ExecutePlanningAsync(async (client, environment, ct) =>
        {
            var scope = await ResolveTargetAsync(client, environment, application, ApplicationTargetPurpose.ExecuteDesired, ct);
            if (scope is null) return CliApplication.Rejected;
            if (scope.Desired is not { } target)
            {
                error.WriteLine("No accepted Desired generation in this Environment. Commit a reviewed Plan first.");
                return CliApplication.Rejected;
            }
            error.WriteLine($"Executing {application} {target.ApplicationVersion} in {environment}, deployment {target.DeploymentId}, generation {target.Generation}, Plan {target.PlanId}.");
            await error.FlushAsync(ct);
            var execution = await RunApplicationAsync(client, environment, application, ct, selected: scope);
            if (jsonOutput()) jsonPresenter.PrintReconfigure(execution.Result, "execute");
            else presenter.PrintReconfigure(execution.Result);
            if (execution.Exit != CliApplication.Success)
                error.WriteLine($"Inspect the exact target with {commandPrefix?.Invoke() ?? "habyctl"} deployment generation get {target.DeploymentId} {target.Generation}.");
            return execution.Exit;
        }, token);
}