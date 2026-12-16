using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using ApplicationId = Haby.Domain.ApplicationId;
using CoreOrigin = Haby.Application.ApplicationParameterOrigin;
using CoreStatus = Haby.Application.ApplicationParameterStatus;
using WireLayer = Haby.Operator.Contracts.ApplicationParameterLayer;
using WireOrigin = Haby.Operator.Contracts.ApplicationParameterOrigin;
using WireStatus = Haby.Operator.Contracts.ApplicationParameterStatus;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    public override Task<ApplicationParameterInspectionReply> ListApplicationParameters(ApplicationParameterListRequest request, ServerCallContext context) =>
        InspectParameters(request, null, context.CancellationToken);

    public override Task<ApplicationParameterInspectionReply> GetApplicationParameter(ApplicationParameterGetRequest request, ServerCallContext context) =>
        InspectParameters(request.Selection, request.Parameter, context.CancellationToken);

    public override Task<ApplicationParameterWriteReply> SetApplicationParameter(ApplicationParameterSetRequest request, ServerCallContext context) =>
        ChangeParameters(request.Context, () => new ApplicationParameterMutation.Apply(
            new Dictionary<ApplicationParameterKey, ConfigurationValue>
            {
                [new(ReadComponent(request.HasComponent ? request.Component : null), ManifestLocalId.Create(request.Parameter))] =
                    ApplicationParameterAssignmentCodec.DecodeLiteral(request.ValueJson.Memory)
            }), context.CancellationToken);

    public override Task<ApplicationParameterWriteReply> ResetApplicationParameter(ApplicationParameterResetRequest request, ServerCallContext context) =>
        ChangeParameters(request.Context, () => new ApplicationParameterMutation.Reset(
            new(ReadComponent(request.HasComponent ? request.Component : null), ManifestLocalId.Create(request.Parameter))), context.CancellationToken);

    public override Task<ApplicationParameterWriteReply> ApplyApplicationParameters(ApplicationParameterApplyRequest request, ServerCallContext context) =>
        ChangeParameters(request.Context, () => new ApplicationParameterMutation.Apply(
            ApplicationParameterAssignmentCodec.Decode(request.AssignmentsJson.Memory)), context.CancellationToken);

    private Task<ApplicationParameterInspectionReply> InspectParameters(ApplicationParameterListRequest? request, string? parameter,
        CancellationToken token) => SafeParameterOperation(async () =>
    {
        (EnvironmentId Environment, ApplicationId Application, ApplicationVersion Version) scope;
        ManifestLocalId? component;
        ManifestLocalId? key;
        try
        {
            scope = ReadScope(request?.Scope);
            component = ReadComponent(request!.HasComponent ? request.Component : null);
            key = parameter is null ? null : ManifestLocalId.Create(parameter);
        }
        catch (ArgumentException) { return new() { Status = WireStatus.InvalidRequest }; }

        var result = await parameters.InspectAsync(scope.Environment, scope.Application, scope.Version, component, key, token);
        var reply = new ApplicationParameterInspectionReply { Status = ParameterStatus(result.Status) };
        if (result.Revision is { } revision)
        {
            reply.Revision = ParameterRevision(revision);
            reply.Scope = request!.Scope.Clone();
            if (component is not null) reply.Component = component.Value;
        }
        if (result.Token is { } current) reply.Assignment = ParameterVersion(current, result.Audit!);
        if (result.Components is { } components) reply.Components.AddRange(components.Select(item => item.Value));
        if (result.Parameters is { } inspected) reply.Parameters.AddRange(inspected.Select(ParameterInspection));
        return reply.CalculateSize() <= 2097152 ? reply : new() { Status = WireStatus.InputTooLarge };
    }, token);

    private Task<ApplicationParameterWriteReply> ChangeParameters(ApplicationParameterWriteContext? request,
        Func<ApplicationParameterMutation> read, CancellationToken token) => SafeParameterOperation(async () =>
    {
        (EnvironmentId Environment, ApplicationId Application, ApplicationVersion Version) scope;
        AssignmentPrecondition precondition;
        ApplicationParameterMutation mutation;
        try
        {
            scope = ReadScope(request?.Scope);
            precondition = request!.PreconditionCase switch
            {
                ApplicationParameterWriteContext.PreconditionOneofCase.ExpectedAbsence when request.ExpectedAbsence =>
                    new AssignmentPrecondition.ExpectedAbsence(),
                ApplicationParameterWriteContext.PreconditionOneofCase.ExpectedConcurrencyToken =>
                    new AssignmentPrecondition.ExpectedConcurrencyToken(AssignmentToken.Parse(request.ExpectedConcurrencyToken)),
                _ => throw new ArgumentException("Expected a parameter write precondition.")
            };
            token.ThrowIfCancellationRequested();
            mutation = read();
        }
        catch (ConfigurationDocumentLimitException) { return new() { Status = WireStatus.InputTooLarge }; }
        catch (Exception error) when (error is JsonException or ArgumentException or FormatException or InvalidDataException or InvalidOperationException)
        { return new() { Status = WireStatus.InvalidRequest }; }

        var result = await parameters.ChangeAsync(scope.Environment, scope.Application, scope.Version, mutation, precondition, Actor, token);
        var reply = new ApplicationParameterWriteReply { Status = ParameterStatus(result.Status) };
        if (result.Status is CoreStatus.Created or CoreStatus.Updated or CoreStatus.Unchanged)
            reply.Scope = request!.Scope.Clone();
        if (result.Token is { } current) reply.Assignment = ParameterVersion(current, result.Audit!);
        return reply;
    }, token);

    private static ApplicationParameterInspection ParameterInspection(ResolvedApplicationParameter value)
    {
        var item = new ApplicationParameterInspection { Parameter = value.Parameter.Value, Declared = value.IsDeclared };
        foreach (var layer in value.Layers)
        {
            var wire = new WireLayer
            {
                Origin = layer.Origin switch
                {
                    CoreOrigin.ApplicationDefault => WireOrigin.ApplicationDefault,
                    CoreOrigin.ComponentDefault => WireOrigin.ComponentDefault,
                    CoreOrigin.ApplicationAssignment => WireOrigin.ApplicationAssignment,
                    CoreOrigin.ComponentAssignment => WireOrigin.ComponentAssignment,
                    _ => throw new InvalidDataException("Unknown parameter origin.")
                },
                Compatible = layer.IsCompatible
            };
            if (layer.Value is { } literal)
                wire.ValueJson = ByteString.CopyFromUtf8(ConfigurationJson.Serialize(literal).Json
                    ?? throw new InvalidDataException("Invalid parameter value."));
            item.Layers.Add(wire);
        }
        if (value.Effective is not null) item.EffectiveLayer = item.Layers.Count - 1;
        return item;
    }

    private static ApplicationParameterAssignmentVersion ParameterVersion(AssignmentToken token, AssignmentAudit audit) => new()
    {
        ConcurrencyToken = token.ToString(),
        Actor = audit.TechnicalActorId,
        ChangedAtUtc = audit.ChangedAtUtc.ToString("O", System.Globalization.CultureInfo.InvariantCulture),
        CheckedRevision = ParameterRevision(audit.CheckedRevision ?? throw new InvalidDataException("Assignment revision unavailable."))
    };

    private static RevisionReference ParameterRevision(ManifestRevisionRef revision) => new()
    {
        ApplicationRecordId = revision.ApplicationRecordId.ToString(),
        RevisionNumber = revision.RevisionNumber.Value
    };

    private static (EnvironmentId, ApplicationId, ApplicationVersion) ReadScope(ApplicationParameterScope? request) =>
        request is not null ? (EnvironmentId.Create(request.Environment), ApplicationId.Create(request.ApplicationId),
            ApplicationVersion.Create(request.ApplicationVersion)) : throw new ArgumentException("A parameter scope is required.");

    private static ManifestLocalId? ReadComponent(string? value) => value is not null ? ManifestLocalId.Create(value) : null;

    private static WireStatus ParameterStatus(CoreStatus status) => status switch
    {
        CoreStatus.Found => WireStatus.Found,
        CoreStatus.Created => WireStatus.Created,
        CoreStatus.Updated => WireStatus.Updated,
        CoreStatus.Unchanged => WireStatus.Unchanged,
        CoreStatus.Conflict => WireStatus.Conflict,
        CoreStatus.InvalidRequest => WireStatus.InvalidRequest,
        CoreStatus.InvalidValue => WireStatus.InvalidValue,
        CoreStatus.InputTooLarge => WireStatus.InputTooLarge,
        CoreStatus.EnvironmentNotFound => WireStatus.EnvironmentNotFound,
        CoreStatus.RevisionNotFound => WireStatus.RevisionNotFound,
        CoreStatus.ComponentNotFound => WireStatus.ComponentNotFound,
        CoreStatus.ParameterNotFound => WireStatus.ParameterNotFound,
        _ => throw new InvalidDataException("Unknown parameter status.")
    };

    private static async Task<T> SafeParameterOperation<T>(Func<ValueTask<T>> action, CancellationToken token)
    {
        try { return await action(); }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
        catch (Exception) { throw new RpcException(new(StatusCode.Unavailable, "Application parameter storage is unavailable.")); }
    }
}
