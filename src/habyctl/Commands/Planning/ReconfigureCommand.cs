using System.CommandLine;

namespace Haby.Cli.Commands.Planning;

internal static class ReconfigureCommand
{
    internal static Command Create(CliCommandContext context)
    {
        var application = new Argument<string>("application");
        var command = new Command("reconfigure", "Apply current configuration for one installed Application.") { application };
        command.SetAction((parse, token) => context.ReconfigureAsync(parse.GetRequiredValue(application), token));
        return command;
    }
}
