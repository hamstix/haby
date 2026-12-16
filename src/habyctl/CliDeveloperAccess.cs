using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliDeveloperGrant(string GrantId, string Environment, string Permission, string ExpiresAtUtc, string? RevokedAtUtc);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(CliEnvelope<CliDeveloperGrant>))]
internal partial class DeveloperAccessOutputJsonContext : JsonSerializerContext;

internal sealed partial class CliCommandContext
{
    internal async Task<int> CreateDeveloperAccessAsync(string? environment, string? expiry, string? destination, CancellationToken token)
    {
        if (environment is null || destination is null || expiry is null || environment.Any(char.IsControl) ||
            !(expiry.EndsWith('Z') || expiry.EndsWith("+00:00", StringComparison.Ordinal)) ||
            !DateTimeOffset.TryParse(expiry, CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiresAt) ||
            expiresAt.Offset != TimeSpan.Zero || expiresAt <= DateTimeOffset.UtcNow)
        {
            error.WriteLine("Developer access creation requires an Environment, a future UTC expiry and a new private token output file.");
            return CliApplication.UsageError;
        }

        FileStream file;
        try { file = PrivateLocalFile.Create(destination); }
        catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            error.WriteLine("Cannot create a new private credential file. No grant was requested.");
            return CliApplication.UsageError;
        }

        await using (file)
        {
            return await ExecuteAsync(async (client, ct) =>
            {
                Guid? known = null;
                try
                {
                    var reply = await client.CreateDeveloperAccessAsync(new CreateDeveloperAccessRequest
                    { Environment = environment, ExpiresAtUtc = expiresAt.ToString("O", CultureInfo.InvariantCulture) }, ct);
                    if (reply.Grant is null && !reply.HasCredential) return PrintDeveloperAccess("create", null);
                    if (reply.Grant is null) throw new InvalidDataException();
                    var id = DeveloperGrantId(reply.Grant);
                    known = id;
                    if (reply.Grant.Environment != environment || reply.Grant.HasRevokedAtUtc || !reply.HasCredential ||
                        !ValidDeveloperCredential(reply.Credential, id)) throw new InvalidDataException();
                    var bytes = Encoding.ASCII.GetBytes(reply.Credential + "\n");
                    try { await file.WriteAsync(bytes, ct); await file.FlushAsync(ct); file.Flush(flushToDisk: true); }
                    finally { CryptographicOperations.ZeroMemory(bytes); }
                    return PrintDeveloperAccess("create", reply.Grant);
                }
                catch (Exception failure) when (failure is IOException or UnauthorizedAccessException or InvalidDataException or
                    Grpc.Core.RpcException or OperationCanceledException or HttpRequestException)
                {
                    var receipt = known is { } id ? $" Grant: {id:D}." : "";
                    error.WriteLine("Developer credential transfer was not confirmed. Issuance may have succeeded." + receipt);
                    return CliApplication.TransportError;
                }
            }, token);
        }
    }

    internal Task<int> RevokeDeveloperAccessAsync(string? grantId, CancellationToken token)
    {
        if (!Guid.TryParseExact(grantId, "D", out var id) || id == Guid.Empty)
        {
            error.WriteLine("Invalid developer grant ID.");
            return Task.FromResult(CliApplication.UsageError);
        }
        return ExecuteAsync(async (client, ct) =>
        {
            var reply = await client.RevokeDeveloperAccessAsync(new RevokeDeveloperAccessRequest { GrantId = id.ToString("D") }, ct);
            if (reply.HasCredential) throw new InvalidDataException();
            if (reply.Grant is null) return PrintDeveloperAccess("revoke", null);
            if (DeveloperGrantId(reply.Grant) != id || !reply.Grant.HasRevokedAtUtc) throw new InvalidDataException();
            return PrintDeveloperAccess("revoke", reply.Grant);
        }, token);
    }

    private static Guid DeveloperGrantId(DeveloperAccessMetadata grant) =>
        Guid.TryParseExact(grant.GrantId, "D", out var id) && id != Guid.Empty ? id : throw new InvalidDataException();

    private int PrintDeveloperAccess(string command, DeveloperAccessMetadata? grant)
    {
        const string permission = "ConfigurationDeveloperRead";
        CliDeveloperGrant? data = null;
        if (grant is not null)
        {
            if (grant.Environment.Length is < 1 or > 128 || grant.Environment.Any(char.IsControl) ||
                !Utc(grant.ExpiresAtUtc) || grant.HasRevokedAtUtc && !Utc(grant.RevokedAtUtc)) throw new InvalidDataException();
            data = new(DeveloperGrantId(grant).ToString("D"), grant.Environment, permission, grant.ExpiresAtUtc,
                grant.HasRevokedAtUtc ? grant.RevokedAtUtc : null);
        }
        var outcome = data is null ? "notFound" : "ok";
        if (jsonOutput())
            output.WriteLine(JsonSerializer.Serialize(new CliEnvelope<CliDeveloperGrant>(1, "developer access " + command,
                outcome, data, []), DeveloperAccessOutputJsonContext.Default.CliEnvelopeCliDeveloperGrant));
        else
        {
            output.WriteLine("developer access " + command + ": " + outcome);
            if (data is not null)
                output.WriteLine($"grant={data.GrantId}; environment={data.Environment}; permission={data.Permission}; expires={data.ExpiresAtUtc}; revoked={data.RevokedAtUtc ?? "no"}");
        }
        return data is null ? CliApplication.Rejected : CliApplication.Success;

        static bool Utc(string text) => DateTimeOffset.TryParseExact(text, "O", CultureInfo.InvariantCulture,
            DateTimeStyles.None, out var instant) && instant.Offset == TimeSpan.Zero;
    }

    private static bool ValidDeveloperCredential(string credential, Guid grant)
    {
        var prefix = "haby_developer_v1." + grant.ToString("N") + ".";
        return credential.Length == prefix.Length + 64 && credential.StartsWith(prefix, StringComparison.Ordinal) &&
            credential.AsSpan(prefix.Length).IndexOfAnyExcept("0123456789abcdef") < 0;
    }
}
