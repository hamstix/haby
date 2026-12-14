using System.CommandLine;
using Haby.Operator.Contracts;

namespace Haby.Cli.Commands.Operations;

internal static class ProvisionRecoveryCommands
{
    internal static void AddTo(Command group, CliCommandContext context)
    {
        group.Subcommands.Add(Create("inspect", "Read the exact uncertain Provision attempt through its Provider.", context));
        group.Subcommands.Add(Create("accept", "Record the inspected result without an external write.", context));
        group.Subcommands.Add(Create("retry", "Authorize one safe retry through ordinary Execute.", context));
    }

    private static Command Create(string name, string description, CliCommandContext context)
    {
        var deployment = new Argument<string>("deployment-id");
        var generation = new Argument<long>("generation");
        var operation = new Argument<string>("operation-id");
        var command = new Command(name, description) { deployment, generation, operation };
        var environment = new Option<string>("--environment-record-id") { Required = true };
        var attempt = new Option<string>("--expected-attempt-id") { Required = true };
        var observation = new Option<string>("--observation-id") { Required = true };
        var basis = new Option<string>("--basis") { Required = true, Description = "providerConfirmed or operatorAccepted" };
        var acknowledged = new Option<bool>("--acknowledge") { Description = "Accept responsibility for compatible existing state." };
        var note = new Option<string?>("--note-file") { Description = "Protected audit note file. Exclude secrets." };
        if (name != "inspect")
        {
            command.Options.Add(environment);
            command.Options.Add(attempt);
            command.Options.Add(observation);
            command.Options.Add(note);
        }
        if (name == "accept")
        {
            command.Options.Add(basis);
            command.Options.Add(acknowledged);
        }
        command.SetAction((parse, token) => context.ExecuteAsync(async (client, ct) =>
        {
            var key = new OperationRequest
            {
                DeploymentId = parse.GetRequiredValue(deployment),
                Generation = parse.GetRequiredValue(generation),
                OperationId = parse.GetRequiredValue(operation)
            };
            if (name == "inspect")
                return context.PrintProvisionRecovery("operation inspect", await client.InspectProvisionRecoveryAsync(key, ct));
            var expected = name == "retry" ? ProvisionDecisionBasis.RetryAuthorized : parse.GetRequiredValue(basis) switch
            {
                "providerConfirmed" => ProvisionDecisionBasis.ProviderConfirmed,
                "operatorAccepted" when parse.GetValue(acknowledged) && parse.GetValue(note) is not null => ProvisionDecisionBasis.OperatorAccepted,
                _ => ProvisionDecisionBasis.Unspecified
            };
            if (expected == ProvisionDecisionBasis.Unspecified)
                return context.InvalidProvisionRecoveryInput();
            var request = new ProvisionRecoveryDecisionRequest
            {
                Key = key,
                EnvironmentRecordId = parse.GetRequiredValue(environment),
                ExpectedAttemptId = parse.GetRequiredValue(attempt),
                ObservationId = parse.GetRequiredValue(observation),
                Basis = expected,
                Acknowledged = name == "accept" && parse.GetValue(acknowledged),
                Note = parse.GetValue(note) is { } path ? await RecoveryCommands.ReadNoteAsync(path, ct) : ""
            };
            return context.PrintProvisionRecovery("operation " + name,
                name == "retry" ? await client.AuthorizeProvisionRetryAsync(request, ct) : await client.AcceptProvisionRecoveryAsync(request, ct));
        }, token));
        return command;
    }
}
