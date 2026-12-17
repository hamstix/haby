using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliProfileInspectionSelection(string ProfileId, string Scope, bool Winning, int? Revision, string? Variant, bool Disabled);
internal sealed record CliProfileInspectionDiagnostic(string Code, string? Document);
internal sealed record CliProfileInspectionState(CliProfileInspectionSelection[] Selections, string[] Documents,
    CliProfileInspectionDiagnostic[] Diagnostics, string[] UnresolvedChecks);
internal sealed record CliProfileInspectionComponent(string Component, CliProfileInspectionState? Applied, CliProfileInspectionState? Desired,
    CliProfileInspectionState? Current, CliProfileInspectionState? Proposed, string[] ChangedDocuments, string[] ProposedDocuments,
    string? CurrentAction, string? ProposedAction);
internal sealed record CliProfileInspection(string Environment, string ApplicationId, long? AppliedGeneration, long? DesiredGeneration,
    long? AppliedRevision, long? DesiredRevision, string? AssignmentBasis, bool Pending, CliProfileInspectionComponent[] Components);

internal sealed partial class CliCommandContext
{
    internal Task<int> PreviewProfilesAsync(string? environment, string application, string profile,
        string? variant, string? component, bool disable, bool inherit, CancellationToken token)
    {
        if (!ProfilePresentation.ValidProfileId(profile) || component is not null && !ProfilePresentation.ValidVariant(component) ||
            (variant is null ? disable == inherit : disable || inherit || !ProfilePresentation.ValidVariant(variant)))
        {
            error.WriteLine("Choose one valid Profile variant, --disable or --inherit.");
            return Task.FromResult(CliApplication.UsageError);
        }
        var edit = new ProfilePreviewEdit { ProfileId = profile, ComponentRef = component ?? "" };
        if (variant is not null) edit.Variant = variant;
        else if (disable) edit.Disable = true;
        else edit.Inherit = true;
        return InspectProfilesAsync(environment, application, edit, token);
    }

    internal Task<int> InspectProfilesAsync(string? environment, string application, ProfilePreviewEdit? edit, CancellationToken token)
    {
        if (!ProfilePresentation.ValidProfileId(application))
        {
            error.WriteLine("Choose a valid --application.");
            return Task.FromResult(CliApplication.UsageError);
        }
        var command = edit is null ? "profile effective" : "profile preview";
        return ExecuteSecretAsync(environment, async (client, env, ct) =>
        {
            var reply = await client.InspectProfilesAsync(new() { ApplicationId = application, Environment = env, Edit = edit }, ct);
            (string outcome, CliProfileInspection? result) inspection;
            try { inspection = ReadInspection(reply, env, application, edit is not null); }
            catch (InvalidDataException)
            {
                error.WriteLine("Invalid Profile inspection reply.");
                return CliApplication.TransportError;
            }
            var (outcome, result) = inspection;
            if (jsonOutput()) jsonPresenter.PrintProfileInspection(command, outcome, result);
            else presenter.PrintProfileInspection(outcome, result);
            return result is null ? 1 : 0;
        }, token);
    }

