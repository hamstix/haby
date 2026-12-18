using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliReconfigureImpact(string Environment, CliReconfigureApplicationImpact[] Applications);
internal sealed record CliReconfigureApplicationImpact(string Application, long? AppliedGeneration, long DesiredGeneration, string Action,
    string[] Reasons, string NextAction, CliReconfigureComponentImpact[] Components);
internal sealed record CliReconfigureComponentImpact(string Component, string Action, string[] Documents, string[] Workloads, string[] Reasons,
    CliProfileInspectionSelection[] AppliedProfiles, CliProfileInspectionSelection[] CurrentProfiles);

internal sealed partial class CliCommandContext
{
    internal Task<int> SelectReconfigureAsync(string[] applications, bool preview, bool all, string? provider, string? profile,
        string? importedLogin, long? expectedApplied, bool stdin, CancellationToken token)
    {
        applications = applications.Distinct(StringComparer.Ordinal).ToArray();
        var selectors = (applications.Length != 0 ? 1 : 0) + (all ? 1 : 0) + (provider is null ? 0 : 1) + (profile is null ? 0 : 1);
        if (selectors != 1 || applications.Any(application => !ProfilePresentation.ValidProfileId(application)) ||
            provider is not null && !ProfilePresentation.ValidProfileId(provider) || profile is not null && !ProfilePresentation.ValidProfileId(profile) ||
            (preview || applications.Length != 1) && (importedLogin is not null || expectedApplied is not null || stdin))
        {
            error.WriteLine("Choose one selector: names, --all, --provider or --profile. Protected replacement requires one Application without --preview.");
            return Task.FromResult(CliApplication.UsageError);
        }
        if (!preview && applications.Length == 1) return ReconfigureAsync(applications[0], token, importedLogin, expectedApplied, stdin);
        return ExecutePlanningAsync(async (client, environment, ct) =>
        {
            var request = new PreviewReconfigureRequest { Environment = environment, All = all, Provider = provider ?? "", Profile = profile ?? "" };
            request.Applications.AddRange(applications);
            var reply = await client.PreviewReconfigureAsync(request, ct);
            if (reply.Status != ReconfigureImpactStatus.Found)
            {
                error.WriteLine("Impact inputs unavailable.");
                return CliApplication.Rejected;
            }
            if (!preview) return await ExecuteReconfigureBatchAsync(client, environment, request, reply, ct);
            CliReconfigureImpact result;
            try
            {
                if (reply.Applications.Count != reply.Applications.Select(item => item.ApplicationId).Distinct(StringComparer.Ordinal).Count())
                    throw new InvalidDataException();
                result = new(environment, [.. reply.Applications.Select(item =>
                {
                    if (!ProfilePresentation.ValidProfileId(item.ApplicationId) || item.DesiredGeneration < 1 ||
                        item.HasAppliedGeneration && (item.AppliedGeneration < 1 || item.AppliedGeneration > item.DesiredGeneration) ||
                        applications.Length != 0 && !applications.Contains(item.ApplicationId, StringComparer.Ordinal)) throw new InvalidDataException();
                    var action = Action(item.Action);
                    return new CliReconfigureApplicationImpact(item.ApplicationId, item.HasAppliedGeneration ? item.AppliedGeneration : null,
                        item.DesiredGeneration, action, Reasons(item.Reasons), action switch
                        {
                            "current" => "none", "pending" => "inspect-existing-generation", "blocked" => "resolve-inputs", _ => "plan"
                        }, [.. item.Components.Select(component =>
                        {
                            if (!ProfilePresentation.ValidVariant(component.Component) || component.Documents.Concat(component.Workloads).Any(document => !ProfilePresentation.ValidVariant(document)))
                                throw new InvalidDataException();
                            return new CliReconfigureComponentImpact(component.Component, Action(component.Action), [.. component.Documents],
                                [.. component.Workloads], Reasons(component.Reasons), [.. component.AppliedProfiles.Select(Profile)], [.. component.CurrentProfiles.Select(Profile)]);
                        })]);
                })]);
            }
            catch (InvalidDataException)
            {
                error.WriteLine("Invalid impact reply.");
                return CliApplication.TransportError;
            }
            if (jsonOutput()) jsonPresenter.PrintReconfigureImpact(result);
            else presenter.PrintReconfigureImpact(result);
            return result.Applications.Any(application => application.Action == "blocked") ? CliApplication.Rejected : CliApplication.Success;
        }, token);
    }

    private static string Action(ReconfigureImpactAction action) => action switch
    {
        ReconfigureImpactAction.Current => "current",
        ReconfigureImpactAction.Refresh => "refresh",
        ReconfigureImpactAction.Restart => "restart",
        ReconfigureImpactAction.Pending => "pending",
        ReconfigureImpactAction.Blocked => "blocked",
        ReconfigureImpactAction.Unknown => "unknown",
        _ => throw new InvalidDataException()
    };

    private static string[] Reasons(IEnumerable<string> reasons) => [.. reasons.Select(reason => reason switch
    {
        "generation-pending" or "parameter-inputs" or "configuration-invalid" or "provider-revision-verification-required" or
        "export-verification-required" or "provider-management-only" or "provider-connection-changed" or "export-connection-changed" or "export-owner-refresh-required" or "provider-selection-unavailable" or "export-authority-unavailable" or "shared-authority-verification-required" or "shared-authority-unavailable" or "resource-naming-changed" or "placement-changed" or "effective-documents" or "workload-recipient-verification-required" or "selection-pin" => reason,
        _ => throw new InvalidDataException()
    })];

    private static CliProfileInspectionSelection Profile(ProfileInspectionSelection selection)
    {
        if (!ProfilePresentation.ValidProfileId(selection.ProfileId) || selection.Scope is not ("environment" or "application" or "component") ||
            selection.HasRevision && selection.Revision < 1 || selection.HasVariant && !ProfilePresentation.ValidVariant(selection.Variant))
            throw new InvalidDataException();
        return new(selection.ProfileId, selection.Scope, selection.Winning, selection.HasRevision ? selection.Revision : null,
            selection.HasVariant ? selection.Variant : null, selection.Disabled);
    }
}

internal sealed partial class CliJsonPresenter
{
    internal void PrintReconfigureImpact(CliReconfigureImpact result) =>
        Write("reconfigure-preview", "found", result, NoDiagnostics, CliOutputJsonContext.Default.CliEnvelopeCliReconfigureImpact);
}

internal sealed partial class CliTextPresenter
{
    internal void PrintReconfigureImpact(CliReconfigureImpact result)
    {
        foreach (var application in result.Applications)
        {
            _output.WriteLine($"{application.Application} in {result.Environment} {application.Action} ({application.NextAction})");
            foreach (var component in application.Components)
            {
                _output.WriteLine($"  {component.Component}: {component.Action} {string.Join(", ", component.Documents)} {string.Join(", ", component.Workloads)}");
                foreach (var choice in component.CurrentProfiles.Where(choice => choice.Winning))
                    _output.WriteLine($"    {choice.ProfileId} ({choice.Scope}) {(choice.Disabled ? "disabled" : choice.Variant ?? "unnamed")}");
            }
            foreach (var reason in application.Reasons) _output.WriteLine($"  {reason}");
        }
        _output.WriteLine($"{result.Applications.Length} Applications");
    }
}
