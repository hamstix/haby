using Google.Protobuf;
using Grpc.Core;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed partial class CliCommandContext
{
    internal Task<int> InspectParametersAsync(string? environment, string application, string version, string? component,
        string? parameter, CancellationToken token) => ExecuteSecretAsync(environment, async (client, env, ct) =>
    {
        var request = new ApplicationParameterListRequest { Scope = ParameterScope(env, application, version) };
        if (component is not null) request.Component = component;
        var reply = parameter is null
            ? await client.ListApplicationParametersAsync(request, ct)
            : await client.GetApplicationParameterAsync(new() { Selection = request, Parameter = parameter }, ct);
        var command = parameter is null ? "parameter list" : "parameter get";
        var data = ParameterPresentation.Inspect(reply, request, parameter);
        return PrintParameters(command, reply.Status, data);
    }, token);

    internal async Task<int> ChangeParametersAsync(string command, string? environment, string application, string version,
        string? component, string? parameter, string? file, bool absent, string? match, CancellationToken token)
    {
        if (absent == (match is not null) || match is not null && !AssignmentPresentation.ValidToken(match))
        {
            error.WriteLine("Use exactly one of --if-absent or --if-match with a nonempty UUID token.");
            return CliApplication.UsageError;
        }

        var requested = false;
        var result = await ExecuteSecretAsync(environment, async (client, env, ct) =>
        {
            var request = new ApplicationParameterWriteContext { Scope = ParameterScope(env, application, version) };
            if (absent) request.ExpectedAbsence = true;
            else request.ExpectedConcurrencyToken = match!;
            var payload = file is not null ? ByteString.CopyFrom(await CliApplication.ReadInputFileAsync(file,
                "Parameter file exceeds the client size limit.", ct)) : ByteString.Empty;
            requested = true;
            try
            {
                var reply = command switch
                {
                    "set" => await client.SetApplicationParameterAsync(SetRequest(request, component, parameter!, payload), ct),
                    "reset" => await client.ResetApplicationParameterAsync(ResetRequest(request, component, parameter!), ct),
                    "apply" => await client.ApplyApplicationParametersAsync(new() { Context = request, AssignmentsJson = payload }, ct),
                    _ => throw new InvalidOperationException("Unknown parameter command.")
                };
                return PrintParameters("parameter " + command, reply.Status, ParameterPresentation.Write(reply, request.Scope));
            }
            catch (Exception failure) when (failure is RpcException or HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
            {
                error.WriteLine(CliApplication.SafeError(failure));
                return CliApplication.TransportError;
            }
        }, token);
        if (requested && result == CliApplication.TransportError)
            error.WriteLine("Parameter write outcome is uncertain. Inspect the same scope and its current concurrency token before retrying.");
        return result;
    }

    private int PrintParameters(string command, ApplicationParameterStatus status, CliParameterData? data) =>
        jsonOutput() ? jsonPresenter.PrintParameters(command, status, data) : presenter.PrintParameters(status, data);

    private static ApplicationParameterScope ParameterScope(string environment, string application, string version) =>
        new() { Environment = environment, ApplicationId = application, ApplicationVersion = version };

    private static ApplicationParameterSetRequest SetRequest(ApplicationParameterWriteContext context, string? component,
        string parameter, ByteString value)
    {
        var request = new ApplicationParameterSetRequest { Context = context, Parameter = parameter, ValueJson = value };
        if (component is not null) request.Component = component;
        return request;
    }

    private static ApplicationParameterResetRequest ResetRequest(ApplicationParameterWriteContext context, string? component, string parameter)
    {
        var request = new ApplicationParameterResetRequest { Context = context, Parameter = parameter };
        if (component is not null) request.Component = component;
        return request;
    }
}
