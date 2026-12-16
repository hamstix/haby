using Google.Protobuf;
using Grpc.Core;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using ApplicationId = Haby.Domain.ApplicationId;

namespace Haby.Operator.Host;

internal sealed partial class DeveloperConfigurationDeliveryService(IDeveloperAccessStore developerAccess,
    IDeveloperConfigurationStore developerConfiguration, ConfigurationDeliveryMaterializer materializer,
    [Microsoft.Extensions.DependencyInjection.FromKeyedServices("developer")] RuntimeDeliveryLifetime developerLifetime,
    TimeProvider clock, ILogger<DeveloperConfigurationDeliveryService> logger) : DeveloperConfigurationDelivery.DeveloperConfigurationDeliveryBase
{
    private const int MaxDeveloperResponseBytes = 8 * 1024 * 1024;

    public override async Task<PullDeveloperConfigurationReply> PullDeveloper(PullDeveloperConfigurationRequest request, ServerCallContext context)
    {
        DeveloperAccessGrant? access = null;
        ApplicationId? application = null;
        long? generation = null;
        var outcome = StatusCode.Unknown;
        var documents = new List<(DeveloperConfigurationDocument Entry, ConfigurationDeliveryResult Delivery)>();
        try
        {
            var headers = context.RequestHeaders.Where(h => h.Key == "authorization").Take(2).ToArray();
            if (headers.Length != 1 || headers[0].IsBinary || !ConfigurationDeliveryService.ValidRuntimeHeader(headers[0].Value) ||
                !DeveloperCredential.TryIdentify(headers[0].Value[7..], out _))
                throw new RpcException(new(StatusCode.Unauthenticated, "Developer credential required."));
            var credential = headers[0].Value[7..];
            using var lease = developerLifetime.Enter();
            if (lease is null) throw new RpcException(new(StatusCode.ResourceExhausted, "Developer delivery is busy."));
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(developerLifetime.Options.RequestTimeoutSeconds), clock);
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken, deadline.Token);
            var token = lifetime.Token;

            var environment = EnvironmentId.Create(request.Environment);
            access = await developerAccess.AuthorizeAsync(credential, environment, token);
            if (access is null) throw DeveloperDenied();
            application = ApplicationId.Create(request.Application);
            if (request.Documents.Count is < 1 or > 32) throw new ArgumentException();
            var selected = request.Documents.Select(d => new DeveloperDocumentTarget(ManifestLocalId.Create(d.Component), ManifestLocalId.Create(d.Document))).ToArray();
            if (selected.Distinct().Count() != selected.Length) throw new ArgumentException();

            var snapshot = await developerConfiguration.ReadAsync(access, application, selected, token);
            if (snapshot is null) throw DeveloperUnavailable();
            generation = snapshot.Target.Generation.Value;
            var reply = new PullDeveloperConfigurationReply { DeploymentId = snapshot.Target.Deployment.ToString(), Generation = generation.Value };
            var size = reply.CalculateSize();
            foreach (var artifact in snapshot.Documents)
            {
                var delivered = await materializer.ExecuteAsync(artifact, token);
                if (delivered.Status != ConfigurationDeliveryStatus.Delivered)
                {
                    delivered.Dispose();
                    throw delivered.Status switch
                    {
                        ConfigurationDeliveryStatus.Denied => DeveloperDenied(),
                        ConfigurationDeliveryStatus.StorageUnavailable => new RpcException(new(StatusCode.Unavailable, "Developer delivery is unavailable.")),
                        ConfigurationDeliveryStatus.LimitExceeded => DeveloperLimit(),
                        _ => DeveloperUnavailable()
                    };
                }
                var metadata = artifact.Revision.Metadata;
                var entry = new DeveloperConfigurationDocument
                {
                    Selection = new() { Component = metadata.Target.Component.Value, Document = metadata.Target.Document.Value },
                    RevisionId = metadata.Id.ToString()
                };
                documents.Add((entry, delivered));
                size += delivered.Json.Length + entry.CalculateSize() + 16;
                if (size > MaxDeveloperResponseBytes) throw DeveloperLimit();
            }

            // Resolution consults live Provider and secret authority outside the selection snapshot.
            // Never send a batch after its Applied selection or developer grant has changed.
            switch (await developerConfiguration.ConfirmAsync(access, snapshot.Target, token))
            {
                case DeveloperSnapshotStatus.Current: break;
                case DeveloperSnapshotStatus.AccessDenied: throw DeveloperDenied();
                default: throw DeveloperUnavailable();
            }
            foreach (var (entry, delivered) in documents)
            {
                token.ThrowIfCancellationRequested();
                entry.Json = ByteString.CopyFrom(delivered.Json.Span);
                reply.Documents.Add(entry);
            }
            outcome = StatusCode.OK;
            return reply;
        }
        catch (RpcException error) { outcome = error.StatusCode; throw; }
        catch (ArgumentException) { outcome = StatusCode.InvalidArgument; throw new RpcException(new(outcome, "Invalid developer pull request.")); }
        catch (ConfigurationDocumentLimitException) { outcome = StatusCode.ResourceExhausted; throw DeveloperLimit(); }
        catch (OperationCanceledException)
        {
            outcome = context.CancellationToken.IsCancellationRequested ? StatusCode.Cancelled : StatusCode.DeadlineExceeded;
            throw new RpcException(new(outcome, "Developer delivery request ended."));
        }
        catch (Exception)
        {
            outcome = StatusCode.Unavailable;
            throw new RpcException(new(outcome, "Developer delivery is unavailable."));
        }
        finally
        {
            foreach (var document in documents) document.Delivery.Dispose();
            if (access is not null)
                LogDeveloperPull(logger, access.Id, access.EnvironmentKey.Value, application?.Value, generation, outcome);
        }
    }

    private static RpcException DeveloperDenied() => new(new(StatusCode.PermissionDenied, "Developer configuration access denied."));
    private static RpcException DeveloperUnavailable() => new(new(StatusCode.FailedPrecondition, "Requested Applied configuration is unavailable."));
    private static RpcException DeveloperLimit() => new(new(StatusCode.ResourceExhausted, "Developer delivery limit exceeded."));

    [LoggerMessage(EventId = 408, Level = LogLevel.Information,
        Message = "Developer configuration pull grant {GrantId}, environment {Environment}, application {Application}, generation {Generation}, outcome {Outcome}")]
    private static partial void LogDeveloperPull(ILogger logger, Guid grantId, string environment, string? application, long? generation, StatusCode outcome);
}
