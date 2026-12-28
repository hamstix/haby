using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Cli;
using Haby.Configuration.Contracts;
using Haby.Operator.Contracts;
using Haby.PostgreSql.IntegrationTests;
using k8s;
using k8s.Models;
using Npgsql;

internal static class StagedAcquisitionCases
{
    private static async Task<JsonDocument> RunOperatorCli(Uri endpoint, string credential, string[] arguments, bool allowObservedWait, CancellationToken token)
    {
        if (endpoint.Scheme != "https" || !endpoint.IsLoopback) throw new InvalidOperationException("Staged CLI endpoint differs.");
        using var output = new StringWriter();
        using var error = new StringWriter();
        var builder = new HabyCliBuilder("habyctl", "Configured staged qualification", new OperatorContext(endpoint, credential))
        { Output = output, Error = error };
        var runtime = builder.MountRegistry(builder.Root).Build();
        var exit = await runtime.RunAsync([.. arguments, "-o", "json"], token);
        if (exit != 0 || error.GetStringBuilder().Length != 0)
        {
            if (allowObservedWait && exit != 0 && error.GetStringBuilder().Length == 0 &&
                arguments is ["deployment", "generation", "wait", ..] &&
                CanReadUnappliedWaitReply(output.GetStringBuilder(), exit))
                return JsonDocument.Parse(output.ToString());
            var submit = arguments is ["deployment", "generation", "submit", ..];
            var stderr = error.GetStringBuilder().Length != 0;
            var refusal = submit && exit != 0 && !stderr ? ClassifySubmitRefusal(output.GetStringBuilder())
                : allowObservedWait && arguments is ["deployment", "generation", "wait", ..]
                    ? (ClassifyWaitRefusal(output.GetStringBuilder(), stderr), "Unavailable")
                    : ("CliRefused", "Unavailable");
            throw new CliRefusedException(refusal);
        }
        var document = JsonDocument.Parse(output.ToString());
        if (allowObservedWait && arguments is ["deployment", "generation", "wait", ..] &&
            document.RootElement.TryGetProperty("outcome"u8, out var outcome) && outcome.ValueEquals("deadline"u8))
        {
            document.Dispose();
            throw new CliRefusedException(("WaitTypedRefusal", "Unavailable"));
        }
        return document;
    }

    internal static bool CanReadUnappliedWaitReply(System.Text.StringBuilder output, int exit)
    {
        var reply = ReadCliOutcome(output, "deployment generation wait", requireUnapplied: true, inspectWait: true);
        return reply.Outcome == "observed" || exit == 3 && reply.BareDeadline;
    }

    private sealed class CliRefusedException((string Category, string Stage) refusal) : Exception("Staged operator CLI refused; output withheld.")
    {
        internal string Category => refusal.Category;
        internal string Stage => refusal.Stage;
    }

    internal static (string Category, string Stage) ClassifySubmitRefusal(System.Text.StringBuilder output)
    {
        var (outcome, stage, _, _) = ReadCliOutcome(output, "deployment generation submit");
        var category = outcome switch
        {
            "cancelled" => "SubmitCanceled",
            "unavailable" => "SubmitUnavailable",
            "stopped" => "SubmitStopped",
            "unsupportedShape" => "SubmitUnsupported",
            _ => "CliRefused"
        };
        return (category, category == "CliRefused" ? "Unavailable" : stage);
    }

    internal static string ClassifyCorrectiveSubmitExit(int exit, string output, string error)
    {
        if (error.Length != 0) return "Stderr Unavailable None";
        if (output.Length == 0) return "NoBody Unavailable None";
        if (output.Length > 1024 * 1024) return "OtherEnvelope Unavailable None";
        var (outcome, stage, _, reason) = ReadCliOutcome(new(output), "deployment generation submit", requireSubmissionData: true);
        var category = (exit, outcome) switch
        {
            (1, "stopped") => "SubmitStopped",
            (1, "notFound") => "SubmitNotFound",
            (1, "unsupportedShape") => "SubmitUnsupported",
            (2, "invalidRequest") => "SubmitInvalidRequest",
            (3, "cancelled") => "SubmitCanceled",
            (3, "unavailable") => "SubmitUnavailable",
            _ => "OtherEnvelope"
        };
        return category == "OtherEnvelope" ? "OtherEnvelope Unavailable None" : $"{category} {stage} {reason}";
    }

