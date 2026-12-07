using Haby.Operator.Contracts;
using System.CommandLine;

namespace Haby.Cli.Commands.Planning;

internal static class PlanningCommands
{
    internal static Command ChangeSet(CliCommandContext context)
    {
        var group = new Command("changeset", "Create and inspect durable deployment intent.");
        group.SetAction(_ => context.MissingSubcommand());
        var application = new Argument<string>("application-record-id");
        var revision = new Argument<long>("revision-number");
        var absence = new Option<bool>("--expected-absence") { Description = "Require no existing deployment." };
        var expected = new Option<long?>("--expected-generation") { Description = "Require this exact fully applied desired generation." };
        var acquisitions = new Option<string?>("--acquisitions") { Description = "Path to the explicit, non-secret Resource acquisition set for initial staging." };
        var create = new Command("create", "Create intent for an exact revision in the selected Environment.")
            { application, revision, absence, expected, acquisitions };
        create.Validators.Add(result =>
        {
            if (result.GetValue(absence) == (result.GetValue(expected) is not null) || result.GetValue(expected) is <= 0)
                result.AddError("Select --expected-absence or a positive --expected-generation, exclusively.");
            if (result.GetValue(acquisitions) is not null && !result.GetValue(absence))
                result.AddError("Explicit Resource staging requires --expected-absence.");
        });
        create.SetAction((parse, token) => context.ExecutePlanningAsync(async (client, environment, ct) =>
        {
            var request = new CreateChangeSetRequest
            {
                EnvironmentId = environment,
                Reference = new RevisionReference
                {
                    ApplicationRecordId = parse.GetRequiredValue(application),
                    RevisionNumber = parse.GetRequiredValue(revision)
                },
                Precondition = parse.GetValue(absence) ? PlanningPrecondition.ExpectedAbsence : PlanningPrecondition.ExpectedGeneration
            };
            if (parse.GetValue(expected) is { } generation) request.ExpectedGeneration = generation;
            if (parse.GetValue(acquisitions) is { } path)
            {
                request.Acquisitions = await CliResourceAcquisitions.ReadAsync(path, ct);
                if (request.CalculateSize() > 1024 * 1024) throw new InvalidDataException("ChangeSet request exceeds the Host limit.");
            }
            return context.PrintPlanning("changeset create", await client.CreateChangeSetAsync(request, ct));
        }, token));
        group.Subcommands.Add(create);
        group.Subcommands.Add(Correct(context));
        group.Subcommands.Add(ForChangeSet("get", "changeset get", context,
            (client, request, ct) => client.GetChangeSetAsync(request, ct)));
        group.Subcommands.Add(CommitCommands.Commit(context));
        group.Subcommands.Add(ResourceImportCommands.Create(context));
        return group;
    }

    private static Command Correct(CliCommandContext context)
    {
        var application = new Argument<string>("application-record-id");
        var revision = new Argument<long>("revision-number");
        var deployment = new Option<string>("--deployment") { Required = true, Description = "Exact deployment UUID." };
        var incomplete = new Option<long>("--expected-incomplete-generation") { Required = true, Description = "Exact incomplete desired generation." };
        var requestId = new Option<string>("--request-id") { Required = true, Description = "Stable UUID for this exact corrective intent." };
        var command = new Command("correct", "Create explicit image correction intent for an incomplete generation. Plan and Commit remain separate.")
            { application, revision, deployment, incomplete, requestId };
        command.Validators.Add(result =>
        {
            if (!NonemptyUuid(result.GetValue(application)) || !NonemptyUuid(result.GetValue(deployment)) ||
                !NonemptyUuid(result.GetValue(requestId)) || result.GetValue(revision) <= 0 || result.GetValue(incomplete) <= 0)
                result.AddError("Corrective intent requires exact nonempty UUIDs and positive revision and generation numbers.");
        });
        command.SetAction((parse, token) => context.ExecutePlanningAsync(async (client, environment, ct) =>
        {
            var request = new CreateCorrectiveChangeSetRequest
            {
                EnvironmentId = environment,
                Reference = new()
                {
                    ApplicationRecordId = Guid.Parse(parse.GetRequiredValue(application)).ToString("D"),
                    RevisionNumber = parse.GetRequiredValue(revision)
                },
                DeploymentId = Guid.Parse(parse.GetRequiredValue(deployment)).ToString("D"),
                ExpectedIncompleteDesiredGeneration = parse.GetRequiredValue(incomplete),
                RequestId = Guid.Parse(parse.GetRequiredValue(requestId)).ToString("D")
            };
            var reply = await client.CreateCorrectiveChangeSetAsync(request, ct);
            if (reply.Status == PlanningStatus.Created &&
                (reply.ChangeSet is not { Correction: { } correction, Reference: { } actual } ||
                 !actual.Equals(request.Reference) || correction.DeploymentId != request.DeploymentId ||
                 correction.ExpectedIncompleteDesiredGeneration != request.ExpectedIncompleteDesiredGeneration))
                throw new InvalidDataException("Corrective ChangeSet reply does not match the requested intent.");
            return context.PrintPlanning("changeset correct", reply);
        }, token));
        return command;

        static bool NonemptyUuid(string? identity) => Guid.TryParseExact(identity, "D", out var value) && value != Guid.Empty;
    }

    internal static Command Plan(CliCommandContext context)
    {
        var group = new Command("plan", "Create, inspect, check and close durable Plans.");
        group.SetAction(_ => context.MissingSubcommand());
        group.Subcommands.Add(ForChangeSet("create", "plan create", context,
            (client, request, ct) => client.CreatePlanAsync(request, ct)));
        group.Subcommands.Add(ForPlan("get", context, (client, request, ct) => client.GetPlanAsync(request, ct)));
        group.Subcommands.Add(ForPlan("check", context, (client, request, ct) => client.CheckPlanAsync(request, ct)));
        group.Subcommands.Add(ForPlan("close", context, (client, request, ct) => client.ClosePlanAsync(request, ct)));
        return group;
    }

    private static Command ForChangeSet(string name, string path, CliCommandContext context,
        Func<IRegistryClient, ChangeSetRequest, CancellationToken, Task<PlanningReply>> call)
    {
        var id = new Argument<string>("changeset-id");
        var command = new Command(name) { id };
        command.SetAction((parse, token) => context.ExecutePlanningAsync(async (client, _, ct) =>
            context.PrintPlanning(path, await call(client,
                new ChangeSetRequest { ChangeSetId = parse.GetRequiredValue(id) }, ct)), token));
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
