using Haby.Operator.Contracts;
using System.CommandLine;

namespace Haby.Cli.Commands.Planning;

internal static class PlanningCommands
{
    internal static Command Plan(CliCommandContext context)
    {
        var group = new Command("plan", "Create, inspect, check and commit durable Plans.");
        group.SetAction(_ => context.MissingSubcommand());
        group.Subcommands.Add(CreateDirect(context));
        var accepted = new Argument<string>("plan-id-or-application");
        var replacement = new Option<bool>("--accept-replacement")
        { Description = "Accept the exact Plan ID's replacements, downtime and management handoffs." };
        var commit = new Command("commit", "Accept an exact Plan ID or review and confirm a Plan by Application name.") { accepted, replacement };
        commit.SetAction((parse, token) => context.CommitApplicationAsync(parse.GetRequiredValue(accepted), parse.GetValue(replacement), token));
        group.Subcommands.Add(commit);
        group.Subcommands.Add(ForPlan("get", context, (client, request, ct) => client.GetPlanAsync(request, ct)));
        group.Subcommands.Add(ForPlan("check", context, (client, request, ct) => client.CheckPlanAsync(request, ct)));
        return group;
    }

    internal static Command Execute(CliCommandContext context)
    {
        var application = new Argument<string>("application");
        var command = new Command("execute", "Show and advance the current accepted Desired generation in the selected Environment.") { application };
        command.SetAction((parse, token) => context.ExecuteApplicationAsync(parse.GetRequiredValue(application), token));
        return command;
    }

    private static Command CreateDirect(CliCommandContext context)
    {
        var application = new Argument<string>("application");
        var revision = new Argument<long?>("revision-number") { Arity = ArgumentArity.ZeroOrOne };
        var version = new Option<string?>("--version") { Description = "Exact accepted application version." };
        var absence = new Option<bool>("--expected-absence") { Description = "Require no existing deployment." };
        var expected = new Option<long?>("--expected-generation") { Description = "Require this exact desired generation." };
        var supersede = new Option<bool>("--supersede") { Description = "Replace the current incomplete target of this installed Application." };
        var acquisitions = new Option<string?>("--acquisitions") { Description = "Path to a non-secret Plan acquisition document." };
        var stdin = new Option<bool>("--stdin") { Description = "Read the single protected input from standard input." };
        var command = new Command("create", "Plan an exact revision in the selected Environment.")
            { application, revision, version, absence, expected, supersede, acquisitions, stdin };
        command.Validators.Add(result =>
        {
            if (result.GetValue(supersede) ? result.GetValue(absence) || result.GetValue(expected) is not null ||
                result.GetValue(acquisitions) is not null || result.GetValue(stdin) :
                result.GetValue(absence) == (result.GetValue(expected) is not null) || result.GetValue(expected) is <= 0)
                result.AddError("Select --expected-absence, a positive --expected-generation, or --supersede without other acquisition or precondition options.");
            if (result.GetValue(version) is { } named)
            {
                if (string.IsNullOrWhiteSpace(named) || result.GetValue(revision) is not null)
                    result.AddError("Specify a logical Application and exact --version.");
            }
            else if (result.GetValue(revision) is null or <= 0 ||
                !Guid.TryParseExact(result.GetValue(application), "D", out var id) || id == Guid.Empty)
                result.AddError("Specify an exact Application record and revision number or use --version.");
        });
        command.SetAction((parse, token) => context.ExecutePlanningAsync(async (client, environment, ct) =>
        {
            var request = new CreatePlanRequest
            {
                EnvironmentId = environment,
                Supersede = parse.GetValue(supersede),
                Precondition = parse.GetValue(supersede) ? PlanningPrecondition.Unspecified :
                    parse.GetValue(absence) ? PlanningPrecondition.ExpectedAbsence : PlanningPrecondition.ExpectedGeneration
            };
            if (parse.GetValue(version) is { } named)
                request.Version = new() { ApplicationId = parse.GetRequiredValue(application), ApplicationVersion = named };
            else request.Reference = new() { ApplicationRecordId = parse.GetRequiredValue(application), RevisionNumber = parse.GetRequiredValue(revision)!.Value };
            if (parse.GetValue(expected) is { } generation) request.ExpectedGeneration = generation;
            var reply = await context.CreateDirectPlanAsync(client, request, parse.GetValue(acquisitions), parse.GetValue(stdin), ct);
            if (reply.Status == PlanningStatus.Planned && (reply.Plan?.Reference is null ||
                request.Reference is { } exact && !exact.Equals(reply.Plan.Reference) ||
                (request.Supersede ? reply.Plan.Precondition != PlanningPrecondition.ExpectedGeneration || !reply.Plan.HasExpectedGeneration ||
                    reply.Plan.ExpectedGeneration <= 0 || reply.Plan.Correction is not { } replacement ||
                    replacement.ExpectedIncompleteDesiredGeneration != reply.Plan.ExpectedGeneration || !Guid.TryParseExact(replacement.DeploymentId, "D", out var deployment) || deployment == Guid.Empty :
                    reply.Plan.Precondition != request.Precondition || reply.Plan.HasExpectedGeneration != request.HasExpectedGeneration ||
                    request.HasExpectedGeneration && reply.Plan.ExpectedGeneration != request.ExpectedGeneration)))
                throw new InvalidDataException("Plan reply does not match the requested revision or precondition.");
            return context.PrintPlanning("plan create", reply);
        }, token));
        return command;
    }

    private static Command ForPlan(string name, CliCommandContext context,
        Func<IRegistryClient, PlanRequest, CancellationToken, Task<PlanningReply>> call)
    {
        var id = new Argument<string>("plan-id");
        var command = new Command(name) { id };
        command.SetAction((parse, token) => context.ExecutePlanningAsync(async (client, _, ct) =>
            context.PrintPlanning("plan " + name, await call(client,
                new PlanRequest { PlanId = parse.GetRequiredValue(id) }, ct)), token));
        return command;
    }
}
