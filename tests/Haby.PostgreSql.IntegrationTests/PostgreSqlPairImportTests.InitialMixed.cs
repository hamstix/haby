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
using ImportStatus = Haby.Operator.Contracts.ResourceImportRequestStatus;
using ProviderSelector = Haby.Operator.Contracts.ProviderSelector;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    [Fact]
    public Task Public_initial_mixed_generation_reuses_its_original_authority_in_a_successive_revision() =>
        Public_initial_mixed_Import_and_Reference_delivers_only_complete_generation_after_restart("successive");

    [Theory]
    [InlineData("success")]
    [InlineData("import-failure")]
    [InlineData("reference-failure")]
    [InlineData("missing-capability")]
    [InlineData("incomplete-pair")]
    [InlineData("staged-workload")]
    [InlineData("managed-import")]
    public Task Public_initial_mixed_Import_and_Reference_delivers_only_complete_generation_after_restart(string scenario) =>
        RunInitialMixedAsync(scenario);

    internal sealed record StagedWorkloadCluster(string KubernetesEndpoint, string CredentialsDirectory, string DeliveryCertificate,
        string DeliveryCa, string DeliveryHost, string Namespace, string Image, Func<CancellationToken, Task> RequireNoWorkloads,
        Func<GrpcChannel, GenerationRequest, string, CancellationToken, Task> VerifyDelivery, CancellationToken Token)
    {
        internal AdoptionSource? Adoption { get; init; }
        internal string? PreviousImage { get; init; }
        internal Func<CancellationToken, Task>? VerifyPrevious { get; init; }
        internal Action<bool>? PendingMigrationReadiness { get; init; }
        internal Func<Uri, string, string[], bool, CancellationToken, Task<JsonDocument>>? OperatorCli { get; init; }
        internal string? OrdinaryUpdateImage { get; init; }
        internal Action<StagedOperatorPhase>? StagedPhase { get; init; }
        internal (TimeProvider Clock, Func<TimeSpan> Remaining)? SuccessorTiming { get; init; }
    }

    internal Task RunStagedWorkloadAsync(StagedWorkloadCluster cluster) => RunInitialMixedAsync("staged-workload", cluster);

    private async Task RunInitialMixedAsync(string scenario, StagedWorkloadCluster? cluster = null)
    {
        var managedImport = scenario == "managed-import";
        var stagedWorkload = managedImport || scenario == "staged-workload";
        var capability = "sample.fixture-management/v1";
        var binary = Environment.GetEnvironmentVariable("HABY_COMPOSITION_SAMPLE_PATH");
        Assert.True(Path.IsPathFullyQualified(binary!) && File.Exists(binary), "Published nonfriend composition sample required.");
        var pair = await ExistingPair();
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
            JsonNode? successorEnvelope = null;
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
                if (cluster?.Adoption is { } migrationMode)
                    hostArguments = [.. hostArguments, .. MigrationHostOptions(migrationMode)];
                else if (startup == 1 && cluster?.OrdinaryUpdateImage is not null)
                    hostArguments = [.. hostArguments, StagedSubmitHostOption(), StagedObservationHostOption()];
                var interruptImport = stagedWorkload && startup == 0 && cluster is null;
                if (interruptImport)
                    hostArguments = [.. hostArguments, "--Sample:InterruptStagedImport=true"];
                if (managedImport)
                    hostArguments = [.. hostArguments, "--Sample:EnableFixtureManagement=true"];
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
                    if (scenario == "missing-capability") envelope["manifest"]!["spec"]!["resources"]!["service"]!["type"] = "sample.import/v1";
                    if (stagedWorkload)
                    {
                        if (cluster is null)
                            await Secret("cluster-token", "ProviderAdministrator", "fixture-token");
                        else
                        {
                            await Secret("cluster-certificate", "ProviderAdministrator", await File.ReadAllTextAsync(Path.Combine(cluster.CredentialsDirectory, "admin.crt"), cluster.Token));
                            await Secret("cluster-key", "ProviderAdministrator", await File.ReadAllTextAsync(Path.Combine(cluster.CredentialsDirectory, "admin.key"), cluster.Token));
                        }
                        await ConfigureDeferredWorkloadAsync(client, envelope, catalog, environment.Environment.RecordId, deliveryPort, cluster);
                    }
                    ConfigurePreviousSourceStartupProfile(envelope, cluster?.Adoption);
                    var authored = new EnvelopeRequest { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) };
                    if (cluster?.Adoption == AdoptionSource.PreviousSource)
                    {
                        successorEnvelope = envelope.DeepClone();
                        successorEnvelope["applicationVersion"] = "migration-successor";
                        var workload = successorEnvelope["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["properties"]!;
                        workload["image"]!["reference"] = cluster.Image;
                        workload["configuration"] = JsonNode.Parse("""{"documents":["settings"]}"""u8);
                    }
                    if (cluster?.OrdinaryUpdateImage is { } ordinaryImage)
                    {
                        ordinaryEnvelope = envelope.DeepClone();
                        ordinaryEnvelope["applicationVersion"] = "staged-image-update";
                        ordinaryEnvelope["manifest"]!["spec"]!["components"]!["worker"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = ordinaryImage;
                    }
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
                    var request = new CreateResourceImportChangeSetRequest
                    {
                        RequestId = Guid.NewGuid().ToString(),
                        EnvironmentRecordId = environment.Environment.RecordId,
                        Reference = next.Created.Revision.Reference,
                        InputFormat = PostgreSqlImportPreparer.NamesFormat,
                        InputJson = ByteString.CopyFromUtf8(PostgreSqlImportPreparer.Encode(new(pair.Database, pair.Login, pair.Input.Schema)).Json),
                        CredentialMaterial = ByteString.CopyFromUtf8(pair.Password),
                        CredentialSlot = "application-password"
                    };
                    Assert.Equal(ImportStatus.ImportNotSupported, (await client.CreateResourceImportChangeSetAsync(request.Clone())).Status);
                    await OperatorHostIntegrationTests.AuthDenied(async () => await new ManifestOperator.ManifestOperatorClient(channel).StageResourceImportAsync(request.Clone()));
                    var staged = await client.StageResourceImportAsync(request); request.CredentialMaterial = ByteString.Empty;
                    Assert.Equal(ImportStatus.Pending, staged.Status);
                    var changeRequest = new CreateChangeSetRequest
                    {
                        EnvironmentId = "pilot",
                        Reference = next.Created.Revision.Reference,
                        Precondition = PlanningPrecondition.ExpectedAbsence,
                        Acquisitions = new()
                    };
                    foreach (var resource in new[] { "db", "app-login" }) changeRequest.Acquisitions.Resources.Add(new ResourceAcquisitionMember
                    {
                        Resource = resource,
                        Mode = AcquisitionMode.ImportUseAndRetain,
                        ImportRequestId = request.RequestId
                    });
                    changeRequest.Acquisitions.Resources.Add(new ResourceAcquisitionMember
                    {
                        Resource = "service",
                        Mode = AcquisitionMode.Reference,
                        Input = new() { Format = "sample.reference-input/v1", Json = "{\"Identity\":\"sample-service\"}" }
                    });
                    if (cluster?.Adoption is { } source)
                    {
                        var clusterProvider = await client.GetProviderAsync(new() { Environment = "pilot", Name = "cluster", Revision = 1 }, cancellationToken: cluster.Token);
                        Assert.Equal(ProviderStatus.Found, clusterProvider.Status);
                        changeRequest.Acquisitions.WorkloadAdoption = new() { Source = source };
                        var member = new AdoptionWorkloadRequest { Component = "worker", Workload = "main", Scope = cluster.Namespace,
                            ProviderInstanceId = clusterProvider.Provider.InstanceId, ProviderConfigurationRevision = 1 };
                        member.Objects.AddRange([
                            new() { Role = "deployment", Action = AdoptionAction.Adopt },
                            new() { Role = "service", Action = AdoptionAction.Adopt },
                            new() { Role = "ingress", Action = AdoptionAction.Adopt },
                            new() { Role = "service-account", Action = AdoptionAction.Create },
                            new() { Role = "headless", Action = AdoptionAction.Create }
                        ]);
                        changeRequest.Acquisitions.WorkloadAdoption.Members.Add(member);
                    }
                    await OperatorHostIntegrationTests.AuthDenied(async () => await new ManifestOperator.ManifestOperatorClient(channel).CreateChangeSetAsync(changeRequest));
                    if (scenario is "incomplete-pair" or "missing-capability")
                    {
                        if (scenario == "incomplete-pair") changeRequest.Acquisitions.Resources.RemoveAt(0);
                        Assert.Equal(scenario == "incomplete-pair" ? PlanningStatus.ImportNotSupported : PlanningStatus.ReferenceNotSupported,
                            (await client.CreateChangeSetAsync(changeRequest)).Status);
                        await using (var refused = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        {
                            Assert.Empty(await refused.DurableChangeSets.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await refused.ApplicationDeployments.AsNoTracking().ToArrayAsync());
                            Assert.Empty(await refused.ResourceManagement.AsNoTracking().ToArrayAsync());
                        }
                        await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                        break;
                    }
                    if (interruptImport)
                    {
                        var changedMaterial = request.Clone();
                        changedMaterial.CredentialMaterial = ByteString.CopyFromUtf8("different-synthetic-material");
                        Assert.Equal(ImportStatus.Conflict, (await client.StageResourceImportAsync(changedMaterial)).Status);

                        var foreign = await client.CreateEnvironmentAsync(new() { Name = "foreign" });
                        Assert.Equal(EnvironmentStatus.Created, foreign.Status);
                        var foreignEnvironment = changeRequest.Clone();
                        foreignEnvironment.EnvironmentId = "foreign";
                        Assert.NotEqual(PlanningStatus.Created, (await client.CreateChangeSetAsync(foreignEnvironment)).Status);

                        var foreignResource = changeRequest.Clone();
                        foreignResource.Acquisitions.Resources[0].Resource = "other-db";
                        Assert.NotEqual(PlanningStatus.Created, (await client.CreateChangeSetAsync(foreignResource)).Status);

                        var foreignRequest = changeRequest.Clone();
                        foreignRequest.Acquisitions.Resources[0].ImportRequestId = Guid.NewGuid().ToString();
                        Assert.NotEqual(PlanningStatus.Created, (await client.CreateChangeSetAsync(foreignRequest)).Status);

                        var foreignApp = envelope.DeepClone();
                        foreignApp["manifest"]!["metadata"]!["id"] = "foreign-consumer";
                        var other = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(foreignApp.ToJsonString()) });
                        Assert.Equal(ImportReply.OutcomeOneofCase.Created, other.OutcomeCase);
                        var foreignApplication = changeRequest.Clone();
                        foreignApplication.Reference = other.Created.Revision.Reference;
                        Assert.NotEqual(PlanningStatus.Created, (await client.CreateChangeSetAsync(foreignApplication)).Status);

                        var newer = envelope.DeepClone();
                        newer["applicationVersion"] = "v2";
                        var newRevision = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(newer.ToJsonString()) });
                        Assert.Equal(ImportReply.OutcomeOneofCase.Created, newRevision.OutcomeCase);
                        var staleRequest = changeRequest.Clone();
                        staleRequest.Reference = newRevision.Created.Revision.Reference;
                        Assert.NotEqual(PlanningStatus.Created, (await client.CreateChangeSetAsync(staleRequest)).Status);

                        await using var rejected = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                        Assert.Empty(await rejected.DurableChangeSets.AsNoTracking().ToArrayAsync());
                        Assert.Empty(await rejected.ApplicationDeployments.AsNoTracking().ToArrayAsync());
                    }
                    if (managedImport)
                    {
                        var unsupported = changeRequest.Clone();
                        unsupported.Acquisitions.Resources[0].Management = new() { Capability = "sample.unregistered/v1" };
                        Assert.Equal(PlanningStatus.ProviderCapabilityMismatch, (await client.CreateChangeSetAsync(unsupported)).Status);
                        var wrongAdapter = changeRequest.Clone();
                        wrongAdapter.Acquisitions.Resources[1].Management = new() { Capability = capability };
                        Assert.Equal(PlanningStatus.ProviderCapabilityMismatch, (await client.CreateChangeSetAsync(wrongAdapter)).Status);
                        var reference = changeRequest.Clone();
                        reference.Acquisitions.Resources[2].Management = new() { Capability = capability };
                        Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreateChangeSetAsync(reference)).Status);
                        changeRequest.Acquisitions.Resources[0].Management = new() { Capability = capability };
                    }
                    PlanningReply change;
                    if (managedImport)
                    {
                        var competitor = changeRequest.Clone();
                        competitor.Acquisitions.Resources[0].Management.Capability = "sample.fixture-alternative/v1";
                        using var first = client.CreateChangeSetAsync(changeRequest);
                        using var second = client.CreateChangeSetAsync(competitor);
                        var results = await Task.WhenAll(first.ResponseAsync, second.ResponseAsync);
                        change = Assert.Single(results, x => x.Status == PlanningStatus.Created);
                        Assert.Single(results, x => x.Status == PlanningStatus.InvalidRequest);
                        if (change == results[1]) changeRequest = competitor;
                        capability = changeRequest.Acquisitions.Resources[0].Management.Capability;
                    }
                    else if (cli is not null)
                    {
                        var acquisitions = Path.Combine(root, "staged-acquisitions.json");
                        await using (var file = new FileStream(acquisitions, FileMode.CreateNew, FileAccess.Write))
                        {
                            using var writer = new Utf8JsonWriter(file);
                            writer.WriteStartObject(); writer.WriteStartArray("resources"u8);
                            foreach (var member in changeRequest.Acquisitions.Resources)
                            {
                                writer.WriteStartObject(); writer.WriteString("resource"u8, member.Resource);
                                if (member.Mode == AcquisitionMode.ImportUseAndRetain)
                                {
                                    writer.WriteString("mode"u8, "importUseAndRetain"u8);
                                    writer.WriteString("importRequestId"u8, member.ImportRequestId);
                                }
                                else
                                {
                                    Assert.Equal(AcquisitionMode.Reference, member.Mode);
                                    writer.WriteString("mode"u8, "reference"u8);
                                    writer.WriteStartObject("input"u8); writer.WriteString("format"u8, member.Input.Format);
                                    writer.WritePropertyName("input"u8); writer.WriteRawValue(member.Input.Json); writer.WriteEndObject();
                                }
                                writer.WriteEndObject();
                            }
                            writer.WriteEndArray(); writer.WriteEndObject();
                        }
                        cluster?.StagedPhase?.Invoke(StagedOperatorPhase.InitialChangeSet);
                        using var stagedIntent = await Cli(["changeset", "create", changeRequest.Reference.ApplicationRecordId,
                            changeRequest.Reference.RevisionNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
                            "--expected-absence", "--acquisitions", acquisitions]);
                        var stagedReview = StagedCliData(stagedIntent, "changeset create", "created").GetProperty("changeSet"u8);
                        var exactRevision = stagedReview.GetProperty("reference"u8);
                        Assert.Equal(changeRequest.Reference.ApplicationRecordId, exactRevision.GetProperty("applicationRecordId"u8).GetString());
                        Assert.Equal(changeRequest.Reference.RevisionNumber, exactRevision.GetProperty("revisionNumber"u8).GetInt64());
                        change = new() { Status = PlanningStatus.Created, ChangeSet = new() { ChangeSetId = stagedReview.GetProperty("changeSetId"u8).GetString()! } };
                        cluster?.StagedPhase?.Invoke(StagedOperatorPhase.InitialResources);
                    }
                    else
                    {
                        change = await client.CreateChangeSetAsync(changeRequest);
                        Assert.Equal(PlanningStatus.Created, change.Status);
                    }
                    Assert.Equal(change.ChangeSet.ChangeSetId, (await client.CreateChangeSetAsync(changeRequest)).ChangeSet.ChangeSetId);
                    committed = await Confirm(change.ChangeSet.ChangeSetId);
                    if (managedImport)
                    {
                        var downgrade = changeRequest.Clone();
                        downgrade.Acquisitions.Resources[0].Management = null;
                        Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreateChangeSetAsync(downgrade)).Status);
                    }
                    Assert.Equal(change.ChangeSet.ChangeSetId, (await client.CreateChangeSetAsync(changeRequest)).ChangeSet.ChangeSetId);
                    var incompleteReplay = changeRequest.Clone();
                    incompleteReplay.Acquisitions.Resources.RemoveAt(incompleteReplay.Acquisitions.Resources.Count - 1);
                    Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreateChangeSetAsync(incompleteReplay)).Status);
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
                            if (managedImport)
                            {
                                Assert.Null((await pending.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                                Assert.All(await pending.ResourceManagement.AsNoTracking().Where(x => x.Resource != "service").ToArrayAsync(), x =>
                                {
                                    Assert.Equal(ResourceOrigin.Imported, x.Origin);
                                    Assert.Equal(ResourceLifecycleAuthority.UseAndRetain, x.Authority);
                                });
                            }
                        }
                        Assert.Equal("resources-not-ready", (await client.SubmitGenerationAsync(generation)).Reason);
                        await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                        continue;
                    }
                    if (scenario == "import-failure") await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" NOLOGIN");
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
                    if (scenario is "import-failure" or "reference-failure")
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
                        if (scenario == "import-failure") await Sql(Control(), $"ALTER ROLE \"{pair.Login}\" LOGIN");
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
                        Assert.All(owned.Where(x => x.Resource != "service"), x => { Assert.Equal(ResourceOrigin.Imported, x.Origin); Assert.Equal(ResourceLifecycleAuthority.UseAndRetain, x.Authority); });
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
                        var reuse = await client.CreateChangeSetAsync(new()
                        {
                            EnvironmentId = "pilot",
                            Reference = successor.Created.Revision.Reference,
                            Precondition = PlanningPrecondition.ExpectedGeneration,
                            ExpectedGeneration = committed.Generation
                        });
                        Assert.Equal(PlanningStatus.Created, reuse.Status);
                        var predecessor = committed;
                        var predecessorExecution = executionId;
                        committed = await Confirm(reuse.ChangeSet.ChangeSetId);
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
                    async Task Secret(string name, string purpose, string material) => Assert.Equal(SecretStatus.Created, (await client.CreateSecretAsync(new() { Environment = "pilot", Name = name, Purpose = purpose, RequestId = Guid.NewGuid().ToString(), Material = ByteString.CopyFromUtf8(material) })).Status);
                    async Task<DurableCommitSummary> Confirm(string change)
                    {
                        var plan = await client.CreatePlanAsync(new() { ChangeSetId = change }); Assert.Equal(PlanningStatus.Planned, plan.Status);
                        Assert.Equal(stagedWorkload, plan.Plan.RequiresSeparateWorkloadAdvance);
                        if (managedImport)
                        {
                            var planned = Assert.Single(plan.Plan.ResourceManagement);
                            Assert.Equal("db", planned.Resource);
                            Assert.Equal(capability, planned.Capability);
                        }
                        else Assert.Empty(plan.Plan.ResourceManagement);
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
                        var commit = await client.CommitDesiredStateAsync(new() { ChangeSetId = change, PlanId = plan.Plan.PlanId }); Assert.Equal(CommitStatus.Committed, commit.Status); return commit.Commit;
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
                    if (managedImport)
                    {
                        var authority = Assert.Single(replay.ResourceManagement);
                        Assert.Equal("db", authority.Resource);
                        Assert.Equal(capability, authority.Capability);
                        Assert.Equal(committed.PlanId, authority.PlanId);
                        Assert.Equal(committed.TechnicalActorId, authority.TechnicalActorId);
                    }
                    else Assert.Empty(replay.ResourceManagement);
                    await using (var saved = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                    {
                        var receipts = await saved.ResourceObservationReceipts.AsNoTracking().Select(x => x.Id).ToArrayAsync();
                        Assert.Equal(2, receipts.Length);
                        Assert.Contains(completedReceipts[0], receipts);
                        if (managedImport)
                        {
                            var association = await saved.ResourceManagement.AsNoTracking().SingleAsync(x => x.Resource == "db");
                            Assert.Equal(ResourceOrigin.Imported, association.Origin);
                            Assert.Equal(ResourceLifecycleAuthority.UseAndRetain, association.Authority);
                            Assert.Equal(association.Id.ToString(), Assert.Single(replay.ResourceManagement).ManagementId);
                            Assert.Single(await saved.ProtectedApplicationCredentials.AsNoTracking().Where(x =>
                                x.Resource == "app-login" && x.ConfirmedReceipt != null).ToArrayAsync());
                        }
                        Assert.Equal(completedAttempts, await saved.DurableOperationAttempts.CountAsync(x => x.OperationId != "service-reference"));
                        Assert.Empty(await saved.ActionIntents.AsNoTracking().ToArrayAsync());
                        Assert.Null((await saved.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                    }
                    if (cluster is null)
                    {
                        await using (var proofStore = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        {
                            var checkpoint = await proofStore.GenerationStageCheckpoints.AsNoTracking().SingleAsync();
                            var stale = "v1:" + new string('0', 64);
                            Assert.NotEqual(checkpoint.InputFingerprint, stale);
                            var row = proofStore.GenerationStageCheckpoints.Where(x => x.Id == checkpoint.Id);
                            Assert.Equal(1, await row.ExecuteUpdateAsync(u => u.SetProperty(x => x.InputFingerprint, stale)));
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
                                Assert.Equal(1, await row.ExecuteUpdateAsync(u => u.SetProperty(x => x.InputFingerprint, checkpoint.InputFingerprint)));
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
                        Assert.Equal("input-unavailable", refused.Reason);
                        Assert.Equal("Documents", refused.Stage);
                        await using var revoked = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                        Assert.Empty(await revoked.ActionIntents.AsNoTracking().ToArrayAsync());
                        Assert.Equal(2, await revoked.ResourceObservationReceipts.CountAsync());
                        Assert.Single(await revoked.GenerationStageCheckpoints.AsNoTracking().ToArrayAsync());
                        Assert.Null((await revoked.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                    }
                    else
                    {
                        await cluster.RequireNoWorkloads(cluster.Token);
                        if (cluster.Adoption is not null)
                        {
                            Assert.Equal("adoption-manager-handoff-required", (await client.SubmitGenerationAsync(generation, cancellationToken: cluster.Token)).Reason);
                            await cluster.RequireNoWorkloads(cluster.Token);
                            generation.AdoptionManagerHandoff = true;
                        }
                        var generationArgument = generation.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        WorkloadSubmissionReply submitted;
                        if (cli is null)
                            submitted = cluster.Adoption is null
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
                            submitted = new()
                            {
                                Outcome = "submitted",
                                Progress = new()
                                {
                                    ResourcesReadyId = progress.GetProperty("resourcesReadyId"u8).GetString()!,
                                    SubmittedId = progress.GetProperty("submittedId"u8).GetString()!
                                }
                            };
                        }
                        string? observedSubmittedId = null;
                        if (cluster.Adoption == AdoptionSource.HabyDelivery)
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
                            RequestId = Guid.NewGuid().ToString("N"),
                            Settings = MigrationWaitSettings(cluster.Adoption, successor: false)
                        };
                        GenerationReadinessReply ready;
                        if (cli is null)
                            ready = cluster.Adoption is null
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
                        NotePendingMigration(cluster, ready, observedSubmittedId ?? submitted.Progress.SubmittedId, successor: false);
                        if (cluster.Adoption is not null)
                            Assert.True(HasExactMigrationCompletion(ready, observedSubmittedId ?? submitted.Progress.SubmittedId, generation.Generation));
                        Assert.True(ready.CurrentReady);
                        Assert.True(ready.RetirementCompleted);
                        Assert.True(ready.CurrentApplied);
                        Assert.Equal(generation.Generation, ready.AppliedGeneration);
                        if (successorEnvelope is not null)
                        {
                            await cluster.VerifyPrevious!(cluster.Token);
                            await using (var baseline = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                            {
                                Assert.Empty(await baseline.RuntimeIdentityBindings.AsNoTracking().ToArrayAsync(cluster.Token));
                                Assert.Empty(await baseline.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync(cluster.Token));
                                Assert.Empty(await baseline.WorkloadConfigurationRecipients.AsNoTracking().ToArrayAsync(cluster.Token));
                            }
                            Console.WriteLine("Q331 migration boundary previous-proven");
                            var receipt = new MigrationSuccessorEvidence();
                            WorkloadSubmissionReply successorSubmit;
                            try
                            {
                                receipt.Begin(MigrationSuccessorStage.Import);
                                var next = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(successorEnvelope.ToJsonString()) }, cancellationToken: cluster.Token);
                                receipt.Reply(next.OutcomeCase);
                                Assert.Equal(ImportReply.OutcomeOneofCase.Created, next.OutcomeCase);
                                receipt.Begin(MigrationSuccessorStage.ChangeSet);
                                var change = await client.CreateChangeSetAsync(new()
                                {
                                    EnvironmentId = "pilot",
                                    Reference = next.Created.Revision.Reference,
                                    Precondition = PlanningPrecondition.ExpectedGeneration,
                                    ExpectedGeneration = generation.Generation
                                }, cancellationToken: cluster.Token);
                                receipt.Reply(change.Status);
                                Assert.Equal(PlanningStatus.Created, change.Status);
                                receipt.Begin(MigrationSuccessorStage.Plan);
                                var plan = await client.CreatePlanAsync(new() { ChangeSetId = change.ChangeSet.ChangeSetId }, cancellationToken: cluster.Token);
                                receipt.Reply(plan.Status);
                                Assert.Equal(PlanningStatus.Planned, plan.Status);
                                receipt.Begin(MigrationSuccessorStage.Check);
                                var checkedPlan = await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId }, cancellationToken: cluster.Token);
                                receipt.Reply(checkedPlan.Status);
                                Assert.Equal(PlanningStatus.Current, checkedPlan.Status);
                                receipt.Begin(MigrationSuccessorStage.Commit);
                                var committedSuccessor = await client.CommitDesiredStateAsync(new()
                                {
                                    ChangeSetId = change.ChangeSet.ChangeSetId,
                                    PlanId = plan.Plan.PlanId
                                }, cancellationToken: cluster.Token);
                                receipt.Reply(committedSuccessor.Status);
                                Assert.Equal(CommitStatus.Committed, committedSuccessor.Status);
                                receipt.Begin(MigrationSuccessorStage.CommitDeployment);
                                receipt.Compare(committedSuccessor.Commit is not null,
                                    committedSuccessor.Commit?.DeploymentId == generation.DeploymentId);
                                Assert.Equal(generation.DeploymentId, committedSuccessor.Commit!.DeploymentId);
                                receipt.Begin(MigrationSuccessorStage.CommitGeneration);
                                receipt.Compare(committedSuccessor.Commit is not null,
                                    committedSuccessor.Commit?.Generation == generation.Generation + 1);
                                Assert.Equal(generation.Generation + 1, committedSuccessor.Commit!.Generation);
                                generation = new() { DeploymentId = generation.DeploymentId, Generation = committedSuccessor.Commit.Generation };
                                receipt.Begin(MigrationSuccessorStage.ExecuteResources);
                                var executedSuccessor = await client.ExecuteGenerationAsync(generation, cancellationToken: cluster.Token);
                                var admitted = executedSuccessor.Status == GenerationExecutionStatus.ResourcesReady &&
                                    Guid.TryParse(executedSuccessor.ExecutionId, out var successorExecutionId) && successorExecutionId != Guid.Empty &&
                                    executedSuccessor.Progress is { RequiresSeparateWorkloadAdvance: true, ResourcesReady: not null } progress &&
                                    progress.DeploymentId == generation.DeploymentId && progress.Generation == generation.Generation &&
                                    progress.DesiredGeneration == generation.Generation && progress.Completed == progress.Total &&
                                    progress.HasAppliedGeneration && progress.AppliedGeneration == generation.Generation - 1;
                                receipt.Compare(executedSuccessor.Progress is not null, admitted);
                                Assert.True(admitted);
                                receipt.Begin(MigrationSuccessorStage.Submit);
                                successorSubmit = await child.AtDiagnosticStageAsync(CompositionDiagnosticStage.PreviousSourceSuccessorSubmit,
                                    () => SubmitSuccessorAsync(client, generation, cluster));
                                receipt.Reply(successorSubmit);
                                Assert.Equal("submitted", successorSubmit.Outcome);
                                if (MigrationSuccessorWaitAdmissionFailure(cluster.SuccessorTiming?.Remaining, cluster.Token) is { } refusal)
                                {
                                    receipt.RefuseWaitAdmission(refusal);
                                    cluster.Token.ThrowIfCancellationRequested();
                                    throw new InvalidOperationException("Successor Wait admission refused.");
                                }
                            }
                            catch (Exception error)
                            {
                                Console.WriteLine("Q331 migration successor-failure " + receipt.Failure(error));
                                if (child.ReadPublicationTiming() is { } timing)
                                    Console.WriteLine("Q331 migration publication-timing " + timing);
                                throw;
                            }
                            var migrated = await WaitPreviousSourceSuccessorAsync(client, generation, successorSubmit.Progress,
                                cluster.SuccessorTiming!.Value, call => child.AtDiagnosticStageAsync(
                                    CompositionDiagnosticStage.PreviousSourceSuccessorWait, call), child.ReadWaitTiming,
                                call => child.AtDiagnosticStageAsync(CompositionDiagnosticStage.PreviousSourceRepeatWait, call),
                                child.ReadPreviousRepeatWaitTiming, cluster.Token);
                            NotePendingMigration(cluster, migrated, successorSubmit.Progress?.SubmittedId ?? "", successor: true);
                            Assert.True(HasExactMigrationCompletion(migrated, successorSubmit.Progress?.SubmittedId, generation.Generation));
                        }
                        if (cluster.Adoption is not null) Console.WriteLine("Q331 migration boundary delivery-start");
                        cluster.StagedPhase?.Invoke(StagedOperatorPhase.InitialDelivery);
                        await cluster.VerifyDelivery(channel, generation, pair.Password, cluster.Token);
                        if (cluster.Adoption is not null) Console.WriteLine("Q331 migration boundary delivery-complete");
                        await using var applied = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                        if (ordinaryEnvelope is not null)
                        {
                            var deploymentId = Guid.Parse(generation.DeploymentId);
                            var receipts = applied.ResourceObservationReceipts.AsNoTracking().Where(x => x.Deployment == deploymentId);
                            var originalReceipts = await receipts.Where(x => x.Generation == generation.Generation)
                                .OrderBy(x => x.Id).Select(x => x.Id).ToArrayAsync(cluster.Token);
                            Assert.Equal(2, originalReceipts.Length);
                            var successor = await RunStagedOrdinaryUpdateAsync(client, Cli, ordinaryEnvelope, generation, cluster.StagedPhase, cluster.SuccessorTiming!.Value, call => ObserveStagedSubmit(StagedOperatorPhase.OrdinarySubmit, call), child, cluster.Token);
                            cluster.StagedPhase?.Invoke(StagedOperatorPhase.OrdinaryDelivery);
                            await cluster.VerifyDelivery(channel, successor, pair.Password, cluster.Token);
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
                            if (successorEnvelope is not null)
                            {
                                var recipient = Assert.Single(await applied.WorkloadConfigurationRecipients.AsNoTracking().ToArrayAsync(cluster.Token));
                                Assert.Equal((Guid.Parse(generation.DeploymentId), generation.Generation, "worker", "main", "settings"),
                                    (recipient.DeploymentId, recipient.Generation, recipient.Component, recipient.Workload, recipient.Document));
                                var permission = Assert.Single(await applied.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync(cluster.Token));
                                var origin = RuntimePublicationCodec.Origin(permission.OriginPayload);
                                Assert.Equal(recipient.RevisionId, permission.RevisionId);
                                Assert.Equal("Published", permission.Status);
                                Assert.Equal((recipient.DeploymentId, recipient.Generation, recipient.Component, recipient.Workload,
                                        recipient.Document, recipient.CheckpointId, recipient.InputFingerprint),
                                    (origin.Deployment, origin.Generation, origin.Component, origin.Workload,
                                        origin.Document, origin.Checkpoint, origin.Fingerprint));
                            }
                            else
                                Assert.Equal(2, await applied.WorkloadConfigurationRecipients.CountAsync(cluster.Token));
                            if (cluster.Adoption is not null) Console.WriteLine("Q331 migration boundary terminal-checks-complete");
                        }
                    }
                    await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                    if (cluster?.Adoption is not null) Console.WriteLine("Q331 migration boundary composition-stopped");
                    continue;
                }
                if (scenario is "import-failure" or "reference-failure")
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
            Assert.True(before == await Snapshot(pair), "Transition mutated existing PostgreSQL state.");
            Assert.True(await PasswordUnchanged(passwordGuard, pair), "Transition changed existing password verifier.");
        }
        finally { Directory.Delete(root, true); }
    }
    private static async Task<GenerationRequest> RunStagedOrdinaryUpdateAsync(ManifestOperator.ManifestOperatorClient client,
        Func<string[], bool, CancellationToken, Task<JsonDocument>> invoke, JsonNode envelope, GenerationRequest original, Action<StagedOperatorPhase>? notePhase,
        (TimeProvider Clock, Func<TimeSpan> Remaining) timing, Func<Func<Task<JsonDocument>>, Task<JsonDocument>> observeSubmit, OperatorHostIntegrationTests.CompositionProcess child, CancellationToken token)
    {
        Task<JsonDocument> Cli(string[] args) => invoke(args, false, token);
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryImport);
        var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) }, cancellationToken: token);
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var revision = imported.Created.Revision.Reference;
        static string Number(long value) => value.ToString(System.Globalization.CultureInfo.InvariantCulture);
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryChangeSet);
        using var change = await Cli(["changeset", "create", revision.ApplicationRecordId, Number(revision.RevisionNumber),
            "--expected-generation", Number(original.Generation)]);
        var changeId = StagedCliData(change, "changeset create", "created")
            .GetProperty("changeSet"u8).GetProperty("changeSetId"u8).GetString()!;
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryPlan);
        using var planned = await Cli(["plan", "create", changeId]);
        var plan = StagedCliData(planned, "plan create", "planned").GetProperty("plan"u8);
        var planId = plan.GetProperty("planId"u8).GetString()!;
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryCheck);
        using var checkedPlan = await Cli(["plan", "check", planId]);
        Assert.Equal(planId, StagedCliData(checkedPlan, "plan check", "current").GetProperty("plan"u8).GetProperty("planId"u8).GetString());
        notePhase?.Invoke(StagedOperatorPhase.OrdinaryCommit);
        using var committed = await Cli(["changeset", "commit", changeId, "--plan", planId]);
        var commit = StagedCliData(committed, "changeset commit", "committed").GetProperty("commit"u8);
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
        }, ct => client.GetGenerationAsync(generation, cancellationToken: ct).ResponseAsync, token, stagedOrdinary: true,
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

    internal static void ConfigurePreviousSourceStartupProfile(JsonNode envelope, AdoptionSource? adoption)
    {
        if (adoption == AdoptionSource.PreviousSource)
            envelope["manifest"]!["spec"]!["components"]!["worker"]!["documents"]!["settings"]!["template"]!
                ["HabyExampleStartupProfile"] = "previous-source-settings";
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

    private const int PreviousSourceSuccessorWaitMilliseconds = 55000;
    private const int PreviousSourceMinimumFirstWaitMilliseconds = 42000;
    // Leave the existing 35s delivery allowance plus 5s for terminal verification and shutdown.
    private const int AfterSuccessorWaitReserveMilliseconds = 40000;

    internal static MigrationWaitAdmissionFailure? MigrationSuccessorWaitAdmissionFailure(Func<TimeSpan>? remaining, CancellationToken token)
    {
        if (token.IsCancellationRequested) return MigrationWaitAdmissionFailure.CallerCancelled;
        if (remaining is null) return MigrationWaitAdmissionFailure.MissingClock;
        var available = remaining();
        if (token.IsCancellationRequested) return MigrationWaitAdmissionFailure.CallerCancelled;
        return available < TimeSpan.FromMilliseconds(PreviousSourceMinimumFirstWaitMilliseconds + AfterSuccessorWaitReserveMilliseconds + SuccessorWaitTransportMilliseconds)
            ? MigrationWaitAdmissionFailure.InsufficientTime : null;
    }

    internal const int StagedSubmitMilliseconds = 75000;
    internal static string StagedSubmitHostOption() =>
        FormattableString.Invariant($"--Haby:WorkloadSubmission:RequestMilliseconds={StagedSubmitMilliseconds}");

    internal static string StagedObservationHostOption() =>
        FormattableString.Invariant($"--Haby:WorkloadObservation:RequestMilliseconds={StagedSuccessorWaitMilliseconds}");

    internal static string[] MigrationHostOptions(AdoptionSource source) => source switch
    {
        AdoptionSource.HabyDelivery => ["--Haby:WorkloadSubmission:RequestMilliseconds=75000"],
        AdoptionSource.PreviousSource => ["--Haby:WorkloadSubmission:RequestMilliseconds=180000",
            $"--Haby:WorkloadObservation:RequestMilliseconds={PreviousSourceSuccessorWaitMilliseconds}"],
        _ => throw new ArgumentOutOfRangeException(nameof(source))
    };

    internal static Haby.Operator.Contracts.GenerationObservationSettings? MigrationWaitSettings(AdoptionSource? source, bool successor) =>
        source == AdoptionSource.PreviousSource
            ? new() { RequestMilliseconds = successor ? PreviousSourceSuccessorWaitMilliseconds : 30000 }
            : null;

    private static void NotePendingMigration(StagedWorkloadCluster cluster, GenerationReadinessReply reply, string submittedId, bool successor)
    {
        if (cluster.Adoption is not null && submittedId.Length > 0 && reply.SubmittedId == submittedId && !reply.CurrentReady &&
            reply.Members is [{ Outcome: "Pending", Code: "rollout-pending" }])
            cluster.PendingMigrationReadiness?.Invoke(successor);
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

    private static async Task<WorkloadSubmissionReply> SubmitSuccessorAsync(ManifestOperator.ManifestOperatorClient client,
        GenerationRequest generation, StagedWorkloadCluster cluster)
    {
        if (cluster.SuccessorTiming is not { } timing)
            return await SubmitMigrationAsync(client, generation, "successor", cluster.Token);

        var sample = new MigrationSuccessorSubmissionSample(timing.Clock, timing.Remaining);
        WorkloadSubmissionReply? reply = null;
        try
        {
            reply = await SubmitMigrationAsync(client, generation, "successor", cluster.Token);
            return reply;
        }
        finally
        {
            if (sample.Finish(generation, reply) is { } evidence)
                Console.WriteLine("Q331 migration successor-sample " + evidence);
        }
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
        string catalog, string environment, int deliveryPort, StagedWorkloadCluster? cluster)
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
            await using var setup = WorkloadServices(catalog);
            var alias = await setup.GetRequiredService<IProviderAliasStore>().ChangeAsync(
                EnvironmentRecordId.Parse(environment), ProviderAlias.Create("kubernetes.primary"), null,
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
            if (cluster.Adoption is not null)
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
            properties["image"]!["reference"] = cluster.PreviousImage ?? cluster.Image;
            if (cluster.Adoption is not null)
            {
                properties["nameOverride"] = "migration-consumer";
                properties["routes"] = JsonNode.Parse("""[{"hostLabel":"migration","path":"/","pathType":"Prefix","port":"web"}]"""u8);
            }
            properties["containerName"] = "configured-consumer";
            if (cluster.Adoption != AdoptionSource.PreviousSource)
                properties["configuration"] = JsonNode.Parse("""{"documents":["settings","other"]}"""u8);
            properties["overrides"] = JsonNode.Parse("""{"minReadySeconds":1,"resources":{"requests":{"cpu":"100m","memory":"128Mi"},"limits":{"cpu":"1","memory":"512Mi"}}}"""u8);
        }
    }

}


