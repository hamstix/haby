using Haby.Operator.Contracts;
using System.CommandLine;

namespace Haby.Cli.Commands.Planning;

internal static class ResourceImportCommands
{
    internal static Command Create(CliCommandContext context)
    {
        var group = new Command("import", "Prepare names on the server and create or inspect import intent; execution remains explicit.");
        group.SetAction(_ => context.MissingSubcommand());
        group.Subcommands.Add(Import(context, stage: false));
        group.Subcommands.Add(Import(context, stage: true));
        var id = new Argument<string>("request-id");
        var get = new Command("get", "Read safe request metadata; UUID knowledge does not grant authorization.") { id };
        get.SetAction((parse, token) => context.GetResourceImportAsync(parse.GetRequiredValue(id), token));
        group.Subcommands.Add(get);
        return group;
    }

    private static Command Import(CliCommandContext context, bool stage)
    {
        var application = new Argument<string>("application-record-id");
        var revision = new Argument<long>("revision-number");
        var input = new Option<string>("--input") { Required = true, Description = "Closed JSON {format,input} names document; no password or client OIDs." };
        var environment = new Option<string?>("--environment") { Description = "Existing Environment name; overrides the selected context." };
        var record = new Option<string?>("--environment-record-id") { Description = "Exact Environment UUID, exclusive with --environment." };
        var requestId = new Option<string?>("--request-id") { Description = "Reuse this UUID only with the exact original input/password; otherwise generated once per invocation." };
        var stdin = new Option<bool>("--password-stdin") { Description = "Read exact password UTF-8 bytes from stdin to EOF, without trimming." };
        var previous = new Option<string?>("--corrects-request") { Description = "Explicit previous unconfirmed import request UUID." };
        var reason = new Option<string?>("--correction-reason") { Description = "credential-rejected, input-correction or explicit-retry." };
        var absence = new Option<bool>("--expected-uncommitted") { Description = "Require that the previous request has no Commit." };
        var deployment = new Option<string?>("--expected-deployment") { Description = "Exact Deployment UUID for a committed failed/unconfirmed import." };
        var generation = new Option<long?>("--expected-generation") { Description = "Exact generation of that previous import." };
        var slot = new Option<string?>("--credential-slot") { Required = true, Description = "Exact adapter-declared application credential slot." };
        var command = new Command(stage ? "stage" : "create", stage
            ? "Stage protected import input for an exact revision. No ChangeSet or Workload is created."
            : "Create only a ChangeSet; Plan, Commit and Execute are separate.")
            { application, revision, input, environment, record, requestId, stdin };
        if (stage)
        {
            requestId.Required = true;
            command.Options.Add(slot);
        }
        else
        {
            command.Options.Add(previous);
            command.Options.Add(reason);
            command.Options.Add(absence);
            command.Options.Add(deployment);
            command.Options.Add(generation);
        }
        command.Validators.Add(result =>
        {
            if (result.GetValue(environment) is not null && result.GetValue(record) is not null)
                result.AddError("Select --environment or --environment-record-id, exclusively.");
            if (result.GetRequiredValue(revision) <= 0) result.AddError("Revision number must be positive.");
            if (stage)
            {
                if (string.IsNullOrWhiteSpace(result.GetValue(slot))) result.AddError("An exact credential slot is required.");
                return;
            }
            var correcting = result.GetValue(previous) is not null;
            var committed = result.GetValue(deployment) is not null || result.GetValue(generation) is not null;
            if (correcting ? result.GetValue(reason) is null || result.GetValue(absence) == committed ||
                    committed && (result.GetValue(deployment) is null || result.GetValue(generation) is not > 0) :
                    result.GetValue(reason) is not null || result.GetValue(absence) || result.GetValue(deployment) is not null || result.GetValue(generation) is not null)
                result.AddError("Correction requires --corrects-request, --correction-reason and exactly --expected-uncommitted or the exact --expected-deployment/--expected-generation pair.");
        });
        command.SetAction((parse, token) => context.CreateResourceImportAsync(parse.GetRequiredValue(application), parse.GetRequiredValue(revision),
            parse.GetRequiredValue(input), parse.GetValue(environment), parse.GetValue(record), parse.GetValue(requestId), parse.GetValue(stdin),
            stage ? null : parse.GetValue(previous), stage ? null : parse.GetValue(reason), !stage && parse.GetValue(absence),
            stage ? null : parse.GetValue(deployment), stage ? null : parse.GetValue(generation), stage ? parse.GetValue(slot) : null, token));
        return command;
    }
}
