using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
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