internal enum StagedOperatorPhase
{
    Setup, InitialChangeSet, InitialResources, InitialSubmit, InitialWait, InitialDelivery, OrdinaryImport,
    OrdinaryChangeSet, OrdinaryPlan, OrdinaryCheck, OrdinaryCommit, OrdinaryExecute, OrdinarySubmit, OrdinaryWait, OrdinaryDelivery, Terminal
}

internal enum MigrationSuccessorStage { Import, ChangeSet, Plan, Check, Commit, CommitDeployment, CommitGeneration, ExecuteResources, Submit, WaitAdmission }
internal enum MigrationWaitAdmissionFailure { MissingClock, InsufficientTime, CallerCancelled }

internal sealed class MigrationSuccessorEvidence
{
    private MigrationSuccessorStage stage;
    private string? evidence;

    internal void Begin(MigrationSuccessorStage value)
    {
        stage = value;
        evidence = null;
    }

    internal void Reply(ImportReply.OutcomeOneofCase status) => Response(status);
    internal void Reply(PlanningStatus status) => Response(status);
    internal void Reply(CommitStatus status) => Response(status);

    internal void Reply(WorkloadSubmissionReply reply) => evidence = "response " + (reply.Outcome switch
    {
        "submitted" => "Submitted",
        "stopped" => "Stopped",
        "cancelled" => "Cancelled",
        "unavailable" => "Unavailable",
        "unsupportedShape" => "UnsupportedShape",
        "notFound" => "NotFound",
        _ => "Other"
    });

