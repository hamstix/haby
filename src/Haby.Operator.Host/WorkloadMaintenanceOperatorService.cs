using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Persistence.PostgreSql;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    public override async Task<Haby.Operator.Contracts.WorkloadMaintenanceReply> MaintainWorkloads(WorkloadMaintenanceRequest request, ServerCallContext context)
    {
        var token = context.CancellationToken;
        token.ThrowIfCancellationRequested();
        var actor = Actor;
        WorkloadMaintenanceSelection selection;
        try
        {
            var kind = request.Action switch
            {
                WorkloadMaintenanceAction.Stop => WorkloadMaintenanceKind.Stop,
                WorkloadMaintenanceAction.Start => WorkloadMaintenanceKind.Start,
                WorkloadMaintenanceAction.Restart => WorkloadMaintenanceKind.Restart,
                WorkloadMaintenanceAction.Scale => WorkloadMaintenanceKind.Scale,
                _ => throw new ArgumentException()
            };
            if (!Guid.TryParseExact(request.RequestId, "D", out var id) || id == Guid.Empty || request.HasExpectedGeneration && request.ExpectedGeneration <= 0 ||
                request.HasStopReference && kind != WorkloadMaintenanceKind.Start ||
                kind == WorkloadMaintenanceKind.Start && request.HasStopReference != request.HasExpectedGeneration ||
                (kind == WorkloadMaintenanceKind.Scale) != request.HasReplicas || request.HasReplicas && request.Replicas is < 0 or > 10000)
                throw new ArgumentException();
            Guid? stop = request.HasStopReference && Guid.TryParseExact(request.StopReference, "D", out var value) && value != Guid.Empty ? value : null;
            if (request.HasStopReference && stop is null) throw new ArgumentException();
            selection = new(EnvironmentId.Create(request.Environment), ApplicationId.Create(request.ApplicationId),
                request.Component.Length == 0 ? null : ManifestLocalId.Create(request.Component), request.Workload.Length == 0 ? null : ManifestLocalId.Create(request.Workload),
                kind, id, stop, request.HasExpectedGeneration ? request.ExpectedGeneration : null, request.HasReplicas ? request.Replicas : null);
        }
        catch (ArgumentException) { return new() { Status = "invalid-request" }; }
        try
        {
            var service = httpContext.HttpContext!.RequestServices.GetRequiredService<InternalDurableActions>();
            var result = await service.MaintainWorkloadsAsync(selection, actor, token);
            var reply = new Haby.Operator.Contracts.WorkloadMaintenanceReply { RequestId = result.Request.ToString("D"), Status = result.Status };
            if (result.Deployment is { } deployment) reply.DeploymentId = deployment.ToString("D");
            if (result.Generation is { } generation) reply.Generation = generation;
            foreach (var member in result.Members ?? [])
            {
                var item = new WorkloadMaintenanceMember { Component = member.Component, Workload = member.Workload, State = member.State, Code = member.Code };
                if (member.StopReference is { } reference) item.StopReference = reference.ToString("D");
                if (member.SavedReplicas is { } replicas) item.SavedReplicas = replicas;
                reply.Members.Add(item);
            }
            return reply;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { return new() { RequestId = selection.Request.ToString("D"), Status = "unavailable" }; }
    }
}
