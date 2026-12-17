using System.CommandLine;

namespace Haby.Cli.Commands.Profiles;

internal static class AssignmentCommands
{
    internal static Command CreateEdit(CliCommandContext context, string action)
    {
        var profile = new Argument<string>("profile-id");
        var variant = new Argument<string?>("variant") { Arity = ArgumentArity.ZeroOrOne };
        var revision = new Option<int?>("--revision") { Description = "Restore an exact previously pinned revision." };
        var environment = new Option<string?>("--environment");
        var application = new Option<string?>("--application");
        var component = new Option<string?>("--component");
        var version = new Option<string?>("--application-version");
        var command = new Command(action, action switch
        {
            "use" => "Select a Profile variant or restore an exact revision.",
            "disable" => "Suppress one Profile at this scope.",
            _ => "Follow the parent selection for one Profile."
        }) { profile, environment, application, component, version };
        if (action == "use")
        {
            command.Arguments.Add(variant);
            command.Options.Add(revision);
        }
        command.SetAction((p, ct) => context.EditAssignmentAsync(action, p.GetRequiredValue(profile),
            action == "use" ? p.GetValue(variant) : null, action == "use" ? p.GetValue(revision) : null,
            p.GetValue(environment), p.GetValue(application), p.GetValue(component), p.GetValue(version), ct));
        return command;
    }

    internal static Command Create(CliCommandContext context)
    {
        var group = new Command("assignment", "Administer conditional local Profile decisions.");
        group.SetAction(_ => context.MissingSubcommand());
        var validationFile = new Argument<string>("file");
        var validate = new Command("validate", "Validate only the portable declaration.") { validationFile };
        validate.SetAction((p, ct) => context.ValidateAssignmentAsync(p.GetRequiredValue(validationFile), ct));
        group.Subcommands.Add(validate);
        var file = new Argument<string?>("file") { Arity = ArgumentArity.ZeroOrOne };
        var environment = new Option<string?>("--environment");
        var version = new Option<string?>("--application-version");
        var absent = new Option<bool>("--if-absent");
        var match = new Option<string?>("--if-match");
        var profile = new Option<string?>("--profile");
        var variant = new Option<string?>("--variant");
        var applyApplication = new Option<string?>("--application");
        var applyComponent = new Option<string?>("--component");
        var apply = new Command("apply", "Replace local decisions from a file or with one named variant.")
        { file, environment, version, absent, match, profile, variant, applyApplication, applyComponent };
        apply.SetAction((p, ct) => context.ApplyAssignmentAsync(p.GetValue(file), p.GetValue(environment), p.GetValue(version),
            p.GetValue(absent), p.GetValue(match), p.GetValue(profile), p.GetValue(variant), p.GetValue(applyApplication), p.GetValue(applyComponent), ct));
        group.Subcommands.Add(apply);
        var getEnvironment = new Option<string?>("--environment");
        var application = new Option<string?>("--application");
        var component = new Option<string?>("--component");
        var get = new Command("get", "Read exact local decisions and their last-change audit.") { getEnvironment, application, component };
        get.SetAction((p, ct) => context.GetAssignmentAsync(p.GetValue(getEnvironment), p.GetValue(application), p.GetValue(component), ct));
        group.Subcommands.Add(get);
        return group;
    }
}