    private static (string Outcome, CliProfileInspection? Result) ReadInspection(InspectProfilesReply reply, string environment, string application, bool preview)
    {
        var outcome = reply.Status switch
        {
            InspectProfilesStatus.Found => "found",
            InspectProfilesStatus.NoBaseline => "noBaseline",
            InspectProfilesStatus.InvalidRequest => "invalidRequest",
            InspectProfilesStatus.VariantNotFound => "variantNotFound",
            InspectProfilesStatus.ComponentNotFound => "componentNotFound",
            InspectProfilesStatus.InputUnavailable => "inputUnavailable",
            _ => throw new InvalidDataException("Invalid Profile inspection reply.")
        };
        if (reply.Status is not (InspectProfilesStatus.Found or InspectProfilesStatus.NoBaseline))
        {
            if (reply.Components.Count != 0) throw new InvalidDataException("Invalid Profile inspection refusal.");
            return (outcome, null);
        }
        if (reply.Environment != environment || reply.ApplicationId != application ||
            reply.HasAppliedRevision != (reply.Status == InspectProfilesStatus.Found) ||
            reply.HasAppliedRevision && (!reply.HasAppliedGeneration || reply.AppliedRevision <= 0) ||
            reply.HasDesiredRevision && (!reply.HasDesiredGeneration || reply.DesiredRevision <= 0) ||
            reply.HasAppliedGeneration && (!reply.HasDesiredGeneration || reply.AppliedGeneration <= 0 ||
                reply.DesiredGeneration < reply.AppliedGeneration || reply.Pending != (reply.DesiredGeneration > reply.AppliedGeneration)) ||
            reply.HasDesiredGeneration && reply.DesiredGeneration <= 0 ||
            reply.Pending && !reply.HasDesiredGeneration ||
            reply.Components.Select(x => x.Component).Distinct(StringComparer.Ordinal).Count() != reply.Components.Count)
            throw new InvalidDataException("Invalid Profile inspection generations or Components.");
        var components = reply.Components.Select(component =>
        {
            var usesApplied = reply.HasAppliedRevision;
            var basisHasComponent = (usesApplied ? component.Applied : component.Desired) is not null;
            if (!ProfilePresentation.ValidVariant(component.Component) ||
                component.Applied is not null && !reply.HasAppliedRevision || component.Desired is not null && !reply.HasDesiredRevision ||
                component.Applied is null && component.Desired is null || basisHasComponent != (component.Current is not null) ||
                (preview && basisHasComponent) != (component.Proposed is not null) ||
                (basisHasComponent ? !ValidAction(component.CurrentAction) : component.CurrentAction.Length != 0) ||
                (preview && basisHasComponent ? !ValidAction(component.ProposedAction) : component.ProposedAction.Length != 0) ||
                component.ChangedDocuments.Concat(component.ProposedDocuments).Any(id => !ProfilePresentation.ValidVariant(id)))
                throw new InvalidDataException("Invalid Profile Component inspection.");
            return new CliProfileInspectionComponent(component.Component, component.Applied is { } applied ? State(applied) : null,
                component.Desired is { } desired ? State(desired) : null, component.Current is { } current ? State(current) : null,
                component.Proposed is { } proposed ? State(proposed) : null, [.. component.ChangedDocuments], [.. component.ProposedDocuments],
                basisHasComponent ? component.CurrentAction : null, preview && basisHasComponent ? component.ProposedAction : null);
        }).ToArray();
        return (outcome, new(environment, application, reply.HasAppliedGeneration ? reply.AppliedGeneration : null,
            reply.HasDesiredGeneration ? reply.DesiredGeneration : null, reply.HasAppliedRevision ? reply.AppliedRevision : null,
            reply.HasDesiredRevision ? reply.DesiredRevision : null, reply.HasAppliedRevision ? "applied" : reply.HasDesiredRevision ? "desired" : null,
            reply.Pending, components));

        static bool ValidAction(string value) => value is "current" or "refresh" or "blocked" or "unknown";
        static CliProfileInspectionState State(ProfileInspectionState source)
        {
            if (source.Documents.Any(id => !ProfilePresentation.ValidVariant(id)) ||
                source.UnresolvedChecks.Any(code => !ValidCode(code)) ||
                source.Diagnostics.Any(diagnostic => !ValidCode(diagnostic.Code) ||
                    diagnostic.HasDocument && !ProfilePresentation.ValidVariant(diagnostic.Document)))
                throw new InvalidDataException("Invalid Profile inspection diagnostics.");
            var selections = source.Selections.Select(selection =>
            {
                if (!ProfilePresentation.ValidProfileId(selection.ProfileId) || selection.Scope is not ("environment" or "application" or "component") ||
                    selection.Disabled == selection.HasRevision || selection.HasRevision && selection.Revision <= 0 ||
                    selection.HasVariant && (!selection.HasRevision || !ProfilePresentation.ValidVariant(selection.Variant)))
                    throw new InvalidDataException("Invalid Profile inspection selection.");
                return new CliProfileInspectionSelection(selection.ProfileId, selection.Scope, selection.Winning,
                    selection.HasRevision ? selection.Revision : null, selection.HasVariant ? selection.Variant : null, selection.Disabled);
            }).ToArray();
            return new(selections, [.. source.Documents], [.. source.Diagnostics.Select(d =>
                new CliProfileInspectionDiagnostic(d.Code, d.HasDocument ? d.Document : null))], [.. source.UnresolvedChecks]);
        }
        static bool ValidCode(string value) => value.Length is > 0 and <= 96 &&
            value.All(c => c is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '.');
    }
}

internal sealed partial class CliJsonPresenter
{
    internal void PrintProfileInspection(string command, string outcome, CliProfileInspection? result) =>
        Write(command, outcome, result, [], CliOutputJsonContext.Default.CliEnvelopeCliProfileInspection);
}

internal sealed partial class CliTextPresenter
{
    internal void PrintProfileInspection(string outcome, CliProfileInspection? result)
    {
        _output.WriteLine(outcome);
        if (result is null) return;
        _output.WriteLine($"Application {result.ApplicationId} in {result.Environment}");
        _output.WriteLine($"Applied generation {result.AppliedGeneration?.ToString() ?? "none"}; desired generation {result.DesiredGeneration?.ToString() ?? "none"}{(result.Pending ? " (pending)" : "")}");
        if (result.AssignmentBasis is { } basis)
            _output.WriteLine($"Current and proposed use the {basis} manifest (revision {(basis == "applied" ? result.AppliedRevision : result.DesiredRevision)}).");
        foreach (var component in result.Components)
        {
            _output.WriteLine(component.Component);
            if (component.Applied is { } applied) PrintState("Applied", applied, null, []);
            else _output.WriteLine("  Applied: absent");
            if (component.Desired is { } desired) PrintState("Desired", desired, null, []);
            else _output.WriteLine("  Desired: absent");
            if (component.Current is { } current) PrintState("Current", current, component.CurrentAction, component.ChangedDocuments);
            else _output.WriteLine("  Current and proposed: outside the analysis manifest");
            if (component.Proposed is { } proposed) PrintState("Proposed", proposed, component.ProposedAction, component.ProposedDocuments);
        }
    }

    private void PrintState(string label, CliProfileInspectionState state, string? action, string[] documents)
    {
        _output.WriteLine(action is null ? $"  {label}" : $"  {label} ({action})");
        foreach (var choice in state.Selections)
        {
            var selection = choice.Disabled ? "disabled" : $"{choice.Variant ?? "unnamed"} (revision {choice.Revision})";
            _output.WriteLine($"    {choice.ProfileId} {selection} from {choice.Scope}{(choice.Winning ? "" : " (shadowed)")}");
        }
        if (documents.Length > 0) _output.WriteLine($"    Changed documents: {string.Join(", ", documents)}");
        foreach (var diagnostic in state.Diagnostics)
            _output.WriteLine(diagnostic.Document is { } document ? $"    {diagnostic.Code} ({document})" : $"    {diagnostic.Code}");
        foreach (var unresolved in state.UnresolvedChecks) _output.WriteLine($"    Unresolved: {unresolved}");
    }
}