    internal static string ClassifyWaitRefusal(System.Text.StringBuilder output, bool stderrPresent)
    {
        if (stderrPresent) return "WaitStderr";
        return ReadCliOutcome(output, "deployment generation wait", requireUnapplied: true, inspectWait: true) switch
        {
            { BareDeadline: true } => "WaitBareDeadline",
            {
                Outcome: "deadline" or "invalidRequest" or "notFound" or "unsupportedShape" or "unknown" or
                "conflict" or "refused" or "canceled" or "unavailable"
            } => "WaitTypedRefusal",
            _ => "WaitEnvelope"
        };
    }

    private static bool IsBareWaitDeadline(JsonElement data) =>
        data.GetProperty("completionReason"u8).GetString() == "not-ready" &&
        !data.GetProperty("currentReady"u8).GetBoolean() && !data.GetProperty("originalRequestReady"u8).GetBoolean() &&
        !data.GetProperty("originalRequestApplied"u8).GetBoolean() && !data.GetProperty("retirementCompleted"u8).GetBoolean() &&
        !data.GetProperty("replayed"u8).GetBoolean() && data.GetProperty("total"u8).GetInt32() == 0 &&
        data.GetProperty("members"u8).GetArrayLength() == 0 &&
        !data.TryGetProperty("stop"u8, out _) && !data.TryGetProperty("submittedId"u8, out _) &&
        !data.TryGetProperty("savedReadyId"u8, out _) && !data.TryGetProperty("appliedGeneration"u8, out _) &&
        !data.TryGetProperty("retirementId"u8, out _);

    private static (string? Outcome, string Stage, bool BareDeadline, string Reason) ReadCliOutcome(System.Text.StringBuilder output,
        string command, bool requireUnapplied = false, bool inspectWait = false, bool requireSubmissionData = false)
    {
        if (output.Length is 0 or > 1024 * 1024) return (null, "Unavailable", false, "None");
        try
        {
            using var document = JsonDocument.Parse(output.ToString());
            var root = document.RootElement;
            if (root.GetProperty("formatVersion"u8).GetInt32() != 1 ||
                root.GetProperty("command"u8).GetString() != command)
                return (null, "Unavailable", false, "None");
            if (requireUnapplied && root.GetProperty("data"u8).GetProperty("currentApplied"u8).GetBoolean())
                return (null, "Unavailable", false, "None");
            if (requireSubmissionData &&
                (!root.TryGetProperty("data"u8, out var submission) || submission.ValueKind != JsonValueKind.Object ||
                 !submission.TryGetProperty("requiresInspection"u8, out var inspection) ||
                 inspection.ValueKind is not (JsonValueKind.True or JsonValueKind.False) ||
                 (submission.TryGetProperty("stage"u8, out var submissionStage) && submissionStage.ValueKind != JsonValueKind.String) ||
                 (submission.TryGetProperty("reason"u8, out var submissionReason) && submissionReason.ValueKind != JsonValueKind.String)))
                return (null, "Unavailable", false, "None");
            var stage = !requireUnapplied && root.TryGetProperty("data"u8, out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("stage"u8, out var typed) && typed.ValueKind == JsonValueKind.String ? typed.GetString() : null;
            var outcome = root.GetProperty("outcome"u8).GetString();
            var reason = command == "deployment generation submit" && root.TryGetProperty("data"u8, out var submitData) &&
                submitData.ValueKind == JsonValueKind.Object && submitData.TryGetProperty("reason"u8, out var typedReason) &&
                typedReason.ValueKind == JsonValueKind.String ? typedReason.GetString() : null;
            var bareDeadline = inspectWait && outcome == "deadline" && IsBareWaitDeadline(root.GetProperty("data"u8));
            return (outcome,
                stage is "Inspection" or "Recovery" or "Documents" or "Identity" or "Publication" or "Deployment" ? stage : "Unavailable",
                bareDeadline, reason switch
                {
                    "cancelled" => "Canceled",
                    "storage-unavailable" => "StorageUnavailable",
                    "input-unavailable" => "InputUnavailable",
                    "execution-not-admitted" => "ExecutionNotAdmitted",
                    "execution-already-released" => "ExecutionReleased",
                    "submission-proof-unavailable" => "SubmissionProofUnavailable",
                    "configuration-incomplete" => "ConfigurationIncomplete",
                    "dispatch-uncertain" => "DispatchUncertain",
                    "api-conflict" => "ApiConflict",
                    "api-access-denied" => "ApiAccessDenied",
                    "owned-state-conflict" => "OwnedStateConflict",
                    "response-unconfirmed" => "ResponseUnconfirmed",
                    null => "None",
                    _ => "Other"
                });
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or KeyNotFoundException or FormatException)
        {
            return (null, "Unavailable", false, "None");
        }
    }

    private sealed class OperatorContext(Uri endpoint, string credential) : ICliContextResolver, ICliCredentialSource
    {
        public ValueTask<CliResolvedContext> ResolveAsync(CliContextSelection selection, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult(new CliResolvedContext(endpoint, "pilot", this, skipTlsCertificateValidation: true));
        }

        public ValueTask<string?> GetCredentialAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            return ValueTask.FromResult<string?>(credential);
        }
    }

