using System.CommandLine;

namespace Haby.Cli.Commands.Parameters;

internal static class ParameterCommands
{
    internal static Command Create(CliCommandContext context)
    {
        var group = new Command("parameter", "Inspect and conditionally change Application parameter assignments.");
        group.SetAction(_ => context.MissingSubcommand());
        Add("list", "List declared and assigned parameter values and origins.");
        Add("get", "Inspect one parameter with all of its layers.");
        Add("set", "Set one exact assignment from a JSON file.");
        Add("reset", "Remove one exact assignment, including an obsolete key.");
        Add("apply", "Apply an atomic partial JSON assignment document.");
        return group;

        void Add(string name, string description)
        {
            var environment = new Option<string?>("--environment");
            var application = new Option<string>("--application") { Required = true };
            var version = new Option<string>("--application-version") { Required = true };
            var command = new Command(name, description) { environment, application, version };
            var component = name == "apply" ? null : new Option<string?>("--component");
            if (component is not null) command.Options.Add(component);
            var parameter = name is "get" or "set" or "reset" ? new Argument<string>("parameter") : null;
            if (parameter is not null) command.Arguments.Add(parameter);
            var file = name is "set" or "apply" ? new Argument<string>("file") : null;
            if (file is not null) command.Arguments.Add(file);
            if (name is "list" or "get")
            {
                command.SetAction((parse, token) => context.InspectParametersAsync(parse.GetValue(environment),
                    parse.GetRequiredValue(application), parse.GetRequiredValue(version), parse.GetValue(component!),
                    parameter is not null ? parse.GetRequiredValue(parameter) : null, token));
            }
            else
            {
                var absent = new Option<bool>("--if-absent");
                var match = new Option<string?>("--if-match");
                command.Options.Add(absent);
                command.Options.Add(match);
                command.SetAction((parse, token) => context.ChangeParametersAsync(name, parse.GetValue(environment),
                    parse.GetRequiredValue(application), parse.GetRequiredValue(version), component is not null ? parse.GetValue(component) : null,
                    parameter is not null ? parse.GetRequiredValue(parameter) : null, file is not null ? parse.GetRequiredValue(file) : null,
                    parse.GetValue(absent), parse.GetValue(match), token));
            }
            group.Subcommands.Add(command);
        }
    }
}
