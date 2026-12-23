using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    public override async Task<ApplicationTargetReply> ResolveApplicationTarget(ApplicationTargetRequest request, ServerCallContext context)
    {
        var token = context.CancellationToken;
        token.ThrowIfCancellationRequested();
        _ = Actor;
        if (request.Purpose is not (ApplicationTargetPurpose.ReviewPlans or ApplicationTargetPurpose.ExecuteDesired))
            return new() { Status = ApplicationTargetStatus.InvalidRequest };
        EnvironmentId environment;
        Haby.Domain.ApplicationId application;
        try
        {
            environment = EnvironmentId.Create(request.EnvironmentId);
            application = Haby.Domain.ApplicationId.Create(request.ApplicationId);
        }
        catch (ArgumentException) { return new() { Status = ApplicationTargetStatus.InvalidRequest }; }
        try
        {
            var scope = await deploymentAdmission.ResolveTargetAsync(environment, application,
                request.Purpose == ApplicationTargetPurpose.ReviewPlans, token);
            if (scope is null) return new() { Status = ApplicationTargetStatus.ScopeUnavailable };
            if (scope.Plans.Count > OperatorTargetScope.MaximumChoices) return new() { Status = ApplicationTargetStatus.TooManyPlans };
            var reply = new ApplicationTargetReply
            {
                Status = ApplicationTargetStatus.Found,
                EnvironmentId = environment.Value,
                ApplicationId = application.Value,
                EnvironmentRecordId = scope.Environment.ToString(),
                ApplicationRecordId = scope.Application.ToString()
            };
            if (scope.Desired is { } current)
            {
                reply.Desired = new()
                {
                    DeploymentId = current.Deployment.ToString(),
                    Generation = current.Generation,
                    PlanId = current.Plan.ToString(),
                    RevisionNumber = current.Revision,
                    ApplicationVersion = ApplicationVersion.Create(current.Version).Value
                };
                if (current.Applied is { } applied) reply.Desired.AppliedGeneration = applied;
            }
            reply.Plans.AddRange(scope.Plans.Select(p => new ReviewPlanCandidate
            {
                PlanId = p.Plan.ToString(),
                RevisionNumber = p.Revision,
                ApplicationVersion = ApplicationVersion.Create(p.Version).Value,
                Fingerprint = p.Fingerprint,
                TechnicalActorId = p.Actor,
                CreatedAtUtc = Utc(p.Created),
                ExpiresAtUtc = Utc(p.Expires)
            }));
            return reply;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new() { Status = ApplicationTargetStatus.Unavailable }; }
    }

    public override async Task<DesiredDeploymentLookupReply> LookupDesiredDeployment(DesiredDeploymentLookupRequest request, ServerCallContext context)
    {
        var token = context.CancellationToken;
        token.ThrowIfCancellationRequested();
        _ = Actor; // The existing operator-admin authorization applies to the whole service.
        EnvironmentRecordId environment;
        ApplicationRecordId application;
        try
        {
            environment = EnvironmentRecordId.Parse(request.EnvironmentRecordId);
            application = ApplicationRecordId.Parse(request.ApplicationRecordId);
        }
        catch (ArgumentException) { return new() { Status = DesiredDeploymentLookupStatus.InvalidRequest }; }
        try
        {
            return (await deploymentAdmission.LookupDesiredDeploymentAsync(environment, application, token)) switch
            {
                DesiredDeploymentLookup.Absent => new() { Status = DesiredDeploymentLookupStatus.Absent },
                DesiredDeploymentLookup.Present present => new()
                {
                    Status = DesiredDeploymentLookupStatus.Present,
                    DeploymentId = present.Deployment.ToString(),
                    DesiredGeneration = present.DesiredGeneration.Value
                },
                DesiredDeploymentLookup.ScopeUnavailable => new() { Status = DesiredDeploymentLookupStatus.ScopeUnavailable },
                _ => new() { Status = DesiredDeploymentLookupStatus.Unavailable }
            };
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new() { Status = DesiredDeploymentLookupStatus.Unavailable }; }
    }
}
