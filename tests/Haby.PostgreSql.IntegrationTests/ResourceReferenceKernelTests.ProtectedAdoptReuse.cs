using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ResourceReferenceKernelTests
{
    [Fact]
    public async Task Public_mixed_update_reuses_Applied_resources_and_observes_two_new_protected_Adopt_groups()
    {
        var connection = await CreateDatabaseAsync("protected_adopt_reuse_");
        var boundary = new Boundary { AcceptProtectedAdopt = true };
        var provisions = new List<string>();
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
        await host.Services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        var environment = await host.Services.GetRequiredService<ISecretStore>().CreateEnvironmentAsync(EnvironmentId.Create("pilot"), default);
        var providerStore = host.Services.GetRequiredService<IProviderConfigurationStore>();
        var configuration = new SampleConfiguration("verified-test-service", "sample.impl/v1");
        var provider = await providerStore.CreateInstanceAsync(environment, configuration, default);
        await providerStore.AddRevisionAsync(environment, provider, ProviderConfigurationRevisionNumber.Create(1), configuration, default);
        Assert.Equal(ProviderAliasChangeOutcome.Changed, (await host.Services.GetRequiredService<IProviderAliasStore>().ChangeAsync(environment,
            ProviderAlias.Create("sample.primary"), null, new(provider, ProviderConfigurationRevisionNumber.Create(1)), "tester", default)).Outcome);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var envelope = JsonNode.Parse("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"protected-adopt-reuse"},"spec":{
              "resources":{"managed":{"type":"test.capability/v1","providerRef":"sample.primary","properties":{}},"referenced":{"type":"test.capability/v1","providerRef":"sample.primary","properties":{}}}}}}
            """u8)!;
        var initial = await Import();
        var proposal = new CreatePlanRequest { EnvironmentId = "pilot", Reference = initial, Precondition = PlanningPrecondition.ExpectedAbsence, Acquisitions = new() };
        AddGroup(proposal, "referenced", adopt: false);
        var first = await Accept(proposal);
        var baseline = await client.ExecuteGenerationAsync(new() { DeploymentId = first.DeploymentId, Generation = first.Generation });
        Assert.True(baseline.Status == GenerationExecutionStatus.Succeeded, baseline.Status + "/" + baseline.StopOutcome);
        Assert.Equal(first.Generation, baseline.Progress.AppliedGeneration);
        Assert.Equal(new[] { "managed" }, provisions);
        Assert.Equal(new[] { "referenced" }, boundary.ProtectedObservations);
        await using var catalog = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var identities = await catalog.CurrentResourceManagement.AsNoTracking().ToDictionaryAsync(row => row.Resource, row => row.Id);
        Assert.Equal(2, identities.Count);
        var baselineReceipts = await catalog.ResourceObservationReceipts.AsNoTracking().CountAsync();
        envelope["applicationVersion"] = "2";
        var resources = envelope["manifest"]!["spec"]!["resources"]!;
        resources["new-a"] = resources["managed"]!.DeepClone(); resources["new-b"] = resources["managed"]!.DeepClone();
        var next = new CreatePlanRequest
        {
            EnvironmentId = "pilot",
            Reference = await Import(),
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = first.Generation,
            Acquisitions = new()
        };
        AddGroup(next, "new-a", adopt: true); AddGroup(next, "new-b", adopt: true);
        var successor = await Accept(next);
        Assert.Equal(first.DeploymentId, successor.DeploymentId);
        Assert.Equal(first.Generation + 1, successor.Generation);
        Assert.Equal(new[] { "managed" }, provisions);
        Assert.Equal(new[] { "referenced" }, boundary.ProtectedObservations);
        var deployment = Guid.Parse(successor.DeploymentId);
        var source = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Generation == successor.Generation);
        var inputs = source.Inputs();
        var existing = inputs.Acquisitions.Resource(Referenced).Credential!;
        var old = await PostgreSqlDurableDeploymentPlanner.ReadRequestCredentialAsync(catalog, existing.Id, default);
        Assert.NotNull(old); Assert.NotNull(old.ConfirmedReceipt);
        var request = new GenerationRequest { DeploymentId = successor.DeploymentId, Generation = successor.Generation };
        // Missing historical confirmation is never treated as a merely pending current stage.
        var commit = new DurablePlanCommit(DeploymentPlanId.Parse(source.PlanId.ToString()), ApplicationDeploymentId.Parse(successor.DeploymentId),
            DeploymentGeneration.Create(source.Generation), source.AcceptedAt, source.ActorId);
        await DurableDeploymentPlanningTests.CorruptImmutableAsync(connection, commit, db =>
            db.ProtectedApplicationCredentials.Where(row => row.Id == existing.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ConfirmedReceipt, (Guid?)null)));
        var refused = await client.ExecuteGenerationAsync(request);
        Assert.NotEqual(GenerationExecutionStatus.Succeeded, refused.Status);
        await AssertNoNewEffects();
        Assert.Equal(1, await catalog.ProtectedApplicationCredentials.Where(row => row.Id == existing.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ConfirmedReceipt, old.ConfirmedReceipt)));

        var second = inputs.Acquisitions.Resource(ManifestLocalId.Create("new-b")).Credential!;
        var stage = await PostgreSqlDurableDeploymentPlanner.ReadRequestCredentialAsync(catalog, second.Id, default);
        Assert.NotNull(stage); Assert.Null(stage.ConfirmedReceipt); Assert.Equal("application-password", stage.InputSlot);
        var group = await catalog.DirectPlanImportGroups.AsNoTracking().SingleAsync(row => row.Plan == source.PlanId && row.Group == stage.Request);
        var prepared = ResourceObservationInputsCodec.DecodePrepared(group.Input, out var slot);
        Assert.Equal(stage.InputSlot, slot);
        Assert.NotNull(prepared);
        var missingSlot = ResourceObservationInputsCodec.Encode(prepared)!;
        await DurableDeploymentPlanningTests.CorruptImmutableAsync(connection, commit, db =>
            db.DirectPlanImportGroups.Where(row => row.Plan == group.Plan && row.Group == group.Group)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Input, missingSlot)));
        refused = await client.ExecuteGenerationAsync(request);
        Assert.NotEqual(GenerationExecutionStatus.Succeeded, refused.Status);
        await AssertNoNewEffects();
        await DurableDeploymentPlanningTests.CorruptImmutableAsync(connection, commit, db =>
            db.DirectPlanImportGroups.Where(row => row.Plan == group.Plan && row.Group == group.Group)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.Input, group.Input)));
        // A syntactically valid but unrelated slot must be rejected even in Plaintext,
        // before any read-only observation or external handler can be entered.
        Assert.Equal("Plaintext", await catalog.ProtectedApplicationCredentials.AsNoTracking().Where(row => row.Id == second.Id).Select(row => row.ProtectionFormat).SingleAsync());
        Assert.Equal(1, await catalog.ProtectedApplicationCredentials.Where(row => row.Id == second.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.InputSlot, "other-password")));
        refused = await client.ExecuteGenerationAsync(request);
        Assert.NotEqual(GenerationExecutionStatus.Succeeded, refused.Status);
        await AssertNoNewEffects();
        Assert.Equal(1, await catalog.ProtectedApplicationCredentials.Where(row => row.Id == second.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.InputSlot, stage.InputSlot)));
        Assert.Equal(1, await catalog.ProtectedApplicationCredentials.Where(row => row.Id == second.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.InputSlot, ReferencedCredentialRefresh.CandidateSlot)));
        refused = await client.ExecuteGenerationAsync(request);
        Assert.NotEqual(GenerationExecutionStatus.Succeeded, refused.Status);
        await AssertNoNewEffects();
        await DurableDeploymentPlanningTests.CorruptImmutableAsync(connection, commit, db =>
            db.ProtectedApplicationCredentials.Where(row => row.Id == second.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.InputSlot, stage.InputSlot)));

        var owner = await catalog.ProtectedCredentialOwners.AsNoTracking().SingleAsync(row => row.Stage == second.Id);
        Assert.Equal(1, await catalog.ProtectedCredentialOwners.Where(row => row.Stage == second.Id).ExecuteDeleteAsync());
        refused = await client.ExecuteGenerationAsync(request);
        Assert.NotEqual(GenerationExecutionStatus.Succeeded, refused.Status);
        await AssertNoNewEffects();
        // Restore only the test-owned row deliberately removed above. The ordinary write
        // guard quite correctly forbids creating a replacement owner after Commit.
        await using (var restore = await catalog.Database.BeginTransactionAsync())
        {
            await AcquisitionMutationGate.LockAsync(catalog, owner.Environment, owner.Application, default);
            Assert.Equal(1, await catalog.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO protected_application_credential_owners
                (environment_record_id, application_record_id, resource_local_id, staged_credential_id, request_id)
                VALUES ({owner.Environment}, {owner.Application}, {owner.Resource}, {owner.Stage}, {owner.Request})
                """));
            await restore.CommitAsync();
        }

        // The second independent observation loses its successful verification before acceptance.
        // Its already-dispatched read-only action can recover; the first receipt remains immutable.
        boundary.RefuseProtectedObservation = "new-b";
        var partial = await client.ExecuteGenerationAsync(request);
        Assert.NotEqual(GenerationExecutionStatus.Succeeded, partial.Status);
        Assert.Equal(first.Generation, partial.Progress.AppliedGeneration);
        Assert.Equal(new[] { "referenced", "new-a", "new-b" }, boundary.ProtectedObservations);
        var receipt = await catalog.ResourceObservationReceipts.AsNoTracking().SingleAsync(row => row.Generation == successor.Generation);
        Assert.Equal(baselineReceipts + 1, await catalog.ResourceObservationReceipts.AsNoTracking().CountAsync());
        var priorStage = inputs.Acquisitions.Resource(ManifestLocalId.Create("new-a")).Credential!;
        var priorOwner = new ManagedResourceKey(inputs.Environment, inputs.Revision.ApplicationRecordId, ManifestLocalId.Create("new-a"));
        var secondOwner = priorOwner with { ResourceLocalId = ManifestLocalId.Create("new-b") };
        Assert.True(await PostgreSqlApplicationCredentialReader.ConfirmImportedAsync(catalog, priorOwner, priorStage.Reference, default));
        Assert.False(await PostgreSqlApplicationCredentialReader.ConfirmImportedAsync(catalog, secondOwner, second.Reference, default));
        Assert.Null(await host.Services.GetRequiredService<IApplicationCredentialReader>().FindAsync(secondOwner, second.Reference, default));
        using (var unavailable = await host.Services.GetRequiredService<ISecretStore>().ResolveBoundedAsync(
            new(new SecretOwner.Resource(secondOwner), SecretPurpose.ApplicationLogin), second.Reference, 128, default))
            Assert.Null(unavailable);
        Assert.False(await catalog.SecretPayloads.AsNoTracking().AnyAsync(row => row.SecretVersionId == stage.Version));
        Assert.Equal(first.Generation, (await catalog.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        var savedFirstReceipt = receipt.Document;
        var execution = partial.ExecutionId;
        Assert.NotEmpty(execution);
        await host.StopAsync();
        boundary.RefuseProtectedObservation = null;
        await using var restarted = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
        using var recovery = GrpcChannel.ForAddress(restarted.Urls.Single());
        var resumed = OperatorTestCredentials.Client(recovery);
        var completed = await resumed.ExecuteGenerationAsync(request);
        Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, completed.Status);
        Assert.Equal(execution, completed.ExecutionId);
        Assert.Equal(successor.Generation, completed.Progress.AppliedGeneration);
        Assert.Equal(new[] { "referenced", "new-a", "new-b", "new-b" }, boundary.ProtectedObservations);
        await using var verify = await restarted.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(savedFirstReceipt, (await verify.ResourceObservationReceipts.AsNoTracking().SingleAsync(row => row.Id == receipt.Id)).Document);
        Assert.Equal(baselineReceipts + 2, await verify.ResourceObservationReceipts.AsNoTracking().CountAsync());
        Assert.True(await PostgreSqlApplicationCredentialReader.ConfirmImportedAsync(verify, secondOwner, second.Reference, default));
        Assert.True(await PostgreSqlApplicationCredentialReader.ConfirmImportedAsync(verify, priorOwner, priorStage.Reference, default));
        Assert.NotNull(await restarted.Services.GetRequiredService<IApplicationCredentialReader>().FindAsync(secondOwner, second.Reference, default));
        using (var available = await restarted.Services.GetRequiredService<ISecretStore>().ResolveBoundedAsync(
            new(new SecretOwner.Resource(secondOwner), SecretPurpose.ApplicationLogin), second.Reference, 128, default))
            Assert.NotNull(available);
        Assert.Equal(identities, await verify.CurrentResourceManagement.AsNoTracking().Where(row => identities.Keys.Contains(row.Resource)).ToDictionaryAsync(row => row.Resource, row => row.Id));
        Assert.Equal(new[] { "managed" }, provisions);
        var replay = await resumed.ExecuteGenerationAsync(request);
        Assert.Equal(GenerationExecutionStatus.AlreadyAdmitted, replay.Status);
        Assert.Equal(execution, replay.ExecutionId);
        Assert.Equal(successor.Generation, replay.Progress.AppliedGeneration);
        Assert.Equal(new[] { "referenced", "new-a", "new-b", "new-b" }, boundary.ProtectedObservations);

        // A later immutable revision reuses the now-complete ordinary resources. No
        // staged permission is needed by this pure reuse or its final completion.
        envelope["applicationVersion"] = "3";
        var imported = await resumed.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
        Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
        var reuse = await resumed.CreatePlanAsync(new()
        {
            EnvironmentId = "pilot",
            Reference = imported.Created.Revision.Reference,
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = successor.Generation
        });
        Assert.Equal(PlanningStatus.Planned, reuse.Status);
        Assert.Equal(4, reuse.Plan.ReusedResources.Count);
        var reuseCommit = await resumed.CommitPlanAsync(new() { PlanId = reuse.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, reuseCommit.Status);
        var reused = await resumed.ExecuteGenerationAsync(new() { DeploymentId = successor.DeploymentId, Generation = reuseCommit.Commit.Generation });
        Assert.Equal(GenerationExecutionStatus.Succeeded, reused.Status);
        Assert.Equal(reuseCommit.Commit.Generation, reused.Progress.AppliedGeneration);
        Assert.Equal(new[] { "managed" }, provisions);
        Assert.Equal(new[] { "referenced", "new-a", "new-b", "new-b" }, boundary.ProtectedObservations);
        Assert.Equal(baselineReceipts + 2, await verify.ResourceObservationReceipts.AsNoTracking().CountAsync());

        async Task AssertNoNewEffects()
        {
            Assert.Empty(await catalog.DurableOperationAttempts.AsNoTracking().Where(row => row.Generation == successor.Generation).ToArrayAsync());
            Assert.Equal(1, boundary.HandlerCalls);
            Assert.Equal(new[] { "referenced" }, boundary.ProtectedObservations);
            Assert.Equal(new[] { "managed" }, provisions);
            Assert.Equal(baselineReceipts, await catalog.ResourceObservationReceipts.AsNoTracking().CountAsync());
            Assert.Equal(first.Generation, (await catalog.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }

        async Task<RevisionReference> Import()
        {
            var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFromUtf8(envelope.ToJsonString()) });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
            return imported.Created.Revision.Reference;
        }
        async Task<DurableCommitSummary> Accept(CreatePlanRequest request)
        {
            var plan = await client.CreatePlanAsync(request); request.Acquisitions.ProtectedInputs.Clear();
            Assert.True(plan.Status == PlanningStatus.Planned, plan.Status.ToString());
            var commit = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, commit.Status); return commit.Commit;
        }
        static void AddGroup(CreatePlanRequest request, string resource, bool adopt)
        {
            var payload = Payload(resource);
            var group = new PlanAcquisitionGroup
            {
                Resources = { resource },
                Input = new() { Format = payload.Format, Json = payload.Json },
                Credential = new() { InputName = resource, Slot = "application-password" }
            };
            if (adopt) request.Acquisitions.AdoptGroups.Add(group);
            else request.Acquisitions.ReferenceGroups.Add(group);
            request.Acquisitions.ProtectedInputs.Add(new PlanProtectedInput() { Name = resource, Material = ByteString.CopyFromUtf8("fixture-owned-" + resource) });
        }
        void Compose(IServiceCollection services)
        {
            services.AddSingleton(new ResourceTypeDefinition(Type, """{"type":"object","additionalProperties":false}"""));
            services.AddSingleton<SampleConfigurationCodec>();
            services.AddSingleton<IProviderConfigurationCodec>(provider => provider.GetRequiredService<SampleConfigurationCodec>());
            services.AddSingleton<IProviderDeclarationAdapter, SampleDeclarationAdapter>();
            services.AddSingleton<IProviderPreflightHandler, RecordingPreflight>();
            services.AddSingleton<IResourceAcquisitionPreparer, ProtectedRecordingPreparer>();
            foreach (var mode in new[] { ResourceAcquisitionMode.Reference, ResourceAcquisitionMode.Adopt })
            {
                Handler HandlerFor(IServiceProvider p) => new(mode, p.GetRequiredService<IDurableOperationJournal>(), p.GetRequiredService<IExternalOperationOutputs>(),
                    p.GetRequiredService<IResourceObservationAcceptance>(), p.GetRequiredService<IProviderConfigurationStore>(), boundary, p.GetRequiredService<IProtectedApplicationCredentialIntake>());
                services.AddSingleton<IDurableActionAdmissionHandler>(HandlerFor);
                services.AddSingleton<IDurableActionHandler>(HandlerFor);
                services.AddSingleton<IExternalOperationOutputContract>(new Evidence(mode));
                services.AddSingleton<IDurableResourceReuseVerifier>(new CapabilityReuseVerifier(mode, boundary));
            }
            RecordingProvision ProvisionFor(IServiceProvider p) => new(p.GetRequiredService<IDurableOperationJournal>(), p.GetRequiredService<IExternalOperationOutputs>(), provisions);
            services.AddSingleton<IDurableActionAdmissionHandler>(ProvisionFor); services.AddSingleton<IDurableActionHandler>(ProvisionFor);
            services.AddSingleton<IExternalOperationOutputContract>(new OutputOnlyEvidence(ResourceAcquisitionMode.Provision));
        }
    }

    private sealed class RecordingPreflight(SampleConfigurationCodec codec) : ProviderPreflightHandler<SampleConfiguration>(codec)
    {
        public override IReadOnlyList<ProviderAdapterKey> Keys { get; } = [Provider];
        public override ValueTask<ProviderPreflightResult> CheckTypedAsync(ProviderPreflightContext context, SampleConfiguration configuration, CancellationToken token) =>
            ValueTask.FromResult(new ProviderPreflightResult(ProviderPreflightOutcome.Ready));
    }

    private sealed class ProtectedRecordingPreparer : IResourceAcquisitionPreparer
    {
        public string InputFormat => "test.capability-input/v1";
        public AcquisitionCredentialSlot CredentialSlot => new("application-password", SecretPurpose.ApplicationLogin);
        public bool SupportsMode(ResourceAcquisitionMode mode) => mode is ResourceAcquisitionMode.Reference or ResourceAcquisitionMode.Adopt;
        public ValueTask<ResourceAcquisitionPreparationResult> PrepareAsync(ResourceAcquisitionPreparationRequest request, IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources, CancellationToken token)
        {
            var member = Assert.Single(resources).Key;
            Assert.Equal(member.Value, Decode(request.Input)!.Identity);
            return ValueTask.FromResult(new ResourceAcquisitionPreparationResult(ResourceAcquisitionPreparationStatus.Prepared,
                new(request.RequestId, request.Environment, request.Revision, member, new([new(member, request.Input)])) { Mode = request.Mode }));
        }
    }

    private sealed class RecordingProvision(IDurableOperationJournal journal, IExternalOperationOutputs outputs, List<string> effects) : IDurableActionAdmissionHandler, IDurableActionHandler, IDurableResourcePlanComposer, IDurableResourceReusePolicy
    {
        public DurableActionExecutionKey Key => ResourceReferenceKernelTests.Key(ResourceAcquisitionMode.Provision);
        public bool RequiresExternalOutput => true;
        public ExternalOperationOutputIdentity OutputIdentity => Output;
        public bool Validate(ResourceOperationInputs inputs) => inputs.Owned.Acquisition.Mode == ResourceAcquisitionMode.Provision;
        public bool Validate(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) => Validate(inputs);
        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs)
        {
            var provider = inputs.Owned.Provider;
            return [new(OperationId.Create(inputs.Resource.Value + "-provision"), inputs.Resource, Key,
                new(provider.Environment, provider.Instance, provider.Configuration, provider.Implementation.Value), Payload(inputs.Resource.Value), []) { RequiresExternalOutput = true, RequiredOutput = Output }];
        }
        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) => Plan(inputs);
        public bool ValidateGraph(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration, IReadOnlyList<DurableOperationNode> nodes) => nodes.Count == 1 && nodes.Single().Input == Plan(inputs).Single().Input;
        public bool CanReuse(ResourceOperationInputs accepted, ResourceOperationInputs target, PreparedProviderConfiguration configuration) =>
            accepted.Owned.Declaration is var before && target.Owned.Declaration is var after &&
            before.Type == after.Type && before.ProviderRef == after.ProviderRef && before.DeletionPolicy == after.DeletionPolicy && before.Properties.Equals(after.Properties);
        public bool Supports(DurableOperationNode node) => node.Action == Key && Decode(node.Input) is not null;
        public async ValueTask<DurableExecutionResult> ExecuteAsync(DurableOperation operation, CancellationToken token)
        {
            var attempt = Assert.IsType<DurableBeginAttemptResult.Started>(await journal.TryBeginAttemptAsync(operation.Key, DateTimeOffset.UtcNow, token)).AttemptId;
            Assert.IsType<DurableMarkerResult.Committed>(await journal.TryCommitDispatchMarkerAsync(operation.Key, attempt, DateTimeOffset.UtcNow, token));
            effects.Add(operation.Node.ResourceId.Value);
            Assert.True(await outputs.CompleteAsync(operation.Key, attempt, new(Output.Contract, Output.Key, operation.Node.Input.Json), DateTimeOffset.UtcNow, token));
            return new(DurableExecutionOutcome.Succeeded, await journal.FindAsync(operation.Key, token));
        }
    }
}
