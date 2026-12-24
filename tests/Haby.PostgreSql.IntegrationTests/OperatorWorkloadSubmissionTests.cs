using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public Task Initial_direct_Workload_Plan_authorizes_exact_generation_publication_and_retirement() =>
        CheckDirectWorkloadAsync(successor: false);

    [Fact]
    public Task Successor_direct_Workload_Plan_retains_exact_UID_and_predecessor_completion() =>
        CheckDirectWorkloadAsync(successor: true);

    [Fact]
    public Task Corrective_direct_Workload_Plan_preserves_confirmed_UID_and_retires_incomplete_predecessor() =>
        CheckDirectWorkloadAsync(successor: true, corrective: true);

    [Fact]
    public Task Applied_Workload_replacement_keeps_generation_one_proof_while_advancing_two_to_three() =>
        CheckDirectWorkloadAsync(successor: true, replaceApplied: true);

    private async Task CheckDirectWorkloadAsync(bool successor, bool corrective = false, bool replaceApplied = false)
    {
        var deployment = new ConfiguredSubmissionFixture { Pending = corrective, ProgressDeadlineExceeded = corrective };
        var identity = new IdentityFixture();
        var update = new UpdateSubmissionFixture();
        IInternalActionHandler[] handlers = [deployment, identity, update];
        System.Text.Json.Nodes.JsonNode? envelope = null;
        await InternalScenarioAsync(initialOnly: true, configureManifest: e =>
        {
            ConfiguredDocuments(e);
            envelope = e.DeepClone();
        }, acceptGeneration: async (services, environment, revision) =>
        {
            var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            await using var catalog = await factory.CreateDbContextAsync();
            var connection = catalog.Database.GetConnectionString()!;
            await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection,
                "--Haby:Tls:Enabled=false", "--Haby:Port=0"], registrations =>
            {
                registrations.AddSingleton<IOperatorDeploymentAdmission>(sp => new PostgreSqlOperatorDeploymentAdmission(
                    sp.GetRequiredService<PostgreSqlDurableDeploymentPlanner>(), (PostgreSqlDurableDesiredStateCommitter)sp.GetRequiredService<IDurableDesiredStateCommitter>(),
                    sp.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), handlers));
                registrations.AddSingleton<InternalDurableActions>(p => new(
                    p.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), handlers,
                    p.GetServices<IProviderConfigurationCodec>(), p.GetServices<IExternalOperationOutputContract>(),
                    p.GetRequiredService<DurableActionAdmission>(), p.GetRequiredService<DurableOperationSerialization>(), p.GetRequiredService<TimeProvider>(),
                    configurationPreparation: p.GetRequiredService<InternalWorkloadConfiguration>()));
            });
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var planner = host.Services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            var plan = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, revision,
                new DeploymentPrecondition.ExpectedAbsence(), "planner", handlers, default)).Plan);
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new PlanRequest { PlanId = plan.Id.ToString() })).Status);
            var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(host.Services.GetRequiredService<IDurableDesiredStateCommitter>());
            var accepted = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(plan.Id,
                "committer", default, handlers)).Commit;

            Assert.Equal(plan.Id, accepted.PlanId);
            var target = new GenerationRequest { DeploymentId = accepted.DeploymentId.ToString(), Generation = accepted.Generation.Value };
            await using (var read = await factory.CreateDbContextAsync())
            {
                var unrelated = accepted with { PlanId = DeploymentPlanId.New() };
                await Assert.ThrowsAsync<InvalidDataException>(() => InternalGenerationAuthority.RequireStageAsync(read, unrelated, default));
                Assert.Empty(await read.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync());
            }
            var early = await client.SubmitGenerationAsync(target);
            Assert.Equal("execution-not-admitted", early.Reason);
            Assert.Equal(0, deployment.Writes);
            Assert.Equal(0, identity.Writes);
            var execution = await client.ExecuteGenerationAsync(target);
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, execution.Status);
            Assert.NotNull(execution.Progress.ResourcesReady);
            Assert.False(execution.Progress.HasAppliedGeneration);
            var submitted = await client.SubmitGenerationAsync(target);
            Assert.Equal("submitted", submitted.Outcome);
            Assert.Equal(target.DeploymentId, submitted.Progress.DeploymentId);
            Assert.Equal(target.Generation, submitted.Progress.Generation);
            Assert.NotEmpty(submitted.Progress.SubmittedId);
            Assert.False(submitted.Progress.HasAppliedGeneration);
            Assert.Equal("available", Assert.Single(submitted.Progress.Members).RuntimeAuthority);
            var waited = await client.WaitGenerationAsync(new()
            {
                DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "direct-plan-applied",
                Settings = new() { MaximumRounds = 1 }
            });
            Assert.Equal(!corrective, waited.CurrentApplied);
            Assert.Equal(!corrective, waited.RetirementCompleted);
            if (corrective) Assert.Equal("progress-deadline", Assert.Single(waited.Members).Code);
            Assert.Equal(1, deployment.Writes);
            Assert.Equal(1, identity.Writes);

            await using var verify = await factory.CreateDbContextAsync();
            Assert.Equal(corrective ? null : (long?)target.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            var source = await verify.DeploymentGenerations.AsNoTracking().SingleAsync();
            Assert.Equal(Guid.Parse(plan.Id.ToString()), source.PlanId);
            var proof = corrective ? null : await InitialRetirementCompletion.RequireProofAsync(verify, source, default);
            if (proof is not null)
            {
                Assert.Equal(source.PlanId, proof.Plan);
                Assert.NotEmpty(proof.Publications);
            }

            if (!successor) return accepted;

            var pending = accepted;
            if (replaceApplied)
            {
                var provisionalEnvelope = envelope!.DeepClone();
                provisionalEnvelope["applicationVersion"] = "unused-direct-successor";
                provisionalEnvelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] =
                    "registry.example/app:unused";
                var provisional = await client.ImportAsync(new()
                { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(provisionalEnvelope.ToJsonString()) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, provisional.OutcomeCase);
                var input = provisional.Created.Revision.Reference;
                var proposed = await planner.CreateDirectPlanAsync(environment,
                    ManifestRevisionRef.Create(ApplicationRecordId.Parse(input.ApplicationRecordId), ManifestRevisionNumber.Create(input.RevisionNumber)),
                    new DeploymentPrecondition.ExpectedGeneration(accepted.Generation), "planner", handlers, default);
                var unused = Assert.IsType<DurablePlan>(proposed.Plan);
                pending = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(unused.Id,
                    "pending", default, handlers)).Commit;
                Assert.Equal(2, pending.Generation.Value);
            }
            envelope!["applicationVersion"] = "direct-successor";
            envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] =
                "registry.example/app:v2";
            var imported = await client.ImportAsync(new()
            { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(envelope.ToJsonString()) });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
            var revised = imported.Created.Revision.Reference;
            var nextRevision = ManifestRevisionRef.Create(ApplicationRecordId.Parse(revised.ApplicationRecordId),
                ManifestRevisionNumber.Create(revised.RevisionNumber));
            var nextPlan = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, nextRevision,
                corrective ? null : new DeploymentPrecondition.ExpectedGeneration(pending.Generation), "planner", handlers, default,
                supersede: corrective)).Plan);
            if (corrective)
            {

                var original = Assert.IsType<WorkloadUpdateInventory>(nextPlan.Graph.WorkloadUpdate).Document;
                Assert.Equal(source.PlanId, original.SupersededIncomplete!.Plan);
                Assert.Null(original.Applied);
            }
            else
            {
                var baseline = Assert.IsType<WorkloadUpdateInventory>(nextPlan.Graph.WorkloadUpdate).Document;
                Assert.Equal(source.PlanId, baseline.Plan);
                Assert.Equal(proof!.Id, baseline.Completion);
                Assert.Equal(accepted.Generation.Value, baseline.BaselineGeneration);
                Assert.Equal(replaceApplied ? 2L : null, baseline.ReplacedDesiredGeneration);
                Assert.Equal(replaceApplied ? 3 : 2, baseline.TargetGeneration);
            }
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new PlanRequest { PlanId = nextPlan.Id.ToString() })).Status);
            var next = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(nextPlan.Id,
                "committer", default, handlers)).Commit;
            Assert.Equal(accepted.DeploymentId, next.DeploymentId);
            if (replaceApplied)
            {
                Assert.Equal(3, next.Generation.Value);
                await using var before = await factory.CreateDbContextAsync();
                var owner = await before.ApplicationDeployments.AsNoTracking().SingleAsync();
                Assert.Equal(1, owner.AppliedGeneration);
                Assert.Equal(3, owner.DesiredGeneration);
                var link = Assert.Single(await before.Set<UnusedWorkloadSupersessionRow>().AsNoTracking().ToArrayAsync());
                Assert.Equal(2, link.Generation);
                Assert.Equal(3, link.SuccessorGeneration);
                Assert.Equal(pending, Assert.IsType<DurableCommitResult.Committed>(
                    await committer.CommitDirectPlanAsync(pending.PlanId, "inert-replay", default, handlers)).Commit);
                Assert.NotEqual(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(new()
                { DeploymentId = pending.DeploymentId.ToString(), Generation = pending.Generation.Value })).Status);
            }
            var nextTarget = new GenerationRequest { DeploymentId = next.DeploymentId.ToString(), Generation = next.Generation.Value };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(nextTarget)).Status);
            var nextSubmitted = await client.SubmitGenerationAsync(nextTarget);
            Assert.True(nextSubmitted.Outcome == "submitted", $"{nextSubmitted.Outcome}/{nextSubmitted.Stage}/{nextSubmitted.Reason}");
            Assert.False(nextSubmitted.Progress.AppliedGeneration == nextTarget.Generation);
            var nextWait = await client.WaitGenerationAsync(new()
            {
                DeploymentId = nextTarget.DeploymentId, Generation = nextTarget.Generation, RequestId = "direct-successor-applied",
                Settings = new() { MaximumRounds = 1 }
            });
            Assert.True(nextWait.CurrentApplied && nextWait.RetirementCompleted, $"{nextWait.Outcome}/{nextWait.CompletionReason}");
            Assert.Equal(1, deployment.Writes);
            Assert.Equal(1, identity.Writes);
            Assert.Equal(1, update.Writes);
            await using var completed = await factory.CreateDbContextAsync();
            var facts = await completed.OperationOutputs.AsNoTracking().Where(x => x.Generation == nextTarget.Generation).ToArrayAsync();
            var receipt = DeploymentIntents.DecodeReceipt(Assert.Single(facts).Payload);
            Assert.Equal("deployment-uid", receipt.Uid);
            Assert.Equal("registry.example/app:v2", receipt.Projection.Image);
            Assert.Equal(nextTarget.Generation, (await completed.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            var nextSource = await completed.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.Generation == nextTarget.Generation);
            Assert.Equal(Guid.Parse(nextPlan.Id.ToString()), (await InitialRetirementCompletion.RequireProofAsync(completed, nextSource, default)).Plan);
            if (corrective)
            {
                Assert.False(await completed.GenerationStageCheckpoints.AsNoTracking().AnyAsync(x =>
                    x.Generation == target.Generation && x.Stage == InitialRetirementCompletion.Stage));
                Assert.Equal(source.PlanId, (await InternalGenerationAuthority.RequireStageReadAsync(completed, source, default)).PlanId);
            }
            else Assert.Equal(proof!.Id, (await InitialRetirementCompletion.RequireProofAsync(completed, source, default)).Id);
            if (replaceApplied)
            {
                Assert.False(await completed.DurableOperationAttempts.AnyAsync(x => x.Generation == pending.Generation.Value));
                Assert.False(await completed.GenerationStageCheckpoints.AnyAsync(x => x.Generation == pending.Generation.Value));
            }

            return next;

        });
    }

    [Theory]
    [InlineData("unused")]
    [InlineData("active")]
    [InlineData("submitted")]
    [InlineData("uncertain")]
    public async Task Replace_unused_direct_Workload_generation_fences_original_control_plane(string state)
    {
        var deployment = new ConfiguredSubmissionFixture { LoseResponse = state == "uncertain" };
        IInternalActionHandler[] handlers = [deployment, new IdentityFixture()];
        System.Text.Json.Nodes.JsonNode? envelope = null;
        await InternalScenarioAsync(initialOnly: true, configureManifest: e => envelope = e.DeepClone(),
            acceptGeneration: async (services, environment, revision) =>
        {
            var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            await using var catalog = await factory.CreateDbContextAsync();
            var connection = catalog.Database.GetConnectionString()!;
            await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection,
                "--Haby:Tls:Enabled=false", "--Haby:Port=0"], registrations => registrations.AddSingleton<InternalDurableActions>(p => new(
                    p.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), handlers,
                    p.GetServices<IProviderConfigurationCodec>(), p.GetServices<IExternalOperationOutputContract>(),
                    p.GetRequiredService<DurableActionAdmission>(), p.GetRequiredService<DurableOperationSerialization>(), p.GetRequiredService<TimeProvider>(),
                    configurationPreparation: p.GetRequiredService<InternalWorkloadConfiguration>())));
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            var planner = host.Services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(host.Services.GetRequiredService<IDurableDesiredStateCommitter>());
            var originalPlan = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, revision,
                new DeploymentPrecondition.ExpectedAbsence(), "planner", handlers, default)).Plan);
            var original = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(originalPlan.Id,
                "original", default, handlers)).Commit;
            var oldTarget = new GenerationRequest { DeploymentId = original.DeploymentId.ToString(), Generation = original.Generation.Value };
            envelope!["applicationVersion"] = "unused-replacement";
            envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] =
                "registry.example/app:replacement";
            var imported = await client.ImportAsync(new()
            { OriginalEnvelope = Google.Protobuf.ByteString.CopyFromUtf8(envelope.ToJsonString()) });
            var revised = imported.Created.Revision.Reference;
            var nextRevision = ManifestRevisionRef.Create(ApplicationRecordId.Parse(revised.ApplicationRecordId),
                ManifestRevisionNumber.Create(revised.RevisionNumber));
            var expected = new DeploymentPrecondition.ExpectedGeneration(original.Generation);
            var proposal = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, nextRevision,
                expected, "planner", handlers, default)).Plan);
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new PlanRequest { PlanId = proposal.Id.ToString() })).Status);
            if (state != "unused")
            {
                Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(oldTarget)).Status);
                if (state == "submitted") Assert.Equal("submitted", (await client.SubmitGenerationAsync(oldTarget)).Outcome);
                if (state == "uncertain") Assert.Equal("stopped", (await client.SubmitGenerationAsync(oldTarget)).Outcome);
                var refusal = await committer.CommitDirectPlanAsync(proposal.Id, "replacement", default, handlers);
                if (state is "active" or "uncertain") Assert.IsType<DurableCommitResult.ExecutionInProgress>(refusal);
                else Assert.IsType<DurableCommitResult.PlanStale>(refusal);
                await using var unchanged = await factory.CreateDbContextAsync();
                Assert.Empty(await unchanged.Set<UnusedWorkloadSupersessionRow>().AsNoTracking().ToArrayAsync());
                Assert.Equal(1, (await unchanged.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
                Assert.Equal(state is "submitted" or "uncertain" ? 1 : 0, deployment.Writes);
                if (state == "uncertain")
                    Assert.Contains(await unchanged.DurableOperationAttempts.AsNoTracking().ToArrayAsync(),
                        x => x.Generation == oldTarget.Generation && x.DispatchedAt != null && x.Outcome == nameof(DurableAttemptOutcome.Uncertain));
                return original;
            }

            var replacement = Assert.IsType<DurableCommitResult.Committed>(
                await committer.CommitDirectPlanAsync(proposal.Id, "replacement", default, handlers)).Commit;
            Assert.Equal(original.DeploymentId, replacement.DeploymentId);
            Assert.Equal(2, replacement.Generation.Value);
            Assert.Equal(original, Assert.IsType<DurableCommitResult.Committed>(
                await committer.CommitDirectPlanAsync(originalPlan.Id, "inert-replay", default, handlers)).Commit);
            await using (var pending = await factory.CreateDbContextAsync())
            {
                var link = await pending.Set<UnusedWorkloadSupersessionRow>().AsNoTracking().SingleAsync();
                Assert.Equal(1, link.Generation);
                Assert.Equal(2, link.SuccessorGeneration);
                Assert.Null((await pending.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                Assert.Empty(await pending.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
            }
            Assert.NotEqual(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(oldTarget)).Status);
            Assert.NotEqual("submitted", (await client.SubmitGenerationAsync(oldTarget)).Outcome);
            var oldWait = await client.WaitGenerationAsync(new()
            {
                DeploymentId = oldTarget.DeploymentId, Generation = oldTarget.Generation, RequestId = "old-fenced",
                Settings = new() { MaximumRounds = 1 }
            });
            Assert.False(oldWait.CurrentApplied);
            var oldResume = await client.ResumeGenerationAsync(new()
            {
                DeploymentId = oldTarget.DeploymentId, Generation = oldTarget.Generation, RequestId = "old-resume-fenced",
                Members = { new GenerationResumeMember { Subject = "Workload/api/main", ExpectedAttemptId = Guid.NewGuid().ToString() } }
            });
            Assert.False(oldResume.CurrentApplied);
            Assert.NotEqual("resumed", oldResume.Outcome);
            Assert.Equal(0, deployment.Writes);

            var target = new GenerationRequest { DeploymentId = replacement.DeploymentId.ToString(), Generation = replacement.Generation.Value };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
            Assert.Equal("submitted", (await client.SubmitGenerationAsync(target)).Outcome);
            var applied = await client.WaitGenerationAsync(new()
            {
                DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = "replacement-ready",
                Settings = new() { MaximumRounds = 1 }
            });
            Assert.True(applied.CurrentApplied && applied.RetirementCompleted, $"{applied.Outcome}/{applied.CompletionReason}");
            await using var verify = await factory.CreateDbContextAsync();
            Assert.Equal(2, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.False(await verify.GenerationStageCheckpoints.AnyAsync(x => x.Generation == 1));
            Assert.Equal(1, deployment.Writes);
            return replacement;
        });
    }

    [Theory]
    [InlineData(true, true, false, false)]
    [InlineData(false, true, true, false)]
    [InlineData(true, false, false, true)]
    [InlineData(false, false, false, false)]
    public async Task Operator_submit_uses_real_acceptance_durable_pipeline_and_independent_Hosts(bool initial, bool configured, bool lost, bool concurrent)
    {
        var diagnostic = new SubmissionFailureDiagnostics(initial, configured, lost, concurrent);
        await HostFailureDiagnostics.RunAsync(async _ =>
        {
            var deployment = new ConfiguredSubmissionFixture { LoseResponse = lost };
            var identity = new IdentityFixture();
            var mixedRecipients = initial && configured && !lost && !concurrent;
            await using var kubernetes = initial ? new WorkloadPlanAbsenceFixture() : null;
            if (kubernetes is not null) await kubernetes.StartAsync();
            var scenario = await InternalScenarioAsync(initialOnly: initial,
                suppliedConfiguration: kubernetes is null ? null : kubernetes.ConfigureAsync,
                actualKubernetesProbe: kubernetes is null ? null : kubernetes.CheckFixtureBindingAsync,
                configureManifest: e =>
                {
                    if (kubernetes is not null)
                    {
                        var name = e["manifest"]!["metadata"]!["id"]!.GetValue<string>();
                        kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{name}-api-main");
                        if (configured) kubernetes.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/{name}-api-main-runtime");
                        if (mixedRecipients) kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{name}-api-z-plain");
                    }
                    if (configured) ConfiguredDocuments(e, secondDocument: true);
                    PortsAndProbes(e);
                    if (!initial) e["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["overrides"] =
                        System.Text.Json.Nodes.JsonNode.Parse("""{"resources":{"requests":{"memory":"64Mi"},"limits":{"memory":"256Mi"}}}"""u8);
                    if (mixedRecipients)
                    {
                        var workloads = e["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!;
                        workloads["z-plain"] = workloads["main"]!.DeepClone();
                        workloads["z-plain"]!["properties"]!.AsObject().Remove("configuration");
                    }
                }, resourcesJson: """{"requests":{"cpu":"250m","memory":"128Mi"},"limits":{"cpu":"1","memory":"512Mi"}}""",
                acceptGeneration: async (services, environment, reference) =>
                {
                    DurablePlanCommit? accepted = null;
                    await HostFailureDiagnostics.RunAsync(async defer =>
                    {
                        var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                        string connection, environmentKey; long? baseline;
                        await using (var read = await factory.CreateDbContextAsync())
                        {
                            connection = read.Database.GetConnectionString()!;
                            environmentKey = (await read.Environments.AsNoTracking().SingleAsync(x => x.Id == Guid.Parse(environment.ToString()))).EnvironmentId;
                            baseline = await read.ApplicationDeployments.AsNoTracking().Select(x => (long?)x.DesiredGeneration).SingleOrDefaultAsync();
                        }
                        var args = new[] { "--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0" };
                        void Compose(IServiceCollection collection) => collection.AddSingleton<InternalDurableActions>(p => new(
                            p.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), [deployment, identity],
                            p.GetServices<IProviderConfigurationCodec>(), p.GetServices<IExternalOperationOutputContract>(), p.GetRequiredService<DurableActionAdmission>(),
                            p.GetRequiredService<DurableOperationSerialization>(), p.GetRequiredService<TimeProvider>(),
                            configurationPreparation: p.GetRequiredService<InternalWorkloadConfiguration>()));
                        diagnostic.At(SubmissionCheckpoint.InitialHostBuild);
                        var host = OperatorHostApplication.Build(args, Compose);
                        defer(host.DisposeAsync);
                        diagnostic.At(SubmissionCheckpoint.InitialHostStart);
                        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                        diagnostic.At(SubmissionCheckpoint.InitialChannel);
                        var channel = GrpcChannel.ForAddress(host.Urls.Single());
                        defer(() => { channel.Dispose(); return ValueTask.CompletedTask; });
                        var client = OperatorTestCredentials.Client(channel);
                        var planRequest = new CreatePlanRequest
                        {
                            EnvironmentId = environmentKey,
                            Reference = new() { ApplicationRecordId = reference.ApplicationRecordId.ToString(), RevisionNumber = reference.RevisionNumber.Value },
                            Precondition = baseline is null ? PlanningPrecondition.ExpectedAbsence : PlanningPrecondition.ExpectedGeneration
                        };
                        if (baseline is not null) planRequest.ExpectedGeneration = baseline.Value;
                        diagnostic.At(SubmissionCheckpoint.Plan);
                        var plan = await client.CreatePlanAsync(planRequest);
                        diagnostic.At(SubmissionCheckpoint.PlanStatus);
                        Assert.Equal(PlanningStatus.Planned, plan.Status);
                        Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new PlanRequest { PlanId = plan.Plan.PlanId })).Status);
                        kubernetes?.AssertReads(2);
                        diagnostic.At(SubmissionCheckpoint.Commit);
                        var commit = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
                        diagnostic.At(SubmissionCheckpoint.CommitStatus);
                        Assert.Equal(CommitStatus.Committed, commit.Status);
                        var request = new GenerationRequest { DeploymentId = commit.Commit.DeploymentId, Generation = commit.Commit.Generation };
                        diagnostic.At(SubmissionCheckpoint.OperatorGrant);
                        var created = await host.Services.GetRequiredService<IOperatorAccessStore>().CreateAsync("submit actor", "test-owner", null, default);
                        var headers = new Metadata { { "authorization", "Bearer " + created.Credential } };
                        var submitter = new ManifestOperator.ManifestOperatorClient(channel);
                        diagnostic.At(SubmissionCheckpoint.DeniedCredentials);
                        foreach (var forbidden in new[] { new Metadata(), new Metadata { { "authorization", "Bearer " + ConfigurationDeliveryCredential.Create(Guid.CreateVersion7()) } } })
                            Assert.Equal(StatusCode.Unauthenticated, (await Assert.ThrowsAsync<RpcException>(async () => await submitter.SubmitGenerationAsync(request, forbidden))).StatusCode);
                        if (!initial || mixedRecipients || (initial && !configured && !lost && concurrent))
                        {
                            var refused = await submitter.SubmitGenerationAsync(request, headers);
                            Assert.Equal("stopped", refused.Outcome);
                            Assert.Equal("execution-not-admitted", refused.Reason);
                            Assert.Null(refused.Progress);
                            Assert.Equal(0, deployment.Writes);
                            Assert.Equal(0, identity.Writes);
                            var deploymentId = Guid.Parse(request.DeploymentId);
                            await using (var beforeExecute = await factory.CreateDbContextAsync())
                            {
                                Assert.False(await beforeExecute.DeploymentExecutions.AnyAsync(x => x.DeploymentId == deploymentId && x.Generation == request.Generation));
                                Assert.False(await beforeExecute.ActionIntents.AnyAsync(x => x.DeploymentId == deploymentId && x.Generation == request.Generation));
                                Assert.False(await beforeExecute.DurableOperationAttempts.AnyAsync(x => x.DeploymentId == deploymentId && x.Generation == request.Generation));
                                Assert.False(await beforeExecute.WorkloadConfigurationRecipients.AnyAsync(x => x.DeploymentId == deploymentId && x.Generation == request.Generation));
                                Assert.Empty(await beforeExecute.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync());
                            }

                            var execution = await submitter.ExecuteGenerationAsync(request, headers);
                            Assert.Equal(GenerationExecutionStatus.ResourcesReady, execution.Status);
                            Assert.True(Guid.TryParse(execution.ExecutionId, out var executionId));
                            Assert.NotEqual(Guid.Empty, executionId);
                            Assert.Equal(request.DeploymentId, execution.Progress.DeploymentId);
                            Assert.Equal(request.Generation, execution.Progress.Generation);
                            Assert.True(execution.Progress.RequiresSeparateWorkloadAdvance);
                            Assert.NotNull(execution.Progress.ResourcesReady);
                            Assert.Equal(baseline, execution.Progress.HasAppliedGeneration ? execution.Progress.AppliedGeneration : (long?)null);
                            await using var afterExecute = await factory.CreateDbContextAsync();
                            var claim = await afterExecute.DeploymentExecutions.AsNoTracking().SingleAsync(x => x.DeploymentId == deploymentId && x.Generation == request.Generation);
                            Assert.Equal(executionId, claim.Id);
                            Assert.Equal(request.Generation, claim.Generation);
                            Assert.Equal(OperatorCredential.Actor(created.Grant.Id), claim.Actor);
                            Assert.Null(claim.ReleasedAt);
                        }

                        WorkloadSubmissionReply first = null!;
                        diagnostic.At(SubmissionCheckpoint.InitialSubmit);
                        if (concurrent)
                        {
                            await HostFailureDiagnostics.RunAsync(async release =>
                            {
                                var peer = OperatorHostApplication.Build(args, Compose);
                                release(peer.DisposeAsync);
                                await OperatorTestCredentials.StartWithIssuedOperatorAsync(peer);
                                var peerChannel = GrpcChannel.ForAddress(peer.Urls.Single());
                                release(() => { peerChannel.Dispose(); return ValueTask.CompletedTask; });
                                var peerClient = new ManifestOperator.ManifestOperatorClient(peerChannel);
                                Assert.NotSame(host.Services.GetRequiredService<DurableOperationSerialization>(), peer.Services.GetRequiredService<DurableOperationSerialization>());
                                diagnostic.At(SubmissionCheckpoint.InitialSubmit);
                                var results = await Task.WhenAll(submitter.SubmitGenerationAsync(request, headers).ResponseAsync,
                                    peerClient.SubmitGenerationAsync(request, headers).ResponseAsync);
                                diagnostic.At(SubmissionCheckpoint.ConcurrentOutcome);
                                Assert.Contains(results, x => x.Outcome == "submitted");
                                foreach (var refused in results.Where(x => x.Outcome != "submitted"))
                                {
                                    Assert.Equal("unavailable", refused.Outcome);
                                    Assert.Equal("storage-unavailable", refused.Reason);
                                    Assert.True(refused.RequiresInspection);
                                    Assert.Null(refused.Progress);
                                }

                                var exactDeployment = Guid.Parse(request.DeploymentId);
                                await using (var verify = await factory.CreateDbContextAsync())
                                {
                                    var attempt = await verify.DurableOperationAttempts.AsNoTracking().SingleAsync(x =>
                                        x.DeploymentId == exactDeployment && x.Generation == request.Generation);
                                    Assert.Equal(nameof(DurableAttemptOutcome.Succeeded), attempt.Outcome);
                                    Assert.NotNull(attempt.DispatchedAt);
                                    Assert.NotNull(attempt.FinishedAt);
                                    var checkpoint = await verify.GenerationStageCheckpoints.AsNoTracking().SingleAsync(x =>
                                        x.DeploymentId == exactDeployment && x.Generation == request.Generation && x.Stage == "WorkloadsSubmitted");
                                    foreach (var winner in results.Where(x => x.Outcome == "submitted"))
                                    {
                                        Assert.Equal(request.DeploymentId, winner.Progress.DeploymentId);
                                        Assert.Equal(request.Generation, winner.Progress.Generation);
                                        Assert.Equal(checkpoint.Id, Guid.Parse(winner.Progress.SubmittedId));
                                    }
                                    Assert.Equal(1, deployment.Writes);
                                }
                                diagnostic.At(SubmissionCheckpoint.InitialSubmit);
                                first = await submitter.SubmitGenerationAsync(request, headers);
                            }, () => HostFailurePhase.Catalog, () => null, diagnostic.Record);
                        }
                        else
                        {
                            diagnostic.At(SubmissionCheckpoint.InitialSubmit);
                            first = await submitter.SubmitGenerationAsync(request, headers);
                        }
                        diagnostic.At(SubmissionCheckpoint.InitialOutcome);
                        diagnostic.Values(lost ? SubmissionDiagnosticValue.Stopped : SubmissionDiagnosticValue.Submitted, first.Outcome);
                        Assert.Equal(lost ? "stopped" : "submitted", first.Outcome);
                        if (lost)
                        {
                            diagnostic.At(SubmissionCheckpoint.InitialProgress);
                            var firstProgress = first.Progress.Submission;
                            diagnostic.Values(SubmissionDiagnosticValue.Partial, firstProgress);
                            Assert.Equal("partial", firstProgress);
                            diagnostic.At(SubmissionCheckpoint.RevokePrepare);
                            var permissions = await host.Services.GetRequiredService<InternalRuntimePublication>().PreparationRequestsAsync(
                                new(DeploymentPlanId.Parse(commit.Commit.PlanId), ApplicationDeploymentId.Parse(request.DeploymentId),
                                    DeploymentGeneration.Create(request.Generation), DateTimeOffset.Parse(commit.Commit.CommittedAtUtc), commit.Commit.TechnicalActorId), "test-revoke", default);
                            diagnostic.At(SubmissionCheckpoint.RevokeRead);
                            var original = (await host.Services.GetRequiredService<InternalRuntimePublication>().ReadAsync(permissions[0].Key, default))!;
                            diagnostic.At(SubmissionCheckpoint.RevokeApply);
                            await host.Services.GetRequiredService<InternalRuntimePublication>().ApplyAsync(permissions[0] with
                            { Key = "operator-submit-revoke", Operation = RuntimePublicationOperation.RevokePermission, ExpectedToken = original.CurrentPermission!.Token, Origin = null }, default);
                        }
                        diagnostic.At(SubmissionCheckpoint.RestartStop);
                        await host.StopAsync();
                        diagnostic.At(SubmissionCheckpoint.RestartBuild);
                        var restarted = OperatorHostApplication.Build(args, Compose);
                        defer(restarted.DisposeAsync);
                        diagnostic.At(SubmissionCheckpoint.RestartStart);
                        await OperatorTestCredentials.StartWithIssuedOperatorAsync(restarted);
                        diagnostic.At(SubmissionCheckpoint.RestartChannel);
                        var freshChannel = GrpcChannel.ForAddress(restarted.Urls.Single());
                        defer(() => { freshChannel.Dispose(); return ValueTask.CompletedTask; });
                        var freshClient = OperatorTestCredentials.Client(freshChannel);
                        diagnostic.At(SubmissionCheckpoint.Replay);
                        var replay = await freshClient.SubmitGenerationAsync(request);
                        diagnostic.At(SubmissionCheckpoint.ReplayOutcome);
                        diagnostic.Values(SubmissionDiagnosticValue.Submitted, replay.Outcome);
                        Assert.True(replay.Outcome == "submitted", $"Expected submitted; got {replay.Outcome}/{replay.Stage}/{replay.Reason}.");
                        diagnostic.At(SubmissionCheckpoint.NativeRequired);
                        var binary = Environment.GetEnvironmentVariable("HABY_AOT_CLI_PATH");
                        if (Environment.GetEnvironmentVariable("HABY_AOT_CLI_REQUIRED") == "1") Assert.False(string.IsNullOrWhiteSpace(binary));
                        if (binary is not null)
                        {
                            diagnostic.At(SubmissionCheckpoint.NativeCli);
                            using var native = System.Text.Json.JsonDocument.Parse(await OperatorHostIntegrationTests.RunNativeCommitCli(binary, restarted.Urls.Single(),
                                ["deployment", "generation", "submit", request.DeploymentId, request.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture)]));
                            diagnostic.At(SubmissionCheckpoint.NativeOutcome);
                            var nativeOutcome = native.RootElement.GetProperty("outcome"u8).GetString();
                            diagnostic.Values(SubmissionDiagnosticValue.Submitted, nativeOutcome);
                            Assert.Equal("submitted", nativeOutcome);
                        }
                        diagnostic.At(SubmissionCheckpoint.RuntimeAuthority);
                        var authority = replay.Progress.Members.Single(x => x.Workload == "main").RuntimeAuthority;
                        diagnostic.Values(lost ? SubmissionDiagnosticValue.Revoked : configured ? SubmissionDiagnosticValue.Available : SubmissionDiagnosticValue.NotApplicable, authority);
                        Assert.Equal(lost ? "revoked" : configured ? "available" : "notApplicable", authority);
                        diagnostic.At(SubmissionCheckpoint.ReadinessReads);
                        Assert.Equal(0, deployment.ReadinessReads);
                        await using (var beforeWait = await factory.CreateDbContextAsync())
                        {
                            diagnostic.At(SubmissionCheckpoint.NoRolloutCheckpoint);
                            Assert.Empty(await beforeWait.GenerationStageCheckpoints.AsNoTracking().Where(x =>
                                x.DeploymentId == Guid.Parse(request.DeploymentId) && x.Generation == request.Generation && x.Stage == "RolloutReady").ToArrayAsync());
                        }
                        var expectedReadinessReads = lost ? 0 : mixedRecipients ? 2 : 1;
                        diagnostic.At(SubmissionCheckpoint.ReadinessReads);
                        var waitRequest = new GenerationWaitRequest
                        {
                            DeploymentId = request.DeploymentId,
                            Generation = request.Generation,
                            RequestId = "public-wait",
                            Settings = new() { MaximumRounds = 1 }
                        };
                        var readiness = await freshClient.WaitGenerationAsync(waitRequest);
                        Assert.Equal("observed", readiness.Outcome);
                        Assert.Equal(!lost, readiness.CurrentReady); Assert.Equal(!lost, readiness.OriginalRequestReady);
                        Assert.Equal(!lost, readiness.CurrentApplied); Assert.Equal(!lost, readiness.RetirementCompleted);
                        Assert.Equal(mixedRecipients ? 2 : 1, readiness.Members.Count);
                        if (lost) Assert.Contains(readiness.Members, x => x.Outcome == "Refused" && x.Code == "runtime-authority-unavailable");
                        else Assert.True(readiness.HasSavedReadyId);
                        diagnostic.At(SubmissionCheckpoint.ReadinessReads);
                        Assert.Equal(expectedReadinessReads, deployment.ReadinessReads);
                        diagnostic.At(SubmissionCheckpoint.Replay);
                        var readsBeforeReplay = deployment.ReadinessReads;
                        var replayWait = await freshClient.WaitGenerationAsync(waitRequest);
                        diagnostic.At(SubmissionCheckpoint.ReadinessReads);
                        Assert.Equal(readsBeforeReplay, deployment.ReadinessReads);
                        diagnostic.At(SubmissionCheckpoint.Replay);
                        Assert.True(replayWait.Replayed); Assert.False(replayWait.CurrentReady);
                        Assert.Equal(readiness.OriginalRequestReady, replayWait.OriginalRequestReady);
                        Assert.Equal(readiness.Members, replayWait.Members);
                        diagnostic.At(SubmissionCheckpoint.DeploymentWrites);
                        Assert.Equal(mixedRecipients ? 2 : 1, deployment.Writes);
                        diagnostic.At(SubmissionCheckpoint.IdentityWrites);
                        Assert.Equal(configured ? 1 : 0, identity.Writes);
                        if (mixedRecipients)
                        {
                            diagnostic.At(SubmissionCheckpoint.PlainMember);
                            var plain = replay.Progress.Members.Single(x => x.Workload == "z-plain");
                            diagnostic.At(SubmissionCheckpoint.PlainDocuments);
                            Assert.Equal("notApplicable", plain.Documents);
                            diagnostic.At(SubmissionCheckpoint.PlainIdentity);
                            Assert.Equal("notApplicable", plain.Identity);
                            diagnostic.At(SubmissionCheckpoint.PlainPublication);
                            Assert.Equal("notApplicable", plain.Publication);
                            diagnostic.At(SubmissionCheckpoint.PlainRuntimeAuthority);
                            Assert.Equal("notApplicable", plain.RuntimeAuthority);
                        }
                        diagnostic.At(SubmissionCheckpoint.ReadinessReads);
                        Assert.Equal(expectedReadinessReads, deployment.ReadinessReads);
                        diagnostic.At(SubmissionCheckpoint.GenerationRead);
                        var get = await freshClient.GetGenerationAsync(request);
                        diagnostic.At(SubmissionCheckpoint.ProgressEquality);
                        var expectedProgress = replay.Progress.Clone();
                        if (!lost) expectedProgress.AppliedGeneration = request.Generation;
                        Assert.Equal(expectedProgress, get.WorkloadSubmission);
                        Assert.Equal(get.WorkloadSubmission.Submission, get.WorkloadStage.Submission);
                        Assert.Equal(get.WorkloadSubmission.HasAppliedGeneration, get.WorkloadStage.HasAppliedGeneration);
                        Assert.Equal(get.WorkloadSubmission.AppliedGeneration, get.WorkloadStage.AppliedGeneration);
                        diagnostic.At(SubmissionCheckpoint.AppliedGeneration);
                        Assert.Equal(lost ? initial ? null : (long?)1 : request.Generation, get.WorkloadSubmission.HasAppliedGeneration ? get.WorkloadSubmission.AppliedGeneration : null);
                        await HostFailureDiagnostics.RunAsync(async release =>
                        {
                            diagnostic.At(SubmissionCheckpoint.AuditContext);
                            var verify = await factory.CreateDbContextAsync();
                            release(verify.DisposeAsync);
                            diagnostic.At(SubmissionCheckpoint.IntentRead);
                            var intents = await verify.ActionIntents.AsNoTracking().Where(x => x.Generation == request.Generation).ToArrayAsync();
                            foreach (var intent in intents.Where(x => x.ActionContract == InternalDeploymentAction.Create))
                            {
                                ExactPortsAndProbes(DeploymentIntents.Decode(intent.Payload).Target);
                                var requirements = DeploymentIntents.Decode(intent.Payload).Target.Resources!;
                                Assert.Equal(initial ? "250m" : null, requirements.Requests!.Cpu);
                                Assert.Equal(initial ? "128Mi" : "64Mi", requirements.Requests.Memory);
                            }
                            diagnostic.At(SubmissionCheckpoint.IntentActors);
                            Assert.All(intents, x => Assert.Equal(OperatorCredential.Actor(created.Grant.Id), x.Actor));
                            diagnostic.At(SubmissionCheckpoint.AttemptRead);
                            var attempts = await verify.DurableOperationAttempts.AsNoTracking().Where(x => x.Generation == request.Generation).ToArrayAsync();
                            diagnostic.At(SubmissionCheckpoint.AttemptActors);
                            Assert.All(attempts, x => Assert.Equal(OperatorCredential.Actor(created.Grant.Id), x.Actor));
                            diagnostic.At(SubmissionCheckpoint.TechnicalActor);
                            Assert.NotEqual(commit.Commit.TechnicalActorId, intents[0].Actor);
                            diagnostic.At(SubmissionCheckpoint.RecipientCount);
                            Assert.Equal(configured ? 2 : 0, await verify.WorkloadConfigurationRecipients.CountAsync());
                            diagnostic.At(SubmissionCheckpoint.SubmittedCheckpoint);
                            Assert.Single(await verify.GenerationStageCheckpoints.AsNoTracking().Where(x => x.Generation == request.Generation && x.Stage == "WorkloadsSubmitted").ToArrayAsync());
                            diagnostic.At(SubmissionCheckpoint.RolloutCheckpoint);
                            var readyCheckpoints = await verify.GenerationStageCheckpoints.AsNoTracking().Where(x =>
                                x.DeploymentId == Guid.Parse(request.DeploymentId) && x.Generation == request.Generation && x.Stage == "RolloutReady").ToArrayAsync();
                            if (lost) Assert.Empty(readyCheckpoints);
                            else Assert.Equal(Guid.Parse(readiness.SavedReadyId), Assert.Single(readyCheckpoints).Id);
                            if (lost)
                            {
                                diagnostic.At(SubmissionCheckpoint.ObservationActor);
                                Assert.NotEqual(intents[0].Actor, (await verify.ActionObservations.AsNoTracking().SingleAsync()).Actor);
                            }
                        }, () => HostFailurePhase.Catalog, () => null, diagnostic.Record);
                        diagnostic.At(SubmissionCheckpoint.ReturnCommit);
                        accepted = new DurablePlanCommit( DeploymentPlanId.Parse(commit.Commit.PlanId),
                            ApplicationDeploymentId.Parse(request.DeploymentId), DeploymentGeneration.Create(request.Generation), DateTimeOffset.Parse(commit.Commit.CommittedAtUtc), commit.Commit.TechnicalActorId);
                    }, () => HostFailurePhase.Catalog, () => null, diagnostic.Record);
                    diagnostic.At(SubmissionCheckpoint.ScenarioCleanup);
                    return accepted!;
                });
            diagnostic.At(SubmissionCheckpoint.CommitPresent);
            Assert.NotNull(scenario.Commit);
            kubernetes?.AssertReads(2);
        }, () => HostFailurePhase.Catalog, () => null, diagnostic.Record);
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public Task Operator_submit_refuses_missing_or_corrupt_first_receipt_without_accepting_or_dispatching_second(bool corrupt) =>
        CheckConfirmedSubmitPrefixAsync(corrupt);

    [Fact]
    public Task Operator_submit_resumes_exact_confirmed_prefix_on_independent_Host() => CheckConfirmedSubmitPrefixAsync(null);

    [Fact]
    public Task Operator_submit_recovery_recaptures_concurrent_pending_suffix() => CheckConfirmedSubmitPrefixAsync(null, race: true);

    private async Task CheckConfirmedSubmitPrefixAsync(bool? corrupt, bool race = false)
    {
        var audit = new SupersededGenerationReads();
        var deployment = new ConfiguredSubmissionFixture();
        var identity = new IdentityFixture();
        var interrupt = true;
        await InternalScenarioAsync(initialOnly: true, configureManifest: envelope =>
        {
            var workloads = envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!;
            workloads["z-last"] = workloads["main"]!.DeepClone();
        }, acceptGeneration: async (services, environment, reference) =>
        {
            var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            string connection;
            await using (var read = await factory.CreateDbContextAsync())
            {
                connection = read.Database.GetConnectionString()!;
            }
            IInternalActionHandler[] handlers = [deployment, identity];
            Microsoft.AspNetCore.Builder.WebApplication BuildSubmitHost(Action<InternalActionFault>? fault = null, SupersededGenerationReads? probe = null) =>
                OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], collection =>
                {
                    if (probe is not null) collection.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(probe));
                    collection.AddSingleton<InternalDurableActions>(p => new(p.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(),
                        handlers, p.GetServices<IProviderConfigurationCodec>(), p.GetServices<IExternalOperationOutputContract>(),
                        p.GetRequiredService<DurableActionAdmission>(), p.GetRequiredService<DurableOperationSerialization>(), p.GetRequiredService<TimeProvider>(),
                        fault: fault, configurationPreparation: p.GetRequiredService<InternalWorkloadConfiguration>()));
                });
            var interruption = race ? InternalActionFault.AfterExternalResult : InternalActionFault.AfterCompletionCommit;
            await using var host = BuildSubmitHost(point =>
            {
                if (point != interruption || !interrupt) return;
                interrupt = false;
                throw new IOException("Controlled first Workload interruption.");
            });
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            // Arrange against the controlled Workload handlers. This case exercises public Submit, not cluster planning.
            var planner = host.Services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            var plan = Assert.IsType<DurablePlan>((await planner.CreateDirectPlanAsync(environment, reference,
                new DeploymentPrecondition.ExpectedAbsence(), "planner", handlers, default)).Plan);
            var committer = Assert.IsType<PostgreSqlDurableDesiredStateCommitter>(host.Services.GetRequiredService<IDurableDesiredStateCommitter>());
            var accepted = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(plan.Id,
                "committer", default, handlers)).Commit;
            var request = new GenerationRequest { DeploymentId = accepted.DeploymentId.ToString(), Generation = accepted.Generation.Value };
            var execution = await client.ExecuteGenerationAsync(request);
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, execution.Status);
            Assert.True(execution.HasExecutionId);
            Assert.Equal(request.DeploymentId, execution.Progress.DeploymentId);
            Assert.Equal(request.Generation, execution.Progress.Generation);
            Assert.NotNull(execution.Progress.ResourcesReady);

            var partial = await client.SubmitGenerationAsync(request);
            Assert.Equal("unavailable", partial.Outcome);
            Assert.Equal("storage-unavailable", partial.Reason);
            Assert.True(partial.RequiresInspection);
            var progress = (await client.GetGenerationAsync(request)).WorkloadSubmission;
            Assert.Equal(request.DeploymentId, progress.DeploymentId);
            Assert.Equal(request.Generation, progress.Generation);
            Assert.Equal(race ? "uncertain" : "confirmed", progress.Members.Single(x => x.Workload == "main").Submission);
            Assert.Equal("notAttempted", progress.Members.Single(x => x.Workload == "z-last").Submission);
            Assert.Equal(1, deployment.Writes);
            if (corrupt is null)
            {
                string confirmedOperation;
                Guid? originalAttempt;
                await using (var read = await factory.CreateDbContextAsync())
                {
                    var first = await read.ActionIntents.AsNoTracking().SingleAsync();
                    confirmedOperation = first.OperationId;
                    originalAttempt = (await read.DurableOperations.AsNoTracking().SingleAsync(row => row.OperationId == confirmedOperation)).CurrentAttemptId;
                }
                await using var independent = BuildSubmitHost(probe: audit);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(independent);
                using var secondChannel = GrpcChannel.ForAddress(independent.Urls.Single());
                var second = OperatorTestCredentials.Client(secondChannel);
                audit.PartialSubmitOperation = confirmedOperation;
                WorkloadSubmissionReply resumed;
                Guid? peerAttempt = null;
                try
                {
                    if (!race) resumed = await second.SubmitGenerationAsync(request);
                    else
                    {
                        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                        var observations = 0;
                        deployment.BeforeObserve = async token =>
                        {
                            if (Interlocked.Increment(ref observations) != 1) return;
                            entered.TrySetResult();
                            await release.Task.WaitAsync(token);
                        };
                        var firstResume = second.SubmitGenerationAsync(request).ResponseAsync;
                        try
                        {
                            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
                            await using var peer = BuildSubmitHost(point =>
                            {
                                if (point == InternalActionFault.AfterExternalResult) throw new IOException("Controlled later Workload interruption.");
                            });
                            await OperatorTestCredentials.StartWithIssuedOperatorAsync(peer);
                            using var peerChannel = GrpcChannel.ForAddress(peer.Urls.Single());
                            var competing = OperatorTestCredentials.Client(peerChannel);
                            var interrupted = await competing.SubmitGenerationAsync(request);
                            Assert.Equal("unavailable", interrupted.Outcome);
                            Assert.Equal("storage-unavailable", interrupted.Reason);
                            Assert.True(interrupted.RequiresInspection);
                            Assert.Equal(2, deployment.Writes);
                            await using var verifyPeer = await factory.CreateDbContextAsync();
                            var later = await verifyPeer.ActionIntents.AsNoTracking().SingleAsync(row => row.LocalId == "z-last");
                            var marked = await verifyPeer.DurableOperations.AsNoTracking().SingleAsync(row => row.OperationId == later.OperationId);
                            Assert.Equal("Dispatching", marked.State);
                            peerAttempt = marked.CurrentAttemptId;
                            Assert.NotNull(peerAttempt);
                            Assert.Equal(1, marked.AttemptNumber);
                        }
                        finally
                        {
                            deployment.BeforeObserve = null;
                            release.TrySetResult();
                            await firstResume;
                        }
                        resumed = await firstResume;
                    }
                }
                finally { audit.PartialSubmitOperation = null; }
                Assert.Equal("submitted", resumed.Outcome);
                Assert.Equal(2, deployment.Writes);
                Assert.All(resumed.Progress.Members, member => Assert.Equal("confirmed", member.Submission));
                Assert.Equal("submitted", (await second.SubmitGenerationAsync(request)).Outcome);
                Assert.Equal(2, deployment.Writes);
                await using var restored = await factory.CreateDbContextAsync();
                var workloadIds = await restored.ActionIntents.AsNoTracking().Select(row => row.OperationId).ToArrayAsync();
                var operations = await restored.DurableOperations.AsNoTracking().Where(row => workloadIds.Contains(row.OperationId)).ToArrayAsync();
                Assert.Equal(2, operations.Length);
                Assert.All(operations, operation => Assert.Equal(1, operation.AttemptNumber));
                Assert.Equal(originalAttempt, operations.Single(operation => operation.OperationId == confirmedOperation).CurrentAttemptId);
                Assert.Single(await restored.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Stage == "WorkloadsSubmitted").ToArrayAsync());
                Assert.True(audit.PartialSubmitCommands > 0);
                if (race)
                {
                    Assert.Equal(peerAttempt, operations.Single(operation => operation.OperationId != confirmedOperation).CurrentAttemptId);
                    Assert.Equal(3, deployment.Reads);
                    Assert.Equal(new[] { 2, 1 }, audit.PartialSubmitRecoveryBatchWidths);
                }
                else
                {
                    Assert.Equal(4, audit.PartialSubmitReceiptQueries);
                    Assert.Equal(audit.PartialSubmitReceiptQueries, audit.PartialSubmitObservationQueries);
                    Assert.Equal(0, audit.PartialSubmitProjectionQueries);
                    Console.WriteLine($"Partial Submit confirmed-prefix audit: commands={audit.PartialSubmitCommands}; exactPrefixReceiptQueries={audit.PartialSubmitReceiptQueries}; exactPrefixObservationQueries={audit.PartialSubmitObservationQueries}.");
                    Console.WriteLine($"Confirmed prefix read projection state queries={audit.PartialSubmitProjectionQueries}.");
                }
                Console.WriteLine($"Exact pending recovery selection queries={audit.PartialSubmitRecoveryQueries}; batch widths={string.Join(",", audit.PartialSubmitRecoveryBatchWidths)}.");
                Assert.Equal(race ? 2 : 1, audit.PartialSubmitRecoveryQueries);
                return accepted;
            }
            OperationOutputRow originalOutput;
            var targetDeployment = Guid.Parse(accepted.DeploymentId.ToString());
            await using (var arrange = await factory.CreateDbContextAsync())
            {
                Assert.StartsWith("haby_plan_", arrange.Database.GetDbConnection().Database, StringComparison.Ordinal);
                var first = await arrange.ActionIntents.AsNoTracking().SingleAsync(x => x.DeploymentId == targetDeployment &&
                    x.Generation == accepted.Generation.Value && x.LocalId == "main");
                var output = arrange.OperationOutputs.Where(x => x.DeploymentId == first.DeploymentId && x.Generation == first.Generation && x.OperationId == first.OperationId);
                originalOutput = await output.AsNoTracking().SingleAsync();
                var immutable = await Assert.ThrowsAsync<Npgsql.PostgresException>(async () =>
                {
                    if (corrupt == true) await output.ExecuteUpdateAsync(x => x.SetProperty(row => row.Payload, "corrupt-confirmation"));
                    else await output.ExecuteDeleteAsync();
                });
                Assert.Equal("P0001", immutable.SqlState);
            }
            var faultApplied = false;
            async Task SetReceiptFault(bool restore)
            {
                await using var exact = new Npgsql.NpgsqlConnection(new Npgsql.NpgsqlConnectionStringBuilder(connection) { Pooling = false }.ConnectionString);
                await exact.OpenAsync();
                await using var arrange = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(exact).Options);
                Assert.StartsWith("haby_plan_", exact.Database, StringComparison.Ordinal);
                Assert.True(await arrange.DeploymentGenerations.AnyAsync(row => row.DeploymentId == targetDeployment &&
                    row.Generation == accepted.Generation.Value && row.PlanId == Guid.Parse(accepted.PlanId.ToString())));
                await using (var tx = await arrange.Database.BeginTransactionAsync())
                {
                    await arrange.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
                    var output = arrange.OperationOutputs.Where(row => row.DeploymentId == originalOutput.DeploymentId &&
                        row.Generation == originalOutput.Generation && row.OperationId == originalOutput.OperationId &&
                        row.Contract == originalOutput.Contract && row.Key == originalOutput.Key);
                    if (restore && corrupt == true)
                        Assert.Equal(1, await output.Where(row => row.Payload == "corrupt-confirmation")
                            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Payload, originalOutput.Payload)));
                    else if (restore)
                    {
                        Assert.False(await output.AnyAsync());
                        arrange.OperationOutputs.Add(originalOutput);
                        Assert.Equal(1, await arrange.SaveChangesAsync());
                    }
                    else if (corrupt == true)
                        Assert.Equal(1, await output.Where(row => row.Payload == originalOutput.Payload)
                            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Payload, "corrupt-confirmation")));
                    else
                        Assert.Equal(1, await output.Where(row => row.Payload == originalOutput.Payload).ExecuteDeleteAsync());
                    await tx.CommitAsync();
                    faultApplied = !restore;
                }
                await using var role = exact.CreateCommand();
                role.CommandText = "SHOW session_replication_role";
                Assert.Equal("origin", await role.ExecuteScalarAsync());
            }
            async Task<string[]> Snapshot()
            {
                await using var read = await factory.CreateDbContextAsync();
                var intents = await read.ActionIntents.AsNoTracking().ToArrayAsync();
                var operations = await read.DurableOperations.AsNoTracking().ToArrayAsync();
                var attempts = await read.DurableOperationAttempts.AsNoTracking().ToArrayAsync();
                var observations = await read.ActionObservations.AsNoTracking().ToArrayAsync();
                var outputs = await read.OperationOutputs.AsNoTracking().ToArrayAsync();
                return [.. intents.Select(x => $"intent:{x.OperationId}:{x.Marker}:{x.Actor}"),
                    .. operations.Select(x => $"operation:{x.OperationId}:{x.State}:{x.CurrentAttemptId}:{x.AttemptNumber}:{x.DispatchedAt}:{x.FinalizedAt}"),
                    .. attempts.Select(x => $"attempt:{x.AttemptId}:{x.Outcome}:{x.Actor}:{x.DispatchedAt}"),
                    .. observations.Select(x => $"observation:{x.Id}:{x.Ordinal}:{x.Confirmed}:{x.Actor}"),
                    .. outputs.Select(x => $"output:{x.OperationId}:{Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(x.Payload)))}")];
            }
            var original = await Snapshot();
            try
            {
                await SetReceiptFault(restore: false);
                var damaged = await Snapshot();
                Assert.Equal("unknown", (await client.GetGenerationAsync(request)).WorkloadSubmission.Submission);
                var refused = await client.SubmitGenerationAsync(request);
                Assert.Equal("stopped", refused.Outcome); Assert.True(refused.RequiresInspection);
                Assert.Equal("unknown", refused.Progress.Submission);
                Assert.Equal(1, deployment.Writes); Assert.Equal(0, deployment.ReadinessReads);
                Assert.Equal(damaged.Order(StringComparer.Ordinal), (await Snapshot()).Order(StringComparer.Ordinal));
                await using (var verify = await factory.CreateDbContextAsync())
                {
                    Assert.Single(await verify.ActionIntents.AsNoTracking().ToArrayAsync());
                    Assert.Single(await verify.ManagedWorkloads.AsNoTracking().ToArrayAsync());
                    Assert.Empty(await verify.ActionIntents.AsNoTracking().Where(x => x.LocalId == "z-last").ToArrayAsync());
                    Assert.Empty(await verify.GenerationStageCheckpoints.AsNoTracking().Where(x => x.Stage == "WorkloadsSubmitted").ToArrayAsync());
                    Assert.Null((await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
                }
            }
            finally
            {
                if (faultApplied) await SetReceiptFault(restore: true);
            }
            Assert.Equal(original.Order(StringComparer.Ordinal), (await Snapshot()).Order(StringComparer.Ordinal));
            return accepted;
        });
    }

    [Fact]
    public async Task Operator_submit_request_budget_expires_while_waiting_for_generation_gate_without_starting_work()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true);
        await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0", "--Haby:WorkloadSubmission:RequestMilliseconds=10"]);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        var request = new GenerationRequest
        {
            DeploymentId = scenario.Commit.DeploymentId.ToString(),
            Generation = scenario.Commit.Generation.Value
        };
        var execution = await client.ExecuteGenerationAsync(request, deadline: DateTime.UtcNow.AddSeconds(30));
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, execution.Status);
        Assert.NotEmpty(execution.ExecutionId);
        var factory = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using var before = await factory.CreateDbContextAsync();
        var checkpoint = await before.GenerationStageCheckpoints.AsNoTracking().SingleAsync();
        Assert.Equal(Guid.Parse(request.DeploymentId), checkpoint.DeploymentId);
        Assert.Equal(request.Generation, checkpoint.Generation);
        Assert.Equal("ResourcesReady", checkpoint.Stage);
        Assert.Equal(execution.Progress.ResourcesReady.CheckpointId, checkpoint.Id.ToString());

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var gate = host.Services.GetRequiredService<DurableOperationSerialization>();
        var held = gate.RunAsync(new(scenario.Commit.DeploymentId, scenario.Commit.Generation, OperationId.Create("budget-test")), async () =>
        { entered.TrySetResult(); await release.Task; return true; }, default).AsTask();
        try
        {
            await entered.Task;
            var reply = await client.SubmitGenerationAsync(request, deadline: DateTime.UtcNow.AddSeconds(30));
            Assert.Equal("cancelled", reply.Outcome);
            Assert.Equal("cancelled", reply.Reason);
            Assert.True(reply.RequiresInspection);
            Assert.False(held.IsCompleted);
            Assert.Null(reply.Progress);
            Assert.False(reply.HasStage);
            await using var verify = await factory.CreateDbContextAsync();
            Assert.Empty(await verify.ActionIntents.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.DurableOperationAttempts.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.ConfigurationDocuments.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.DurableOperations.AsNoTracking().ToArrayAsync());
            var saved = await verify.GenerationStageCheckpoints.AsNoTracking().SingleAsync();
            Assert.Equal((checkpoint.Id, checkpoint.DeploymentId, checkpoint.Generation, checkpoint.Stage, checkpoint.FormatVersion,
                checkpoint.InputFingerprint, checkpoint.EvidenceJson, checkpoint.EvidenceFingerprint, checkpoint.ConfirmedAt),
                (saved.Id, saved.DeploymentId, saved.Generation, saved.Stage, saved.FormatVersion,
                    saved.InputFingerprint, saved.EvidenceJson, saved.EvidenceFingerprint, saved.ConfirmedAt));
            Assert.Null((await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }
        finally { release.TrySetResult(); await held; await host.StopAsync(); }
    }

}

