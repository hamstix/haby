using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    public override Task<InspectProfilesReply> InspectProfiles(InspectProfilesRequest request, ServerCallContext context) =>
        SafeProfileOperation(async () =>
        {
            EnvironmentId environment;
            ApplicationId application;
            ProfileInspectionEdit? edit = null;
            try
            {
                environment = EnvironmentId.Create(request.Environment);
                application = ApplicationId.Create(request.ApplicationId);
                if (request.Edit is { } change)
                {
                    var component = change.ComponentRef.Length == 0 ? null : ManifestLocalId.Create(change.ComponentRef);
                    var profile = ProfileId.Create(change.ProfileId);
                    ProfileDecision? decision = change.ChoiceCase switch
                    {
                        ProfilePreviewEdit.ChoiceOneofCase.Variant => new ProfileDecision.SelectVariant(profile, ProfileVariantName.Create(change.Variant)),
                        ProfilePreviewEdit.ChoiceOneofCase.Disable when change.Disable => new ProfileDecision.Disable(profile),
                        ProfilePreviewEdit.ChoiceOneofCase.Inherit when change.Inherit => null,
                        _ => throw new ArgumentException("Profile preview requires an edit.")
                    };
                    edit = new(profile, component, decision);
                }
            }
            catch (ArgumentException) { return new() { Status = InspectProfilesStatus.InvalidRequest }; }

            ProfileInspectionResult result;
            try { result = await profileInspection.InspectAsync(environment, application, edit, context.CancellationToken); }
            catch (InvalidDataException) { return new() { Status = InspectProfilesStatus.InputUnavailable }; }
            var reply = new InspectProfilesReply
            {
                Environment = environment.Value,
                ApplicationId = application.Value,
                Status = result.Status switch
                {
                    ProfileInspectionStatus.Found => InspectProfilesStatus.Found,
                    ProfileInspectionStatus.NoBaseline => InspectProfilesStatus.NoBaseline,
                    ProfileInspectionStatus.ComponentNotFound => InspectProfilesStatus.ComponentNotFound,
                    ProfileInspectionStatus.VariantNotFound => InspectProfilesStatus.VariantNotFound,
                    _ => throw new InvalidOperationException("Unknown Profile inspection status.")
                }
            };
            if (result.AppliedGeneration is { } applied) reply.AppliedGeneration = applied;
            if (result.DesiredGeneration is { } desired) reply.DesiredGeneration = desired;
            if (result.AppliedRevision is { } appliedRevision) reply.AppliedRevision = appliedRevision;
            if (result.DesiredRevision is { } desiredRevision) reply.DesiredRevision = desiredRevision;
            reply.Pending = result.Pending;
            foreach (var component in result.Components ?? [])
            {
                var item = new ProfileComponentInspection
                {
                    Component = component.Component.Value,
                    Applied = component.Applied is null ? null : InspectionState(component.Applied),
                    Desired = component.Desired is null ? null : InspectionState(component.Desired),
                    Current = component.Current is null ? null : InspectionState(component.Current),
                    Proposed = component.Proposed is null ? null : InspectionState(component.Proposed),
                    CurrentAction = component.CurrentAction is { } current ? InspectionAction(current) : "",
                    ProposedAction = component.ProposedAction is { } proposed ? InspectionAction(proposed) : ""
                };
                item.ChangedDocuments.AddRange(component.ChangedDocuments);
                item.ProposedDocuments.AddRange(component.ProposedDocuments);
                reply.Components.Add(item);
            }
            return reply.CalculateSize() <= 2 * 1024 * 1024 ? reply : new() { Status = InspectProfilesStatus.InputUnavailable };
        }, context.CancellationToken);

    private static string InspectionAction(ProfileInspectionAction action) => action.ToString().ToLowerInvariant();

    private static Haby.Operator.Contracts.ProfileInspectionSelection InspectionSelection(Haby.Application.ProfileInspectionSelection selection)
    {
        var row = new Haby.Operator.Contracts.ProfileInspectionSelection
        {
            ProfileId = selection.Profile.Value,
            Scope = selection.Scope.ToString().ToLowerInvariant(),
            Winning = selection.Winning,
            Disabled = selection.Disabled
        };
        if (selection.Revision is { } revision) row.Revision = revision;
        if (selection.Variant is { } variant) row.Variant = variant.Value;
        return row;
    }

    private static Haby.Operator.Contracts.ProfileInspectionState InspectionState(Haby.Application.ProfileInspectionState state)
    {
        var wire = new Haby.Operator.Contracts.ProfileInspectionState();
        foreach (var selection in state.Selections)
        {
            wire.Selections.Add(InspectionSelection(selection));
        }
        wire.Documents.AddRange(state.Documents);
        foreach (var diagnostic in state.Diagnostics)
        {
            var row = new Haby.Operator.Contracts.ProfileInspectionDiagnostic { Code = diagnostic.Code };
            if (diagnostic.Document is { } document) row.Document = document;
            wire.Diagnostics.Add(row);
        }
        wire.UnresolvedChecks.AddRange(state.UnresolvedChecks);
        return wire;
    }
}