    internal void Compare(bool present, bool equal) => evidence = "boundary " + (present ? equal ? "Match" : "Different" : "Missing");

    internal void RefuseWaitAdmission(MigrationWaitAdmissionFailure refusal)
    {
        stage = MigrationSuccessorStage.WaitAdmission;
        evidence = refusal switch
        {
            MigrationWaitAdmissionFailure.MissingClock => "boundary MissingClock",
            MigrationWaitAdmissionFailure.CallerCancelled => "boundary CallerCancelled",
            _ => "boundary InsufficientTime"
        };
    }

    private void Response<T>(T status) where T : struct, Enum =>
        evidence = "response " + (Enum.IsDefined(status) ? status.ToString() : "Other");

    internal string Failure(Exception error) => stage + " " + (evidence ?? (error switch
    {
        RpcException { StatusCode: StatusCode.Cancelled } => "no-reply rpc-cancelled",
        RpcException { StatusCode: StatusCode.DeadlineExceeded } => "no-reply rpc-deadline",
        RpcException => "no-reply rpc-failed",
        OperationCanceledException => "no-reply caller-cancelled",
        _ => "exception Unexpected"
    }));
}

internal sealed class MigrationSuccessorSubmissionSample(TimeProvider clock, Func<TimeSpan> remaining)
{
    private readonly long started = clock.GetTimestamp();
    private readonly TimeSpan enteredWith = remaining();

