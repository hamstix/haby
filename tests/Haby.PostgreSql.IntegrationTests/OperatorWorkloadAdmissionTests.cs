using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using System.Text.Json;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class OperatorHostIntegrationTests
{
    [Fact]
    public async Task Admission_stage_does_not_report_historical_internal_work_as_not_submitted_or_read_receipts()
    {
        var scenario = await new DurableDeploymentPlanningTests(fixture).InternalScenarioAsync(initialOnly: true);
        await using var services = DurableDeploymentPlanningTests.InternalServices(scenario.Connection, scenario.Time);
        var admission = new PostgreSqlOperatorDeploymentAdmission(services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>(),
            (PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>(),
            services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), services.GetServices<IInternalActionHandler>());
        Assert.Equal(OperatorWorkloadSubmission.NotSubmitted, (await admission.ReadStageAsync(scenario.Commit.DeploymentId, scenario.Commit.Generation, default))!.Submission);
        var handler = services.GetRequiredService<IInternalActionHandler>();
        await DurableDeploymentPlanningTests.Actions(services, handler).AcceptAsync(scenario.Commit,
            new ProviderInput.Workload(ManifestLocalId.Create("api"), ManifestLocalId.Create("main")), Haby.Kubernetes.InternalDeploymentAction.Create, "tester", default);
        var result = await admission.ReadStageAsync(scenario.Commit.DeploymentId, scenario.Commit.Generation, default);
        Assert.Equal(OperatorWorkloadSubmission.Unknown, result!.Submission);
        Assert.Null(result.AppliedGeneration);
    }

    [Theory]
    [InlineData("initial-resource", true)]
    [InlineData("new-resource", false)]
    [InlineData("removed-resource", false)]
    [InlineData("later-subject", true)]
    public async Task Operator_Workload_shapes_refuse_before_acceptance_despite_unknown_authority_fields(string fault, bool initial)
    {
        await using var kubernetes = fault == "later-subject" && initial ? new WorkloadPlanAbsenceFixture() : null;
        if (kubernetes is not null) await kubernetes.StartAsync();
        await Assert.ThrowsAsync<AdmissionCheckedException>(() => new DurableDeploymentPlanningTests(fixture).InternalScenarioAsync(initialOnly: initial,
            suppliedConfiguration: kubernetes is null ? null : kubernetes.ConfigureAsync,
            actualKubernetesProbe: kubernetes is null ? null : kubernetes.CheckFixtureBindingAsync,
            invalidSecondWorkload: fault == "later-subject", configureManifest: envelope =>
            {
                var spec = envelope["manifest"]!["spec"]!;
                if (fault == "removed-resource") spec.AsObject().Remove("resources");
                if (fault is "initial-resource" or "new-resource")
                {
                    spec["resources"] ??= new System.Text.Json.Nodes.JsonObject();
                    spec["resources"]!["added"] = System.Text.Json.Nodes.JsonNode.Parse("""{"type":"postgresql.database/v1alpha1","providerRef":"postgresql.primary","properties":{"name":"added"}}"""u8);
                }
            }, acceptGeneration: async (services, environment, reference) =>
            {
                var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                string connection; long? baseline;
                await using (var read = await factory.CreateDbContextAsync())
                {
                    connection = read.Database.GetConnectionString()!;
                    if (kubernetes is not null)
                    {
                        var application = Guid.Parse(reference.ApplicationRecordId.ToString());
                        var name = await read.Applications.AsNoTracking().Where(x => x.Id == application).Select(x => x.ApplicationId).SingleAsync();
                        kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{name}-api-main");
                        kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{name}-invalid-main");
                    }
                    baseline = await read.ApplicationDeployments.Select(x => (long?)x.DesiredGeneration).SingleOrDefaultAsync();
                }
                await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"]);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var request = new CreatePlanRequest
                {
                    EnvironmentId = initial ? "initial" : "pilot",
                    Reference = new() { ApplicationRecordId = reference.ApplicationRecordId.ToString(), RevisionNumber = reference.RevisionNumber.Value },
                    Precondition = baseline is null ? PlanningPrecondition.ExpectedAbsence : PlanningPrecondition.ExpectedGeneration
                };
                if (baseline is { } expected) request.ExpectedGeneration = expected;
                using var bytes = new MemoryStream();
                using (var wire = new Google.Protobuf.CodedOutputStream(bytes, leaveOpen: true))
                {
                    request.WriteTo(wire);
                    wire.WriteTag(91, Google.Protobuf.WireFormat.WireType.Varint); wire.WriteBool(true);
                    wire.WriteTag(92, Google.Protobuf.WireFormat.WireType.LengthDelimited); wire.WriteString("forged-internal-receipt");
                    wire.WriteTag(93, Google.Protobuf.WireFormat.WireType.LengthDelimited); wire.WriteString("operator-admin");
                }
                var reply = await client.CreatePlanAsync(CreatePlanRequest.Parser.ParseFrom(bytes.ToArray()));
                await using var verify = await factory.CreateDbContextAsync();
                Assert.Equal(initial ? 0 : 1, await verify.DeploymentGenerations.CountAsync());
                Assert.Empty(await verify.ActionIntents.AsNoTracking().ToArrayAsync());
                Assert.Empty(await verify.WorkloadConfigurationRecipients.AsNoTracking().ToArrayAsync());
                if (kubernetes is not null)
                {
                    kubernetes.AssertReads(1);
                    Assert.Null(reply.Plan);
                    Assert.Empty(await verify.DurablePlans.AsNoTracking().ToArrayAsync());
                    Assert.Empty(await verify.DeploymentPlanCommits.AsNoTracking().ToArrayAsync());
                    Assert.Empty(await verify.ApplicationDeployments.AsNoTracking().ToArrayAsync());
                    Assert.Empty(await verify.DeploymentExecutions.AsNoTracking().ToArrayAsync());
                    Assert.Empty(await verify.DurableOperations.AsNoTracking().ToArrayAsync());
                    Assert.Empty(await verify.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
                    Assert.Empty(await verify.OperationOutputs.AsNoTracking().ToArrayAsync());
                    Assert.Empty(await verify.GenerationStageCheckpoints.AsNoTracking().ToArrayAsync());
                    // Both target reads precede rejection of the later Route during preparation.
                    Assert.Equal(PlanningStatus.PlanInputUnavailable, reply.Status);
                }
                else
                    Assert.Equal(fault == "initial-resource" ? PlanningStatus.AliasNotResolved : PlanningStatus.UnsupportedShape, reply.Status);
                throw new AdmissionCheckedException();
            }));
    }

    [Theory]
    [InlineData("handler")]
    [InlineData("placement")]
    [InlineData("expired")]
    public async Task Operator_Workload_Check_and_Commit_revalidate_saved_support_and_freshness(string fault)
    {
        await using var kubernetes = new WorkloadPlanAbsenceFixture();
        await kubernetes.StartAsync();
        await Assert.ThrowsAsync<AdmissionCheckedException>(() => new DurableDeploymentPlanningTests(fixture).InternalScenarioAsync(initialOnly: true,
            suppliedConfiguration: kubernetes.ConfigureAsync, actualKubernetesProbe: kubernetes.CheckFixtureBindingAsync,
            acceptGeneration: async (services, environment, reference) =>
            {
                var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                string connection;
                await using (var read = await factory.CreateDbContextAsync())
                {
                    connection = read.Database.GetConnectionString()!;
                    var application = Guid.Parse(reference.ApplicationRecordId.ToString());
                    var name = await read.Applications.AsNoTracking().Where(x => x.Id == application).Select(x => x.ApplicationId).SingleAsync();
                    kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{name}-api-main");
                }
                var args = new[] { "--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
                await using var host = OperatorHostApplication.Build(args);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var request = new CreatePlanRequest
                {
                    EnvironmentId = "initial",
                    Reference = new() { ApplicationRecordId = reference.ApplicationRecordId.ToString(), RevisionNumber = reference.RevisionNumber.Value },
                    Precondition = PlanningPrecondition.ExpectedAbsence
                };
                var plan = await client.CreatePlanAsync(request);
                Assert.Equal(PlanningStatus.Planned, plan.Status);
                kubernetes.AssertReads(1);
                if (fault == "placement")
                {
                    var codec = new Haby.Kubernetes.Contracts.KubernetesPlacementCodec();
                    var declaration = codec.Decode("""{"apiVersion":"haby.dev/v1alpha1","kind":"KubernetesPlacement","metadata":{"name":"later","revision":1},"spec":{"namespace":"later"}}"""u8.ToArray());
                    var alias = ProviderAlias.Create("kubernetes.primary");
                    var key = new PlacementRevisionKey(environment, alias, declaration.Name, declaration.Revision);
                    await new PostgreSqlPlacementRevisionStore(factory, new PlacementCodecs([codec])).CompareAndCreateAsync(key, declaration, new("tester", DateTimeOffset.UtcNow), default);
                    var selections = new PostgreSqlPlacementSelectionStore(factory, new PlacementCodecs([codec]));
                    var target = Haby.Application.PlacementSelectionTarget.Create("environment", "", "", "");
                    var current = (await selections.FindAsync(environment, alias, target, default))!;
                    await selections.ApplyAsync(target, key, new PlacementSelectionPrecondition.ExpectedToken(current.Token), new("tester", DateTimeOffset.UtcNow, null), default);
                }
                await host.StopAsync();
                await using var restarted = OperatorHostApplication.Build(args, s =>
                {
                    if (fault == "expired") s.AddSingleton<TimeProvider>(new AdmissionFutureClock());
                    if (fault == "handler") s.AddSingleton<IOperatorDeploymentAdmission>(p => new PostgreSqlOperatorDeploymentAdmission(
                        p.GetRequiredService<PostgreSqlDurableDeploymentPlanner>(), (PostgreSqlDurableDesiredStateCommitter)p.GetRequiredService<IDurableDesiredStateCommitter>(), factory, []));
                });
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
                using var freshChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
                client = OperatorTestCredentials.Client(freshChannel);
                Assert.NotEqual(PlanningStatus.Current, (await client.CheckPlanAsync(new PlanRequest { PlanId = plan.Plan.PlanId })).Status);
                Assert.Equal(plan.Plan.ProviderInputs, (await client.GetPlanAsync(new PlanRequest { PlanId = plan.Plan.PlanId })).Plan.ProviderInputs);
                var result = await client.CommitPlanAsync(new PlanRequest { PlanId = plan.Plan.PlanId });
                Assert.Equal(fault == "expired" ? CommitStatus.Expired : CommitStatus.PlanInputUnavailable, result.Status);
                if (fault == "handler")
                    Assert.Equal(PlanningStatus.UnsupportedShape, (await client.CreatePlanAsync(request)).Status);
                await using var verify = await factory.CreateDbContextAsync();
                Assert.Empty(await verify.DeploymentGenerations.AsNoTracking().ToArrayAsync());
                Assert.Empty(await verify.ActionIntents.AsNoTracking().ToArrayAsync());
                Assert.Empty(await verify.GenerationStageCheckpoints.AsNoTracking().ToArrayAsync());
                throw new AdmissionCheckedException();
            }));
        kubernetes.AssertReads(1);
    }

    private sealed class AdmissionCheckedException : Exception;
    private sealed class AdmissionFutureClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddDays(2);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Operator_admits_supported_Workload_desired_state_without_execution(bool initial)
    {
        var diagnostic = new WorkloadAdmissionDiagnostics(initial);
        await diagnostic.RunAsync(async releaseRoot =>
        {
            diagnostic.At(WorkloadAdmissionCheckpoint.TrapBuild);
            var kubernetes = initial ? new WorkloadPlanAbsenceFixture() : null;
            var trap = initial ? null : new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
            diagnostic.At(WorkloadAdmissionCheckpoint.TrapStart);
            if (kubernetes is not null)
            {
                releaseRoot(kubernetes.DisposeAsync);
                await kubernetes.StartAsync();
            }
            else
            {
                releaseRoot(() => { trap!.Dispose(); return ValueTask.CompletedTask; });
                trap!.Start();
            }
            diagnostic.At(WorkloadAdmissionCheckpoint.TrapAccept);
            var contact = trap?.AcceptTcpClientAsync();
            diagnostic.At(WorkloadAdmissionCheckpoint.ScenarioSetup);
            EnvironmentRecordId? fixtureEnvironment = null;
            Haby.Kubernetes.KubernetesProviderConfiguration? fixtureConfiguration = null;
            ManifestOperator.ManifestOperatorClient? restartedClient = null;
            var secretTrap = initial ? null : new AdmissionSecretTrap();
            var scenario = await new DurableDeploymentPlanningTests(fixture).InternalScenarioAsync(initialOnly: initial, suppliedConfiguration: async (secrets, environment) =>
            {
                if (kubernetes is not null) return await kubernetes.ConfigureAsync(secrets, environment);
                var secret = new SecretRef(SecretId.New(), SecretVersionId.New());
                await secrets.CreateAsync(new(new SecretOwner.Environment(environment), SecretPurpose.ProviderAdministrator), secret, "operator-workload-no-effects-sentinel"u8.ToArray(), default);
                fixtureEnvironment = environment;
                fixtureConfiguration = new Haby.Kubernetes.KubernetesProviderConfiguration(new Uri("https://127.0.0.1:" + ((System.Net.IPEndPoint)trap!.LocalEndpoint).Port), null, secret, null, null);
                return fixtureConfiguration;
            }, actualKubernetesProbe: async (secrets, environment, binding, configuration, token) =>
            {
                if (kubernetes is not null) return await kubernetes.CheckFixtureBindingAsync(secrets, environment, binding, configuration, token);
                // Setup-only deterministic double for this invocation, not production preflight evidence.
                token.ThrowIfCancellationRequested();
                var expectedEnvironment = fixtureEnvironment;
                var expectedConfiguration = fixtureConfiguration;
                if (expectedEnvironment is null || environment != expectedEnvironment || expectedConfiguration is null ||
                    configuration != expectedConfiguration ||
                    !string.Equals(configuration.Endpoint.AbsoluteUri, expectedConfiguration.Endpoint.AbsoluteUri, StringComparison.Ordinal) ||
                    expectedConfiguration.BearerToken is not { } secret)
                    return new(ProviderPreflightOutcome.ConfigurationUnavailable);
                using var material = await secrets.ResolveBoundedAsync(
                    new(new SecretOwner.Environment(expectedEnvironment), SecretPurpose.ProviderAdministrator), secret, 64, token);
                token.ThrowIfCancellationRequested();
                if (material is null) return new(ProviderPreflightOutcome.SecretUnavailable);
                var bytes = material.CopyBytes();
                try
                {
                    token.ThrowIfCancellationRequested();
                    return new(bytes.AsSpan().SequenceEqual("operator-workload-no-effects-sentinel"u8)
                        ? ProviderPreflightOutcome.Ready : ProviderPreflightOutcome.AuthenticationFailed);
                }
                finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(bytes); }
            }, configureManifest: e => DurableDeploymentPlanningTests.ConfiguredDocuments(e), acceptGeneration: async (services, environment, reference) =>
            {
                diagnostic.At(WorkloadAdmissionCheckpoint.AdmissionServices);
                DurablePlanCommit? saved = null;
                await diagnostic.RunAsync(async releaseAdmission =>
                {
                    var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                    long? baseline = null;
                    diagnostic.At(WorkloadAdmissionCheckpoint.BaselineRead);
                    await diagnostic.RunAsync(async releaseBaseline =>
                {
                    var read = await factory.CreateDbContextAsync();
                    releaseBaseline(read.DisposeAsync);
                    baseline = await read.ApplicationDeployments.Select(x => (long?)x.DesiredGeneration).SingleOrDefaultAsync();
                });
                    string connection = null!;
                    diagnostic.At(WorkloadAdmissionCheckpoint.ConnectionRead);
                    await diagnostic.RunAsync(async releaseConnection =>
                {
                    var read = await factory.CreateDbContextAsync();
                    releaseConnection(read.DisposeAsync);
                    connection = read.Database.GetConnectionString()!;
                    if (kubernetes is not null)
                    {
                        var application = Guid.Parse(reference.ApplicationRecordId.ToString());
                        var name = await read.Applications.AsNoTracking().Where(x => x.Id == application).Select(x => x.ApplicationId).SingleAsync();
                        kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{name}-api-main");
                        kubernetes.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/{name}-api-main-runtime");
                    }
                });
                    void AddSecretTrap(IServiceCollection services)
                    {
                        if (secretTrap is not null) services.AddSingleton<ISecretStore>(secretTrap);
                    }
                    diagnostic.At(WorkloadAdmissionCheckpoint.HostBuild);
                    var host = OperatorHostApplication.Build([
                    "--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], AddSecretTrap);
                    releaseAdmission(host.DisposeAsync);
                    diagnostic.At(WorkloadAdmissionCheckpoint.HostStart);
                    await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                    diagnostic.At(WorkloadAdmissionCheckpoint.Channel);
                    var channel = GrpcChannel.ForAddress(host.Urls.Single());
                    releaseAdmission(() => { channel.Dispose(); return ValueTask.CompletedTask; });
                    var client = OperatorTestCredentials.Client(channel);
                    diagnostic.At(WorkloadAdmissionCheckpoint.RequestBuild);
                    var request = new CreatePlanRequest
                    {
                        EnvironmentId = initial ? "initial" : "pilot",
                        Reference = new RevisionReference { ApplicationRecordId = reference.ApplicationRecordId.ToString(), RevisionNumber = reference.RevisionNumber.Value },
                        Precondition = baseline is null ? PlanningPrecondition.ExpectedAbsence : PlanningPrecondition.ExpectedGeneration
                    };
                    // Read the actual persisted Environment key rather than assume the fixture's name.
                    diagnostic.At(WorkloadAdmissionCheckpoint.EnvironmentRead);
                    await diagnostic.RunAsync(async releaseEnvironment =>
                {
                    var read = await factory.CreateDbContextAsync();
                    releaseEnvironment(read.DisposeAsync);
                    request.EnvironmentId = (await read.Environments.AsNoTracking().SingleAsync(x => x.Id == Guid.Parse(environment.ToString()))).EnvironmentId;
                });
                    if (baseline is { } expected) request.ExpectedGeneration = expected;
                    diagnostic.At(WorkloadAdmissionCheckpoint.AnonymousClient);
                    var anonymous = new ManifestOperator.ManifestOperatorClient(channel);
                    foreach (var headers in new[] { new Metadata(), new Metadata { { "authorization", "Bearer " + ConfigurationDeliveryCredential.Create(Guid.CreateVersion7()) } } })
                    {
                        diagnostic.At(WorkloadAdmissionCheckpoint.AnonymousDenied);
                        Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(async () => await anonymous.CreatePlanAsync(request, headers))).StatusCode);
                    }
                    diagnostic.At(WorkloadAdmissionCheckpoint.PlanCreate);
                    var plan = await client.CreatePlanAsync(request);
                    diagnostic.At(WorkloadAdmissionCheckpoint.PlanStatus);
                    Assert.Equal(PlanningStatus.Planned, plan.Status);
                    diagnostic.At(WorkloadAdmissionCheckpoint.PlanCurrent);
                    Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new PlanRequest { PlanId = plan.Plan.PlanId })).Status);
                    diagnostic.At(WorkloadAdmissionCheckpoint.DescriptionStatus);
                    Assert.Equal("available", plan.Plan.WorkloadDescription.Status);
                    diagnostic.At(WorkloadAdmissionCheckpoint.DescriptionItems);
                    Assert.Single(plan.Plan.WorkloadDescription.Items);
                    diagnostic.At(WorkloadAdmissionCheckpoint.DescriptionRedaction);
                    Assert.DoesNotContain(initial ? "fixture-token" : "operator-workload-no-effects-sentinel", plan.ToString());
                    var key = new PlanRequest { PlanId = plan.Plan.PlanId };
                    diagnostic.At(WorkloadAdmissionCheckpoint.PlanMembership);
                    Assert.Equal(CommitStatus.PlanNotFound, (await client.CommitPlanAsync(new() { PlanId = Guid.CreateVersion7().ToString() })).Status);
                    var binary = Environment.GetEnvironmentVariable("HABY_AOT_CLI_PATH");
                    diagnostic.At(WorkloadAdmissionCheckpoint.NativeRequired);
                    if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrWhiteSpace(binary));
                    if (binary is not null)
                    {
                        await diagnostic.RunAsync(async releaseNative =>
                    {
                        diagnostic.At(WorkloadAdmissionCheckpoint.NativePlan);
                        var nativePlan = JsonDocument.Parse(await RunNativeCommitCli(binary, host.Urls.Single(), ["plan", "create", reference.ApplicationRecordId.ToString(), reference.RevisionNumber.Value.ToString(), .. (baseline is null ? new[] { "--expected-absence" } : new[] { "--expected-generation", baseline.Value.ToString() })], environment: request.EnvironmentId));
                        releaseNative(() => { nativePlan.Dispose(); return ValueTask.CompletedTask; });
                        diagnostic.At(WorkloadAdmissionCheckpoint.NativeDescription);
                        Assert.Equal("available", nativePlan.RootElement.GetProperty("data"u8).GetProperty("plan"u8).GetProperty("workloadDescription"u8).GetProperty("status"u8).GetString());
                        diagnostic.At(WorkloadAdmissionCheckpoint.NativeCheck);
                        await RunNativeCommitCli(binary, host.Urls.Single(), ["plan", "check", plan.Plan.PlanId]);
                        diagnostic.At(WorkloadAdmissionCheckpoint.NativeCommit);
                        var committed = JsonDocument.Parse(await RunNativeCommitCli(binary, host.Urls.Single(), ["plan", "commit", plan.Plan.PlanId]));
                        releaseNative(() => { committed.Dispose(); return ValueTask.CompletedTask; });
                        diagnostic.At(WorkloadAdmissionCheckpoint.NativeSubmission);
                        Assert.Equal("notSubmitted", committed.RootElement.GetProperty("data"u8).GetProperty("workloadStage"u8).GetProperty("submission"u8).GetString());
                    });
                    }
                    diagnostic.At(WorkloadAdmissionCheckpoint.Commit);
                    var accepted = await client.CommitPlanAsync(key);
                    diagnostic.At(WorkloadAdmissionCheckpoint.CommitStatus);
                    Assert.Equal(CommitStatus.Committed, accepted.Status);
                    diagnostic.At(WorkloadAdmissionCheckpoint.Submission);
                    Assert.Equal("notSubmitted", accepted.WorkloadStage.Submission);
                    diagnostic.At(WorkloadAdmissionCheckpoint.AppliedFlag);
                    Assert.Equal(baseline is not null, accepted.WorkloadStage.HasAppliedGeneration);
                    diagnostic.At(WorkloadAdmissionCheckpoint.FrozenDescription);
                    Assert.Equal(plan.Plan.WorkloadDescription, accepted.DesiredGeneration.WorkloadDescription);
                    diagnostic.At(WorkloadAdmissionCheckpoint.ActorAuthorization);
                    Assert.Equal(OperatorCredential.Actor((await host.Services.GetRequiredService<IOperatorAccessStore>().AuthorizeAsync(OperatorTestCredentials.Credential(host.Urls.Single()), default))!.Id), accepted.Commit.TechnicalActorId);
                    diagnostic.At(WorkloadAdmissionCheckpoint.ActorIdentity);
                    await using (var identity = await factory.CreateDbContextAsync())
                    {
                        var id = Guid.Parse(key.PlanId);
                        Assert.Equal(accepted.Commit.TechnicalActorId, await identity.DurablePlans.AsNoTracking()
                            .Where(x => x.Id == id).Select(x => x.ActorId).SingleAsync());
                    }
                    var generationRequest = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
                    diagnostic.At(WorkloadAdmissionCheckpoint.NoProgress);
                    Assert.Null((await client.GetGenerationAsync(generationRequest)).Progress);
                    diagnostic.At(WorkloadAdmissionCheckpoint.HostStop);
                    await host.StopAsync();
                    diagnostic.At(WorkloadAdmissionCheckpoint.RestartBuild);
                    var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], AddSecretTrap);
                    releaseRoot(restarted.DisposeAsync);
                    diagnostic.At(WorkloadAdmissionCheckpoint.RestartStart);
                    await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
                    diagnostic.At(WorkloadAdmissionCheckpoint.RestartChannel);
                    var freshChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
                    releaseRoot(() => { freshChannel.Dispose(); return ValueTask.CompletedTask; });
                    restartedClient = client = OperatorTestCredentials.Client(freshChannel);
                    diagnostic.At(WorkloadAdmissionCheckpoint.GenerationRead);
                    var readBack = await client.GetGenerationAsync(generationRequest);
                    diagnostic.At(WorkloadAdmissionCheckpoint.GenerationIdentity);
                    Assert.Equal(accepted.DesiredGeneration, readBack.DesiredGeneration);
                    diagnostic.At(WorkloadAdmissionCheckpoint.PlanIdentity);
                    Assert.Equal(plan.Plan, (await client.GetPlanAsync(new PlanRequest { PlanId = plan.Plan.PlanId })).Plan);
                    if (binary is not null)
                    {
                        await diagnostic.RunAsync(async releaseNative =>
                    {
                        diagnostic.At(WorkloadAdmissionCheckpoint.NativeRead);
                        var text = await RunNativeCommitCli(binary, restarted.Urls.Single(), ["deployment", "generation", "get", generationRequest.DeploymentId, generationRequest.Generation.ToString()], format: "text");
                        diagnostic.At(WorkloadAdmissionCheckpoint.NativeReadText);
                        Assert.Contains("notSubmitted", text);
                        diagnostic.At(WorkloadAdmissionCheckpoint.NativeReadinessText);
                        Assert.Contains("Readiness is not established", text);
                    });
                    }
                    diagnostic.At(WorkloadAdmissionCheckpoint.Replay);
                    var retry = await client.CommitPlanAsync(key);
                    diagnostic.At(WorkloadAdmissionCheckpoint.ReplayIdentity);
                    Assert.Equal(accepted, retry);
                    diagnostic.At(WorkloadAdmissionCheckpoint.ReceiptRead);
                    saved = Assert.IsType<DurableCommitResult.Committed>(await ((PostgreSqlDurableDesiredStateCommitter)
                        services.GetRequiredService<IDurableDesiredStateCommitter>()).CommitDirectPlanAsync(DeploymentPlanId.Parse(key.PlanId), "tester", default)).Commit;
                    diagnostic.At(WorkloadAdmissionCheckpoint.ReceiptPresent);
                    Assert.NotNull(saved);
                    diagnostic.At(WorkloadAdmissionCheckpoint.SecretReads);
                    if (secretTrap is not null) Assert.Equal(0, secretTrap.Reads);
                    kubernetes?.AssertReads(binary is null ? 2 : 4);
                });
                diagnostic.At(WorkloadAdmissionCheckpoint.ScenarioSetup);
                return saved!;
            });
            diagnostic.At(WorkloadAdmissionCheckpoint.PublicConfigurationGuard);
            await DurableDeploymentPlanningTests.PublicConfigurationRefusesAsync(scenario);
            diagnostic.At(WorkloadAdmissionCheckpoint.VerificationServices);
            var verifyServices = DurableDeploymentPlanningTests.InternalServices(scenario.Connection, scenario.Time);
            releaseRoot(verifyServices.DisposeAsync);
            diagnostic.At(WorkloadAdmissionCheckpoint.VerificationContext);
            var verify = await verifyServices.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            releaseRoot(verify.DisposeAsync);
            diagnostic.At(WorkloadAdmissionCheckpoint.NoProviderContact);
            if (contact is not null) Assert.False(contact.IsCompleted, "Plan/Commit/Get contacted the Kubernetes boundary.");
            diagnostic.At(WorkloadAdmissionCheckpoint.DeploymentRead);
            var owner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
            diagnostic.At(WorkloadAdmissionCheckpoint.DesiredGeneration);
            Assert.Equal(initial ? 1 : 2, owner.DesiredGeneration);
            diagnostic.At(WorkloadAdmissionCheckpoint.AppliedGeneration);
            Assert.Equal(initial ? (long?)null : 1, owner.AppliedGeneration);
            await AssertNoWorkloadEffectsAsync(verify);
            diagnostic.At(WorkloadAdmissionCheckpoint.TargetIdentity);
            var target = Guid.Parse(scenario.Commit.DeploymentId.ToString());
            var generation = scenario.Commit.Generation.Value;
            diagnostic.At(WorkloadAdmissionCheckpoint.NoOperations);
            Assert.False(await verify.DurableOperations.AnyAsync(x => x.DeploymentId == target && x.Generation == generation));
            Assert.False(await verify.DeploymentExecutions.AnyAsync(x => x.DeploymentId == target && x.Generation == generation));
            Assert.False(await verify.DurableOperationAttempts.AnyAsync(x => x.DeploymentId == target && x.Generation == generation));
            diagnostic.At(WorkloadAdmissionCheckpoint.NoCheckpoints);
            Assert.False(await verify.GenerationStageCheckpoints.AnyAsync(x => x.DeploymentId == target && x.Generation == generation));
            diagnostic.At(WorkloadAdmissionCheckpoint.NoJournalProgress);
            Assert.Null(await verifyServices.GetRequiredService<IDurableOperationJournal>().ProgressAsync(scenario.Commit.DeploymentId, scenario.Commit.Generation, default));

            if (!initial)
            {
                diagnostic.At(WorkloadAdmissionCheckpoint.ExecutionGuard);
                var executed = await restartedClient!.ExecuteGenerationAsync(new()
                {
                    DeploymentId = scenario.Commit.DeploymentId.ToString(),
                    Generation = generation
                });
                Assert.Equal(GenerationExecutionStatus.ResourcesReady, executed.Status);
                Assert.True(Guid.TryParse(executed.ExecutionId, out var executionId) && executionId != Guid.Empty);
                var progress = Assert.IsType<GenerationProgress>(executed.Progress);
                Assert.Equal(scenario.Commit.DeploymentId.ToString(), progress.DeploymentId);
                Assert.Equal(generation, progress.Generation);
                Assert.Equal(generation, progress.DesiredGeneration);
                Assert.Equal(owner.AppliedGeneration, progress.AppliedGeneration);
                Assert.True(progress.RequiresSeparateWorkloadAdvance);
                Assert.Equal(0, progress.Total);
                var ready = Assert.IsType<ResourceStageCheckpointSummary>(progress.ResourcesReady);

                await using var after = await verifyServices.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                Assert.Equal(executionId, (await after.DeploymentExecutions.AsNoTracking().SingleAsync(x => x.DeploymentId == target && x.Generation == generation)).Id);
                var checkpoint = await after.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x => x.DeploymentId == target && x.Generation == generation);
                Assert.Equal("ResourcesReady", checkpoint.Stage);
                Assert.Equal(ready.CheckpointId, checkpoint.Id.ToString());
                Assert.Equal(ready.InputFingerprint, checkpoint.InputFingerprint);
                Assert.Equal(owner.AppliedGeneration, (await after.ApplicationDeployments.AsNoTracking().SingleAsync(x => x.Id == target)).AppliedGeneration);
                Assert.False(await after.DurableOperations.AnyAsync(x => x.DeploymentId == target && x.Generation == generation));
                Assert.False(await after.DurableOperationAttempts.AnyAsync(x => x.DeploymentId == target && x.Generation == generation));
                await AssertNoWorkloadEffectsAsync(after);
                Assert.Equal(0, secretTrap!.Reads);
                Assert.False(contact!.IsCompleted, "Resource execution contacted the Kubernetes boundary.");
                diagnostic.At(WorkloadAdmissionCheckpoint.PublicConfigurationGuard);
                await DurableDeploymentPlanningTests.PublicConfigurationRefusesAsync(scenario);
            }

            async Task AssertNoWorkloadEffectsAsync(ManifestCatalogDbContext catalog)
            {
                diagnostic.At(WorkloadAdmissionCheckpoint.NoActionIntents);
                Assert.False(await catalog.ActionIntents.AnyAsync());
                diagnostic.At(WorkloadAdmissionCheckpoint.NoRecipients);
                Assert.False(await catalog.WorkloadConfigurationRecipients.AnyAsync());
                diagnostic.At(WorkloadAdmissionCheckpoint.NoDocuments);
                Assert.False(await catalog.ConfigurationDocuments.AnyAsync());
                diagnostic.At(WorkloadAdmissionCheckpoint.NoIdentities);
                Assert.False(await catalog.RuntimeIdentityBindings.AnyAsync());
                diagnostic.At(WorkloadAdmissionCheckpoint.NoPermissions);
                Assert.False(await catalog.RuntimeConfigurationPermissions.AnyAsync());
                diagnostic.At(WorkloadAdmissionCheckpoint.NoManagedWorkloads);
                Assert.False(await catalog.ManagedWorkloads.AnyAsync());
            }
        });
    }

    private sealed class AdmissionSecretTrap : ISecretStore
    {
        internal int Reads;
        public ValueTask<EnvironmentRecordId> CreateEnvironmentAsync(EnvironmentId id, CancellationToken token) => throw new InvalidOperationException("Unexpected secret write.");
        public ValueTask CreateAsync(SecretDefinition definition, SecretRef reference, byte[] material, CancellationToken token) => throw new InvalidOperationException("Unexpected secret write.");
        public ValueTask AddVersionAsync(EnvironmentRecordId environment, SecretRef reference, byte[] material, CancellationToken token) => throw new InvalidOperationException("Unexpected secret write.");
        public ValueTask<SecretMaterial?> ResolveAsync(SecretDefinition definition, SecretRef reference, CancellationToken token)
        { Interlocked.Increment(ref Reads); throw new InvalidOperationException("Admission resolved secret material."); }
        public ValueTask<SecretMaterial?> ResolveBoundedAsync(SecretDefinition definition, SecretRef reference, int maximumBytes, CancellationToken token)
        { Interlocked.Increment(ref Reads); throw new InvalidOperationException("Admission resolved secret material."); }
    }

}
