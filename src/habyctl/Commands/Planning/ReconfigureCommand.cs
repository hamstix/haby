using System.CommandLine;

namespace Haby.Cli.Commands.Planning;

internal static class ReconfigureCommand
{
    internal static Command Create(CliCommandContext context)
    {
        var application = new Argument<string[]>("application") { Arity = ArgumentArity.ZeroOrMore };
        var preview = new Option<bool>("--preview") { Description = "Inspect impact without making a Plan or changing the installed Application." };
        var all = new Option<bool>("--all") { Description = "Select all installed Applications in the selected Environment." };
        var provider = new Option<string?>("--provider") { Description = "Select Applications depending on this Provider name or alias." };
        var profile = new Option<string?>("--profile") { Description = "Select Applications depending on this Profile." };
        var login = new Option<string?>("--replace-referenced-login") { Description = "Replace the protected credential of this existing referenced Resource." };
        var generation = new Option<long?>("--expected-applied-generation") { Description = "Require this exact Applied generation for replacement." };
        var stdin = new Option<bool>("--stdin") { Description = "Read the protected replacement credential from standard input." };
        var command = new Command("reconfigure", "Preview impact or apply current configuration for selected installed Applications.")
            { application, preview, all, provider, profile, login, generation, stdin };
        command.SetAction((parse, token) => context.SelectReconfigureAsync(parse.GetValue(application) ?? [], parse.GetValue(preview),
            parse.GetValue(all), parse.GetValue(provider), parse.GetValue(profile), parse.GetValue(login), parse.GetValue(generation), parse.GetValue(stdin), token));
        return command;
    }
}