    internal string? Finish(GenerationRequest expected, WorkloadSubmissionReply? reply)
    {
        if (reply is not null && reply is not { Outcome: "cancelled", Stage: "Deployment", Reason: "cancelled" })
            return null;

        var elapsed = Milliseconds(clock.GetElapsedTime(started));
        var entry = Milliseconds(enteredWith);
        var exit = Milliseconds(remaining());
        var evidence = reply is null ? "no-reply unknown unknown unknown" : Describe(expected, reply);
        return FormattableString.Invariant($"{elapsed} {entry} {exit} {evidence}");
    }

    private static int Milliseconds(TimeSpan elapsed) => (int)Math.Clamp(elapsed.TotalMilliseconds, 0, 450000);

    private static string Describe(GenerationRequest expected, WorkloadSubmissionReply reply)
    {
        var inspection = reply.RequiresInspection ? "inspection" : "no-inspection";
        if (reply.Progress is not { } progress)
            return $"absent unknown unknown {inspection}";
        if (expected.DeploymentId.Length == 0 || expected.Generation <= 0 ||
            progress.DeploymentId != expected.DeploymentId || progress.Generation != expected.Generation ||
            progress.DesiredGeneration != expected.Generation || progress.Total != 1 ||
            progress.Members is not [{ Component: "worker", Workload: "main" } member])
            return $"unbound unknown unknown {inspection}";

        var checkpoint = NonemptyId(progress.SubmittedId) ? "present" : progress.SubmittedId.Length == 0 ? "absent" : "unknown";
        var state = member.Submission switch
        {
            "notAttempted" when member.OperationId.Length == 0 && progress.Completed == 0 && checkpoint == "absent" => "not-attempted",
            "confirmed" when member.OperationId.Length > 0 && progress.Completed == 1 => "confirmed",
            "pending" when member.OperationId.Length > 0 && progress.Completed == 0 && checkpoint == "absent" => "pending",
            "uncertain" when member.OperationId.Length > 0 && progress.Completed == 0 && checkpoint == "absent" => "uncertain",
            _ => "unknown"
        };
        return $"bound {checkpoint} {state} {inspection}";
    }

    private static bool NonemptyId(string id) => Guid.TryParseExact(id, "D", out var value) && value != Guid.Empty;
}