internal enum SubmissionCheckpoint
{
    Setup, InitialHostBuild, InitialHostStart, InitialChannel, ChangeSet, Plan, PlanStatus, Commit, CommitStatus, OperatorGrant, DeniedCredentials,
    InitialSubmit, ConcurrentOutcome, InitialOutcome, InitialProgress, RevokePrepare, RevokeRead, RevokeApply,
    RestartStop, RestartBuild, RestartStart, RestartChannel, Replay, ReplayOutcome, NativeRequired, NativeCli, NativeOutcome,
    RuntimeAuthority, DeploymentWrites, IdentityWrites, PlainMember, PlainDocuments, PlainIdentity, PlainPublication, PlainRuntimeAuthority,
    ReadinessReads, GenerationRead, ProgressEquality, AppliedGeneration, AuditContext, IntentRead, IntentActors, AttemptRead, AttemptActors,
    TechnicalActor, RecipientCount, SubmittedCheckpoint, NoRolloutCheckpoint, RolloutCheckpoint, ObservationActor, ReturnCommit, ScenarioCleanup, CommitPresent
}
internal enum SubmissionDiagnosticValue { None, Submitted, Stopped, Partial, Cancelled, Unavailable, Unknown, Revoked, Available, NotApplicable, Missing, Other }

// Only the existing operator-submission theory uses these closed failure fields; no messages, IDs or payloads.
internal sealed class SubmissionFailureDiagnostics(bool initial, bool configured, bool lost, bool concurrent, Action<string>? capture = null)
{
    internal const string Method = "Haby.PostgreSql.IntegrationTests.DurableDeploymentPlanningTests.Operator_submit_uses_real_acceptance_durable_pipeline_and_independent_Hosts";
    private readonly HashSet<Exception> recorded = new(ReferenceEqualityComparer.Instance);
    private SubmissionCheckpoint checkpoint;
    private SubmissionDiagnosticValue expected, actual;
    private bool bodyRecorded;
    internal void At(SubmissionCheckpoint value) { checkpoint = value; expected = actual = SubmissionDiagnosticValue.None; }
    internal void Values(SubmissionDiagnosticValue wanted, string? observed)
    {
        expected = wanted;
        actual = observed switch
        {
            "submitted" => SubmissionDiagnosticValue.Submitted,
            "stopped" => SubmissionDiagnosticValue.Stopped,
            "partial" => SubmissionDiagnosticValue.Partial,
            "cancelled" => SubmissionDiagnosticValue.Cancelled,
            "unavailable" => SubmissionDiagnosticValue.Unavailable,
            "unknown" => SubmissionDiagnosticValue.Unknown,
            "revoked" => SubmissionDiagnosticValue.Revoked,
            "available" => SubmissionDiagnosticValue.Available,
            "notApplicable" => SubmissionDiagnosticValue.NotApplicable,
            null => SubmissionDiagnosticValue.Missing,
            _ => SubmissionDiagnosticValue.Other
        };
    }
    internal void Record(HostFailurePhase phase, Exception error, StatusCode? _)
    {
        var first = recorded.Add(error);
        if (phase != HostFailurePhase.Cleanup && !first) return;
        if (phase != HostFailurePhase.Cleanup && bodyRecorded) phase = HostFailurePhase.Cleanup;
        else if (phase != HostFailurePhase.Cleanup) bodyRecorded = true;
        try
        {
            if (capture is null) HostFailureDiagnostics.RecordSubmission(this, phase, error);
            else capture(Render(phase, error));
        }
        catch (Exception) { Console.Error.WriteLine("Allowlisted submission diagnostic unavailable; primary failure preserved."); }
    }
    internal string Render(HostFailurePhase phase, Exception error)
    {
        var row = (initial, configured, lost, concurrent) switch
        {
            (true, true, false, false) => "initial-configured",
            (false, true, true, false) => "addition-configured-lost",
            (true, false, false, true) => "initial-plain-concurrent",
            (false, false, false, false) => "addition-plain",
            _ => "unknown-row"
        };
        var stage = !Enum.IsDefined(checkpoint) ? "unknown" : checkpoint switch
        {
            SubmissionCheckpoint.InitialSubmit or SubmissionCheckpoint.ConcurrentOutcome or SubmissionCheckpoint.InitialOutcome or SubmissionCheckpoint.InitialProgress => "initial-submit",
            SubmissionCheckpoint.RevokePrepare or SubmissionCheckpoint.RevokeRead or SubmissionCheckpoint.RevokeApply => "revoke",
            SubmissionCheckpoint.RestartStop or SubmissionCheckpoint.RestartBuild or SubmissionCheckpoint.RestartStart or SubmissionCheckpoint.RestartChannel or SubmissionCheckpoint.Replay or SubmissionCheckpoint.ReplayOutcome => "restart-replay",
            SubmissionCheckpoint.NativeRequired or SubmissionCheckpoint.NativeCli or SubmissionCheckpoint.NativeOutcome => "native-cli",
            SubmissionCheckpoint.RuntimeAuthority or SubmissionCheckpoint.DeploymentWrites or SubmissionCheckpoint.IdentityWrites or SubmissionCheckpoint.PlainMember or SubmissionCheckpoint.PlainDocuments or SubmissionCheckpoint.PlainIdentity or SubmissionCheckpoint.PlainPublication or SubmissionCheckpoint.PlainRuntimeAuthority or SubmissionCheckpoint.ReadinessReads or SubmissionCheckpoint.GenerationRead or SubmissionCheckpoint.ProgressEquality or SubmissionCheckpoint.AppliedGeneration => "progress-readback",
            SubmissionCheckpoint.AuditContext or SubmissionCheckpoint.IntentRead or SubmissionCheckpoint.IntentActors or SubmissionCheckpoint.AttemptRead or SubmissionCheckpoint.AttemptActors or SubmissionCheckpoint.TechnicalActor or SubmissionCheckpoint.RecipientCount or SubmissionCheckpoint.SubmittedCheckpoint or SubmissionCheckpoint.NoRolloutCheckpoint or SubmissionCheckpoint.RolloutCheckpoint or SubmissionCheckpoint.ObservationActor or SubmissionCheckpoint.ReturnCommit => "audit-verification",
            SubmissionCheckpoint.ScenarioCleanup => "cleanup",
            _ => "setup"
        };
        var cleanup = phase == HostFailurePhase.Cleanup || checkpoint == SubmissionCheckpoint.ScenarioCleanup;
        if (cleanup) stage = "cleanup";
        var id = cleanup ? "Cleanup" : Enum.IsDefined(checkpoint) ? checkpoint.ToString() : "Unknown";
        var category = error switch
        {
            RpcException => "rpc",
            Xunit.Sdk.XunitException => "assertion",
            OperationCanceledException => "cancellation",
            TimeoutException => "timeout",
            System.Text.Json.JsonException => "json",
            Npgsql.NpgsqlException or DbUpdateException => "storage",
            IOException => "io",
            _ => "other"
        };
        var status = error is RpcException rpc ? Enum.IsDefined(rpc.StatusCode) ? rpc.StatusCode.ToString() : "unknown-status" : "unavailable-evidence";
        static string Value(SubmissionDiagnosticValue value) => Enum.IsDefined(value) ? value.ToString() : "Other";
        return Method + "," + row + "," + stage + "," + id + "," + Value(cleanup ? SubmissionDiagnosticValue.None : expected) + "," +
            Value(cleanup ? SubmissionDiagnosticValue.None : actual) + "," + category + "," + status;
    }
}
