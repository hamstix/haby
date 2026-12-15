using Haby.Operator.Contracts;
using System.CommandLine;

namespace Haby.Cli.Commands.Planning;

internal static class CommitCommands
{
    internal static Command Deployment(CliCommandContext context)
    {
        var group = new Command("deployment", "Inspect accepted deployment desired state.");
        group.SetAction(_ => context.MissingSubcommand());
        var generation = new Command("generation", "Inspect immutable desired generations.");
        generation.SetAction(_ => context.MissingSubcommand());
        var id = new Argument<string>("deployment-id");
        var number = new Argument<long>("generation");
        var get = new Command("get", "Read a desired snapshot; this does not prove infrastructure was applied.") { id, number };
        get.SetAction((parse, token) => context.ExecutePlanningAsync(async (client, _, ct) =>
            context.PrintCommit("deployment generation get", await client.GetGenerationAsync(new GenerationRequest
            { DeploymentId = parse.GetRequiredValue(id), Generation = parse.GetRequiredValue(number) }, ct)), token));
        generation.Subcommands.Add(get);
        var executeId = new Argument<string>("deployment-id");
        var executeNumber = new Argument<long>("generation");
        var execute = new Command("execute", "Execute one committed generation. Inspect after a lost or canceled response before any explicit repeat.")
            { executeId, executeNumber };
        execute.SetAction((parse, token) => context.ExecuteGenerationAsync(new GenerationRequest
        { DeploymentId = parse.GetRequiredValue(executeId), Generation = parse.GetRequiredValue(executeNumber) }, token));
        generation.Subcommands.Add(execute);
        var submitId = new Argument<string>("deployment-id");
        var submitNumber = new Argument<long>("generation");
        var submit = new Command("submit", "Submit one exact admitted Workload generation. Readiness, retirement and Applied remain separate.") { submitId, submitNumber };
        submit.SetAction((parse, token) => context.SubmitGenerationAsync(new GenerationRequest
        { DeploymentId = parse.GetRequiredValue(submitId), Generation = parse.GetRequiredValue(submitNumber) }, token));
        generation.Subcommands.Add(submit);
        generation.Subcommands.Add(ObservationCommands.Wait(context));
        generation.Subcommands.Add(ObservationCommands.WaitBatch(context));
        generation.Subcommands.Add(ObservationCommands.Resume(context));
        group.Subcommands.Add(generation);
        return group;
    }
}
