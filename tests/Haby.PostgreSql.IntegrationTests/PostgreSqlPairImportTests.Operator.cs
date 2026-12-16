using System.Diagnostics;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Core.Interceptors;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.AspNetCore.Builder;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Public_operator_import_rehearsal_preserves_tls_identity_history_and_delivery_across_correction_and_restart(bool postCommit)
    {
        var phase = "setup";
        string? assertion = null;
        try
        {
            await RunPublicOperatorImportRehearsal(postCommit, entered =>
            {
                phase = entered;
                assertion = null;
            }, failedAssertion => assertion = failedAssertion);
        }
        catch (Exception failure) when (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1")
        {
            var category = failure switch
            {
                Xunit.Sdk.XunitException => "assertion",
                TimeoutException => "timeout",
                OperationCanceledException => "cancellation",
                RpcException { StatusCode: StatusCode.DeadlineExceeded } => "timeout",
                RpcException { StatusCode: StatusCode.Cancelled } => "cancellation",
                RpcException { StatusCode: StatusCode.Unavailable } or SocketException or AuthenticationException => "transport",
                _ => "unknown"
            };
            var detail = category == "assertion" && assertion is not null ? $" {assertion}" : "";
            Assert.Fail($"HABY-IMPORT-TLS-FAILURE {phase} {category}{detail}");
        }
    }

    private async Task RunPublicOperatorImportRehearsal(bool postCommit, Action<string> enter, Action<string> recordAssertion)
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var before = await Snapshot(pair);
        enter("postgresql-tls");
        var tls = await EnableTls();
        enter("host-certificate");
        using var pgRoot = X509Certificate2.CreateFromPem(await File.ReadAllTextAsync(tls.RootFile));
        using var caKey = RSA.Create(2048);
        using var ca = Root(caKey, "haby-owned-operator-" + Guid.NewGuid().ToString("N"));
        using var publicCa = X509CertificateLoader.LoadCertificate(ca.RawData);
        var (pem, key) = Leaf(ca, true);
        using var certificate = X509Certificate2.CreateFromPem(pem, key);
        var directory = Path.Combine(Path.GetTempPath(), "haby-import-tls-" + Guid.NewGuid().ToString("N"));
        tlsDirectories.Add(Path.GetFullPath(directory)); Directory.CreateDirectory(directory);
        var certificatePath = Path.Combine(directory, "operator.pfx");
        var configPath = Path.Combine(directory, "cli.yaml");
        var inputPath = Path.Combine(directory, "names.json");
        await File.WriteAllBytesAsync(certificatePath, certificate.Export(X509ContentType.Pfx, "test-only"));
        var pairInput = PostgreSqlImportPreparer.Encode(new(pair.Database, pair.Login, pair.Input.Schema));
        await File.WriteAllTextAsync(inputPath, $$$"""
            {"imports":[{"resources":["db","app-login"],"input":{"format":"{{{pairInput.Format}}}","input":{{{pairInput.Json}}}},
            "credential":{"slot":"application-password","inputName":"application-password"}}]}
            """);
        enter("catalog");
        var catalogName = "import_operator_" + Guid.NewGuid().ToString("N"); databases.Add(catalogName);
        await Sql(Control(), $"CREATE DATABASE \"{catalogName}\"");
        var catalog = new NpgsqlConnectionStringBuilder(Control()) { Database = catalogName }.ConnectionString;
        enter("native-setup");
        var native = Environment.GetEnvironmentVariable("HABY_AOT_CLI_PATH");
        var required = Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1";
        if (required) Assert.False(string.IsNullOrWhiteSpace(native), "The hosted rehearsal requires the published Native AOT CLI.");
        var isolated = OperatingSystem.IsLinux() && Environment.GetEnvironmentVariable("HABY_IMPORT_REHEARSAL_ISOLATED_PROFILE") == "1";
        if (required) Assert.True(isolated, "Published CLI TLS rehearsal requires an explicitly isolated Linux qualification profile.");
        var binary = isolated ? native ?? Environment.GetEnvironmentVariable("HABY_IMPORT_REHEARSAL_CLI_PATH") : null;
        if (binary is not null) Assert.True(Path.IsPathFullyQualified(binary) && File.Exists(binary), "Published rehearsal CLI is missing.");
        var transport = isolated ? null : new PostgreSqlProviderTransport(tls.RootFile);
        var lose = new LosePublicImportResponse();
        enter("isolated-trust");
        using var roots = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
        if (isolated) roots.Open(OpenFlags.ReadWrite);
        var ownedRoots = new List<X509Certificate2>();
        try
        {
            // Hosted Linux uses an explicitly disposable profile and stock client trust.
            // Developer runs use explicit test CA trust without editing the user's root store.
            foreach (var root in isolated ? new[] { pgRoot, publicCa } : [])
            {
                Assert.Empty(roots.Certificates.Find(X509FindType.FindByThumbprint, root.Thumbprint, false));
                roots.Add(root); ownedRoots.Add(root);
            }
            enter("provider-registration");
            await SeedPublicImportProvider(catalog, transport);
            var applicationName = "public-import-" + Guid.NewGuid().ToString("N")[..12];
            RevisionReference reference;
            var rejected = Guid.NewGuid().ToString("N");
            string oldPlanId;
            string committedPlanId;
            CommitReply accepted;
            await VerificationLogging();
            enter("host-start");
            await using (var host = await StartPublicImportHost(catalog, certificatePath, transport, lose))
            {
                enter("first-rpc");
                using var channel = PublicImportChannel(host, publicCa, isolated);
                var anonymous = new ManifestOperator.ManifestOperatorClient(channel);
                var missing = new PlanRequest { PlanId = Guid.CreateVersion7().ToString() };
                await OperatorHostIntegrationTests.AuthDenied(async () => await anonymous.GetPlanAsync(missing));
                await OperatorHostIntegrationTests.AuthDenied(async () => await anonymous.CreatePlanAsync(new()));
                var client = OperatorTestCredentials.Client(channel);
                Assert.Equal(PlanningStatus.PlanNotFound, (await client.GetPlanAsync(missing)).Status);
                enter("import-flow");
                var envelope = Declaration(applicationName);
                envelope["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["use"]!["options"]!["sslMode"] = "verify-full";
                var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFrom(PostgreSqlPairPlanningTests.Bytes(envelope)) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
                reference = imported.Created.Revision.Reference;
                var original = await PlanPublic(host, client, rejected);
                oldPlanId = original.Plan.PlanId;
                long? expected = null;
                if (postCommit)
                {
                    var wrong = await client.CommitPlanAsync(new() { PlanId = oldPlanId });
                    Assert.Equal(CommitStatus.Committed, wrong.Status);
                    Assert.Equal(1, wrong.Commit.Generation);
                    await ExecutePublic(host, client, wrong.Commit, success: false);
                    expected = wrong.Commit.Generation;
                }
                var corrected = await PlanPublic(host, client, pair.Password, expected, corrected: true);
                committedPlanId = corrected.Plan.PlanId;
                Assert.NotEqual(oldPlanId, committedPlanId);
                lose.PlanId = committedPlanId;
                if (binary is null)
                    Assert.Equal(StatusCode.Unavailable, (await Assert.ThrowsAsync<RpcException>(
                        async () => await client.CommitPlanAsync(new() { PlanId = committedPlanId }))).StatusCode);
                else
                    Assert.True(string.IsNullOrWhiteSpace(await RunCli(host, ["plan", "commit", committedPlanId], null, 3)),
                        "Lost native Commit response unexpectedly contained output.");
                Assert.True(lose.Thrown);
                accepted = await client.CommitPlanAsync(new() { PlanId = committedPlanId });
                Assert.Equal(CommitStatus.Committed, accepted.Status);
                Assert.Equal(postCommit ? 2 : 1, accepted.Commit.Generation);
            }
            enter("host-start");
            await using (var host = await StartPublicImportHost(catalog, certificatePath, transport))
            {
                enter("first-rpc");
                using var channel = PublicImportChannel(host, publicCa, isolated);
                var client = OperatorTestCredentials.Client(channel);
                Assert.Equal(reference, (await client.GetPlanAsync(new() { PlanId = oldPlanId })).Plan.Reference);
                enter("import-flow");
                if (binary is not null)
                    using (await Cli(host, ["plan", "commit", committedPlanId], null, 0)) { }
                var commit = await client.CommitPlanAsync(new() { PlanId = committedPlanId });
                Assert.Equal(accepted.Commit, commit.Commit);
                await ExecutePublic(host, client, commit.Commit, success: true);
                if (postCommit)
                {
                    var inert = await client.CommitPlanAsync(new() { PlanId = oldPlanId });
                    Assert.Equal(1, inert.Commit.Generation);
                    Assert.Equal(commit.Commit.DeploymentId, inert.Commit.DeploymentId);
                    var superseded = new GenerationRequest { DeploymentId = inert.Commit.DeploymentId, Generation = inert.Commit.Generation };
                    Assert.Equal(GenerationExecutionStatus.NotFound, (await client.ExecuteGenerationAsync(superseded)).Status);
                    var old = await client.GetGenerationAsync(superseded);
                    Assert.Equal(CommitStatus.Found, old.Status);
                    Assert.Equal(commit.Commit.Generation, old.Progress.DesiredGeneration);
                    Assert.Equal(commit.Commit.Generation, old.Progress.SupersededByGeneration);
                }
                var unchanged = DirectImportPlan(reference, pair);
                unchanged.Precondition = PlanningPrecondition.ExpectedGeneration;
                unchanged.ExpectedGeneration = commit.Commit.Generation;
                try { Assert.NotEqual(PlanningStatus.Planned, (await client.CreatePlanAsync(unchanged)).Status); }
                finally { unchanged.Acquisitions.ProtectedInputs.Clear(); }
                var selection = new ConfigurationDocumentRequest { Environment = "pilot", ApplicationId = applicationName, ComponentId = "worker", DocumentId = "settings", Generation = commit.Commit.Generation };
                var document = await client.MaterializeConfigurationAsync(selection);
                Assert.Equal(Haby.Operator.Contracts.ConfigurationDocumentStatus.Created, document.Status);
                var access = await client.CreateConfigurationAccessAsync(new() { Selector = selection });
                Assert.Equal(ConfigurationAccessStatus.Created, access.Status);
                var delivered = await new ConfigurationDelivery.ConfigurationDeliveryClient(channel).DeliverAsync(new() { RevisionId = document.Artifact.RevisionId },
                    new Metadata { { "authorization", "Bearer " + access.Credential } });
                using var json = JsonDocument.Parse(delivered.Json.Memory);
                var connection = new NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("Connection"u8).GetString()) { Pooling = false };
                try
                {
                    Assert.Equal(SslMode.VerifyFull, connection.SslMode);
                    if (!isolated) connection.RootCertificate = tls.RootFile;
                    Assert.True(connection.Password == pair.Password, "Delivered password differs from the supplied existing credential.");
                    await using var db = new NpgsqlConnection(connection.ConnectionString); await db.OpenAsync();
                    await using var query = new NpgsqlCommand("SELECT value FROM public.fixture_data WHERE id = 1", db);
                    Assert.Equal("retained", await query.ExecuteScalarAsync());
                }
                finally { connection.Password = null; }
                await using var verify = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();

                Assert.Equal(2, await verify.DurablePlans.CountAsync());
                var confirmedCredential = Assert.Single(await verify.ProtectedApplicationCredentials.AsNoTracking()
                    .Where(x => x.ConfirmedReceipt != null).Select(x => new { x.Request, x.ConfirmedReceipt }).ToArrayAsync());
                Assert.Equal(confirmedCredential.Request, (await verify.ProtectedCredentialOwners.AsNoTracking().SingleAsync()).Request);
                Assert.Equal(postCommit ? 2 : 1, await verify.DeploymentPlanCommits.CountAsync());
                var oldPlanGuid = Guid.Parse(oldPlanId);
                var acceptedPlanGuid = Guid.Parse(committedPlanId);
                var deployGuid = Guid.Parse(commit.Commit.DeploymentId);
                Assert.Equal(acceptedPlanGuid, await verify.ProtectedApplicationCredentials.AsNoTracking()
                    .Where(x => x.Request == confirmedCredential.Request).Select(x => x.CandidatePlan).SingleAsync());
                Assert.Equal(!postCommit, await verify.ProtectedApplicationCredentials.AnyAsync(x => x.CandidatePlan == oldPlanGuid));
                if (postCommit)
                {
                    Assert.Single(await verify.Set<UnusedWorkloadSupersessionRow>().AsNoTracking()
                        .Where(x => x.DeploymentId == deployGuid && x.Generation == 1 && x.SuccessorGeneration == 2).ToArrayAsync());
                    Assert.Equal(2, await verify.DurableOperations.CountAsync(x => x.DeploymentId == deployGuid && x.Generation == 1));
                    Assert.False(await verify.OperationOutputs.AnyAsync(x => x.DeploymentId == deployGuid && x.Generation == 1));
                }
                Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
                Assert.Equal(commit.Commit.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                var receipt = await host.Services.GetRequiredService<IResourceObservationAcceptance>().FindAsync(new(ApplicationDeploymentId.Parse(commit.Commit.DeploymentId),
                    DeploymentGeneration.Create(commit.Commit.Generation), OperationId.Create("app-login-access")), default);
                var observed = PostgreSqlImportObservation.Decode(receipt!.Evidence)!;
                Assert.True(observed.AdministratorTls && observed.ApplicationTls);
            }
            Assert.True(before == await Snapshot(pair), "Public import changed external identity, owner, ACL or data.");
            Assert.True(await PasswordUnchanged(passwordGuard, pair), "Public import changed the existing password verifier.");
            var serverLogs = await fixture.ReadServerLogsAsync();
            Assert.False(serverLogs.Contains(pair.Password, StringComparison.Ordinal) || serverLogs.Contains(rejected, StringComparison.Ordinal), "Public import leaked credential material into server logs.");
            var verification = serverLogs.Split('\n').Where(x => x.StartsWith(PostgreSqlImportVerifier.ApplicationName + "|" + pair.Database + "|", StringComparison.Ordinal)).ToArray();
            Assert.NotEmpty(verification);
            Assert.False(System.Text.RegularExpressions.Regex.IsMatch(string.Join('\n', verification),
                @"(?:statement:|execute[^:]*:)\s*(?:CREATE|ALTER|GRANT|REVOKE|DROP|TRUNCATE|INSERT|UPDATE|DELETE)\b",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase), "Public import verification dispatched an external mutation.");

            async Task<PlanningReply> PlanPublic(WebApplication host, ManifestOperator.ManifestOperatorClient client,
                string password, long? expected = null, bool corrected = false)
            {
                PlanningReply plan;
                if (binary is not null)
                {
                    var precondition = expected is { } desired
                        ? new[] { "--expected-generation", desired.ToString(System.Globalization.CultureInfo.InvariantCulture) }
                        : new[] { "--expected-absence" };
                    enter(corrected ? "native-plan-create-corrected" : "native-plan-create-first");
                    using var result = await Cli(host, ["plan", "create", reference.ApplicationRecordId,
                        reference.RevisionNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        "--acquisitions", inputPath, "--stdin", .. precondition], password, 0, describePlanCreateFailure: true);
                    plan = await client.GetPlanAsync(new() { PlanId = result.RootElement.GetProperty("data"u8).GetProperty("plan"u8).GetProperty("planId"u8).GetString()! });
                    enter("native-plan-check");
                    using var check = await Cli(host, ["plan", "check", plan.Plan.PlanId], null, 0);
                }
                else
                {
                    var request = DirectImportPlan(reference, pair);
                    request.Acquisitions.ProtectedInputs[0].Material = ByteString.CopyFromUtf8(password);
                    if (expected is { } desired)
                    {
                        request.Precondition = PlanningPrecondition.ExpectedGeneration;
                        request.ExpectedGeneration = desired;
                    }
                    try { plan = await client.CreatePlanAsync(request); }
                    finally { request.Acquisitions.ProtectedInputs.Clear(); }
                    Assert.Equal(PlanningStatus.Planned, plan.Status);
                }
                enter("import-flow");
                Assert.NotNull(plan.Plan);
                Assert.Equal("pilot", plan.Plan.EnvironmentId);
                Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId })).Status);
                return plan;
            }
            async Task ExecutePublic(WebApplication host, ManifestOperator.ManifestOperatorClient client, DurableCommitSummary commit, bool success)
            {
                var request = new GenerationRequest { DeploymentId = commit.DeploymentId, Generation = commit.Generation };
                if (binary is null)
                {
                    Assert.Equal(success ? GenerationExecutionStatus.Succeeded : GenerationExecutionStatus.Failed,
                        (await client.ExecuteGenerationAsync(request)).Status);
                    return;
                }

                using var result = await Cli(host, ["deployment", "generation", "execute", request.DeploymentId,
                    request.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture)], null, success ? 0 : 1);
                Assert.Equal(success ? "succeeded" : "failed", result.RootElement.GetProperty("outcome"u8).GetString());
                var progress = result.RootElement.GetProperty("data"u8).GetProperty("progress"u8);
                Assert.Equal(request.DeploymentId, progress.GetProperty("deploymentId"u8).GetString());
                Assert.Equal(request.Generation, progress.GetProperty("generation"u8).GetInt64());

                var saved = await client.GetGenerationAsync(request);
                Assert.Equal(CommitStatus.Found, saved.Status);
                Assert.Equal(request.DeploymentId, saved.Progress.DeploymentId);
                Assert.Equal(request.Generation, saved.Progress.Generation);
                if (success)
                {
                    Assert.Equal(request.Generation, progress.GetProperty("appliedGeneration"u8).GetInt64());
                    Assert.Equal(request.Generation, saved.Progress.AppliedGeneration);
                }
                else
                {
                    Assert.False(saved.Progress.HasAppliedGeneration);
                    Assert.Contains(saved.Progress.Nodes, node => node.Operation.State == OperationState.Failed);
                }
            }

            async Task<JsonDocument> Cli(WebApplication host, List<string> arguments, string? password, int expected,
                bool describePlanCreateFailure = false) =>
                JsonDocument.Parse(await RunCli(host, arguments, password, expected, describePlanCreateFailure));

            async Task<string> RunCli(WebApplication host, List<string> arguments, string? password, int expected,
                bool describePlanCreateFailure = false)
            {
                await OperatorTestCredentials.WriteConfigAsync(configPath, host.Urls.Single());
                var start = new ProcessStartInfo(binary!) { UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
                foreach (var argument in arguments) start.ArgumentList.Add(argument);
                start.ArgumentList.Add("--config"); start.ArgumentList.Add(configPath); start.ArgumentList.Add("-o"); start.ArgumentList.Add("json");
                start.Environment.Remove("HABY_OPERATOR_SKIP_TLS_VALIDATION"); start.Environment.Remove("HABYCTL_CONFIG");
                using var process = Process.Start(start)!;
                var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
                if (password is not null)
                {
                    var bytes = Encoding.UTF8.GetBytes(password);
                    try { await process.StandardInput.BaseStream.WriteAsync(bytes); }
                    finally { Array.Clear(bytes); }
                }
                process.StandardInput.Close();
                using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                await process.WaitForExitAsync(deadline.Token);
                var text = await stdout; var error = await stderr;
                var combined = text + error;
                var disclosed = combined.Contains(pair.Password, StringComparison.Ordinal) || combined.Contains(rejected, StringComparison.Ordinal);
                if (describePlanCreateFailure && disclosed) recordAssertion("no-disclosure");
                Assert.False(disclosed, "CLI disclosed password material.");
                var exit = process.ExitCode;
                if (describePlanCreateFailure && expected != exit)
                    recordAssertion(exit switch
                    {
                        1 => "exit-rejected",
                        2 => "exit-usage",
                        3 => "exit-transport",
                        _ => "exit-other"
                    });
                Assert.Equal(expected, exit);
                return text;
            }
        }
        finally
        {
            foreach (var root in ownedRoots)
            {
                try
                {
                    roots.Remove(root);
                    Assert.Empty(roots.Certificates.Find(X509FindType.FindByThumbprint, root.Thumbprint, false));
                }
                catch
                {
                    enter("trust-cleanup");
                    throw;
                }
            }
        }
    }

    private async Task<EnvironmentRecordId> SeedPublicImportProvider(string catalog, PostgreSqlProviderTransport? transport)
    {
        await using var services = Services(catalog, transport: transport);
        await services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        var secrets = services.GetRequiredService<ISecretStore>();
        var environment = await secrets.CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
        var secret = new SecretRef(SecretId.New(), SecretVersionId.New());
        var control = new NpgsqlConnectionStringBuilder(Control());
        var bytes = Encoding.UTF8.GetBytes(control.Password!);
        try { await secrets.CreateAsync(new(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator), secret, bytes, default); }
        finally { Array.Clear(bytes); control.Password = null; }
        var configuration = new PostgreSqlProviderConfiguration(PostgreSqlProviderConfiguration.CurrentShapeVersion, "127.0.0.1", control.Port,
            "postgres", "postgres", secret, PostgreSqlDatabaseCheckpointCapability.ImplementationId, PostgreSqlTransportMode.VerifyFull);
        var providers = services.GetRequiredService<IProviderConfigurationStore>();
        var instance = await providers.CreateInstanceAsync(environment, configuration, default);
        await providers.AddRevisionAsync(environment, instance, ProviderConfigurationRevisionNumber.Create(1), configuration, default);
        Assert.Equal(ProviderAliasChangeOutcome.Changed, (await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(environment, ProviderAlias.Create("postgresql.primary"),
            null, new(instance, ProviderConfigurationRevisionNumber.Create(1)), "fixture", default)).Outcome);
        return environment;
    }

    private static async Task<WebApplication> StartPublicImportHost(string catalog, string path, PostgreSqlProviderTransport? transport, LosePublicImportResponse? loss = null)
    {
        var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=true", "--Haby:Tls:CertificatePath=" + path,
            "--Haby:Tls:CertificatePassword=test-only", "--Haby:Port=0", "--environment=Production"], services =>
            {
                if (transport is not null) services.AddSingleton(transport);
                if (loss is not null) { services.AddSingleton(loss); services.AddGrpc(options => options.Interceptors.Add<LosePublicImportResponse>()); }
            });
        await host.Services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        return host;
    }

    private static GrpcChannel PublicImportChannel(WebApplication host, X509Certificate2 root, bool systemTrust)
    {
        if (systemTrust) return GrpcChannel.ForAddress(host.Urls.Single());
        var handler = new HttpClientHandler
        {
            ServerCertificateCustomValidationCallback = (_, certificate, _, errors) =>
            {
                if (certificate is null || (errors & (SslPolicyErrors.RemoteCertificateNameMismatch | SslPolicyErrors.RemoteCertificateNotAvailable)) != 0) return false;
                using var chain = new X509Chain();
                chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
                chain.ChainPolicy.CustomTrustStore.Add(root);
                chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
                return chain.Build(certificate);
            }
        };
        return GrpcChannel.ForAddress(host.Urls.Single(), new GrpcChannelOptions { HttpHandler = handler });
    }

    private sealed class LosePublicImportResponse : Interceptor
    {
        internal bool Thrown;
        internal string? PlanId;
        public override async Task<TResponse> UnaryServerHandler<TRequest, TResponse>(TRequest message, ServerCallContext context, UnaryServerMethod<TRequest, TResponse> continuation)
        {
            var response = await continuation(message, context);
            if (!Thrown && message is PlanRequest commit && commit.PlanId == PlanId &&
                context.Method.EndsWith("/CommitPlan", StringComparison.Ordinal) && response is CommitReply { Status: CommitStatus.Committed })
            { Thrown = true; throw new RpcException(new Status(StatusCode.Unavailable, "Injected lost import response.")); }
            return response;
        }
    }

}
