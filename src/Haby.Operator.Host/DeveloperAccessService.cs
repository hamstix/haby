using System.Globalization;
using Grpc.Core;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;

namespace Haby.Operator.Host;

public sealed partial class ManifestOperatorService
{
    public override async Task<DeveloperAccessReply> CreateDeveloperAccess(CreateDeveloperAccessRequest request, ServerCallContext context)
    {
        try
        {
            var environment = EnvironmentId.Create(request.Environment);
            if (!DateTimeOffset.TryParseExact(request.ExpiresAtUtc, "O", CultureInfo.InvariantCulture, DateTimeStyles.None, out var expiry) ||
                expiry.Offset != TimeSpan.Zero) throw new ArgumentException();
            var issued = await developerAccess.CreateAsync(environment, Actor, expiry, context.CancellationToken);
            return issued is null ? new() : new() { Grant = DeveloperMetadata(issued.Grant), Credential = issued.Credential };
        }
        catch (ArgumentException) { throw new RpcException(new(StatusCode.InvalidArgument, "Invalid developer access request.")); }
        catch (OperationCanceledException) { throw new RpcException(new(StatusCode.Cancelled, "Developer access canceled.")); }
        catch (Exception) { throw new RpcException(new(StatusCode.Unavailable, "Developer access storage unavailable; issuance outcome may be uncertain.")); }
    }

    public override async Task<DeveloperAccessReply> RevokeDeveloperAccess(RevokeDeveloperAccessRequest request, ServerCallContext context)
    {
        if (!Guid.TryParseExact(request.GrantId, "D", out var id) || id == Guid.Empty)
            throw new RpcException(new(StatusCode.InvalidArgument, "Invalid developer grant identity."));
        try
        {
            var revoked = await developerAccess.RevokeAsync(id, Actor, context.CancellationToken);
            return revoked is null ? new() : new() { Grant = DeveloperMetadata(revoked) };
        }
        catch (OperationCanceledException) { throw new RpcException(new(StatusCode.Cancelled, "Developer access canceled.")); }
        catch (Exception) { throw new RpcException(new(StatusCode.Unavailable, "Developer access storage unavailable.")); }
    }

    private static DeveloperAccessMetadata DeveloperMetadata(DeveloperAccessGrant grant)
    {
        var reply = new DeveloperAccessMetadata
        {
            GrantId = grant.Id.ToString(),
            Environment = grant.EnvironmentKey.Value,
            Actor = grant.Actor,
            CreatedAtUtc = grant.CreatedAt.ToString("O", CultureInfo.InvariantCulture),
            ExpiresAtUtc = grant.ExpiresAt.ToString("O", CultureInfo.InvariantCulture)
        };
        if (grant.RevokedAt is { } revoked)
        {
            reply.RevokedAtUtc = revoked.ToString("O", CultureInfo.InvariantCulture);
            reply.RevokedBy = grant.RevokedBy!;
        }
        return reply;
    }
}
