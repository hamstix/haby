using Haby.Operator.Contracts;
using System.CommandLine;

namespace Haby.Cli.Commands.Planning;

internal static class WorkloadMaintenanceCommand
{
    internal static Command Create(CliCommandContext context, WorkloadMaintenanceAction action)
    {
        var application = new Argument<string>("application") { Description = "Installed Application ID." };
        var component = new Option<string?>("--component") { Description = "Select only Workloads in this Component." };
        var workload = new Option<string?>("--workload") { Description = "Select one unambiguous Workload." };
        var request = new Option<string?>("--request-id") { Description = "Explicit request identity for retry or recovery." };
        var expected = new Option<long?>("--expected-generation") { Description = "Require the exact current Applied generation." };
        var stop = new Option<string?>("--stop-ref") { Description = "Require the exact active stop reference for targeted Start." };
        var replicas = new Option<int?>("--replicas") { Description = "Set the desired replica count (zero stops and holds).", Required = true };
        var command = new Command(action.ToString().ToLowerInvariant(), "Operate on selected installed Workloads.") { application, component, workload, request, expected };
        if (action == WorkloadMaintenanceAction.Start) command.Options.Add(stop);
        if (action == WorkloadMaintenanceAction.Scale) command.Options.Add(replicas);
        command.SetAction((parse, token) => context.MaintainWorkloadsAsync(action, parse.GetValue(application), parse.GetValue(component),
            parse.GetValue(workload), parse.GetValue(request), parse.GetValue(expected), action == WorkloadMaintenanceAction.Start ? parse.GetValue(stop) : null,
            action == WorkloadMaintenanceAction.Scale ? parse.GetValue(replicas) : null, token));
        return command;
    }
}
