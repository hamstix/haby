using Haby.TestDiagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Client;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Operator.Contracts;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;
using ProviderSelector = Haby.Operator.Contracts.ProviderSelector;
using SecretMetadata = Haby.Operator.Contracts.SecretMetadata;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    [Fact]
    public Task Public_initial_mixed_generation_reuses_its_original_authority_in_a_successive_revision() =>
        Public_initial_mixed_resource_acquisitions_deliver_only_complete_generation_after_restart("successive");

    [Theory]
    [InlineData("success")]
    [InlineData("grouped-reference-failure")]
    [InlineData("reference-failure")]
    [InlineData("missing-capability")]
    [InlineData("incomplete-pair")]
    [InlineData("staged-workload")]
    [InlineData("adopt")]
    public Task Public_initial_mixed_resource_acquisitions_deliver_only_complete_generation_after_restart(string scenario) =>
        RunInitialMixedAsync(scenario);

    internal sealed record StagedWorkloadCluster(string KubernetesEndpoint, string CredentialsDirectory, string DeliveryCertificate,
        string DeliveryCa, string DeliveryHost, string Namespace, string Image, Func<CancellationToken, Task> RequireNoWorkloads,
        Func<GrpcChannel, GenerationRequest, string, CancellationToken, Task<RuntimeBootstrap>> VerifyDelivery, CancellationToken Token)
    {
        internal bool Adoption { get; init; }
        internal Action? PendingMigrationReadiness { get; init; }
        internal Func<Func<CancellationToken, Task<(Haby.Kubernetes.DeploymentIntent, Haby.Kubernetes.DeploymentReceipt)>>, Task>? ObserveLater { get; init; }
        internal Func<Uri, string, string[], bool, CancellationToken, Task<JsonDocument>>? OperatorCli { get; init; }
        internal string? OrdinaryUpdateImage { get; init; }
        internal Action<StagedOperatorPhase>? StagedPhase { get; init; }
        internal (TimeProvider Clock, Func<TimeSpan> Remaining)? SuccessorTiming { get; init; }
    }

    internal Task RunStagedWorkloadAsync(StagedWorkloadCluster cluster) => RunInitialMixedAsync("staged-workload", cluster);

    internal static CreatePlanRequest DirectImportPlan(RevisionReference revision, Pair pair) => new()
    {
        EnvironmentId = "pilot",
        Reference = revision,
        Precondition = PlanningPrecondition.ExpectedAbsence,
        Acquisitions = new()
        {
            ReferenceGroups = { DirectPairGroup(pair, "db", "app-login", "application-password") },
            ProtectedInputs = { new PlanProtectedInput { Name = "application-password", Material = ByteString.CopyFromUtf8(pair.Password) } }
        }
    };

    private static PlanAcquisitionGroup DirectPairGroup(Pair pair, string database, string login, string inputName)
    {
        var input = PostgreSqlExistingPairPreparer.Encode(new(pair.Database, pair.Login, pair.Input.Schema));
        return new PlanAcquisitionGroup
        {
            Resources = { database, login },
            Input = new() { Format = input.Format, Json = input.Json },
            Credential = new() { InputName = inputName, Slot = "application-password" }
        };
    }

    private async Task RunInitialMixedAsync(string scenario, StagedWorkloadCluster? cluster = null)
    {
        var adopt = scenario == "adopt";
        var stagedWorkload = adopt || scenario == "staged-workload";
        await using var planningBackend = cluster is null && stagedWorkload ? new WorkloadPlanAbsenceFixture() : null;
        if (planningBackend is not null)
        {
            planningBackend.ExpectMissing("/apis/apps/v1/namespaces/test/deployments/transition-consumer-worker-main");
            await planningBackend.StartAsync();
        }
        var binary = Environment.GetEnvironmentVariable("HABY_COMPOSITION_SAMPLE_PATH");
        Assert.True(Path.IsPathFullyQualified(binary!) && File.Exists(binary), "Published nonfriend composition sample required.");
        var pair = await ExistingPair();
        if (adopt) await ArrangeManagedPairParity(pair);
        await using var passwordGuard = await PasswordGuard(pair);
        var before = await Snapshot(pair);
        var catalogName = "additive_public_" + Guid.NewGuid().ToString("N"); databases.Add(catalogName);
        await Sql(Control(), $"CREATE DATABASE \"{catalogName}\"");
        var catalog = new NpgsqlConnectionStringBuilder(Control()) { Database = catalogName }.ConnectionString;
        var root = Path.Combine(Path.GetTempPath(), "haby303-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        await File.WriteAllTextAsync(Path.Combine(root, "appsettings.json"), """{"Logging":{"LogLevel":{"Default":"None"}},"Sample":{"Value":"transition"}}""");
        try
        {
            string credential;
            await using (var issue = new OperatorHostIntegrationTests.CompositionProcess(binary!, catalog, root,
                ["operator-token-issue", "--token-output-file", Path.Combine(root, "operator.token")]))
                await issue.RequireExitAsync(0);
            credential = (await File.ReadAllTextAsync(Path.Combine(root, "operator.token"))).TrimEnd();
            DurableCommitSummary? committed = null;
            JsonNode? ordinaryEnvelope = null;
            ConfigurationAccessReply? grant = null;
            Guid[] completedReceipts = [];
            int completedAttempts = 0;
            string? executionId = null;
            var deliveryPort = cluster is null ? 0 : OperatorHostCompositionTests.AvailablePort();
            for (var startup = 0; startup < 2; startup++)
            {
                var port = cluster is null ? OperatorHostCompositionTests.AvailablePort() : deliveryPort;
                string[] hostArguments = cluster is null ?
                    ["--contentRoot=" + root, "--Haby:Port=" + port, "--Haby:Tls:Enabled=false"] :
                    ["--contentRoot=" + root, "--Haby:Port=" + port, "--Haby:Tls:Enabled=true",
                        "--Haby:Tls:CertificatePath=" + cluster.DeliveryCertificate, "--Haby:ListenAddress=0.0.0.0"];
                if (cluster?.Adoption == true)
                    hostArguments = [.. hostArguments, StagedSubmitHostOption()];
                else if (startup == 1 && cluster?.OrdinaryUpdateImage is not null)
                    hostArguments = [.. hostArguments, StagedSubmitHostOption(), StagedObservationHostOption()];
                var interruptImport = stagedWorkload && startup == 0 && cluster is null;
                if (interruptImport)
                    hostArguments = [.. hostArguments, "--Sample:InterruptStagedImport=true"];
                await using var child = new OperatorHostIntegrationTests.CompositionProcess(binary!, catalog, root, hostArguments, retainDiagnostics: true);
                await child.ExpectAsync("composition-built"); await child.SendAsync("start"); await child.ExpectAsync("composition-started");
                using var channel = cluster is null ? GrpcChannel.ForAddress("http://127.0.0.1:" + port) :
                    RuntimeBootstrapChannel.Create(new($"https://{cluster.DeliveryHost}:{port}/", new("custom-ca", cluster.DeliveryCa), new()));
                var client = OperatorTestCredentials.Client(channel, credential);
                var cli = cluster?.OperatorCli;
                Task<JsonDocument> Cli(string[] arguments, bool allowObservedWait = false, CancellationToken callToken = default) => cli!(
                    new Uri($"https://127.0.0.1:{port}"), credential, arguments, allowObservedWait, callToken.CanBeCanceled ? callToken : cluster!.Token);
                async Task<JsonDocument> ObserveStagedSubmit(StagedOperatorPhase phase, Func<Task<JsonDocument>> submit)
                {
                    var (clock, remaining) = cluster!.SuccessorTiming!.Value;
                    var entry = clock.GetTimestamp();
                    var available = (int)Math.Clamp(remaining().TotalMilliseconds, 0, 265000);
                    var success = false;
                    try
                    {
                        var response = await child.AtDiagnosticStageAsync(CompositionDiagnosticStage.StagedSubmit, submit);
                        success = true;
                        return response;
                    }
                    catch
                    {
                        if (child.ReadPublicationTiming() is { } timing)
                            Console.WriteLine("Q320 staged submit-timing " + timing);
                        throw;
                    }
                    finally
                    {
                        var elapsed = (int)Math.Clamp(clock.GetElapsedTime(entry).TotalMilliseconds, 0, 320000);
                        Console.WriteLine(FormattableString.Invariant($"Q320 staged submit-window {phase} {(success ? "Returned" : "Failed")} {elapsed} {available}"));
                    }
                }
                if (startup == 0)
                {
                    var checkedPlans = 0;
                    var environment = await client.CreateEnvironmentAsync(new() { Name = "pilot" });
                    Assert.Equal(EnvironmentStatus.Created, environment.Status);
                    var control = new NpgsqlConnectionStringBuilder(Control());
                    await Secret("administrator", "ProviderAdministrator", control.Password!); control.Password = null;
                    await Secret("shared", "SharedApplicationCredential", "synthetic-shared-material");
                    var provider = JsonNode.Parse("""
                        {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"postgresql","environment":"pilot"},"spec":{
                         "revision":1,"providerKind":"postgresql/v1","configurationContract":"haby.postgresql.connection/v1","implementationId":"haby.postgresql.database-checkpoint/v1",
                         "properties":{"host":"127.0.0.1","port":5432,"maintenanceDatabase":"postgres","administratorUserName":"postgres","transportMode":"disable"},
                         "secretRefs":{"administrator-password":{"secretName":"administrator","version":1}}}}
                        """u8)!;
                    provider["spec"]!["properties"]!["port"] = control.Port;
                    provider["spec"]!["implementationId"] = PostgreSqlDatabaseCheckpointCapability.ImplementationId;
                    Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(provider.ToJsonString()) })).Status);
                    Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new() { Environment = "pilot", Alias = "postgresql.primary", ExpectedAbsent = true, Target = new() { Name = "postgresql", Revision = 1 } })).Status);
                    var envelope = Declaration("transition-consumer");
                    Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8("""
                        {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"sample","environment":"pilot"},"spec":{
                         "revision":1,"providerKind":"sample.service/v1","configurationContract":"sample.service.configuration/v1","implementationId":"sample.service.impl/v1",
                         "properties":{"Endpoint":"https://service.example.invalid/"},"secretRefs":{"system":{"secretName":"shared","version":1},"application":{"secretName":"shared","version":1}}}}
                        """) })).Status);
                    await client.SetProviderAliasAsync(new() { Environment = "pilot", Alias = "sample.primary", ExpectedAbsent = true, Target = new() { Name = "sample", Revision = 1 } });
                    envelope["manifest"]!["spec"]!["resources"]!["service"] = JsonNode.Parse("""{"type":"sample.reference/v1","providerRef":"sample.primary","properties":{}}"""u8);
                    envelope["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["service"] = JsonNode.Parse("""
                        {"target":{"kind":"local-resource","resourceRef":"service"},"options":{"label":"combined"},"documentProjections":[{"documentRef":"settings","path":"/Service","rendererRef":"sample.access-json/v1"}]}
                        """u8);
                    if (scenario == "missing-capability")
                    {
                        envelope["manifest"]!["spec"]!["resources"]!["service"]!["providerRef"] = "postgresql.primary";
                        Assert.True(envelope["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!.AsObject().Remove("service"));
                    }
                    if (stagedWorkload)
                    {
                        SecretMetadata? clusterToken = null;
                        if (cluster is null)
                            clusterToken = await Secret("cluster-token", "ProviderAdministrator", "fixture-token");
                        else
                        {
                            await Secret("cluster-certificate", "ProviderAdministrator", await File.ReadAllTextAsync(Path.Combine(cluster.CredentialsDirectory, "admin.crt"), cluster.Token));
                            await Secret("cluster-key", "ProviderAdministrator", await File.ReadAllTextAsync(Path.Combine(cluster.CredentialsDirectory, "admin.key"), cluster.Token));
                        }
                        await ConfigureDeferredWorkloadAsync(client, envelope, catalog, environment.Environment.RecordId, deliveryPort, cluster, planningBackend, clusterToken);
                    }
                    if (cluster?.OrdinaryUpdateImage is { } ordinaryImage)
                    {
                        var spec = envelope["manifest"]!["spec"]!;
                        spec["parameters"] = JsonNode.Parse("""
                            {"processing":{"type":"object","default":{"enabled":true,"batchSize":48,"flags":[false,null]}}}
                            """u8);
                        spec["components"]!["worker"]!["documents"]!["settings"]!["parameterProjections"] =
                            JsonNode.Parse("""[{"parameterRef":"processing","path":"/Processing"}]"""u8);
                        ordinaryEnvelope = envelope.DeepClone();
                        ordinaryEnvelope["applicationVersion"] = "staged-image-update";
                        ordinaryEnvelope["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = ordinaryImage;
                    }
                    var authored = new EnvelopeRequest { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) };
                    var next = await client.ImportAsync(authored);
                    if (stagedWorkload)
                    {
                        Assert.Equal(next.Created.Revision.Reference, (await client.ImportAsync(authored)).ExistingEquivalent.Revision.Reference);
                        var changed = envelope.DeepClone();
                        changed["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/replacement:v1";
                        Assert.Equal(ImportReply.OutcomeOneofCase.VersionContentConflict,
                            (await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(changed.ToJsonString()) })).OutcomeCase);
                    }
                    Assert.Equal(ImportReply.OutcomeOneofCase.Created, next.OutcomeCase);
                    var planRequest = DirectImportPlan(next.Created.Revision.Reference, pair);
                    planRequest.Acquisitions.References.Add(new PlanReference
                    {
                        Resource = "service",
                        Input = new() { Format = "sample.reference-input/v1", Json = "{\"Identity\":\"sample-service\"}" }
                    });
                    if (cluster?.Adoption == true)
                        planRequest.Acquisitions.Workloads = new() { Mode = Haby.Operator.Contracts.WorkloadAcquisitionMode.AdoptOrCreate };
                    await OperatorHostIntegrationTests.AuthDenied(async () => await new ManifestOperator.ManifestOperatorClient(channel).CreatePlanAsync(planRequest));
                    if (scenario is "incomplete-pair" or "missing-capability")
                    {
                        if (scenario == "incomplete-pair") planRequest.Acquisitions.ReferenceGroups[0].Resources.RemoveAt(0);
                        Assert.Equal(PlanningStatus.ReferenceNotSupported,
                            (await client.CreatePlanAsync(planRequest)).Status);
                        await using (var refused = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        {
                            Assert.Empty(await refused.DurablePlans.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await refused.ProtectedApplicationCredentials.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await refused.ApplicationDeployments.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await refused.ResourceManagement.AsNoTracking().ToArrayAsync());
                        }
                        await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                        break;
                    }
                    if (interruptImport)
                    {
                        var foreign = await client.CreateEnvironmentAsync(new() { Name = "foreign" });
                        Assert.Equal(EnvironmentStatus.Created, foreign.Status);
                        var foreignEnvironment = planRequest.Clone();
                        foreignEnvironment.EnvironmentId = "foreign";
                        Assert.NotEqual(PlanningStatus.Planned, (await client.CreatePlanAsync(foreignEnvironment)).Status);

                        var foreignResource = planRequest.Clone();
                        foreignResource.Acquisitions.ReferenceGroups[0].Resources[0] = "other-db";
                        Assert.NotEqual(PlanningStatus.Planned, (await client.CreatePlanAsync(foreignResource)).Status);

                        var wrongInput = planRequest.Clone();
                        wrongInput.Acquisitions.ReferenceGroups[0].Credential.InputName = "foreign-input";
                        Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(wrongInput)).Status);

                        var unknownRevision = planRequest.Clone();
                        unknownRevision.Reference.RevisionNumber += 1000;
                        Assert.Equal(PlanningStatus.RevisionNotFound, (await client.CreatePlanAsync(unknownRevision)).Status);

                        await using var rejected = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                        Assert.Empty(await rejected.DurablePlans.AsNoTracking().ToArrayAsync());
                        Assert.Empty(await rejected.ProtectedApplicationCredentials.AsNoTracking().ToArrayAsync());
                        Assert.Empty(await rejected.ApplicationDeployments.AsNoTracking().ToArrayAsync());
                    }
                    if (adopt)
                    {
                        var group = planRequest.Acquisitions.ReferenceGroups[0];
                        planRequest.Acquisitions.ReferenceGroups.RemoveAt(0);
                        planRequest.Acquisitions.AdoptGroups.Add(group);
                        var duplicate = planRequest.Clone();
                        duplicate.Acquisitions.ReferenceGroups.Add(group.Clone());
                        Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(duplicate)).Status);
                        var wrongGroup = planRequest.Clone();
                        wrongGroup.Acquisitions.AdoptGroups[0].Resources.Add("service");
                        Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreatePlanAsync(wrongGroup)).Status);
                    }
                    cluster?.StagedPhase?.Invoke(StagedOperatorPhase.InitialPlan);
                    var plan = await client.CreatePlanAsync(planRequest);
                    Assert.Equal(PlanningStatus.Planned, plan.Status);
                    Assert.Equal(planRequest.Reference, plan.Plan.Reference);
                    string? losingPlan = null;
                    if (adopt)
                    {
                        var competingRequest = planRequest.Clone();
                        var alternate = competingRequest.Acquisitions.AdoptGroups[0];
                        competingRequest.Acquisitions.AdoptGroups.RemoveAt(0);
                        competingRequest.Acquisitions.ReferenceGroups.Add(alternate);
                        var competitor = await client.CreatePlanAsync(competingRequest);
                        competingRequest.Acquisitions.ProtectedInputs.Clear();
                        Assert.Equal(PlanningStatus.Planned, competitor.Status);
                        Assert.NotEqual(plan.Plan.PlanId, competitor.Plan.PlanId);
                        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = competitor.Plan.PlanId })).Status);
                        losingPlan = competitor.Plan.PlanId;
                        await using var uncommitted = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                        Assert.Empty(await uncommitted.ProtectedCredentialOwners.ToArrayAsync());
                    }
                    var incomplete = planRequest.Clone();
                    incomplete.Acquisitions.References.Clear();
                    Assert.NotEqual(PlanningStatus.Planned, (await client.CreatePlanAsync(incomplete)).Status);
                    incomplete.Acquisitions.ProtectedInputs.Clear();
                    planRequest.Acquisitions.ProtectedInputs.Clear();
                    cluster?.StagedPhase?.Invoke(StagedOperatorPhase.InitialResources);
                    committed = await Confirm(plan);
                    if (losingPlan is not null)
                        Assert.Equal(CommitStatus.PlanStale, (await client.CommitPlanAsync(new() { PlanId = losingPlan })).Status);
                    Assert.Equal(committed, (await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId })).Commit);
                    Assert.NotEqual(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, (await child.AtDiagnosticStageAsync(CompositionDiagnosticStage.InitialMixedMaterialization,
                            async () => await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" }))).Status);
                    if (stagedWorkload)
                    {
                        var generation = new GenerationRequest { DeploymentId = committed.DeploymentId, Generation = committed.Generation };
                        await OperatorHostIntegrationTests.AuthDenied(async () => await new ManifestOperator.ManifestOperatorClient(channel).SubmitGenerationAsync(generation));
                        var unadmitted = await client.SubmitGenerationAsync(generation);
                        Assert.Equal("stopped", unadmitted.Outcome);
                        Assert.Equal("execution-not-admitted", unadmitted.Reason);
                        Assert.Null(unadmitted.Progress);
                        await using (var beforeExecution = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        {
                            Assert.Empty(await beforeExecution.DeploymentExecutions.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await beforeExecution.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await beforeExecution.GenerationStageCheckpoints.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await beforeExecution.ActionIntents.AsNoTracking().ToArrayAsync());
                            Assert.Null((await beforeExecution.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                        }
                        var importOperation = new OperationRequest
                        {
                            DeploymentId = committed.DeploymentId, Generation = committed.Generation, OperationId = "db-import"
                        };
                        if (interruptImport)
                        {
                            await InterruptImportAsync("staged-import-dispatched");
                            await using var interrupted = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                            var openAttempt = Assert.Single(await interrupted.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
                            Assert.NotNull(openAttempt.DispatchedAt);
                            Assert.Null(openAttempt.FinishedAt);
                            Assert.Empty(await interrupted.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await interrupted.GenerationStageCheckpoints.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await interrupted.ActionIntents.AsNoTracking().ToArrayAsync());
                            Assert.Null((await interrupted.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                            Assert.Equal("resources-not-ready", (await client.SubmitGenerationAsync(generation)).Reason);
                            await InterruptImportAsync("staged-import-accepted");
                            var resumedAttempt = await interrupted.DurableOperationAttempts.AsNoTracking().SingleAsync(x => x.AttemptId == openAttempt.AttemptId);
                            Assert.NotNull(resumedAttempt.FinishedAt);
                        }
                        else
                            Assert.Equal(OperationStatus.Succeeded, (await client.ExecuteOperationAsync(importOperation)).Status);

                        async Task InterruptImportAsync(string barrier)
                        {
                            using var cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                            using var call = client.ExecuteOperationAsync(importOperation, cancellationToken: cancellation.Token);
                            await child.ExpectAsync(barrier);
                            await cancellation.CancelAsync();
                            var failure = await Assert.ThrowsAsync<RpcException>(async () => await call.ResponseAsync);
                            Assert.Equal(StatusCode.Cancelled, failure.StatusCode);
                        }
                        await using (var pending = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        {
                            completedReceipts = await pending.ResourceObservationReceipts.AsNoTracking().Select(x => x.Id).ToArrayAsync();
                            Assert.Single(completedReceipts);
                            completedAttempts = await pending.DurableOperationAttempts.CountAsync();
                            Assert.Equal(2, completedAttempts);
                            Assert.Empty(await pending.ActionIntents.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await pending.GenerationStageCheckpoints.AsNoTracking().ToArrayAsync());
                            if (adopt)
                            {
                                Assert.Null((await pending.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                                Assert.All(await pending.ResourceManagement.AsNoTracking().Where(x => x.Resource != "service").ToArrayAsync(), x =>
                                {
                                    Assert.Equal(ResourceOrigin.Adopted, x.Origin);
                                    Assert.Equal(ResourceLifecycleAuthority.Provisioned, x.Authority);
                                });
                            }
                        }
                        Assert.Equal("resources-not-ready", (await client.SubmitGenerationAsync(generation)).Reason);
                        await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                        continue;
                    }
                    if (scenario == "grouped-reference-failure") await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" NOLOGIN");
                    if (scenario == "reference-failure")
                    {
                        var applied = await client.GetProviderAsync(new() { Environment = "pilot", Name = "sample", Revision = 1 });
                        var bindings = await client.GetSharedCredentialBindingsAsync(new() { Environment = "pilot", ProviderInstanceId = applied.Provider.InstanceId, Revision = 1 });
                        var systemUse = bindings.Bindings.Single(x => x.Use == "SystemAccess");
                        Assert.Equal("Revoked", (await client.RevokeSharedCredentialUseAsync(new()
                        {
                            Environment = "pilot",
                            ProviderInstanceId = applied.Provider.InstanceId,
                            Revision = 1,
                            Slot = systemUse.Slot,
                            Use = systemUse.Use,
                            SecretId = systemUse.SecretId,
                            SecretVersionId = systemUse.SecretVersionId
                        })).Status);
                    }
                    if (scenario is "grouped-reference-failure" or "reference-failure")
                    {
                        Assert.NotEqual(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new() { DeploymentId = committed.DeploymentId, Generation = committed.Generation })).Status);
                        Assert.NotEqual(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, (await child.AtDiagnosticStageAsync(CompositionDiagnosticStage.InitialMixedMaterialization,
                            async () => await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" }))).Status);
                        Assert.NotEqual(ConfigurationAccessStatus.Created, (await client.CreateConfigurationAccessAsync(new() { Selector = new() { Environment = "pilot", ApplicationId = "transition-consumer", ComponentId = "worker", DocumentId = "settings" } })).Status);
                        await using (var refused = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        {
                            Assert.Null((await refused.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                            completedReceipts = await refused.ResourceObservationReceipts.AsNoTracking().Select(x => x.Id).ToArrayAsync();
                            Assert.Equal(scenario == "reference-failure" ? 1 : 0, completedReceipts.Length);
                            Assert.Equal(scenario == "reference-failure" ? 2 : 0, await refused.OperationOutputs.CountAsync());
                            completedAttempts = await refused.DurableOperationAttempts.CountAsync(x => x.OperationId != "service-reference");
                        }
                        if (scenario == "grouped-reference-failure") await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" LOGIN");
                        await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                        continue;
                    }
                    var executed = await client.ExecuteGenerationAsync(new() { DeploymentId = committed.DeploymentId, Generation = committed.Generation });
                    Assert.Equal(GenerationExecutionStatus.Succeeded, executed.Status);
                    Assert.True(Guid.TryParse(executed.ExecutionId, out var acceptedExecutionId) && acceptedExecutionId != Guid.Empty);
                    executionId = executed.ExecutionId;
                    Assert.Equal(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, (await child.AtDiagnosticStageAsync(CompositionDiagnosticStage.InitialMixedMaterialization,
                            async () => await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" }))).Status);
                    await using (var confirmed = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                    {
                        var owned = await confirmed.ResourceManagement.AsNoTracking().OrderBy(x => x.Resource).ToArrayAsync();
                        Assert.Equal(3, owned.Length);
                        Assert.All(owned, x => Assert.Equal(committed.Generation, x.SourceGeneration));
                        Assert.All(owned.Where(x => x.Resource != "service"), x => { Assert.Equal(ResourceOrigin.Referenced, x.Origin); Assert.Equal(ResourceLifecycleAuthority.ConsumptionOnly, x.Authority); });
                        Assert.Equal(ResourceOrigin.Referenced, owned.Single(x => x.Resource == "service").Origin);
                        Assert.Equal(ResourceLifecycleAuthority.ConsumptionOnly, owned.Single(x => x.Resource == "service").Authority);
                        Assert.Single(await confirmed.ProtectedApplicationCredentials.AsNoTracking().Where(x => x.Resource == "app-login" && x.ConfirmedReceipt != null).ToArrayAsync());
                        Assert.Equal(2, await confirmed.ResourceObservationReceipts.CountAsync());
                    }
                    if (scenario == "successive")
                    {
                        Guid[] receipts;
                        AdditiveImportAuthority[] authority;
                        AdditiveImportCredential[] credentials;
                        await using (var initial = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        {
                            receipts = await initial.ResourceObservationReceipts.AsNoTracking().Select(x => x.Id).ToArrayAsync();
                            authority = await initial.ResourceManagement.AsNoTracking().OrderBy(x => x.Resource).Select(x => new AdditiveImportAuthority(x.Id, x.Origin, x.Authority, x.SourceGeneration)).ToArrayAsync();
                            credentials = await initial.ProtectedApplicationCredentials.AsNoTracking().Select(x => new AdditiveImportCredential(x.Id, x.Secret, x.Version, x.ConfirmedReceipt)).ToArrayAsync();
                        }
                        envelope["applicationVersion"] = "v2";
                        envelope["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["service"]!["options"]!["label"] = "successive";
                        var successor = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
                        Assert.Equal(ImportReply.OutcomeOneofCase.Created, successor.OutcomeCase);
                        var reuse = await client.CreatePlanAsync(new()
                        {
                            EnvironmentId = "pilot",
                            Reference = successor.Created.Revision.Reference,
                            Precondition = PlanningPrecondition.ExpectedGeneration,
                            ExpectedGeneration = committed.Generation
                        });
                        Assert.Equal(PlanningStatus.Planned, reuse.Status);
                        var predecessor = committed;
                        var predecessorExecution = executionId;
                        committed = await Confirm(reuse);
                        Assert.Equal(predecessor.DeploymentId, committed.DeploymentId);
                        Assert.Equal(predecessor.Generation + 1, committed.Generation);
                        var executedSuccessor = await client.ExecuteGenerationAsync(new()
                        { DeploymentId = committed.DeploymentId, Generation = committed.Generation });
                        Assert.Equal(GenerationExecutionStatus.Succeeded, executedSuccessor.Status);
                        Assert.True(Guid.TryParse(executedSuccessor.ExecutionId, out var successorExecution) && successorExecution != Guid.Empty);
                        Assert.NotEqual(predecessorExecution, executedSuccessor.ExecutionId);
                        Assert.NotNull(executedSuccessor.Progress);
                        Assert.Equal(committed.DeploymentId, executedSuccessor.Progress.DeploymentId);
                        Assert.Equal(committed.Generation, executedSuccessor.Progress.Generation);
                        executionId = executedSuccessor.ExecutionId;
                        Assert.Equal(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, (await child.AtDiagnosticStageAsync(CompositionDiagnosticStage.InitialMixedMaterialization,
                            async () => await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" }))).Status);
                        await using var reused = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                        Assert.Equal(receipts, await reused.ResourceObservationReceipts.AsNoTracking().Select(x => x.Id).ToArrayAsync());
                        Assert.Equal(authority, await reused.ResourceManagement.AsNoTracking().OrderBy(x => x.Resource).Select(x => new AdditiveImportAuthority(x.Id, x.Origin, x.Authority, x.SourceGeneration)).ToArrayAsync());
                        Assert.Equal(credentials, await reused.ProtectedApplicationCredentials.AsNoTracking().Select(x => new AdditiveImportCredential(x.Id, x.Secret, x.Version, x.ConfirmedReceipt)).ToArrayAsync());
                    }
                    grant = await client.CreateConfigurationAccessAsync(new() { Selector = new() { Environment = "pilot", ApplicationId = "transition-consumer", ComponentId = "worker", DocumentId = "settings" } });
                    Assert.Equal(ConfigurationAccessStatus.Created, grant.Status);
                    async Task<SecretMetadata> Secret(string name, string purpose, string material)
                    {
                        var created = await client.CreateSecretAsync(new() { Environment = "pilot", Name = name, Purpose = purpose, RequestId = Guid.NewGuid().ToString(), Material = ByteString.CopyFromUtf8(material) });
                        Assert.Equal(SecretStatus.Created, created.Status);
                        return created.Secret;
                    }
                    async Task<DurableCommitSummary> Confirm(PlanningReply plan)
                    {
                        Assert.Equal(stagedWorkload, plan.Plan.RequiresSeparateWorkloadAdvance);
                        if (interruptImport)
                        {
                            var substitute = provider.DeepClone();
                            substitute["metadata"]!["name"] = "other-postgresql";
                            Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(
                                new() { Declaration = ByteString.CopyFromUtf8(substitute.ToJsonString()) })).Status);
                            var original = new ProviderSelector { Name = "postgresql", Revision = 1 };
                            var replacement = new ProviderSelector { Name = "other-postgresql", Revision = 1 };
                            await RetargetProvider(original, replacement);
                            try
                            {
                                Assert.Equal(PlanningStatus.PlanStale, (await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId })).Status);
                                await using var stale = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                                Assert.Empty(await stale.ApplicationDeployments.AsNoTracking().ToArrayAsync());
                                Assert.Empty(await stale.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
                            }
                            finally
                            {
                                await RetargetProvider(replacement, original);
                            }

                            async Task RetargetProvider(ProviderSelector expected, ProviderSelector target) =>
                                Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
                                {
                                    Environment = "pilot", Alias = "postgresql.primary", Expected = expected, Target = target
                                })).Status);
                        }
                        var stage = ++checkedPlans == 1 ? CompositionDiagnosticStage.InitialProtectedImportBaselineCheckPlan : CompositionDiagnosticStage.AdditiveCheckPlan;
                        Assert.Equal(PlanningStatus.Current, (await child.AtDiagnosticStageAsync(stage,
                            async () => await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId }))).Status);
                        var commit = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId }); Assert.Equal(CommitStatus.Committed, commit.Status); return commit.Commit;
                    }
                }
                if (stagedWorkload)
                {
                    var generation = new GenerationRequest { DeploymentId = committed!.DeploymentId, Generation = committed.Generation };
                    var completed = await client.ExecuteGenerationAsync(generation);
                    // The initial per-operation Import admitted this generation before the Host restarted.
                    Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, completed.Status);
                    Assert.True(Guid.TryParse(completed.ExecutionId, out var resumedExecutionId) && resumedExecutionId != Guid.Empty);
                    Assert.True(completed.Progress.RequiresSeparateWorkloadAdvance);
                    Assert.False(completed.Progress.HasAppliedGeneration);
                    Assert.Equal(completed.Progress.Total, completed.Progress.Completed);
                    Assert.NotNull(completed.Progress.ResourcesReady);
                    var repeated = await client.ExecuteGenerationAsync(generation);
                    Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, repeated.Status);
                    Assert.Equal(completed.ExecutionId, repeated.ExecutionId);
                    var replay = repeated.Progress.ResourcesReady;
                    Assert.Equal(completed.Progress.ResourcesReady, replay);
                    await using (var saved = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                    {
                        var receipts = await saved.ResourceObservationReceipts.AsNoTracking().Select(x => x.Id).ToArrayAsync();
                        Assert.Equal(2, receipts.Length);
                        Assert.Contains(completedReceipts[0], receipts);
                        if (adopt)
                        {
                            var association = await saved.ResourceManagement.AsNoTracking().SingleAsync(x => x.Resource == "db");
                            Assert.Equal(ResourceOrigin.Adopted, association.Origin);
                            Assert.Equal(ResourceLifecycleAuthority.Provisioned, association.Authority);
                            Assert.Single(await saved.ProtectedApplicationCredentials.AsNoTracking().Where(x =>
                                x.Resource == "app-login" && x.ConfirmedReceipt != null).ToArrayAsync());
                        }
                        Assert.Equal(completedAttempts, await saved.DurableOperationAttempts.CountAsync(x => x.OperationId != "service-reference"));
                        Assert.Empty(await saved.ActionIntents.AsNoTracking().ToArrayAsync());
                        Assert.Null((await saved.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                    }
                    if (cluster is null)
                    {
                        GenerationStageCheckpointRow checkpoint;
                        (Guid AttemptId, DateTimeOffset? DispatchedAt, DateTimeOffset? FinishedAt, string? Outcome)[] retainedAttempts;
                        (Guid Id, string Fingerprint)[] retainedReceipts;
                        await using (var proofStore = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        {
                            checkpoint = await proofStore.GenerationStageCheckpoints.AsNoTracking().SingleAsync();
                            retainedAttempts = await ReadAttemptsAsync(proofStore);
                            retainedReceipts = await ReadReceiptsAsync(proofStore);
                            var stale = "v1:" + new string('0', 64);
                            Assert.NotEqual(checkpoint.InputFingerprint, stale);
                            var accepted = await proofStore.DeploymentGenerations.AsNoTracking().SingleAsync();
                            var commit = new DurablePlanCommit(DeploymentPlanId.Parse(committed.PlanId),
                                ApplicationDeploymentId.Parse(committed.DeploymentId), DeploymentGeneration.Create(committed.Generation),
                                accepted.AcceptedAt, accepted.ActorId);
                            Task SetFingerprint(string value) => DurableDeploymentPlanningTests.CorruptImmutableAsync(catalog, commit, db =>
                                db.GenerationStageCheckpoints.Where(x => x.Id == checkpoint.Id)
                                    .ExecuteUpdateAsync(u => u.SetProperty(x => x.InputFingerprint, value)));
                            await SetFingerprint(stale);
                            try
                            {
                                var refusedProof = await client.SubmitGenerationAsync(generation);
                                Assert.Equal("stopped", refusedProof.Outcome);
                                Assert.Equal("input-unavailable", refusedProof.Reason);
                                Assert.Equal("Inspection", refusedProof.Stage);
                                Assert.Empty(await proofStore.ActionIntents.AsNoTracking().ToArrayAsync());
                                Assert.Null((await proofStore.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                            }
                            finally
                            {
                                await SetFingerprint(checkpoint.InputFingerprint);
                            }
                            Assert.Equal(completed.Progress.ResourcesReady.CheckpointId,
                                (await client.ExecuteGenerationAsync(generation)).Progress.ResourcesReady.CheckpointId);
                        }
                        var provider = await client.GetProviderAsync(new() { Environment = "pilot", Name = "sample", Revision = 1 });
                        var scope = new SharedCredentialRequest { Environment = "pilot", ProviderInstanceId = provider.Provider.InstanceId, Revision = 1 };
                        var binding = (await client.GetSharedCredentialBindingsAsync(scope)).Bindings.Single(x => x.Use == "SystemAccess");
                        scope.Slot = binding.Slot; scope.Use = binding.Use;
                        scope.SecretId = binding.SecretId; scope.SecretVersionId = binding.SecretVersionId;
                        Assert.Equal("Revoked", (await client.RevokeSharedCredentialUseAsync(scope)).Status);
                        var refused = await client.SubmitGenerationAsync(generation);
                        Assert.Equal("stopped", refused.Outcome);
                        Assert.Equal("resource-reuse-unavailable", refused.Reason);
                        Assert.Equal("Documents", refused.Stage);
                        var deliveryAfterRevocation = await client.CreateConfigurationAccessAsync(new()
                        {
                            Selector = new() { Environment = "pilot", ApplicationId = "transition-consumer", ComponentId = "worker", DocumentId = "settings" }
                        });
                        Assert.NotEqual(ConfigurationAccessStatus.Created, deliveryAfterRevocation.Status);
                        Assert.Null(deliveryAfterRevocation.Grant);
                        await using var revoked = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                        Assert.Empty(await revoked.ActionIntents.AsNoTracking().ToArrayAsync());
                        Assert.Equal(2, await revoked.ResourceObservationReceipts.CountAsync());
                        var after = await revoked.GenerationStageCheckpoints.AsNoTracking().SingleAsync();
                        Assert.Null((await revoked.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                        Assert.Equal(retainedAttempts, await ReadAttemptsAsync(revoked));
                        Assert.Equal(retainedReceipts, await ReadReceiptsAsync(revoked));
                        Assert.Equal((checkpoint.Id, checkpoint.Stage, checkpoint.InputFingerprint, checkpoint.EvidenceFingerprint),
                            (after.Id, after.Stage, after.InputFingerprint, after.EvidenceFingerprint));
                        Assert.Empty(await revoked.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync());
                        Assert.Empty(await revoked.ConfigurationAccess.AsNoTracking().ToArrayAsync());

                        static async Task<(Guid, DateTimeOffset?, DateTimeOffset?, string?)[]> ReadAttemptsAsync(ManifestCatalogDbContext db) =>
                            (await db.DurableOperationAttempts.AsNoTracking().OrderBy(row => row.AttemptId)
                                .Select(row => new { row.AttemptId, row.DispatchedAt, row.FinishedAt, row.Outcome }).ToArrayAsync())
                                .Select(row => (row.AttemptId, row.DispatchedAt, row.FinishedAt, row.Outcome)).ToArray();

                        static async Task<(Guid, string)[]> ReadReceiptsAsync(ManifestCatalogDbContext db) =>
                            (await db.ResourceObservationReceipts.AsNoTracking().OrderBy(row => row.Id)
                                .Select(row => new { row.Id, row.Fingerprint }).ToArrayAsync())
                                .Select(row => (row.Id, row.Fingerprint)).ToArray();
                    }
                    else
                    {
                        await cluster.RequireNoWorkloads(cluster.Token);
                        if (cluster.Adoption)
                        {
                            Assert.Equal("adoption-manager-handoff-required", (await client.SubmitGenerationAsync(generation, cancellationToken: cluster.Token)).Reason);
                            await cluster.RequireNoWorkloads(cluster.Token);
                            generation.AdoptionManagerHandoff = true;
                        }
                        var generationArgument = generation.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        WorkloadSubmissionReply submitted;
                        if (cli is null)
                            submitted = !cluster.Adoption
                                ? await client.SubmitGenerationAsync(generation, cancellationToken: cluster.Token)
                                : await SubmitMigrationAsync(client, generation, "initial", cluster.Token);
                        else
                        {
                            cluster.StagedPhase?.Invoke(StagedOperatorPhase.InitialSubmit);
                            using var response = await ObserveStagedSubmit(StagedOperatorPhase.InitialSubmit,
                                () => Cli(["deployment", "generation", "submit", generation.DeploymentId, generationArgument]));
                            var progress = StagedCliData(response, "deployment generation submit", "submitted").GetProperty("progress"u8);
                            Assert.Equal(generation.DeploymentId, progress.GetProperty("deploymentId"u8).GetString());
                            Assert.Equal(generation.Generation, progress.GetProperty("generation"u8).GetInt64());
                            Assert.False(progress.TryGetProperty("appliedGeneration"u8, out _));
                            var initial = ReadStagedSubmission(progress);
                            Assert.True(initial is { Submission: "submitted", Completed: 1, Total: 1, SubmittedId.Length: > 0 } &&
                                initial.DesiredGeneration == generation.Generation && initial.Members is
                                [{ Component: "worker", Workload: "main", Documents: "prepared", Identity: "confirmed",
                                    Publication: "published", Submission: "confirmed", RuntimeAuthority: "available", OperationId.Length: > 0 }]);
                            submitted = new() { Outcome = "submitted", Progress = initial };
                        }
                        string? observedSubmittedId = null;
                        if (cluster.Adoption)
                        {
                            if (DirectMigrationObservation.HasSubmittedHint(submitted))
                            {
                                observedSubmittedId = await DirectMigrationObservation.ObserveAsync(submitted, generation, completed.Progress.ResourcesReady,
                                    async ct => await client.GetGenerationAsync(generation, cancellationToken: ct), cluster.Token);
                                Console.WriteLine(observedSubmittedId is null
                                    ? "Q331 migration submitted observation refused"
                                    : "Q331 migration submitted observation confirmed");
                            }
                            else
                            {
                                submitted = await DirectMigrationContinuation.RunAsync(submitted, generation, completed.Progress.ResourcesReady,
                                    async ct => await client.GetGenerationAsync(generation, cancellationToken: ct),
                                    ct => SubmitMigrationAsync(client, generation, "continuation", ct), cluster.Token);
                            }
                        }
                        if (observedSubmittedId is null) Assert.Equal("submitted", submitted.Outcome);
                        Assert.Equal(completed.Progress.ResourcesReady.CheckpointId, submitted.Progress.ResourcesReadyId);
                        Assert.False(submitted.Progress.HasAppliedGeneration);
                        var initialWait = new GenerationWaitRequest
                        {
                            DeploymentId = generation.DeploymentId, Generation = generation.Generation,
                            RequestId = Guid.NewGuid().ToString("N")
                        };
                        GenerationReadinessReply ready;
                        if (cli is null)
                            ready = !cluster.Adoption
                                ? await client.WaitGenerationAsync(initialWait, cancellationToken: cluster.Token)
                                : await WaitMigrationAsync(client, initialWait, "initial", observedSubmittedId ?? submitted.Progress.SubmittedId, cluster.Token);
                        else
                        {
                            cluster.StagedPhase?.Invoke(StagedOperatorPhase.InitialWait);
                            using var response = await Cli(["deployment", "generation", "wait", generation.DeploymentId, generationArgument,
                                "--request-id", Guid.Parse(initialWait.RequestId).ToString("D"),
                                "--request-ms", StagedInitialWaitMilliseconds.ToString(System.Globalization.CultureInfo.InvariantCulture)]);
                            var proof = StagedCliData(response, "deployment generation wait", "observed");
                            Assert.Equal(submitted.Progress.SubmittedId, proof.GetProperty("submittedId"u8).GetString());
                            Assert.False(proof.GetProperty("replayed"u8).GetBoolean());
                            ready = new()
                            {
                                CurrentReady = proof.GetProperty("currentReady"u8).GetBoolean(),
                                CurrentApplied = proof.GetProperty("currentApplied"u8).GetBoolean(),
                                RetirementCompleted = proof.GetProperty("retirementCompleted"u8).GetBoolean(),
                                AppliedGeneration = proof.GetProperty("appliedGeneration"u8).GetInt64()
                            };
                        }
                        NotePendingMigration(cluster, ready, observedSubmittedId ?? submitted.Progress.SubmittedId);
                        if (cluster.Adoption && cluster.ObserveLater is { } observe &&
                            LaterConflict(initialWait, ready, observedSubmittedId ?? submitted.Progress.SubmittedId))
                        {
                            try { await observe(ct => ReadMigrationActionAsync(catalog, initialWait, submitted.Progress, ct)); }
                            catch (Exception) { } // Diagnostic failure must not mask the original assertion.
                        }
                        if (cluster.Adoption)
                            Assert.True(HasExactMigrationCompletion(ready, observedSubmittedId ?? submitted.Progress.SubmittedId, generation.Generation));
                        Assert.True(ready.CurrentReady);
                        Assert.True(ready.RetirementCompleted);
                        Assert.True(ready.CurrentApplied);
                        Assert.Equal(generation.Generation, ready.AppliedGeneration);
                        if (cluster.Adoption) Console.WriteLine("Q331 migration boundary delivery-start");
                        cluster.StagedPhase?.Invoke(StagedOperatorPhase.InitialDelivery);
                        var originalBootstrap = await cluster.VerifyDelivery(channel, generation, pair.Password, cluster.Token);
                        if (cluster.Adoption) Console.WriteLine("Q331 migration boundary delivery-complete");
                        await using var applied = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                        if (ordinaryEnvelope is not null)
                        {
                            var deploymentId = Guid.Parse(generation.DeploymentId);
                            var receipts = applied.ResourceObservationReceipts.AsNoTracking().Where(x => x.Deployment == deploymentId);
                            var originalReceipts = await receipts.Where(x => x.Generation == generation.Generation)
                                .OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync(cluster.Token);
                            Assert.Equal(2, originalReceipts.Length);
                            var binding = Guid.Parse(originalBootstrap.BindingId);
                            var grants = applied.RuntimeConfigurationPermissions.AsNoTracking().Where(row => row.BindingId == binding)
                                .OrderBy(row => row.Id).Select(row => new { row.Id, row.RevisionId, row.Status, row.ConcurrencyToken });
                            var originalGrants = await grants.ToArrayAsync(cluster.Token);
                            Assert.Equal(2, originalGrants.Length);
                            Assert.All(originalGrants, grant => Assert.Equal("Published", grant.Status));
                            Assert.True(originalGrants.Select(row => row.RevisionId).ToHashSet().SetEquals(originalBootstrap.Documents.Values.Select(Guid.Parse)));
                            var successor = await RunStagedOrdinaryUpdateAsync(client, Cli, ordinaryEnvelope, generation, applied, cluster.StagedPhase, cluster.SuccessorTiming!.Value, call => ObserveStagedSubmit(StagedOperatorPhase.OrdinarySubmit, call), child, cluster.Token);
                            cluster.StagedPhase?.Invoke(StagedOperatorPhase.OrdinaryDelivery);
                            await cluster.VerifyDelivery(channel, successor, pair.Password, cluster.Token);
                            Assert.Equal(originalGrants, await grants.ToArrayAsync(cluster.Token));
                            Assert.False(await applied.WorkloadConfigurationRecipients.AsNoTracking().AnyAsync(row =>
                                row.DeploymentId == deploymentId && row.Generation == successor.Generation, cluster.Token));
                            Assert.Equal(originalReceipts, await receipts.OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync(cluster.Token));
                            Assert.False(await applied.DurableOperationAttempts.AnyAsync(x => x.DeploymentId == deploymentId &&
                                x.Generation == successor.Generation && (x.OperationId == "db-import" || x.OperationId == "service-reference"), cluster.Token));
                            Console.WriteLine("Q320 staged ordinary CLI image update applied and delivery verified");
                            cluster.StagedPhase?.Invoke(StagedOperatorPhase.Terminal);
                        }
                        else
                        {
                            Assert.Equal(2, await applied.ResourceObservationReceipts.CountAsync(cluster.Token));
                            Assert.Empty(await applied.GeneratedCredentialSlots.AsNoTracking().ToArrayAsync(cluster.Token));
                            Assert.Equal(2, await applied.WorkloadConfigurationRecipients.CountAsync(cluster.Token));
                            var deploymentId = Guid.Parse(generation.DeploymentId);
                            var persisted = await applied.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == deploymentId, cluster.Token);
                            Assert.Equal(generation.Generation, persisted.AppliedGeneration);
                            if (cluster.Adoption) Console.WriteLine("Q331 migration boundary terminal-checks-complete");
                        }
                    }
                    await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                    if (cluster?.Adoption == true) Console.WriteLine("Q331 migration boundary composition-stopped");
                    continue;
                }
                if (scenario is "grouped-reference-failure" or "reference-failure")
                {
                    Assert.NotEqual(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new() { DeploymentId = committed!.DeploymentId, Generation = committed.Generation })).Status);
                    await using (var retry = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                    {
                        Assert.Equal(completedReceipts, await retry.ResourceObservationReceipts.AsNoTracking().Select(x => x.Id).ToArrayAsync());
                        Assert.Equal(completedAttempts, await retry.DurableOperationAttempts.CountAsync(x => x.OperationId != "service-reference"));
                        Assert.Null((await retry.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                    }
                    await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                    continue;
                }
                var existing = await client.ExecuteGenerationAsync(new() { DeploymentId = committed!.DeploymentId, Generation = committed.Generation });
                Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, existing.Status);
                Assert.Equal(executionId, existing.ExecutionId);
                Assert.Equal(committed.Generation, existing.Progress.AppliedGeneration);
                Assert.NotNull(existing.Progress.ResourcesReady);
                var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
                var delivered = await delivery.DeliverAsync(new() { RevisionId = grant!.Grant.Document.RevisionId }, new Metadata { { "authorization", "Bearer " + grant.Credential } });
                using var json = JsonDocument.Parse(delivered.Json.Memory);
                var connection = new NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("Connection"u8).GetString());
                Assert.True(connection.Password == pair.Password, "Retained credential changed."); connection.Password = null;
                Assert.Equal("synthetic-shared-material", json.RootElement.GetProperty("Service"u8).GetProperty("credential"u8).GetString());
                await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
            }
            planningBackend?.AssertReads(adopt ? 4 : 2);
            Assert.True(before == await Snapshot(pair), "Transition mutated existing PostgreSQL state.");
            Assert.True(await PasswordUnchanged(passwordGuard, pair), "Transition changed existing password verifier.");
        }
        finally { Directory.Delete(root, true); }
    }
    private static async Task<GenerationRequest> RunStagedOrdinaryUpdateAsync(ManifestOperator.ManifestOperatorClient client,
        Func<string[], bool, CancellationToken, Task<JsonDocument>> invoke, JsonNode envelope, GenerationRequest original,
        ManifestCatalogDbContext catalog, Action<StagedOperatorPhase>? notePhase,
        (TimeProvider Clock, Func<TimeSpan> Remaining) timing, Func<Func<Task<JsonDocument>>, Task<JsonDocument>> observeSubmit, OperatorHostIntegrationTests.CompositionProcess child, CancellationToken token)
    {
        Task<JsonDocument> Cli(string[] args) => invoke(args, false, token);
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryImport);
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) }, cancellationToken: token);
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var revision = imported.Created.Revision.Reference;
        static string Number(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryPlan);
        using var planned = await Cli(["plan", "create", revision.ApplicationRecordId, Number(revision.RevisionNumber),
            "--expected-generation", Number(original.Generation)]);
        var plan = StagedCliData(planned, "plan create", "planned").GetProperty("plan"u8);
        var planId = plan.GetProperty("planId"u8).GetString()!;
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryCheck);
        using var checkedPlan = await Cli(["plan", "check", planId]);
        Assert.Equal(planId, StagedCliData(checkedPlan, "plan check", "current").GetProperty("plan"u8).GetProperty("planId"u8).GetString());
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryCommit);
        using var committed = await Cli(["plan", "commit", planId]);
        var commit = StagedCliData(committed, "plan commit", "committed").GetProperty("commit"u8);
        Assert.Equal(original.DeploymentId, commit.GetProperty("deploymentId"u8).GetString());
        Assert.Equal(original.Generation + 1, commit.GetProperty("generation"u8).GetInt64());
        var generation = new GenerationRequest { DeploymentId = original.DeploymentId, Generation = original.Generation + 1 };
        var number = Number(generation.Generation);
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryExecute);
        using var executed = await Cli(["deployment", "generation", "execute", generation.DeploymentId, number]);
        var ready = StagedCliData(executed, "deployment generation execute", "resourcesReady").GetProperty("progress"u8);
        Assert.True(ready.GetProperty("requiresSeparateWorkloadAdvance"u8).GetBoolean());
        Assert.Equal(original.Generation, ready.GetProperty("appliedGeneration"u8).GetInt64());
        notePhase?.Invoke(StagedOperatorPhase.OrdinarySubmit);
        using var submitted = await observeSubmit(() => Cli(["deployment", "generation", "submit", generation.DeploymentId, number]));
        var submission = StagedCliData(submitted, "deployment generation submit", "submitted").GetProperty("progress"u8);
        Assert.Equal(generation.DeploymentId, submission.GetProperty("deploymentId"u8).GetString());
        Assert.Equal(generation.Generation, submission.GetProperty("generation"u8).GetInt64());
        Assert.Equal(ready.GetProperty("resourcesReady"u8).GetProperty("checkpointId"u8).GetString(),
            submission.GetProperty("resourcesReadyId"u8).GetString());
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryWait);
        var submittedProof = ReadStagedSubmission(submission);
        var deploymentId = Guid.Parse(generation.DeploymentId);
        var operation = await catalog.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == deploymentId &&
            row.Generation == generation.Generation && row.Component == "worker" && row.LocalId == "main" &&
            row.ActionContract == Haby.Kubernetes.InternalDeploymentAction.Update).Select(row => row.OperationId).SingleAsync(token);
        Assert.Equal(operation, submittedProof.Members.Single().OperationId);
        var waitCalls = 0;
        var firstBareDeadline = false;
        string? repeatTiming = null;
        string? repeatRequest = null;
        SuccessorWaitDecision? decision = null;
        var applied = await WaitForSubmittedSuccessorAsync(generation, submittedProof, timing, async (request, ct, checkDispatch) =>
        {
            string[] arguments = ["deployment", "generation", "wait", generation.DeploymentId, number,
                "--request-id", request.RequestId, "--request-ms", Number(request.Settings.RequestMilliseconds)];
            Task<JsonDocument> InvokeWait()
            {
                checkDispatch();
                waitCalls++;
                return invoke(arguments, true, ct);
            }
            JsonDocument result;
            if (waitCalls == 1 && firstBareDeadline)
            {
                (result, repeatTiming) = await child.ObserveStagedRepeatWaitAsync(InvokeWait);
                repeatRequest = request.RequestId;
            }
            else result = await InvokeWait();
            using var waited = result;
            var bareDeadline = waited.RootElement.GetProperty("outcome"u8).ValueEquals("deadline"u8);
            if (waitCalls == 1) firstBareDeadline = bareDeadline;
            return ReadStagedWait(StagedCliData(waited, "deployment generation wait", bareDeadline ? "deadline" : "observed"), bareDeadline);
        }, ct => client.GetGenerationAsync(generation, cancellationToken: ct).ResponseAsync, token,
            noteDecision: value => decision = value);
        var complete = HasExactMigrationCompletion(applied, submittedProof.SubmittedId, generation.Generation);
        if (!complete)
        {
            var evidence = StagedWaitIncompleteEvidence(applied, submittedProof.SubmittedId, generation.Generation, decision, waitCalls > 1);
            Console.WriteLine(evidence);
            if (repeatTiming is not null && applied.RequestId == repeatRequest &&
                evidence == "Q320 staged wait-incomplete BareDeadline ReplyRejected 1 0 0 0 0")
                Console.WriteLine("Q320 staged repeat-wait-timing " + repeatTiming);
        }
        Assert.True(complete);
        return generation;
    }

    private static JsonElement StagedCliData(JsonDocument response, string command, string outcome)
    {
        var root = response.RootElement;
        Assert.Equal(1, root.GetProperty("formatVersion"u8).GetInt32());
        Assert.Equal(command, root.GetProperty("command"u8).GetString());
        Assert.Equal(outcome, root.GetProperty("outcome"u8).GetString());
        return root.GetProperty("data"u8);
    }

    internal static bool HasExactMigrationCompletion(GenerationReadinessReply reply, string? submittedId, long generation) =>
        !string.IsNullOrEmpty(submittedId) && reply.SubmittedId == submittedId && reply.CurrentReady &&
        reply.RetirementCompleted && reply.CurrentApplied && reply.HasAppliedGeneration && reply.AppliedGeneration == generation;

    internal const int StagedSubmitMilliseconds = 75000;
    internal static string StagedSubmitHostOption() =>
        FormattableString.Invariant($"--Haby:WorkloadSubmission:RequestMilliseconds={StagedSubmitMilliseconds}");

    internal static string StagedObservationHostOption() =>
        FormattableString.Invariant($"--Haby:WorkloadObservation:RequestMilliseconds={StagedSuccessorWaitMilliseconds}");

    internal static bool LaterConflict(GenerationWaitRequest request, GenerationReadinessReply reply, string submittedId) =>
        request.Generation == 1 && request.RequestId.Length != 0 && reply.RequestId == request.RequestId &&
        submittedId.Length != 0 && reply.SubmittedId == submittedId && reply is
        {
            Outcome: "observed", Stop: "Complete", Replayed: false, CurrentApplied: false, CurrentReady: false,
            OriginalRequestReady: false, OriginalRequestApplied: false, RetirementCompleted: false, Total: 1,
            Members: [{ Subject: "Workload/worker/main", Temporary: false, Outcome: "Conflict", Code: "owned-state-conflict" }]
        };

    private static async Task<(Haby.Kubernetes.DeploymentIntent, Haby.Kubernetes.DeploymentReceipt)> ReadMigrationActionAsync(
        string catalog, GenerationWaitRequest request, Haby.Operator.Contracts.WorkloadSubmissionProgress progress, CancellationToken token)
    {
        if (progress.DeploymentId != request.DeploymentId || progress.Generation != request.Generation ||
            progress.Members is not [{ Component: "worker", Workload: "main", OperationId: { Length: > 0 } operation }])
            throw new InvalidDataException("Migration member unavailable.");
        var id = Guid.Parse(request.DeploymentId);
        await using var db = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
        var action = (await AppliedMemberFacts.ReadSelectedActionsAsync(db, id, [(request.Generation, operation)], token))
            [(request.Generation, operation)];
        var intent = Haby.Kubernetes.DeploymentIntents.Decode(action.Intent.Payload);
        if (action.Intent is not { Component: "worker", LocalId: "main", ActionContract: Haby.Kubernetes.InternalDeploymentAction.AdoptedDeploy } ||
            intent is not { Component: "worker", Workload: "main", TargetGeneration: 1, AdoptsObject: true } ||
            intent.Owner != id || intent.ManagedWorkload != action.Intent.ManagedIdentity || intent.Operation != action.Intent.Marker)
            throw new InvalidDataException("Migration action differs.");
        return (intent, Haby.Kubernetes.DeploymentIntents.DecodeReceipt(action.Output.Payload));
    }

    private static void NotePendingMigration(StagedWorkloadCluster cluster, GenerationReadinessReply reply, string submittedId)
    {
        if (cluster.Adoption && submittedId.Length > 0 && reply.SubmittedId == submittedId && !reply.CurrentReady &&
            reply.Members is [{ Outcome: "Pending", Code: "rollout-pending" }])
            cluster.PendingMigrationReadiness?.Invoke();
    }

    private static async Task<GenerationReadinessReply> WaitMigrationAsync(ManifestOperator.ManifestOperatorClient client,
        GenerationWaitRequest request, string step, string expectedSubmittedId, CancellationToken token)
    {
        Console.WriteLine($"Q331 migration wait {step} entry");
        var reply = await CallMigrationWaitAsync(
            () => client.WaitGenerationAsync(request, cancellationToken: token).ResponseAsync, step);
        Console.WriteLine($"Q331 migration wait {step} {MigrationWaitEvidence(reply, expectedSubmittedId)}");
        return reply;
    }

    private static async Task<GenerationReadinessReply> CallMigrationWaitAsync(
        Func<Task<GenerationReadinessReply>> call, string step)
    {
        GenerationReadinessReply reply;
        try
        {
            reply = await call();
        }
        catch (RpcException error)
        {
            var reason = error.StatusCode switch
            {
                StatusCode.Cancelled => "rpc-cancelled",
                StatusCode.DeadlineExceeded => "rpc-deadline",
                _ => "rpc-failed"
            };
            Console.WriteLine($"Q331 migration wait {step} no-reply {reason}");
            throw;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"Q331 migration wait {step} no-reply caller-cancelled");
            throw;
        }

        return reply;
    }

    internal static string MigrationWaitEvidence(GenerationReadinessReply reply, string expectedSubmittedId)
    {
        var outcome = reply.Outcome is "observed" or "invalidRequest" or "notFound" or "unsupportedShape" or "unknown" or
            "conflict" or "refused" or "canceled" or "deadline" or "unavailable" ? reply.Outcome : "other";
        var stop = reply.Stop switch
        {
            "Complete" or "CallLimit" or "RequestDeadline" or "Canceled" or "Interrupted" => reply.Stop,
            "" => "none",
            _ => "other"
        };
        var checkpoint = expectedSubmittedId.Length == 0 || !reply.HasSubmittedId ? "missing" :
            expectedSubmittedId == reply.SubmittedId ? "match" : "different";
        var memberStatus = reply.Members.Count == 0 ? "none" : "multiple";
        var memberCode = "none";
        if (reply.Members is [var member])
        {
            memberStatus = member.Outcome is "Ready" or "Pending" or "Conflict" or "Unavailable" or "Refused" or
                "NotSubmitted" or "NotObserved" ? member.Outcome : "other";
            memberCode = member.Code is "ready" or "rollout-pending" or "status-invalid" or "progress-deadline" or
                "owned-state-conflict" or "input-invalid" or "object-absent" or "api-access-denied" or "api-rejected" or
                "observation-unavailable" ? member.Code : "other";
        }
        return $"return {outcome} {stop} {(reply.CurrentReady ? 1 : 0)} {(reply.RetirementCompleted ? 1 : 0)} {(reply.CurrentApplied ? 1 : 0)} {checkpoint} {memberStatus} {memberCode}";
    }

    private static async Task<WorkloadSubmissionReply> SubmitMigrationAsync(ManifestOperator.ManifestOperatorClient client,
        GenerationRequest generation, string step, CancellationToken token)
    {
        WorkloadSubmissionReply reply;
        try
        {
            reply = await client.SubmitGenerationAsync(generation, cancellationToken: token);
        }
        catch (RpcException error)
        {
            var reason = error.StatusCode switch
            {
                StatusCode.Cancelled => "rpc-cancelled",
                StatusCode.DeadlineExceeded => "rpc-deadline",
                _ => "rpc-failed"
            };
            Console.WriteLine($"Q331 migration submit {step} no-reply none {reason}");
            throw;
        }
        catch (OperationCanceledException)
        {
            Console.WriteLine($"Q331 migration submit {step} no-reply none caller-cancelled");
            throw;
        }
        var outcome = reply.Outcome is "submitted" or "stopped" or "cancelled" or "unavailable" or "unsupportedShape" or "notFound" ? reply.Outcome : "other";
        var stage = reply.Stage switch
        {
            "Inspection" or "Recovery" or "Documents" or "Identity" or "Publication" or "Deployment" => reply.Stage,
            "" => "none",
            _ => "other"
        };
        var closedReason = reply.Reason switch
        {
            "cancelled" or "input-unavailable" or "storage-unavailable" or "resources-not-ready" or "submission-proof-unavailable" or
                "configuration-incomplete" or "adoption-baseline-refused" or "adoption-proof-unavailable" or "adoption-api-unavailable" or
                "resource-reuse-conflict" or "resource-reuse-connectivity" or "resource-reuse-unavailable" => reply.Reason,
            "" => "none",
            _ => "other"
        };
        Console.WriteLine($"Q331 migration submit {step} {outcome} {stage} {closedReason}");
        return reply;
    }

    private static async Task ConfigureDeferredWorkloadAsync(ManifestOperator.ManifestOperatorClient client, JsonNode envelope,
        string catalog, string environment, int deliveryPort, StagedWorkloadCluster? cluster,
        WorkloadPlanAbsenceFixture? planningBackend, SecretMetadata? clusterToken)
    {
        var declaration = JsonNode.Parse("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"cluster","environment":"pilot"},"spec":{
             "revision":1,"providerKind":"kubernetes/v1","configurationContract":"haby.kubernetes.connection/v1","implementationId":"haby.kubernetes/v1",
             "properties":{"endpoint":"https://127.0.0.1:6443"},"secretRefs":{"bearer-token":{"secretName":"cluster-token","version":1}}}}
            """u8)!;
        if (cluster is not null)
        {
            declaration["spec"]!["properties"]!["endpoint"] = cluster.KubernetesEndpoint;
            declaration["spec"]!["properties"]!["serverCaPem"] = await File.ReadAllTextAsync(Path.Combine(cluster.CredentialsDirectory, "ca.crt"), cluster.Token);
            // The disposable K3s CA has no revocation service; keep exact CA and hostname validation.
            declaration["spec"]!["properties"]!["tls"] = JsonNode.Parse("""{"mode":"customCa","revocation":"noCheck"}"""u8);
            declaration["spec"]!["secretRefs"] = JsonNode.Parse("""
                {"client-certificate":{"secretName":"cluster-certificate","version":1},"client-private-key":{"secretName":"cluster-key","version":1}}
                """u8);
        }
        var environmentId = EnvironmentRecordId.Parse(environment);
        if (planningBackend is not null)
        {
            Assert.Equal(environment, clusterToken!.EnvironmentRecordId);
            var secret = new SecretRef(SecretId.Parse(clusterToken.SecretId), SecretVersionId.Parse(Assert.Single(clusterToken.Versions).VersionId));
            planningBackend.ConfigureDeclaration(declaration["spec"]!["properties"]!, environmentId, secret);
        }
        var provider = await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8(declaration.ToJsonString()) });
        Assert.Equal(ProviderStatus.Created, provider.Status);
        if (cluster is not null)
            Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
            {
                Environment = "pilot", Alias = "kubernetes.primary", ExpectedAbsent = true,
                Target = new() { Name = "cluster", Revision = 1 }
            }, cancellationToken: cluster.Token)).Status);
        else
        {
            // Administrative fixture pin only for the case without a cluster.
            await using var setup = WorkloadServices(catalog,
                kubernetesProbe: planningBackend is null ? null : planningBackend.CheckFixtureConfigurationAsync);
            var alias = await setup.GetRequiredService<IProviderAliasStore>().ChangeAsync(
                environmentId, ProviderAlias.Create("kubernetes.primary"), null,
                new(ProviderInstanceId.Parse(provider.Provider.InstanceId), ProviderConfigurationRevisionNumber.Create(1)),
                "fixture", default);
            Assert.Equal(ProviderAliasChangeOutcome.Changed, alias.Outcome);
        }
        var placement = JsonNode.Parse("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"KubernetesPlacement","metadata":{"name":"standard","revision":1},"spec":{"namespace":"test"}}
            """u8)!;
        if (cluster is not null)
        {
            placement["spec"]!["namespace"] = cluster.Namespace;
            placement["spec"]!["runtimeConfiguration"] = new JsonObject
            {
                ["endpoint"] = $"https://{cluster.DeliveryHost}:{deliveryPort}/",
                ["tls"] = new JsonObject { ["mode"] = "custom-ca", ["caPem"] = cluster.DeliveryCa },
                ["client"] = new JsonObject { ["totalTimeoutSeconds"] = 30 }
            };
            DurableDeploymentPlanningTests.ApplyPortsAndProbes(placement["spec"]!);
            if (cluster.Adoption)
            {
                placement["spec"]!["service"] = JsonNode.Parse("""{"enabled":true}"""u8);
                placement["spec"]!["headlessService"] = JsonNode.Parse("""{"enabled":true}"""u8);
                placement["spec"]!["ingress"] = JsonNode.Parse("""{"enabled":true,"domain":"example.test","className":"fixture"}"""u8);
            }
        }
        Assert.Equal(PlacementStatus.Created, (await client.ImportPlacementAsync(new()
        {
            Environment = "pilot", ProviderAlias = "kubernetes.primary", Payload = ByteString.CopyFromUtf8(placement.ToJsonString())
        })).Status);
        Assert.Equal(PlacementSelectionStatus.Created, (await client.ApplyPlacementSelectionAsync(new()
        {
            Environment = "pilot", ProviderAlias = "kubernetes.primary", Target = new() { Kind = "environment" },
            PlacementName = "standard", Revision = 1, ExpectedAbsence = true
        })).Status);
        envelope["manifest"]!["spec"]!["components"]!["worker"]!["workloads"] = JsonNode.Parse("""
            {"main":{"type":"kubernetes.workload/v1alpha1","providerRef":"kubernetes.primary","properties":{"image":{"reference":"registry.example/app:v1"}}}}
            """u8);
        if (cluster is not null)
        {
            var worker = envelope["manifest"]!["spec"]!["components"]!["worker"]!;
            worker["documents"]!["other"] = JsonNode.Parse("""{"fileName":"other.json","format":"json","template":{}}"""u8);
            var properties = worker["workloads"]!["main"]!["properties"]!;
            properties["image"]!["reference"] = cluster.Image;
            if (cluster.Adoption)
            {
                properties["nameOverride"] = "migration-consumer";
                properties["routes"] = JsonNode.Parse("""[{"hostLabel":"migration","path":"/","pathType":"Prefix","port":"web"}]"""u8);
            }
            properties["containerName"] = "configured-consumer";
            properties["configuration"] = JsonNode.Parse("""{"documents":["settings","other"]}"""u8);
            properties["overrides"] = JsonNode.Parse("""{"minReadySeconds":1,"resources":{"requests":{"cpu":"100m","memory":"128Mi"},"limits":{"cpu":"1","memory":"512Mi"}}}"""u8);
        }
    }

}


internal enum StagedOperatorPhase
{
    Setup, InitialPlan, InitialResources, InitialSubmit, InitialWait, InitialDelivery, OrdinaryImport,
    OrdinaryChangeSet, OrdinaryPlan, OrdinaryCheck, OrdinaryCommit, OrdinaryExecute, OrdinarySubmit, OrdinaryWait, OrdinaryDelivery, Terminal
}
