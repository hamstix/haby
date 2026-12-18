using System.CommandLine;

namespace Haby.Cli.Commands.Planning;

internal static class ReconfigureCommand
{
    internal static Command Create(CliCommandContext context)
    {
        var application = new Argument<string>("application");
        var login = new Option<string?>("--replace-imported-login") { Description = "Replace the protected credential of this existing imported Resource." };
        var generation = new Option<long?>("--expected-applied-generation") { Description = "Require this exact Applied generation for replacement." };
        var stdin = new Option<bool>("--stdin") { Description = "Read the protected replacement credential from standard input." };
        var command = new Command("reconfigure", "Apply current configuration for one installed Application.") { application, login, generation, stdin };
        command.SetAction((parse, token) => context.ReconfigureAsync(parse.GetRequiredValue(application), token,
            parse.GetValue(login), parse.GetValue(generation), parse.GetValue(stdin)));
        return command;
    }
}
