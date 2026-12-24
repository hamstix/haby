using Haby.TestDiagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Operator.Contracts;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    private sealed record AdditiveImportAuthority(Guid Id, ResourceOrigin Origin, ResourceLifecycleAuthority Authority, long SourceGeneration);
    private sealed record AdditiveImportCredential(Guid Id, Guid Secret, Guid Version, Guid? ConfirmedReceipt);

    [Theory]
    [InlineData("success")]
    [InlineData("partial")]
    [InlineData("correction")]
    [InlineData("replay-negatives")]
    public async Task Public_mixed_baseline_adds_two_protected_Import_groups_atomically_and_preserves_authority(string scenario)
    {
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
            ConfigurationAccessReply? grant = null;
            long retainedApplied = 0;
            RevisionReference? additiveRevision = null;
            JsonNode? additiveManifest = null;
            string? executionId = null;
            Guid[] protectedGroups = [];
            for (var startup = 0; startup < 2; startup++)
            {
                var port = OperatorHostCompositionTests.AvailablePort();
                await using var child = new OperatorHostIntegrationTests.CompositionProcess(binary!, catalog, root,
                    ["--contentRoot=" + root, "--Haby:Port=" + port, "--Haby:Tls:Enabled=false"], retainDiagnostics: true);
                await child.ExpectAsync("composition-built"); await child.SendAsync("start"); await child.ExpectAsync("composition-started");
                using var channel = GrpcChannel.ForAddress("http://127.0.0.1:" + port);
                var client = OperatorTestCredentials.Client(channel, credential);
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
                    var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
                    Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
                    var baseline = await Confirm(await client.CreatePlanAsync(DirectImportPlan(imported.Created.Revision.Reference, pair)));
                    Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new() { DeploymentId = baseline.DeploymentId, Generation = baseline.Generation })).Status);
                    AdditiveImportAuthority[] authority;
                    AdditiveImportCredential[] originalCredentials;
                    await using (var baselineRead = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                    {
                        authority = await baselineRead.ResourceManagement.AsNoTracking().OrderBy(x => x.Resource).Select(x => new AdditiveImportAuthority(x.Id, x.Origin, x.Authority, x.SourceGeneration)).ToArrayAsync();
                        originalCredentials = await baselineRead.ProtectedApplicationCredentials.AsNoTracking().Select(x => new AdditiveImportCredential(x.Id, x.Secret, x.Version, x.ConfirmedReceipt)).ToArrayAsync();
                    }
                    Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8("""
                        {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"sample","environment":"pilot"},"spec":{
                         "revision":1,"providerKind":"sample.service/v1","configurationContract":"sample.service.configuration/v1","implementationId":"sample.service.impl/v1",
                         "properties":{"Endpoint":"https://service.example.invalid/"},"secretRefs":{"system":{"secretName":"shared","version":1},"application":{"secretName":"shared","version":1}}}}
                        """) })).Status);
                    await client.SetProviderAliasAsync(new() { Environment = "pilot", Alias = "sample.primary", ExpectedAbsent = true, Target = new() { Name = "sample", Revision = 1 } });
                    envelope["applicationVersion"] = "v2";
                    envelope["manifest"]!["spec"]!["resources"]!["service"] = JsonNode.Parse("""{"type":"sample.reference/v1","providerRef":"sample.primary","properties":{}}"""u8);
                    envelope["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["service"] = JsonNode.Parse("""
                        {"target":{"kind":"local-resource","resourceRef":"service"},"options":{"label":"combined"},"documentProjections":[{"documentRef":"settings","path":"/Service","rendererRef":"sample.access-json/v1"}]}
                        """u8);
                    var next = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
                    Assert.Equal(ImportReply.OutcomeOneofCase.Created, next.OutcomeCase);
                    var referenceRequest = new CreatePlanRequest
                    {
                        EnvironmentId = "pilot",
                        Reference = next.Created.Revision.Reference,
                        Precondition = PlanningPrecondition.ExpectedGeneration,
                        ExpectedGeneration = baseline.Generation,
                        Acquisitions = new()
                        {
                            References = { new PlanReference
                            {
                                Resource = "service",
                                Input = new() { Format = "sample.reference-input/v1", Json = "{\"Identity\":\"sample-service\"}" }
                            } }
                        }
                    };
                    await OperatorHostIntegrationTests.AuthDenied(async () => await new ManifestOperator.ManifestOperatorClient(channel).CreatePlanAsync(referenceRequest));
                    committed = await Confirm(await client.CreatePlanAsync(referenceRequest));
                    Assert.NotEqual(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, (await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" })).Status);
                    Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new() { DeploymentId = committed.DeploymentId, Generation = committed.Generation })).Status);
                    Assert.Equal(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, (await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" })).Status);
                    var retainedGeneration = committed.Generation; retainedApplied = retainedGeneration;
                    var replayScenario = scenario == "replay-negatives";
                    envelope["applicationVersion"] = "v3";
                    if (replayScenario)
                    {
                        Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8("""
                            {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"sample-next","environment":"pilot"},"spec":{
                             "revision":1,"providerKind":"sample.service/v1","configurationContract":"sample.service.configuration/v1","implementationId":"sample.service.impl/v1",
                             "properties":{"Endpoint":"https://service.example.invalid/"},"secretRefs":{"system":{"secretName":"shared","version":1},"application":{"secretName":"shared","version":1}}}}
                            """) })).Status);
                        await client.SetProviderAliasAsync(new() { Environment = "pilot", Alias = "sample.next", ExpectedAbsent = true, Target = new() { Name = "sample-next", Revision = 1 } });
                        envelope["manifest"]!["spec"]!["resources"]!["new-service"] = JsonNode.Parse("""{"type":"sample.reference/v1","providerRef":"sample.next","properties":{}}"""u8);
                    }
                    foreach (var resource in new[] { "archive", "audit" })
                    {
                        envelope["manifest"]!["spec"]!["resources"]![resource] = JsonNode.Parse("""{"type":"sample.import/v1","providerRef":"sample.primary","properties":{}}"""u8);
                        envelope["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]![resource] = JsonNode.Parse($$"""
                            {"target":{"kind":"local-resource","resourceRef":"{{resource}}"},"options":{"label":"{{resource}}"},"documentProjections":[{"documentRef":"settings","path":"/{{resource}}","rendererRef":"sample.import-json/v1"}]}
                            """);
                    }
                    foreach (var resource in new[] { "archive-proof", "audit-proof" })
                        envelope["manifest"]!["spec"]!["resources"]![resource] = JsonNode.Parse("""{"type":"sample.import/v1","providerRef":"sample.primary","properties":{}}"""u8);
                    var third = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
                    Assert.Equal(ImportReply.OutcomeOneofCase.Created, third.OutcomeCase);
                    additiveRevision = third.Created.Revision.Reference;
                    if (scenario == "partial") additiveManifest = envelope.DeepClone();
                    CreatePlanRequest Request()
                    {
                        var request = new CreatePlanRequest
                        {
                            EnvironmentId = "pilot",
                            Reference = third.Created.Revision.Reference,
                            Precondition = PlanningPrecondition.ExpectedGeneration,
                            ExpectedGeneration = retainedGeneration,
                            Acquisitions = new()
                        };
                        foreach (var resource in new[] { "archive", "audit" })
                        {
                            var group = new PlanAcquisitionGroup
                            {
                                Input = new() { Format = "sample.import-names/v1", Json = JsonSerializer.Serialize(
                                    new { Resource = resource, Identity = "sample-service", Companion = resource + "-proof" }) },
                                Credential = new() { Slot = "application-password", InputName = resource }
                            };
                            group.Resources.AddRange([resource, resource + "-proof"]);
                            request.Acquisitions.ReferenceGroups.Add(group);
                            request.Acquisitions.ProtectedInputs.Add(new PlanProtectedInput { Name = resource, Material = ByteString.CopyFromUtf8(
                                resource == "audit" && scenario == "partial" ? "rejected-material" : "synthetic-import-material") });
                        }
                        if (replayScenario)
                            request.Acquisitions.References.Add(new PlanReference { Resource = "new-service",
                                Input = new() { Format = "sample.reference-input/v1", Json = "{\"Identity\":\"sample-service\"}" } });
                        return request;
                    }

                    async Task<PlanningReply> Create(CreatePlanRequest request)
                    {
                        try { return await client.CreatePlanAsync(request); }
                        finally { request.Acquisitions.ProtectedInputs.Clear(); }
                    }

                    var unknownInput = Request();
                    unknownInput.Acquisitions.ReferenceGroups[1].Credential.InputName = "missing-input";
                    Assert.Equal(PlanningStatus.InvalidRequest, (await Create(unknownInput)).Status);
                    var wrongSlot = Request();
                    wrongSlot.Acquisitions.ReferenceGroups[1].Credential.Slot = "provider-administrator";
                    Assert.Equal(PlanningStatus.ReferenceNotSupported, (await Create(wrongSlot)).Status);
                    await OperatorHostIntegrationTests.AuthDenied(async () => await new ManifestOperator.ManifestOperatorClient(channel).CreatePlanAsync(Request()));
                    var mismatched = Request();
                    var firstInput = mismatched.Acquisitions.ReferenceGroups[0].Input;
                    mismatched.Acquisitions.ReferenceGroups[0].Input = mismatched.Acquisitions.ReferenceGroups[1].Input;
                    mismatched.Acquisitions.ReferenceGroups[1].Input = firstInput;
                    Assert.NotEqual(PlanningStatus.Planned, (await Create(mismatched)).Status);
                    await using (var afterInvalid = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                    {
                        Assert.Equal(2, await afterInvalid.DurablePlans.CountAsync());
                        Assert.False(await afterInvalid.ProtectedCredentialOwners.AnyAsync(x => x.Resource == "archive" || x.Resource == "audit"));
                        Assert.False(await afterInvalid.ProtectedApplicationCredentials.AnyAsync(x => x.Resource == "archive" || x.Resource == "audit"));
                        Assert.Equal(retainedGeneration, (await afterInvalid.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
                        Assert.Empty(await afterInvalid.Set<UnusedWorkloadSupersessionRow>().ToArrayAsync());
                    }
                    var proposed = await Create(Request());
                    Assert.Equal(PlanningStatus.Planned, proposed.Status);
                    var planKey = new PlanRequest { PlanId = proposed.Plan.PlanId };
                    if (replayScenario)
                    {
                        var unchanged = await ReadReplayState();
                        foreach (var variant in new[] { "omit-group", "omit-member", "omit-reference", "extra-retained" })
                        {
                            var altered = Request();
                            switch (variant)
                            {
                                case "omit-group":
                                    altered.Acquisitions.ReferenceGroups.RemoveAt(1);
                                    altered.Acquisitions.ProtectedInputs.RemoveAt(1);
                                    break;
                                case "omit-member":
                                    altered.Acquisitions.ReferenceGroups[1].Resources.Remove("audit-proof");
                                    break;
                                case "omit-reference":
                                    altered.Acquisitions.References.Clear();
                                    break;
                                case "extra-retained":
                                    var changedRetained = referenceRequest.Acquisitions.References[0].Clone();
                                    changedRetained.Input.Json = "{\"Identity\":\"different-identity\"}";
                                    altered.Acquisitions.References.Add(changedRetained);
                                    break;
                            }
                            var denied = await Create(altered);
                            Assert.True(denied.Status != PlanningStatus.Planned && denied.Plan is null,
                                $"Replay {variant} must refuse without a Plan, received {denied.Status}.");
                            Assert.True(proposed.Plan.Equals((await client.GetPlanAsync(planKey)).Plan),
                                $"Replay {variant} changed the saved proposal.");
                            Assert.True(unchanged == await ReadReplayState(), $"Replay {variant} changed durable state.");
                            Assert.True(before == await Snapshot(pair), $"Replay {variant} changed the imported pair.");
                        }

                        async Task<string> ReadReplayState()
                        {
                            await using var saved = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>()
                                .UseNpgsql(catalog).Options);
                            return JsonSerializer.Serialize(new
                            {
                                Proposals = await saved.DurablePlans.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync(),
                                Groups = await saved.DirectPlanImportGroups.AsNoTracking().OrderBy(x => x.Plan).ThenBy(x => x.Group).ToArrayAsync(),
                                Credentials = await saved.ProtectedApplicationCredentials.AsNoTracking().OrderBy(x => x.Id).Select(x =>
                                    new { x.Id, x.Request, x.CandidatePlan, x.Environment, x.Application, x.Resource, x.Secret, x.Version, x.ConfirmedReceipt }).ToArrayAsync(),
                                MaterialDigests = await saved.Database.SqlQueryRaw<string>(
                                    """SELECT encode(sha256(material), 'hex') AS "Value" FROM protected_application_credentials ORDER BY id""").ToArrayAsync(),
                                CredentialOwners = await saved.ProtectedCredentialOwners.AsNoTracking().OrderBy(x => x.Stage).ToArrayAsync(),
                                Owner = await saved.ApplicationDeployments.AsNoTracking().SingleAsync(),
                                Generations = await saved.DeploymentGenerations.AsNoTracking().OrderBy(x => x.Generation).ToArrayAsync(),
                                Commits = await saved.DeploymentPlanCommits.AsNoTracking().OrderBy(x => x.Generation).ToArrayAsync(),
                                Claims = await saved.DeploymentExecutions.AsNoTracking().OrderBy(x => x.Generation).ToArrayAsync(),
                                Operations = await saved.DurableOperations.AsNoTracking().OrderBy(x => x.Generation).ThenBy(x => x.OperationId).ToArrayAsync(),
                                Attempts = await saved.DurableOperationAttempts.AsNoTracking().OrderBy(x => x.AttemptId).ToArrayAsync(),
                                Receipts = await saved.ResourceObservationReceipts.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync(),
                                Management = await saved.ResourceManagement.AsNoTracking().OrderBy(x => x.Id).ToArrayAsync(),
                                Outputs = await saved.OperationOutputs.AsNoTracking().OrderBy(x => x.Generation).ThenBy(x => x.OperationId)
                                    .ThenBy(x => x.Contract).ThenBy(x => x.Key).ToArrayAsync()
                            });
                        }
                        await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                        break;
                    }
                    if (scenario == "correction")
                    {
                        var alternatives = new[] { proposed, await Create(Request()) };
                        foreach (var plan in alternatives)
                        {
                            Assert.Equal(PlanningStatus.Planned, plan.Status);
                            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId })).Status);
                        }
                        Assert.NotEqual(alternatives[0].Plan.PlanId, alternatives[1].Plan.PlanId);
                        await using (var beforeAcceptance = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        {
                            Assert.False(await beforeAcceptance.ProtectedCredentialOwners.AnyAsync(x => x.Resource == "archive" || x.Resource == "audit"));
                            Assert.Empty(await beforeAcceptance.Set<UnusedWorkloadSupersessionRow>().ToArrayAsync());
                        }
                        var competing = await Task.WhenAll(alternatives.Select(async p => await client.CommitPlanAsync(new() { PlanId = p.Plan.PlanId })));
                        committed = Assert.Single(competing, x => x.Status == CommitStatus.Committed).Commit;
                        Assert.Single(competing, x => x.Status == CommitStatus.PlanStale);
                        await using var catalogCheck = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                        var winner = Guid.Parse(alternatives[Array.FindIndex(competing, x => x.Status == CommitStatus.Committed)].Plan.PlanId);
                        var groups = await catalogCheck.DirectPlanImportGroups.AsNoTracking().Where(x => x.Plan == winner).Select(x => x.Group).ToArrayAsync();
                        Assert.Equal(2, groups.Length);
                        Assert.Equal(groups.Order(), (await catalogCheck.ProtectedCredentialOwners.AsNoTracking().Where(x => x.Resource == "archive" || x.Resource == "audit")
                            .Select(x => x.Request).ToArrayAsync()).Order());
                    }
                    else
                    {
                        committed = await Confirm(proposed);
                        Assert.Equal(committed, (await client.CommitPlanAsync(planKey)).Commit);
                    }
                    Assert.NotEqual(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, (await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" })).Status);
                    var outcome = await client.ExecuteGenerationAsync(new() { DeploymentId = committed.DeploymentId, Generation = committed.Generation });
                    string progress;
                    await using (var readProgress = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        progress = JsonSerializer.Serialize(await readProgress.DurableOperations.AsNoTracking().Where(x => x.Generation == committed.Generation)
                            .Select(x => new { x.OperationId, x.State, x.ReasonCode, x.AttemptNumber }).ToArrayAsync());
                    if (scenario == "partial")
                    {
                        Assert.NotEqual(GenerationExecutionStatus.Succeeded, outcome.Status);
                        Assert.NotEqual(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, (await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" })).Status);
                        await using var partial = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                        Assert.Equal(retainedGeneration, (await partial.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                        Assert.True(2 == await partial.ProtectedApplicationCredentials.AsNoTracking().CountAsync(x => x.ConfirmedReceipt != null), progress);
                        Assert.Equal(2, await partial.OperationOutputs.AsNoTracking().CountAsync(x => x.Generation == committed.Generation));
                        await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                        continue;
                    }
                    Assert.True(outcome.Status == GenerationExecutionStatus.Succeeded, outcome.Status + " " + progress);
                    Assert.True(Guid.TryParse(outcome.ExecutionId, out var execution) && execution != Guid.Empty);
                    executionId = outcome.ExecutionId;
                    Assert.Equal(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, (await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" })).Status);
                    grant = await client.CreateConfigurationAccessAsync(new() { Selector = new() { Environment = "pilot", ApplicationId = "transition-consumer", ComponentId = "worker", DocumentId = "settings" } });
                    Assert.Equal(ConfigurationAccessStatus.Created, grant.Status);
                    await using var verify = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                    Assert.Equal(authority, await verify.ResourceManagement.AsNoTracking().Where(x => x.Resource != "service" && x.Resource != "archive" && x.Resource != "audit" && x.Resource != "archive-proof" && x.Resource != "audit-proof").OrderBy(x => x.Resource).Select(x => new AdditiveImportAuthority(x.Id, x.Origin, x.Authority, x.SourceGeneration)).ToArrayAsync());
                    Assert.Equal(originalCredentials, await verify.ProtectedApplicationCredentials.AsNoTracking().Where(x => x.Resource != "archive" && x.Resource != "audit").Select(x => new AdditiveImportCredential(x.Id, x.Secret, x.Version, x.ConfirmedReceipt)).ToArrayAsync());
                    async Task Secret(string name, string purpose, string material) => Assert.Equal(SecretStatus.Created, (await client.CreateSecretAsync(new() { Environment = "pilot", Name = name, Purpose = purpose, RequestId = Guid.NewGuid().ToString(), Material = ByteString.CopyFromUtf8(material) })).Status);
                    async Task<DurableCommitSummary> Confirm(PlanningReply plan)
                    {
                        Assert.Equal(PlanningStatus.Planned, plan.Status);
                        var stage = ++checkedPlans == 1 ? CompositionDiagnosticStage.InitialProtectedImportBaselineCheckPlan : CompositionDiagnosticStage.AdditiveCheckPlan;
                        Assert.Equal(PlanningStatus.Current, (await child.AtDiagnosticStageAsync(stage,
                            async () => await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId }))).Status);
                        var commit = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId }); Assert.Equal(CommitStatus.Committed, commit.Status); return commit.Commit;
                    }
                }
                if (scenario == "partial")
                {
                    string completedAttempts;
                    await using (var beforeRetry = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options))
                        completedAttempts = JsonSerializer.Serialize(await beforeRetry.DurableOperations.AsNoTracking().Where(x => x.Generation == committed!.Generation && x.OperationId.StartsWith("archive"))
                            .OrderBy(x => x.OperationId).Select(x => new { x.OperationId, x.CurrentAttemptId, x.AttemptNumber }).ToArrayAsync());
                    Assert.NotEqual(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new() { DeploymentId = committed!.DeploymentId, Generation = committed.Generation })).Status);
                    Assert.NotEqual(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded, (await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" })).Status);
                    await using var afterRetry = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                    Assert.Equal(completedAttempts, JsonSerializer.Serialize(await afterRetry.DurableOperations.AsNoTracking().Where(x => x.Generation == committed.Generation && x.OperationId.StartsWith("archive"))
                        .OrderBy(x => x.OperationId).Select(x => new { x.OperationId, x.CurrentAttemptId, x.AttemptNumber }).ToArrayAsync()));
                    Assert.Equal(2, await afterRetry.OperationOutputs.AsNoTracking().CountAsync(x => x.Generation == committed.Generation));
                    Assert.Equal(2, await afterRetry.ProtectedApplicationCredentials.AsNoTracking().CountAsync(x => x.ConfirmedReceipt != null));
                    Assert.Equal(retainedApplied, (await afterRetry.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                    var incomplete = await afterRetry.DeploymentGenerations.AsNoTracking().SingleAsync(x =>
                        x.DeploymentId == Guid.Parse(committed.DeploymentId) && x.Generation == committed.Generation);
                    Assert.False(await PostgreSqlDeploymentExecutionAdmission.HasActiveAsync(afterRetry, incomplete.DeploymentId, default));
                    var auditStates = await afterRetry.DurableOperations.AsNoTracking().Where(x => x.DeploymentId == incomplete.DeploymentId &&
                        x.Generation == incomplete.Generation && x.OperationId.StartsWith("audit"))
                        .Select(x => x.State).ToArrayAsync();
                    Assert.Contains(nameof(DurableOperationState.Failed), auditStates);
                    var archiveHeads = await afterRetry.CurrentResourceManagement.AsNoTracking().Where(x =>
                        x.Deployment == incomplete.DeploymentId && x.SourceGeneration == incomplete.Generation && x.Resource.StartsWith("archive")).ToArrayAsync();
                    Assert.Equal(2, archiveHeads.Length);
                    foreach (var head in archiveHeads)
                        Assert.NotNull(await ResourceContinuity.ConfirmedAcquisitionGroupEvidenceAsync(afterRetry, incomplete, head, default));
                    var correction = new CreatePlanRequest
                    {
                        EnvironmentId = "pilot",
                        Reference = additiveRevision,
                        Precondition = PlanningPrecondition.ExpectedGeneration,
                        ExpectedGeneration = committed.Generation,
                        Acquisitions = new()
                        {
                            ReferenceGroups = { new PlanAcquisitionGroup
                            {
                                Resources = { "audit", "audit-proof" },
                                Input = new() { Format = "sample.import-names/v1", Json = JsonSerializer.Serialize(
                                    new { Resource = "audit", Identity = "sample-service", Companion = "audit-proof" }) },
                                Credential = new() { Slot = "application-password", InputName = "audit" }
                            } },
                            ProtectedInputs = { new PlanProtectedInput { Name = "audit", Material = ByteString.CopyFromUtf8("synthetic-import-material") } }
                        }
                    };
                    var replacement = await client.CreatePlanAsync(correction);
                    correction.Acquisitions.ProtectedInputs.Clear();
                    Assert.Equal(PlanningStatus.Planned, replacement.Status);
                    var archive = Assert.Single(replacement.Plan.ReusedResources, item => item.ResourceId == "archive");
                    Assert.Equal(committed.Generation, archive.SourceGeneration);
                    Assert.DoesNotContain(replacement.Plan.Operations, item => item.ResourceId == "archive" || item.ResourceId == "archive-proof");
                    var source = committed;
                    var replacementKey = new PlanRequest { PlanId = replacement.Plan.PlanId };
                    var oldDeployment = Guid.Parse(source.DeploymentId);
                    var archiveEvidence = await afterRetry.ResourceObservationReceipts.AsNoTracking()
                        .Where(x => x.Deployment == oldDeployment && x.Generation == source.Generation).Select(x => x.Id).SingleAsync();
                    var oldCredential = await afterRetry.ProtectedCredentialOwners.AsNoTracking()
                        .Where(x => x.Resource == "archive").Select(x => x.Stage).SingleAsync();
                    var auditCredential = await afterRetry.ProtectedCredentialOwners.AsNoTracking()
                        .Where(x => x.Resource == "audit").Select(x => x.Stage).SingleAsync();
                    Assert.Equal(PlanningStatus.Current, (await child.AtDiagnosticStageAsync(CompositionDiagnosticStage.AdditiveCheckPlan,
                        async () => await client.CheckPlanAsync(replacementKey))).Status);
                    var originalHead = archiveHeads.Single(x => x.Resource == "archive");
                    Assert.Null(await ResourceContinuity.AcceptedReplacementReuseAsync(afterRetry, incomplete, originalHead, default));
                    var corrected = await client.CommitPlanAsync(replacementKey);
                    Assert.Equal(CommitStatus.Committed, corrected.Status);
                    Assert.Equal(source.DeploymentId, corrected.Commit.DeploymentId);
                    Assert.Equal(source.Generation + 1, corrected.Commit.Generation);
                    Assert.Equal(retainedApplied, await afterRetry.ApplicationDeployments.AsNoTracking().Select(x => x.AppliedGeneration).SingleAsync());
                    Assert.Equal(GenerationExecutionStatus.NotFound, (await client.ExecuteGenerationAsync(new()
                    { DeploymentId = source.DeploymentId, Generation = source.Generation })).Status);
                    await VerifyReplacementProofAsync(afterRetry, incomplete, originalHead, corrected.Commit.Generation);
                    var completed = await client.ExecuteGenerationAsync(new() { DeploymentId = corrected.Commit.DeploymentId, Generation = corrected.Commit.Generation });
                    if (completed.Status != GenerationExecutionStatus.Succeeded)
                    {
                        var operations = await afterRetry.DurableOperations.AsNoTracking()
                            .Where(x => x.DeploymentId == oldDeployment && x.Generation == corrected.Commit.Generation)
                            .Select(x => new { x.State, x.ReasonCode }).ToArrayAsync();
                        Assert.Fail($"Replacement execution: {completed.Status}/{completed.StopOutcome}; progress={completed.Progress is not null}; operation={completed.HasStoppedOperationId}; states={string.Join(", ", operations.Select(x => $"{x.State}/{x.ReasonCode}"))}.");
                    }
                    Assert.Equal(corrected.Commit.Generation, completed.Progress.AppliedGeneration);
                    Assert.Equal(source, (await client.CommitPlanAsync(new() { PlanId = source.PlanId })).Commit);
                    await using var verifyReplacement = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                    Assert.Equal(archiveEvidence, await verifyReplacement.ResourceObservationReceipts.AsNoTracking()
                        .Where(x => x.Deployment == oldDeployment && x.Generation == source.Generation).Select(x => x.Id).SingleAsync());
                    Assert.Equal(oldCredential, await verifyReplacement.ProtectedCredentialOwners.AsNoTracking()
                        .Where(x => x.Resource == "archive").Select(x => x.Stage).SingleAsync());
                    Assert.NotEqual(auditCredential, await verifyReplacement.ProtectedCredentialOwners.AsNoTracking()
                        .Where(x => x.Resource == "audit").Select(x => x.Stage).SingleAsync());
                    Assert.False(await verifyReplacement.ProtectedApplicationCredentials.AnyAsync(x => x.Id == auditCredential));
                    Assert.False(await verifyReplacement.DurableOperations.AnyAsync(x => x.Generation == corrected.Commit.Generation && x.OperationId.StartsWith("archive")));
                    Assert.Equal(completedAttempts, JsonSerializer.Serialize(await verifyReplacement.DurableOperations.AsNoTracking().Where(x =>
                        x.Generation == source.Generation && x.OperationId.StartsWith("archive")).OrderBy(x => x.OperationId)
                        .Select(x => new { x.OperationId, x.CurrentAttemptId, x.AttemptNumber }).ToArrayAsync()));
                    Assert.Equal(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded,
                        (await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" })).Status);
                    var successor = Assert.IsAssignableFrom<JsonNode>(additiveManifest);
                    successor["applicationVersion"] = "post-correction-retained";
                    var importedSuccessor = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(successor.ToJsonString()) });
                    Assert.Equal(ImportReply.OutcomeOneofCase.Created, importedSuccessor.OutcomeCase);
                    var next = await client.CreatePlanAsync(new()
                    {
                        EnvironmentId = "pilot", Reference = importedSuccessor.Created.Revision.Reference,
                        Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = corrected.Commit.Generation
                    });
                    Assert.Equal(PlanningStatus.Planned, next.Status);
                    var nextKey = new PlanRequest { PlanId = next.Plan.PlanId };
                    Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(nextKey)).Status);
                    var acceptedNext = await client.CommitPlanAsync(nextKey);
                    Assert.Equal(CommitStatus.Committed, acceptedNext.Status);
                    Assert.Equal(source.DeploymentId, acceptedNext.Commit.DeploymentId);
                    Assert.Equal(corrected.Commit.Generation + 1, acceptedNext.Commit.Generation);
                    var nextResult = await client.ExecuteGenerationAsync(new()
                    { DeploymentId = acceptedNext.Commit.DeploymentId, Generation = acceptedNext.Commit.Generation });
                    Assert.Equal(GenerationExecutionStatus.Succeeded, nextResult.Status);
                    Assert.Equal(acceptedNext.Commit.Generation, nextResult.Progress.AppliedGeneration);
                    Assert.False(await verifyReplacement.DurableOperations.AsNoTracking().AnyAsync(x =>
                        x.DeploymentId == oldDeployment && x.Generation == acceptedNext.Commit.Generation));
                    Assert.Equal(archiveEvidence, await verifyReplacement.ResourceObservationReceipts.AsNoTracking()
                        .Where(x => x.Deployment == oldDeployment && x.Generation == source.Generation).Select(x => x.Id).SingleAsync());
                    Assert.Equal(Haby.Operator.Contracts.ConfigurationApplicationStatus.Succeeded,
                        (await client.MaterializeApplicationConfigurationAsync(new() { Environment = "pilot", ApplicationId = "transition-consumer" })).Status);
                    await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                    continue;
                }
                var replay = await client.ExecuteGenerationAsync(new() { DeploymentId = committed!.DeploymentId, Generation = committed.Generation });
                Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, replay.Status);
                Assert.Equal(executionId, replay.ExecutionId);
                Assert.Equal(committed.DeploymentId, replay.Progress.DeploymentId);
                Assert.Equal(committed.Generation, replay.Progress.Generation);
                Assert.Equal(committed.Generation, replay.Progress.AppliedGeneration);
                Assert.Equal(replay.Progress.Total, replay.Progress.Completed);
                var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(channel);
                var delivered = await delivery.DeliverAsync(new() { RevisionId = grant!.Grant.Document.RevisionId }, new Metadata { { "authorization", "Bearer " + grant.Credential } });
                using var json = JsonDocument.Parse(delivered.Json.Memory);
                var connection = new NpgsqlConnectionStringBuilder(json.RootElement.GetProperty("Connection"u8).GetString());
                Assert.True(connection.Password == pair.Password, "Retained credential changed."); connection.Password = null;
                Assert.Equal("synthetic-shared-material", json.RootElement.GetProperty("Service"u8).GetProperty("credential"u8).GetString());
                Assert.Equal("synthetic-import-material", json.RootElement.GetProperty("archive"u8).GetProperty("credential"u8).GetString());
                Assert.Equal("synthetic-import-material", json.RootElement.GetProperty("audit"u8).GetProperty("credential"u8).GetString());
                await child.SendAsync("stop"); await child.ExpectAsync("composition-stopped"); await child.RequireExitAsync(0);
                if (scenario == "success")
                {
                    var acceptedId = Guid.Parse(committed.PlanId);
                    await using var catalogRead = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(catalog).Options);
                    var groups = await catalogRead.DirectPlanImportGroups.AsNoTracking().Where(x => x.Plan == acceptedId)
                        .OrderBy(x => x.Group).Select(x => x.Group).ToArrayAsync();
                    Assert.Equal(2, groups.Length);
                    if (startup == 0) protectedGroups = groups;
                    else Assert.Equal(protectedGroups, groups);
                    Assert.True(await catalogRead.DeploymentPlanCommits.AsNoTracking().AnyAsync(row => row.PlanId == acceptedId &&
                        row.DeploymentId == Guid.Parse(committed.DeploymentId) && row.Generation == committed.Generation));
                }
            }
            Assert.True(before == await Snapshot(pair), "Transition mutated existing PostgreSQL state.");
            Assert.True(await PasswordUnchanged(passwordGuard, pair), "Transition changed existing password verifier.");
        }
        finally { Directory.Delete(root, true); }
    }

    private static async Task VerifyReplacementProofAsync(ManifestCatalogDbContext db, DeploymentGenerationRow original,
        ResourceManagementRow archive, long generation)
    {
        var current = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x =>
            x.DeploymentId == original.DeploymentId && x.Generation == generation);
        var target = DurableOperationGraphCodec.Decode(current.GraphJson);
        var prior = DurableOperationGraphCodec.Decode(original.GraphJson);
        var requests = original.Inputs();
        var reused = target.ReusedResources.Where(x => x.SourceGeneration == original.Generation).ToArray();
        Assert.Equal(2, reused.Length);
        Assert.Equal(Assert.Single(reused, x => x.ManagementId == archive.Id),
            await ResourceContinuity.AcceptedReplacementReuseAsync(db, original, archive, default));
        var foreign = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x =>
            x.DeploymentId == original.DeploymentId && x.Generation == original.Generation);
        foreign.Fingerprint = current.Fingerprint;
        Assert.Null(await ResourceContinuity.AcceptedReplacementReuseAsync(db, foreign, archive, default));

        Assert.Null(DurableAggregateCompletion.SelectConfirmedImport(original, requests, prior, [reused[0]]));
        Assert.Null(DurableAggregateCompletion.SelectConfirmedImport(original, requests, prior,
            [reused[0], reused[1] with { Resource = Haby.Domain.ManifestLocalId.Create("audit-proof") }]));
        var selected = DurableAggregateCompletion.SelectConfirmedImport(original, requests, prior, reused);
        Assert.NotNull(selected);
        Assert.Equal("audit", selected.ReplacedReference!.Resource.Value);
        var now = new DurableAggregateCompletion.ReadinessSource(current, current.Inputs(), target, target.Nodes);
        var pending = now.Inputs.Acquisitions.Resource(Haby.Domain.ManifestLocalId.Create("audit")).Credential!.Id;
        var metadata = new DurableAggregateCompletion.ReadinessMetadata(original.DeploymentId, generation, current.Fingerprint,
            [selected, now], new Dictionary<string, Guid>(), [], DurableAggregateCompletion.EvidencePurpose.Aggregate, false, null);
        var owners = await AcquisitionAdmissionAuthority.ReadCurrentObservationOwnersAsync(db, current, now.Inputs, default);
        Assert.NotNull(owners);
        Assert.Equal(pending, Assert.Single(owners).Stage);
        await using (var damage = await db.Database.BeginTransactionAsync())
        {
            Assert.Equal(1, await db.ProtectedApplicationCredentials.Where(x => x.Id == pending && x.CandidatePlan == current.PlanId)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.InputSlot, "other-password")));
            Assert.Null(await AcquisitionAdmissionAuthority.ReadCurrentObservationOwnersAsync(db, current, now.Inputs, default));
            await damage.RollbackAsync();
        }
        var stages = owners.Select(owner => owner.Stage).ToHashSet();
        Assert.False(await DurableAggregateCompletion.CheckCredentialMetadataAsync(db, metadata,
            new HashSet<Guid> { selected.ReplacedReference.Credential!.Id }, default));
        Assert.True(await DurableAggregateCompletion.CheckCredentialMetadataAsync(db, metadata, stages, default));
        Assert.False(await DurableAggregateCompletion.CheckCredentialMetadataAsync(db, metadata with
        { Sources = [selected with { ReplacedReference = null }, now] }, stages, default));

        // Lose only the confirmed sibling's credential inside this rollback-only fixture transaction.
        await using var tx = await db.Database.BeginTransactionAsync();
        var stage = requests.Acquisitions.Resource(Haby.Domain.ManifestLocalId.Create("archive")).Credential!.Id;
        Assert.Matches("^additive_public_[a-f0-9]{32}$", db.Database.GetDbConnection().Database);
        await tx.CreateSavepointAsync("before_damage");
        var refusal = await Assert.ThrowsAsync<PostgresException>(() => db.ProtectedApplicationCredentials.Where(x => x.Id == stage)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ConfirmedReceipt, (Guid?)null)));
        Assert.Equal(PostgresErrorCodes.RaiseException, refusal.SqlState);
        await tx.RollbackToSavepointAsync("before_damage");
        await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
        Assert.Equal(1, await db.ProtectedApplicationCredentials.Where(x => x.Id == stage)
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ConfirmedReceipt, (Guid?)null)));
        await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = origin");
        Assert.False(await DurableAggregateCompletion.CheckCredentialMetadataAsync(db, metadata, stages, default));
        await tx.RollbackAsync();
        Assert.True(await DurableAggregateCompletion.CheckCredentialMetadataAsync(db, metadata, stages, default));
    }
}