    internal static async Task Run(Kubernetes admin, Uri endpoint, string directory, ConfiguredLifecycle lifetime, bool adoption = false)
    {
        var token = lifetime.Functional.Token;
        var hostAddress = IPAddress.Parse((await File.ReadAllTextAsync(Path.Combine(directory, "pod-host-address"), token)).Trim());
        var image = (await File.ReadAllTextAsync(Path.Combine(directory, "consumer-image"), token)).Trim();
        if (image.Length == 0) throw new InvalidDataException("Staged consumer image missing.");
        var ordinaryUpdateImage = !adoption ? ConfiguredDeploymentUpdateTarget.ImageReference(image) : null;
        string? appliedDeploymentUid = null;
        string? appliedBootstrap = null;
        var name = "haby325-" + Guid.NewGuid().ToString("N")[..12];
        using var rootKey = RSA.Create(2048);
        var rootRequest = new CertificateRequest("CN=Haby staged fixture root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        using var root = rootRequest.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow.AddHours(1));
        using var leafKey = RSA.Create(2048);
        var leafRequest = new CertificateRequest("CN=Haby staged fixture delivery", leafKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var san = new SubjectAlternativeNameBuilder();
        san.AddIpAddress(hostAddress);
        san.AddIpAddress(IPAddress.Loopback);
        leafRequest.CertificateExtensions.Add(san.Build());
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, true));
        using var publicLeaf = leafRequest.Create(root, DateTimeOffset.UtcNow.AddMinutes(-2),
            DateTimeOffset.UtcNow.AddMinutes(45), RandomNumberGenerator.GetBytes(16));
        using var leaf = publicLeaf.CopyWithPrivateKey(leafKey);
        var certificate = Path.Combine(directory, name + "-delivery.pfx");
        var pfx = leaf.Export(X509ContentType.Pfx);
        try { await File.WriteAllBytesAsync(certificate, pfx, token); }
        finally { CryptographicOperations.ZeroMemory(pfx); }
        var owned = await admin.CoreV1.CreateNamespaceAsync(new()
        {
            Metadata = new() { Name = name, Labels = new Dictionary<string, string> { ["haby.dev/qualification"] = name } }
        }, cancellationToken: token);
        if (owned.Metadata.Uid is not { Length: > 0 }) throw new InvalidDataException("Staged namespace UID missing.");
        MigrationBaseline? baseline = null;
        var pendingMigration = false;
        var postgres = new PostgreSqlFixture();
        Exception? primary = null;
        var stagedPhase = StagedOperatorPhase.Setup;
        try
        {
            if (adoption)
                baseline = await MigrationBaseline.CreateAsync(admin, name, token);
            await postgres.InitializeAsync();
            var scenario = new PostgreSqlPairImportTests(postgres);
            await scenario.InitializeAsync();
            try
            {
                if (baseline is not null)
                {
                    try { await baseline.WaitUntilReadyAsync(admin, name, token); }
                    catch (TimeoutException)
                    {
                        await ReportMigrationPodAsync(baseline, predecessor: true);
                        throw;
                    }
                }
                await scenario.RunStagedWorkloadAsync(new(endpoint.AbsoluteUri, directory, certificate, root.ExportCertificatePem(),
                    hostAddress.ToString(), name, image, RequireNoWorkloadsAsync, VerifyDeliveryAsync, token)
                {
                    Adoption = adoption,
                    PendingMigrationReadiness = () => pendingMigration = true,
                    ObserveLater = baseline is null ? null : async evidence =>
                    {
                        var target = baseline.Deployment.Metadata.Name;
                        var state = await MigrationLater.CaptureAsync(lifetime, baseline.Deployment, image, evidence,
                            ct => admin.AppsV1.ReadNamespacedDeploymentAsync(target, name, cancellationToken: ct),
                            ct => admin.AppsV1.ListNamespacedReplicaSetAsync(name, labelSelector: "app=" + target,
                                limit: ConfiguredCorrectivePodSnapshot.Limit, cancellationToken: ct),
                            ct => admin.CoreV1.ListNamespacedPodAsync(name, labelSelector: "app=" + target,
                                limit: ConfiguredCorrectivePodSnapshot.Limit, cancellationToken: ct));
                        Console.WriteLine("Q331 migration later " + state);
                    },
                    OperatorCli = !adoption ? RunOperatorCli : null,
                    OrdinaryUpdateImage = ordinaryUpdateImage,
                    StagedPhase = !adoption ? phase => stagedPhase = phase : null,
                    SuccessorTiming = (lifetime.Clock, () => lifetime.Functional.Remaining)
                });
            }
            finally { await scenario.DisposeAsync(); }
            lifetime.Functional.Complete();
            Console.WriteLine(adoption
                ? "PASS mixed direct target adoption, old-to-new rollout, same Deployment UID, authorized delivery and persisted Applied"
                : "PASS staged protected observation, restart, exact Kubernetes submit, authenticated startup, retirement and Applied");
        }
        catch (Exception error)
        {
            primary = error;
            if (!adoption)
            {
                var category = error switch
                {
                    CliRefusedException refused => refused.Category,
                    Xunit.Sdk.XunitException => "Assertion",
                    JsonException or KeyNotFoundException => "ReplyShape",
                    Grpc.Core.RpcException => "Rpc",
                    OperationCanceledException => "Canceled",
                    _ => "Other"
                };
                Console.WriteLine($"Q320 staged failure {stagedPhase} {category}");
                if (stagedPhase is StagedOperatorPhase.InitialSubmit or StagedOperatorPhase.OrdinarySubmit && error is CliRefusedException refusedSubmit)
                    Console.WriteLine("Q320 staged submit-stage " + refusedSubmit.Stage);
            }
            if (baseline is not null && pendingMigration)
                await ReportMigrationPodAsync(baseline, predecessor: false);
            throw;
        }
        finally
        {
            try { await postgres.DisposeAsync(); Console.WriteLine("PASS staged owned catalog cleanup"); }
            catch (Exception error) { throw ConfiguredLifecycle.Combine(primary, [error]); }
        }

        async Task ReportMigrationPodAsync(MigrationBaseline migration, bool predecessor)
        {
            var selector = "app=" + migration.Deployment.Metadata.Name;
            var state = await MigrationPodSnapshot.CaptureAsync(lifetime, migration.Deployment,
                predecessor ? MigrationBaseline.OldImage : image, predecessor,
                ct => admin.AppsV1.ListNamespacedReplicaSetAsync(name, labelSelector: selector,
                    limit: ConfiguredCorrectivePodSnapshot.Limit, cancellationToken: ct),
                ct => admin.CoreV1.ListNamespacedPodAsync(name, labelSelector: selector,
                    limit: ConfiguredCorrectivePodSnapshot.Limit, cancellationToken: ct),
                predecessor ? null : (pod, ct) => admin.CoreV1.ReadNamespacedPodLogAsync(pod.Metadata.Name, name,
                    container: "configured-consumer", previous: true, limitBytes: MigrationPodSnapshot.PreviousLogLimit, cancellationToken: ct),
                predecessor ? null : (pod, ct) => admin.CoreV1.ReadNamespacedPodAsync(pod.Metadata.Name, name, cancellationToken: ct));
            Console.WriteLine(predecessor ? $"Q331 migration pod old {state}" : $"Q331 migration pod initial {state}");
        }

        async Task<RuntimeBootstrap> VerifyDeliveryAsync(GrpcChannel channel, GenerationRequest generation, string expectedPassword, CancellationToken cancellation)
        {
            var deployment = (await admin.AppsV1.ListNamespacedDeploymentAsync(name, cancellationToken: cancellation)).Items.Single();
            if (baseline is not null) await baseline.RequireRetainedAsync(admin, name, deployment, image, cancellation);
            var pod = (await admin.CoreV1.ListNamespacedPodAsync(name, cancellationToken: cancellation)).Items
                .Single(x => x.Metadata.DeletionTimestamp is null);
            var controller = ConfiguredFreshDelivery.Controller(pod.Metadata, "ReplicaSet") ?? throw new InvalidDataException("Staged Pod owner missing.");
            var replicaSet = await admin.AppsV1.ReadNamespacedReplicaSetAsync(controller.Name, name, cancellationToken: cancellation);
            if (!ConfiguredFreshDelivery.HasExactParent(replicaSet, controller, name, deployment.Metadata.Name, deployment.Metadata.Uid))
                throw new InvalidDataException("Staged Pod owner differs from the accepted Deployment.");
            var expectedImage = image;
            if (ordinaryUpdateImage is not null)
            {
                if (appliedDeploymentUid is not null)
                {
                    if (deployment.Metadata.Uid != appliedDeploymentUid)
                        throw new InvalidDataException("Ordinary image update replaced the original Deployment.");
                    expectedImage = ordinaryUpdateImage;
                }
                else
                    appliedDeploymentUid = deployment.Metadata.Uid ?? throw new InvalidDataException("Staged Deployment UID missing.");
            }
            var container = pod.Spec.Containers.Single(x => x.Image == expectedImage);
            var encoded = container.Env.Single(x => x.Name == RuntimeBootstrap.Variable).Value;
            var bootstrap = RuntimeBootstrapCodec.Decode(encoded);
            if (ordinaryUpdateImage is not null)
            {
                if (!bootstrap.Documents.Keys.ToHashSet(StringComparer.Ordinal).SetEquals(["settings", "other"]) ||
                    appliedBootstrap is not null && appliedBootstrap != encoded)
                    throw new InvalidDataException("Staged image update changed the original delivery selection or binding.");
                appliedBootstrap = encoded;
            }
            var audience = pod.Spec.Volumes.Where(x => x.Projected is not null).SelectMany(x => x.Projected.Sources)
                .Select(x => x.ServiceAccountToken).Single(x => x?.Path == "token").Audience;
            var bound = await admin.CoreV1.CreateNamespacedServiceAccountTokenAsync(new Authenticationv1TokenRequest
            {
                Spec = new()
                {
                    Audiences = [audience],
                    ExpirationSeconds = 600,
                    BoundObjectRef = new() { ApiVersion = "v1", Kind = "Pod", Name = pod.Metadata.Name, Uid = pod.Metadata.Uid }
                }
            }, pod.Spec.ServiceAccountName, name, cancellationToken: cancellation);
            var headers = new Metadata { { "authorization", "Bearer " + bound.Status.Token } };
            var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
            var delivered = await delivery.DeliverRuntimeAsync(new()
            {
                BindingId = bootstrap.BindingId,
                RevisionId = bootstrap.Documents["settings"]
            }, headers, cancellationToken: cancellation);
            using var json = JsonDocument.Parse(delivered.Json.Memory);
            var connection = new NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("Connection"u8).GetString());
            if (!string.Equals(connection.Password, expectedPassword, StringComparison.Ordinal) ||
                json.RootElement.GetProperty("Service"u8).GetProperty("credential"u8).GetString() != "synthetic-shared-material")
                throw new InvalidDataException("Staged delivery differs from the original observations.");
            connection.Password = null;
            if (ordinaryUpdateImage is not null)
            {
                var other = await delivery.DeliverRuntimeAsync(new()
                {
                    BindingId = bootstrap.BindingId,
                    RevisionId = bootstrap.Documents["other"]
                }, headers, cancellationToken: cancellation);
                using var second = JsonDocument.Parse(other.Json.Memory);
                if (second.RootElement.ValueKind != JsonValueKind.Object || second.RootElement.EnumerateObject().Any())
                    throw new InvalidDataException("Staged secondary document differs.");
                var processing = json.RootElement.GetProperty("Processing"u8);
                var flags = processing.GetProperty("flags"u8);
                if (processing.EnumerateObject().Count() != 3 || !processing.GetProperty("enabled"u8).GetBoolean() ||
                    processing.GetProperty("batchSize"u8).GetInt32() != 48 || flags.GetArrayLength() != 2 ||
                    flags[0].ValueKind != JsonValueKind.False || flags[1].ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException("Staged delivery differs from the frozen parameter projection.");
            }
            try
            {
                await new ManifestOperator.ManifestOperatorClient(channel).SubmitGenerationAsync(generation, headers, cancellationToken: cancellation);
                throw new InvalidDataException("Runtime delivery credential acquired operator authority.");
            }
            catch (RpcException error) when (error.StatusCode is StatusCode.Unauthenticated or StatusCode.PermissionDenied) { }
            return bootstrap;
        }

        async Task RequireNoWorkloadsAsync(CancellationToken cancellation)
        {
            if (baseline is not null)
            {
                await baseline.RequireUntouchedAsync(admin, name, cancellation);
                return;
            }
            var deployments = await admin.AppsV1.ListNamespacedDeploymentAsync(name, cancellationToken: cancellation);
            var pods = await admin.CoreV1.ListNamespacedPodAsync(name, cancellationToken: cancellation);
            if (deployments.Items.Count != 0 || pods.Items.Count != 0)
                throw new InvalidDataException("Workload dispatched before explicit advance.");
        }
    }
}
