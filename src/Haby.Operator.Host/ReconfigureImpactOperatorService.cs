using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using ApplicationId = Haby.Domain.ApplicationId;
using ImpactAction = Haby.Application.ReconfigureImpactAction;
using WireAction = Haby.Operator.Contracts.ReconfigureImpactAction;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    public override Task<PreviewReconfigureReply> PreviewReconfigure(PreviewReconfigureRequest request, ServerCallContext context) =>
        SafeProfileOperation(async () =>
        {
            ReconfigureImpactSelection selection;
            try
            {
                var applications = request.Applications.Select(ApplicationId.Create).Distinct().ToArray();
                var provider = request.Provider.Length == 0 ? null : ProviderAlias.Create(request.Provider);
                var profile = request.Profile.Length == 0 ? null : ProfileId.Create(request.Profile);
                var selectors = (request.All ? 1 : 0) + (applications.Length != 0 ? 1 : 0) + (provider is null ? 0 : 1) + (profile is null ? 0 : 1);
                if (selectors != 1) return new() { Status = ReconfigureImpactStatus.InvalidRequest };
                selection = new(EnvironmentId.Create(request.Environment), applications, request.All, provider, profile);
            }
            catch (ArgumentException) { return new() { Status = ReconfigureImpactStatus.InvalidRequest }; }
            IReadOnlyList<Haby.Application.ReconfigureApplicationImpact> result;
            try { result = await reconfigureImpact.InspectAsync(selection, context.CancellationToken); }
            catch (InvalidDataException) { return new() { Status = ReconfigureImpactStatus.InputUnavailable }; }
            var reply = new PreviewReconfigureReply { Status = ReconfigureImpactStatus.Found };
            foreach (var application in result)
            {
                var item = new Haby.Operator.Contracts.ReconfigureApplicationImpact
                {
                    ApplicationId = application.Application.Value,
                    DesiredGeneration = application.DesiredGeneration,
                    Action = ImpactWire(application.Action)
                };
                if (application.AppliedGeneration is { } applied) item.AppliedGeneration = applied;
                item.Reasons.AddRange(application.Reasons);
                if (application.Deployment is { } deployment) item.DeploymentId = deployment.ToString();
                if (application.TargetRevision is { } revision) item.TargetRevision = new()
                { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value };
                item.SelectionToken = application.SelectionToken ?? "";
                item.Owners.AddRange(application.Owners.Select(owner => new ReconfigureOwnerExpectation
                {
                    ApplicationId = owner.Application.Value,
                    DeploymentId = owner.Deployment.ToString(),
                    AppliedGeneration = owner.AppliedGeneration,
                    RequiresRefresh = owner.RequiresRefresh
                }));
                foreach (var component in application.Components)
                {
                    var details = new Haby.Operator.Contracts.ReconfigureComponentImpact { Component = component.Component.Value, Action = ImpactWire(component.Action) };
                    details.Documents.AddRange(component.Documents);
                    details.Workloads.AddRange(component.Workloads);
                    details.Reasons.AddRange(component.Reasons);
                    details.AppliedProfiles.AddRange(component.Applied.Select(InspectionSelection));
                    details.CurrentProfiles.AddRange(component.Current.Select(InspectionSelection));
                    item.Components.Add(details);
                }
                reply.Applications.Add(item);
            }
            return reply.CalculateSize() <= 2 * 1024 * 1024 ? reply : new() { Status = ReconfigureImpactStatus.InputUnavailable };
        }, context.CancellationToken);

    private static WireAction ImpactWire(ImpactAction action) => action switch
    {
        ImpactAction.Current => WireAction.Current,
        ImpactAction.Refresh => WireAction.Refresh,
        ImpactAction.Restart => WireAction.Restart,
        ImpactAction.Pending => WireAction.Pending,
        ImpactAction.Blocked => WireAction.Blocked,
        ImpactAction.Unknown => WireAction.Unknown,
        _ => throw new InvalidDataException("Invalid impact action.")
    };
}
