using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed partial class CliCommandContext
{
    internal int PrintAssignment(string command, ProfileAssignmentReply reply) => jsonOutput()
        ? jsonPresenter.PrintAssignment(command, reply) : presenter.PrintAssignment(command, reply);
    internal Task<int> ValidateAssignmentAsync(string file, CancellationToken token) => ExecuteAsync(async (client, ct) =>
        PrintAssignment("profile assignment validate", await client.ValidateProfileAssignmentAsync(new()
        { Payload = ByteString.CopyFrom(await CliApplication.ReadEnvelopeAsync(file, ct)) }, ct)), token);

    internal Task<int> GetAssignmentAsync(string? environment, string? application, string? component, CancellationToken token)
    {
        if (component is not null && application is null)
        {
            error.WriteLine("--component requires --application.");
            return Task.FromResult(CliApplication.UsageError);
        }
        return ExecuteSecretAsync(environment, async (client, env, ct) =>
        {
            var target = new ProfileAssignmentTarget
            {
                Kind = component is not null ? "component" : application is not null ? "application" : "environment",
                ApplicationId = application ?? "",
                ComponentRef = component ?? ""
            };
            var reply = await client.GetProfileAssignmentAsync(new() { Environment = env, Target = target }, ct);
            AssignmentPresentation.CheckScope(reply, env, target);
            return PrintAssignment("profile assignment get", reply);
        }, token);
    }
    internal async Task<int> ApplyAssignmentAsync(string? file, string? environment, string? version, bool absent, string? match,
        string? profile, string? variant, string? application, string? component, CancellationToken token)
    {
        if (file is null ? profile is null || variant is null || !ProfilePresentation.ValidProfileId(profile) ||
                !ProfilePresentation.ValidVariant(variant) || application is not null && !ProfilePresentation.ValidProfileId(application) ||
                component is not null && (application is null || !ProfilePresentation.ValidVariant(component)) ||
                !absent && match is null :
            profile is not null || variant is not null || application is not null || component is not null)
        {
            error.WriteLine("Supply a file or choose --profile and --variant with an explicit replacement precondition.");
            return CliApplication.UsageError;
        }
        if (absent && match is not null || match is not null && !AssignmentPresentation.ValidToken(match))
        {
            error.WriteLine("Use exactly one of --if-absent or --if-match with a nonempty UUID token.");
            return CliApplication.UsageError;
        }
        var writeStarted = false;
        var result = await ExecuteSecretAsync(environment, async (client, env, ct) =>
        {
            ByteString payload;
            ProfileAssignmentTarget target;
            if (file is null)
            {
                target = new()
                {
                    Kind = component is not null ? "component" : application is not null ? "application" : "environment",
                    ApplicationId = application ?? "",
                    ComponentRef = component ?? ""
                };
                payload = VariantAssignment(profile!, variant!, target);
            }
            else
            {
                payload = ByteString.CopyFrom(await CliApplication.ReadEnvelopeAsync(file, ct));
                // Obtain the authoritative target for portable file input even with an explicit precondition.
                var validation = await client.ValidateProfileAssignmentAsync(new() { Payload = payload }, ct);
                AssignmentPresentation.Check("profile assignment validate", validation);
                if (validation.Status != ProfileAssignmentStatus.Valid) return PrintAssignment("profile assignment apply", validation);
                target = validation.Target;
            }
            var request = new ApplyProfileAssignmentRequest { Payload = payload, Environment = env };
            if (version is not null) request.ApplicationVersion = version;
            if (absent) request.ExpectedAbsence = true;
            else if (match is not null) request.ExpectedConcurrencyToken = match;
            else
            {
                var current = await client.GetProfileAssignmentAsync(new() { Environment = env, Target = target }, ct);
                AssignmentPresentation.Check("profile assignment get", current);
                AssignmentPresentation.CheckScope(current, env, target);
                if (current.Status == ProfileAssignmentStatus.Found) request.ExpectedConcurrencyToken = current.Assignment.ConcurrencyToken;
                else if (current.Status == ProfileAssignmentStatus.NotFound) request.ExpectedAbsence = true;
                else return PrintAssignment("profile assignment apply", current);
            }
            writeStarted = true;
            try
            {
                var reply = await client.ApplyProfileAssignmentAsync(request, ct);
                AssignmentPresentation.CheckScope(reply, env, target);
                return PrintAssignment("profile assignment apply", reply);
            }
            catch (Exception failure) when (failure is RpcException or HttpRequestException or OperationCanceledException or IOException or InvalidDataException)
            {
                error.WriteLine(CliApplication.SafeError(failure));
                return CliApplication.TransportError;
            }
        }, token);
        if (writeStarted && result == CliApplication.TransportError)
            error.WriteLine("Assignment outcome is uncertain. Read the exact scope with profile assignment get and compare decisions. Equality proves current state, not which request wrote it. Do not blindly resubmit; no automatic retry was performed.");
        return result;
    }

    private static ByteString VariantAssignment(string profile, string variant, ProfileAssignmentTarget target)
    {
        using var buffer = new MemoryStream();
        using (var json = new Utf8JsonWriter(buffer))
        {
            json.WriteStartObject();
            json.WriteString("apiVersion"u8, "haby.dev/v1alpha1"u8);
            json.WriteString("kind"u8, "ConfigurationProfileAssignment"u8);
            json.WriteStartObject("spec"u8);
            json.WriteStartObject("target"u8);
            json.WriteString("kind"u8, target.Kind);
            if (target.ApplicationId.Length > 0) json.WriteString("applicationId"u8, target.ApplicationId);
            if (target.ComponentRef.Length > 0) json.WriteString("componentRef"u8, target.ComponentRef);
            json.WriteEndObject();
            json.WriteStartArray("decisions"u8);
            json.WriteStartObject();
            json.WriteString("kind"u8, "use"u8);
            json.WriteStartObject("profileRef"u8);
            json.WriteString("profileId"u8, profile);
            json.WriteString("variant"u8, variant);
            json.WriteEndObject();
            json.WriteEndObject();
            json.WriteEndArray();
            json.WriteEndObject();
            json.WriteEndObject();
        }
        return ByteString.CopyFrom(buffer.ToArray());
    }
}
