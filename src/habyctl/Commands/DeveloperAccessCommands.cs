using System.CommandLine;

namespace Haby.Cli.Commands;

internal static class DeveloperAccessCommands
{
    internal static Command Create(CliCommandContext context)
    {
        var root = new Command("developer", "Administer Environment-scoped developer configuration access.");
        var access = new Command("access", "Issue and revoke developer credentials.");
        root.Subcommands.Add(access);
        root.SetAction(_ => context.MissingSubcommand());
        access.SetAction(_ => context.MissingSubcommand());
        var create = new Command("create", "Issue a credential to a new private file. The recipient can read all deliverable application secrets in the Environment.");
        var environment = new Argument<string>("environment");
        var expiry = new Option<string>("--expires-at") { Required = true };
        var output = new Option<string>("--token-output-file") { Required = true };
        create.Arguments.Add(environment);
        create.Options.Add(expiry);
        create.Options.Add(output);
        create.SetAction((parsed, token) => context.CreateDeveloperAccessAsync(parsed.GetValue(environment), parsed.GetValue(expiry), parsed.GetValue(output), token));
        access.Subcommands.Add(create);

        var revoke = new Command("revoke", "Revoke a developer credential by its grant ID.");
        var id = new Argument<string>("grant-id");
        revoke.Arguments.Add(id);
        revoke.SetAction((parsed, token) => context.RevokeDeveloperAccessAsync(parsed.GetValue(id), token));
        access.Subcommands.Add(revoke);
        return root;
    }
}
