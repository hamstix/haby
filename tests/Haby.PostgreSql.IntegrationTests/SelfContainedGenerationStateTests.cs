using System.Data.Common;
using System.Diagnostics;
using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Haby.Tests;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public Task Public_image_update_does_not_read_superseded_generation_rows() => CheckSelfContainedImageUpdateAsync(pendingRound: false);

    [Fact]
    public Task Public_resource_image_update_does_not_read_superseded_generation_rows() =>
        CheckSelfContainedImageUpdateAsync(pendingRound: false, withResource: true);

    [Fact]
    public Task Public_first_workload_reads_only_current_resource_baseline() =>
        CheckSelfContainedImageUpdateAsync(pendingRound: false, withResource: true, resourceBaseline: true);

    [Fact]
    public Task Public_image_update_pending_round_preserves_current_authority_and_completes() => CheckSelfContainedImageUpdateAsync(pendingRound: true);

    [Fact]
    public Task Public_applied_member_fact_reader_batches_one_and_ten_exact_members() => CheckSelfContainedImageUpdateAsync(pendingRound: false, factWidth: 10);

    [Fact]
    public Task Public_resource_terminal_reader_batches_one_and_ten_exact_members() =>
        CheckSelfContainedImageUpdateAsync(pendingRound: false, withResource: true, resourceWidth: 10);

    private async Task CheckSelfContainedImageUpdateAsync(bool pendingRound, int factWidth = 1, bool withResource = false, int resourceWidth = 1, bool resourceBaseline = false)
    {
        SupersededGenerationReads.VerifyDetector();
        VerifyFrozenAcquisition();
        var history = new SupersededGenerationReads { MeasureRows = true };
        await using var kubernetes = new WorkloadPlanAbsenceFixture();
        await kubernetes.StartAsync();
        var create = new ConfiguredSubmissionFixture { DistinctOwnedUids = factWidth > 1 };
        var identity = new IdentityFixture();
        var update = new UpdateSubmissionFixture();
        JsonNode? manifest = null;
        string? environmentKey = null;
        var scenario = await InternalScenarioAsync(initialOnly: !withResource, combinedInitial: withResource && !resourceBaseline, suppliedConfiguration: kubernetes.ConfigureAsync,
            actualKubernetesProbe: kubernetes.CheckFixtureBindingAsync, configureManifest: envelope =>
            {
                if (factWidth == 1) ConfiguredDocuments(envelope);
                if (resourceWidth > 1)
                {
                    var resources = envelope["manifest"]!["spec"]!["resources"]!.AsObject();
                    for (var index = 1; index < resourceWidth; index++)
                    {
                        var peer = resources["db"]!.DeepClone();
                        peer["properties"]!["name"] = peer["properties"]!["name"]!.GetValue<string>() + "_" + index;
                        resources.Add($"db{index}", peer);
                    }
                }
                var application = envelope["manifest"]!["metadata"]!["id"]!.GetValue<string>();
                var workloads = envelope["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!.AsObject();
                for (var index = 1; index < factWidth; index++) workloads.Add($"peer{index}", workloads["main"]!.DeepClone());
                foreach (var workload in workloads)
                    kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{application}-api-{workload.Key}");
                if (factWidth == 1) kubernetes.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/{application}-api-main-runtime");
                manifest = envelope.DeepClone();
            }, acceptGeneration: async (services, environment, revision) =>
            {
                await using var db = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                environmentKey = (await db.Environments.AsNoTracking().SingleAsync()).EnvironmentId;
                await using var initial = StartHost(db.Database.GetConnectionString()!);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(initial);
                using var channel = GrpcChannel.ForAddress(initial.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var request = new CreatePlanRequest { EnvironmentId = environmentKey, Reference = Reference(revision), Precondition = PlanningPrecondition.ExpectedAbsence };
                if (resourceBaseline)
                {
                    await history.WaitForInitialEmptyExpiryAsync();
                    var only = manifest!.DeepClone();
                    only["manifest"]!["spec"]!.AsObject().Remove("components");
                    var second = await ImportUpdate(services, only, "resource-second");
                    var next = await client.CreatePlanAsync(new() { EnvironmentId = environmentKey, Reference = Reference(second),
                        Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = 1 });
                    Assert.Equal(PlanningStatus.Planned, next.Status);
                    var commit = await client.CommitPlanAsync(new() { PlanId = next.Plan.PlanId });
                    Assert.Equal(CommitStatus.Committed, commit.Status);
                    Assert.Equal(2, commit.Commit.Generation);
                    Assert.Equal(GenerationExecutionStatus.Succeeded, (await client.ExecuteGenerationAsync(new()
                        { DeploymentId = commit.Commit.DeploymentId, Generation = 2 })).Status);
                    var owner = await db.ApplicationDeployments.AsNoTracking().SingleAsync();
                    Assert.Equal(2, owner.AppliedGeneration);
                    Assert.Equal(commit.Commit.DeploymentId, owner.Id.ToString());
                    Assert.StartsWith("haby_plan_", db.Database.GetDbConnection().Database, StringComparison.Ordinal);
                    var output = db.OperationOutputs.Where(row => row.DeploymentId == owner.Id && row.Generation == 1 &&
                        row.Contract == PostgreSqlDatabaseOutputContract.Contract);
                    var anchor = Assert.IsType<WorkloadAppliedBaseline>(await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, default));
                    Assert.Equal("P0001", (await Assert.ThrowsAsync<PostgresException>(() => output.ExecuteDeleteAsync())).SqlState);
                    await using (var fault = await db.Database.BeginTransactionAsync())
                    {
                        await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
                        Assert.Equal(1, await output.ExecuteDeleteAsync());
                        await db.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = origin");
                        Assert.True(await db.GenerationStageCheckpoints.AnyAsync(row => row.Id == anchor.Completion && row.EvidenceFingerprint == anchor.CompletionHash));
                        var rejected = await Assert.ThrowsAsync<InvalidDataException>(() => DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, default));
                        Assert.Equal("Resource checkpoint evidence mismatch.", rejected.Message);
                        await fault.RollbackAsync();
                    }
                    Assert.Equal(anchor, await DirectResourceAdmission.ReadResourceOnlyBaselineAsync(db, owner, default));
                    var oldPlan = await db.DeploymentGenerations.Where(row => row.Generation == 1).Select(row => row.PlanId).SingleAsync();
                    history.SupersededIds = (await db.GenerationStageCheckpoints.Where(row => row.Generation == 1)
                        .Select(row => row.Id).ToArrayAsync()).Append(oldPlan).ToHashSet();
                    request.Precondition = PlanningPrecondition.ExpectedGeneration;
                    request.ExpectedGeneration = 2;
                    history.MeasureResourceGroupProof = true;
                    history.MinimumGeneration = 2;
                    history.Phase = "Plan";
                }
                var plan = await client.CreatePlanAsync(request);
                Assert.Equal(PlanningStatus.Planned, plan.Status);
                if (resourceBaseline)
                {
                    history.Phase = "Check";
                    Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = plan.Plan.PlanId })).Status);
                    history.Phase = "Commit";
                }
                var accepted = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, accepted.Status);
                var target = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
                await Complete(client, target, "initial", factWidth > 1 || resourceBaseline ? history : null, checkPartialRound: factWidth > 1);
                history.MinimumGeneration = 0;
                history.MeasureResourceGroupProof = false;
                return new(DeploymentPlanId.Parse(accepted.Commit.PlanId), ApplicationDeploymentId.Parse(target.DeploymentId),
                    DeploymentGeneration.Create(target.Generation), DateTimeOffset.Parse(accepted.Commit.CommittedAtUtc), accepted.Commit.TechnicalActorId);
            });
        if (resourceWidth > 1)
        {
            Assert.Equal(1, create.Writes);
            await VerifyResourceTerminalWidthAsync(scenario.Connection, resourceWidth);
            return;
        }
        if (factWidth > 1)
        {
            Assert.Equal(factWidth, create.Writes);
            await VerifyAppliedFactWidthAsync(scenario.Connection, factWidth);
            return;
        }
        if (resourceBaseline) history.ResetInitialExpiryObservation();
        await using var host = StartHost(scenario.Connection);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        if (resourceBaseline)
        {
            await history.WaitForInitialEmptyExpiryAsync();
            Assert.Equal(3, scenario.Commit.Generation.Value);
            await using var catalog = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var prior = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == 2);
            var priorReady = await catalog.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row => row.Generation == 2 && row.Stage == "ResourcesReady");
            history.SupersededIds = history.SupersededIds.Append(prior.PlanId).Append(priorReady.Id).ToHashSet();
            history.MinimumGeneration = 3;
            history.Phase = "WaitReplay";
            var replay = await client.WaitGenerationAsync(new() { DeploymentId = scenario.Commit.DeploymentId.ToString(), Generation = 3, RequestId = "initial" });
            Assert.True(replay.Replayed && replay.OriginalRequestApplied);
            Assert.Equal(1, create.Writes);
            var direct = history.GroupProofQueries("direct-terminal-operations");
            Assert.True(direct > 0);
            Console.WriteLine($"First Workload: directTerminalOperationSelections={direct}; {history.Totals}; {history.RowSummary}; outside={history.OutsideSummary}; history={history.Summary}.");
            Assert.True(history.Count == 0, history.Summary);
            Assert.Equal(0, history.Outside);
            history.MinimumGeneration = 0;
            await using var import = InternalServices(scenario.Connection, scenario.Time);
            manifest!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:v2";
            var revision = await ImportUpdate(import, manifest, "after-first-workload");
            var next = await client.CreatePlanAsync(new() { EnvironmentId = environmentKey, Reference = Reference(revision),
                Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = 3 });
            Assert.Equal(PlanningStatus.Planned, next.Status);
            var committed = await client.CommitPlanAsync(new() { PlanId = next.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, committed.Status);
            Assert.Equal(4, committed.Commit.Generation);
            await Complete(client, new() { DeploymentId = committed.Commit.DeploymentId, Generation = 4 }, "later");
            var historical = await client.WaitGenerationAsync(new() { DeploymentId = committed.Commit.DeploymentId, Generation = 3, RequestId = "initial" });
            Assert.True(historical.Replayed && historical.OriginalRequestApplied && !historical.CurrentApplied, historical.CompletionReason);
            Assert.Equal(1, create.Writes);
            Assert.Equal(1, update.Writes);
            return;
        }
        await using var importer = InternalServices(scenario.Connection, scenario.Time);
        Guid initialPublication;
        string bootstrap;
        ResourceManagementRow? originalManagement = null;
        PostgreSqlDatabaseOutput? originalDatabase = null;
        await using (var verify = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            initialPublication = (await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync()).RevisionId;
            var target = await verify.ActionIntents.AsNoTracking().SingleAsync(row => row.ActionContract == InternalDeploymentAction.Create);
            var receipt = await verify.OperationOutputs.AsNoTracking().SingleAsync(row => row.OperationId == target.OperationId);
            bootstrap = DeploymentIntents.DecodeReceipt(receipt.Payload).Projection.Runtime!.Bootstrap;
            if (withResource)
            {
                originalManagement = await verify.ResourceManagement.AsNoTracking().SingleAsync();
                var immutableAdmission = await Assert.ThrowsAsync<PostgresException>(() => verify.ResourceManagement
                    .Where(row => row.Id == originalManagement.Id)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.SourceGeneration, row => row.SourceGeneration)));
                Assert.Equal("P0001", immutableAdmission.SqlState);
                var admitted = ResourceAdmissionFactCodec.Decode(originalManagement.AdmissionJson);
                Assert.Equal(originalManagement.Id, admitted.Fact.Management);
                Assert.Equal(originalManagement.SourceGeneration, admitted.Fact.Generation);
                Assert.Equal(originalManagement.Resource, admitted.Owner.Acquisition.Resource.Value);
                Assert.NotEmpty(admitted.OwnNodes);
                var output = await verify.OperationOutputs.AsNoTracking().SingleAsync(row => row.Contract == PostgreSqlDatabaseOutputContract.Contract);
                originalDatabase = PostgreSqlDatabaseOutputContract.Decode(new(output.Contract, output.Key, output.Payload));
                Assert.NotNull(originalDatabase);
                await AssertPhysicalIdentity(originalDatabase);

                var owner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
                var anchor = await verify.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row =>
                    row.DeploymentId == owner.Id && row.Generation == owner.AppliedGeneration && row.Stage == InitialRetirementCompletion.Stage);
                await CorruptPublicationFixtureAsync(scenario, arrange => arrange.GenerationStageCheckpoints
                    .Where(row => row.Id == anchor.Id).ExecuteDeleteAsync());
                try
                {
                    Assert.Null(await DirectResourceAdmission.ReadAppliedStateAsync(verify, owner, default));
                }
                finally
                {
                    await CorruptPublicationFixtureAsync(scenario, async arrange =>
                    {
                        arrange.GenerationStageCheckpoints.Add(anchor);
                        return await arrange.SaveChangesAsync();
                    });
                }
                Assert.NotNull(await DirectResourceAdmission.ReadAppliedStateAsync(verify, owner, default));
            }
        }
        for (var baseline = 1; baseline <= 2; baseline++)
        {
            manifest!["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = $"registry.example/app:v{baseline + 1}";
            var revision = await ImportUpdate(importer, manifest, $"self-contained-{baseline + 1}");
            if (baseline == 2)
            {
                await using var catalog = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                var oldPlan = await catalog.DeploymentGenerations.AsNoTracking().Where(row => row.Generation == 1).Select(row => row.PlanId).SingleAsync();
                var oldStages = await catalog.GenerationStageCheckpoints.AsNoTracking().Where(row => row.Generation == 1).Select(row => row.Id).ToArrayAsync();
                history.SupersededIds = oldStages.Append(oldPlan).ToHashSet();
                if (!withResource && !pendingRound && factWidth == 1)
                {
                    var applied = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == baseline);
                    var snapshot = await catalog.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row => row.DeploymentId == applied.DeploymentId &&
                        row.Generation == baseline && row.Stage == "ObjectTransitions");
                    Assert.NotEmpty(await catalog.ManagedObjectStates.AsNoTracking().Where(row => row.DeploymentId == applied.DeploymentId && row.Generation == baseline).ToArrayAsync());
                    _ = await UpdateRetirementCompletion.RequireProofAsync(catalog, applied, default);
                    var immutableSnapshot = await Assert.ThrowsAsync<PostgresException>(() => catalog.GenerationStageCheckpoints.Where(row => row.Id == snapshot.Id).ExecuteDeleteAsync());
                    Assert.Equal("P0001", immutableSnapshot.SqlState);
                    await using (var fault = await catalog.Database.BeginTransactionAsync())
                    {
                        await DurableAggregateCompletion.LockAsync(catalog, applied.DeploymentId, default);
                        _ = await InternalGenerationAuthority.RequireReadAsync(catalog, applied, default);
                        var staleSource = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == baseline);
                        staleSource.AcceptedAt = staleSource.AcceptedAt.AddSeconds(1);
                        await Assert.ThrowsAsync<InvalidDataException>(() => InternalGenerationAuthority.RequireReadAsync(catalog, staleSource, default));
                        await catalog.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
                        Assert.Equal(1, await catalog.GenerationStageCheckpoints.Where(row => row.Id == snapshot.Id).ExecuteDeleteAsync());
                        Assert.NotEmpty(await catalog.ManagedObjectStates.AsNoTracking().Where(row => row.DeploymentId == applied.DeploymentId && row.Generation == baseline).ToArrayAsync());
                        await Assert.ThrowsAsync<InvalidDataException>(() => UpdateRetirementCompletion.RequireProofAsync(catalog, applied, default));
                        await Assert.ThrowsAsync<InvalidDataException>(() => InternalGenerationAuthority.RequireReadAsync(catalog, applied, default));
                        await Assert.ThrowsAsync<InvalidDataException>(() => InternalGenerationAuthority.RequireCompletedBaselineAsync(catalog, applied, default));
                        await fault.RollbackAsync();
                    }
                    _ = await UpdateRetirementCompletion.RequireProofAsync(catalog, applied, default);
                    Assert.Equal(1, update.Writes);
                }
                // The current fact is protected independently of the EF change tracker.
                var managed = await catalog.ManagedWorkloads.AsNoTracking().SingleAsync();
                var initial = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == 1);
                var frozenSelection = initial.Inputs().Acquisitions.WorkloadAdoption!.RequireMember(new ProviderInput.Workload(
                    ManifestLocalId.Create(managed.Component), ManifestLocalId.Create(managed.Workload))).Member;
                Assert.Equal(ResourceAcquisitionIntentCodec.EncodeWorkloadMember(frozenSelection), managed.InitialAcquisitionJson);
                Assert.All(frozenSelection.Objects, item => Assert.Equal(AdoptionObjectAction.Create, item.Action));
                Assert.False(initial.Inputs().Acquisitions.WorkloadAdoption!.RequiresDependencies);
                var missingSelection = await Assert.ThrowsAsync<PostgresException>(() => catalog.ManagedWorkloads.Where(row => row.Id == managed.Id)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(row => row.InitialAcquisitionJson, "{}")));
                Assert.Equal("P0001", missingSelection.SqlState);
                var primary = await catalog.AppliedMemberFacts.AsNoTracking().SingleAsync(row => row.Generation == baseline && row.Role == AppliedMemberFacts.PrimaryRole);
                var immutable = await Assert.ThrowsAsync<PostgresException>(() => catalog.AppliedMemberFacts.Where(row => row.DeploymentId == primary.DeploymentId &&
                    row.Generation == primary.Generation && row.ManagedWorkloadId == primary.ManagedWorkloadId && row.Role == primary.Role).ExecuteDeleteAsync());
                Assert.Equal("P0001", immutable.SqlState);
                // Deliberate corruption in this fixture-owned catalog only. Restore exactly in finally.
                await using (var fault = await catalog.Database.BeginTransactionAsync())
                {
                    await catalog.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
                    Assert.Equal(1, await catalog.AppliedMemberFacts.Where(row => row.DeploymentId == primary.DeploymentId &&
                        row.Generation == primary.Generation && row.ManagedWorkloadId == primary.ManagedWorkloadId && row.Role == primary.Role).ExecuteDeleteAsync());
                    await fault.CommitAsync();
                }
                try
                {
                    var refused = await client.CreatePlanAsync(new() { EnvironmentId = environmentKey!, Reference = Reference(revision),
                        Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = baseline });
                    Assert.NotEqual(PlanningStatus.Planned, refused.Status);
                    Assert.Null(refused.Plan);
                    Assert.Equal(baseline, await catalog.ApplicationDeployments.AsNoTracking().Select(row => row.DesiredGeneration).SingleAsync());
                    Assert.Equal(1, update.Writes);
                }
                finally
                {
                    await using var restore = await catalog.Database.BeginTransactionAsync();
                    await catalog.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
                    catalog.AppliedMemberFacts.Add(primary);
                    await catalog.SaveChangesAsync();
                    await restore.CommitAsync();
                }
            }
            history.MinimumGeneration = baseline;
            history.Phase = "Plan";
            var measureCompletion = baseline == 2 && !withResource && !pendingRound;
            if (measureCompletion) history.MeasurePlanCompletion = (Guid.Parse(scenario.Commit.DeploymentId.ToString()), baseline);
            var plan = await client.CreatePlanAsync(new() { EnvironmentId = environmentKey!, Reference = Reference(revision),
                Precondition = PlanningPrecondition.ExpectedGeneration, ExpectedGeneration = baseline });
            Assert.Equal(PlanningStatus.Planned, plan.Status);
            if (measureCompletion)
            {
                history.MeasurePlanCompletion = null;
                var reads = history.LockedPlanCompletionReads;
                Console.WriteLine($"Locked Plan current completion full proof entry reads per transaction: {string.Join(",", reads)}; {history.LockedPlanCompletionCallers}.");
                Assert.Equal(2, Assert.Single(reads));
                Assert.Equal("authority=1,shape=1", history.LockedPlanCompletionCallers);
            }
            history.Phase = "Commit";
            var accepted = await client.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, accepted.Status);
            Assert.Equal(scenario.Commit.DeploymentId.ToString(), accepted.Commit.DeploymentId);
            Assert.Equal(baseline + 1L, accepted.Commit.Generation);
            var target = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
            history.MeasureResourceGroupProof = baseline == 2 && !withResource && !pendingRound;
            if (history.MeasureResourceGroupProof) history.ResetGroupProofQueries();
            var measureFinalizer = baseline == 2 && !withResource && !pendingRound;
            var readinessBefore = update.ReadinessReads;
            var recipientsBefore = update.RecipientReads;
            if (measureFinalizer) history.WaitFinalizationGeneration = target.Generation;
            try
            {
                await Complete(client, target, $"update-{baseline}", history, pendingRound && baseline == 2 ? update : null,
                    inspectSubmit: baseline == 2 && !withResource && !pendingRound ? async () =>
                    {
                        var minimum = history.MinimumGeneration;
                        var measureGroup = history.MeasureResourceGroupProof;
                        history.MinimumGeneration = 0;
                        history.MeasureResourceGroupProof = false;
                        history.MeasureSubmitIntake.Value = target.Generation;
                        try
                        {
                            var receipt = new DurablePlanCommit(DeploymentPlanId.Parse(accepted.Commit.PlanId),
                                ApplicationDeploymentId.Parse(target.DeploymentId), DeploymentGeneration.Create(target.Generation),
                                DateTimeOffset.Parse(accepted.Commit.CommittedAtUtc), accepted.Commit.TechnicalActorId);
                            var (invocation, status) = await host.Services.GetRequiredService<InternalDurableActions>().CaptureSubmitAsync(receipt, default);
                            Assert.Equal(ResourceReuseValidationStatus.Confirmed, status);
                            Assert.NotNull(invocation);
                            Assert.Equal(receipt, invocation.Accepted);
                            Assert.Equal(receipt.Generation.Value, invocation.ResourceProof.Generation);
                            Assert.Empty(invocation.ResourceProof.Resources);
                            Assert.Empty(invocation.Resources.Management);
                            Assert.Empty(invocation.Resources.Credentials);
                            Assert.Equal(1, update.Writes);
                            Console.WriteLine($"Submit intake exact stage joins={history.SubmitIntakeQueries}; current={history.CurrentSubmitIntakeQueries}; repeatable-read transactions={history.SubmitIntakeTransactions}.");
                            Assert.Equal(1, history.SubmitIntakeTransactions);
                            Assert.Equal(2, history.SubmitIntakeQueries);
                            Assert.Equal(1, history.CurrentSubmitIntakeQueries);
                            history.MeasureSubmitIntake.Value = null;
                            await VerifySubmitEmptyProofAsync(host.Services, receipt);
                        }
                        finally
                        {
                            history.MeasureSubmitIntake.Value = null;
                            history.MeasureResourceGroupProof = measureGroup;
                            history.MinimumGeneration = minimum;
                        }
                    } : null);
            }
            finally
            {
                history.MeasureResourceGroupProof = false;
                history.WaitFinalizationGeneration = null;
            }
            history.MinimumGeneration = 0;
            if (measureFinalizer)
            {
                Console.WriteLine($"Ordinary Wait finalization: {history.WaitFinalizationSummary}; readinessReads={update.ReadinessReads-readinessBefore}; recipientReads={update.RecipientReads-recipientsBefore}; clientMilliseconds={history.WaitClientMilliseconds}.");
                Console.WriteLine($"Image update command audit: {history.Totals}; outside={history.Outside}; historical={history.Count}.");
                Console.WriteLine($"Image update row audit: {history.RowSummary}.");
                Assert.Equal(0, history.GroupProofQueries("empty-resource-output"));
                Assert.Equal(1, history.WaitClosureTransactions);
                Assert.Equal(0, history.ObsoleteReads);
                Assert.Equal(1, history.WaitFinalizationCount(UpdateCompletionStage.ClosureSource));
                Assert.Equal(1, history.SubmittedClosureSourceReads);
                Assert.Equal(1, history.ReadyClosureSourceReads);
                Assert.Equal(1, history.WaitFinalizationCount(UpdateCompletionStage.FreshSamples));
                Assert.Equal(1, history.WaitFinalizationCount(UpdateCompletionStage.AppliedCas));
                Assert.Equal(0, history.WaitFinalizationCount(UpdateCompletionStage.RetirementStart));
                Assert.Equal(0, history.WaitFinalizationCount(UpdateCompletionStage.Revoke));
            }
            Assert.Equal(baseline, update.Writes);
            Assert.Equal(1, create.Writes);
            Assert.Equal(1, identity.Writes);
            await using var verify = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var owner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Equal(target.Generation, owner.AppliedGeneration);
            Assert.Equal(target.Generation, owner.DesiredGeneration);
        }
        Assert.True(history.CompleteRpcCoverage, "Measured command scope must contain each of the five RPCs.");
        Console.WriteLine($"Image update command audit: {history.Totals}; outside={history.Outside}; historical={history.Count}.");
        Console.WriteLine($"Image update row audit: {history.RowSummary}.");
        Assert.True(history.Count == 0, $"Historical catalog commands: {history.Summary}.");
        Assert.Equal(0, history.Outside);
        await using (var verify = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            var permissions = await verify.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync();
            var permission = Assert.Single(permissions);
            Assert.Equal(initialPublication, permission.RevisionId);
            Assert.Equal("Published", permission.Status);
            Assert.Equal(1, await verify.ConfigurationDocuments.CountAsync());
            Assert.Equal(1, await verify.WorkloadConfigurationRecipients.CountAsync());
            Assert.Equal(1, await verify.RuntimePublicationReceipts.CountAsync());
            var target = await verify.ActionIntents.AsNoTracking().SingleAsync(row => row.Generation == 3 && row.ActionContract == InternalDeploymentAction.Update);
            var receipt = await verify.OperationOutputs.AsNoTracking().SingleAsync(row => row.Generation == 3 && row.OperationId == target.OperationId);
            Assert.Equal(bootstrap, DeploymentIntents.DecodeReceipt(receipt.Payload).Projection.Runtime!.Bootstrap);
            Assert.Equal("registry.example/app:v3", DeploymentIntents.DecodeReceipt(receipt.Payload).Projection.Image);
            Assert.Equal(2, update.Writes);
            if (withResource)
            {
                var management = await verify.ResourceManagement.AsNoTracking().SingleAsync();
                Assert.Equal(originalManagement!.Id, management.Id);
                Assert.Equal(originalManagement.SourceGeneration, management.SourceGeneration);
                var output = await verify.OperationOutputs.AsNoTracking().SingleAsync(row => row.Contract == PostgreSqlDatabaseOutputContract.Contract);
                Assert.Equal(originalDatabase, PostgreSqlDatabaseOutputContract.Decode(new(output.Contract, output.Key, output.Payload)));
                Assert.Equal(originalManagement.SourceGeneration, output.Generation);
                await AssertPhysicalIdentity(originalDatabase!);
            }

            var contexts = host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            var source = await verify.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.Generation == 3);
            var originalGraph = source.GraphJson;
            var membership = JsonNode.Parse(originalGraph)!;
            var retained = membership["WorkloadUpdate"]!["RetainedPublications"]!.AsArray();
            Assert.Single(retained);
            Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeAsync(contexts, permission.BindingId, permission.RevisionId, default));
            await Assert.ThrowsAsync<PostgresException>(() => verify.DeploymentGenerations.Where(row =>
                row.DeploymentId == source.DeploymentId && row.Generation == source.Generation)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.GraphJson, row => row.GraphJson)));
            try
            {
                retained[0]!["Binding"] = Guid.NewGuid().ToString("D");
                await ChangeMembership(membership.ToJsonString());
                Assert.Null(await RuntimePublicationAuthorization.AuthorizeAsync(contexts, permission.BindingId, permission.RevisionId, default));
                retained.Clear();
                await ChangeMembership(membership.ToJsonString());
                Assert.Null(await RuntimePublicationAuthorization.AuthorizeAsync(contexts, permission.BindingId, permission.RevisionId, default));
            }
            finally
            {
                await ChangeMembership(originalGraph);
            }
            Assert.Equal(originalGraph, await verify.DeploymentGenerations.AsNoTracking().Where(row =>
                row.DeploymentId == source.DeploymentId && row.Generation == source.Generation).Select(row => row.GraphJson).SingleAsync());
            Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeAsync(contexts, permission.BindingId, permission.RevisionId, default));

            var primary = Assert.Single(await AppliedMemberFacts.ReadAsync(verify, source, default),
                fact => fact.Role == AppliedMemberFacts.PrimaryRole);
            var extraOutputRefused = false;
            await using (var fault = await verify.Database.BeginTransactionAsync())
            {
                try
                {
                    Assert.Equal(1, await verify.Database.ExecuteSqlInterpolatedAsync($"""
                        INSERT INTO operation_outputs (deployment_id, generation, operation_id, output_contract, output_key, payload)
                        SELECT deployment_id, generation, operation_id, output_contract, 'fixture-extra', payload
                        FROM operation_outputs WHERE deployment_id = {primary.DeploymentId} AND generation = {primary.FactGeneration}
                            AND operation_id = {primary.OperationId} AND output_key = 'receipt'
                        """));
                    extraOutputRefused = await Record.ExceptionAsync(() => AppliedMemberFacts.ReadActionsAsync(verify, [primary], default))
                        is InvalidDataException;
                }
                finally { await fault.RollbackAsync(); }
            }
            Assert.Single(await AppliedMemberFacts.ReadActionsAsync(verify, [primary], default));
            Console.WriteLine($"Applied terminal publication queries={history.CompletionTerminalQueries}; extraOutputRefused={extraOutputRefused}.");
            Assert.True(history.CompletionTerminalQueries == 1 && extraOutputRefused,
                "One exact publication terminal batch and complete output cardinality required.");

            Task ChangeMembership(string graph) => CorruptPublicationFixtureAsync(scenario, arrange =>
                arrange.DeploymentGenerations.Where(row => row.DeploymentId == source.DeploymentId && row.Generation == source.Generation)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.GraphJson, graph)));
        }
        // First measured simplification must lower both observed dominant RPC costs.
        // These predecessor counts are a RED comparator, not final regression budgets.
        if (pendingRound)
            Assert.InRange(history.CommandsFor("WaitPending"), 1, 408); // Measured predecessor: 409 commands.
        else if (!withResource)
        {
            Assert.True(history.CommandsFor("Submit") <= 1730 && history.CommandsFor("Wait") <= 1215,
                $"Current permission validation exceeded measured predecessor: {history.Totals}.");
            var progressReads = history.GroupProofQueries("execute-progress-source");
            Console.WriteLine($"Execute current Progress source reads: {progressReads}.");
            Assert.Equal(1, progressReads);
        }

        async Task AssertPhysicalIdentity(PostgreSqlDatabaseOutput evidence)
        {
            await using var connection = new NpgsqlConnection(scenario.Connection);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand("SELECT oid FROM pg_database WHERE datname = $1", connection);
            command.Parameters.AddWithValue(evidence.DatabaseName);
            Assert.Equal(evidence.DatabaseOid, Assert.IsType<uint>(await command.ExecuteScalarAsync()));
        }

        Microsoft.AspNetCore.Builder.WebApplication StartHost(string connection) => OperatorHostApplication.Build([
            "--Haby:PostgreSql:ConnectionString=" + connection, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], services =>
        {
            services.Remove(Assert.Single(services, registration =>
                registration.ServiceType == typeof(IProviderPreflightHandler) && registration.ImplementationType == typeof(KubernetesPreflightHandler)));
            services.AddInternalKubernetesFixturePreflight(provider => new InternalKubernetesFixturePreflight(
                provider.GetRequiredService<KubernetesProviderConfigurationCodec>(), provider.GetRequiredService<ISecretStore>(), kubernetes.CheckFixtureConfigurationAsync));
            services.AddSingleton<InternalDurableActions>(provider => new(
                provider.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), [create, identity, update],
                provider.GetServices<IProviderConfigurationCodec>(), provider.GetServices<IExternalOperationOutputContract>(),
                provider.GetRequiredService<DurableActionAdmission>(), provider.GetRequiredService<DurableOperationSerialization>(),
                provider.GetRequiredService<TimeProvider>(), configurationPreparation: provider.GetRequiredService<InternalWorkloadConfiguration>(),
                updateDiagnostic: history.ObserveCompletion, reuseVerifiers: provider.GetServices<IDurableResourceReuseVerifier>()));
            services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(history));
        });

        static RevisionReference Reference(ManifestRevisionRef revision) => new()
        {
            ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value
        };

        static async Task Complete(ManifestOperator.ManifestOperatorClient client, GenerationRequest target, string request, SupersededGenerationReads? probe = null, UpdateSubmissionFixture? pending = null, bool checkPartialRound = false, Func<Task>? inspectSubmit = null)
        {
            if (probe is not null) probe.Phase = "Execute";
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
            if (inspectSubmit is not null) await inspectSubmit();
            if (probe is not null) probe.Phase = "Submit";
            var submitted = await client.SubmitGenerationAsync(target);
            Assert.True(submitted.Outcome == "submitted", submitted.Outcome + "/" + submitted.Reason);
            var partialPromotion = 0;
            if (checkPartialRound)
            {
                probe!.MeasurePromotion = true;
                var partial = await client.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = request + "-partial", Settings = new() { MaximumRounds = 1, MaximumCalls = 1 } });
                Assert.False(partial.CurrentReady);
                Assert.False(partial.CurrentApplied);
                partialPromotion = probe.PromotionCount;
            }
            if (pending is not null)
            {
                pending.PendingReadiness = true;
                probe!.Phase = "WaitPending";
                var observed = await client.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = request + "-pending", Settings = new() { MaximumRounds = 1 } });
                Assert.False(observed.CurrentReady);
                Assert.False(observed.CurrentApplied);
                pending.PendingReadiness = false;
            }
            if (probe is not null) probe.Phase = "Wait";
            var waitStarted = Stopwatch.GetTimestamp();
            var applied = await client.WaitGenerationAsync(new() { DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = request });
            if (probe?.WaitFinalizationGeneration is not null) probe.WaitClientMilliseconds = Stopwatch.GetElapsedTime(waitStarted).TotalMilliseconds;
            Assert.True(applied.CurrentApplied && applied.CurrentReady, applied.CompletionReason);
            if (checkPartialRound)
            {
                probe!.MeasurePromotion = false;
                var completePromotion = probe.PromotionCount - partialPromotion;
                Console.WriteLine($"Ready-round promotions: partial={partialPromotion}; complete={completePromotion}.");
                Assert.Equal(0, partialPromotion);
                Assert.Equal(1, completePromotion);
            }
        }
    }

    private static async Task VerifySubmitEmptyProofAsync(IServiceProvider services, DurablePlanCommit accepted)
    {
        var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        var admission = services.GetRequiredService<DurableActionAdmission>();
        await using var catalog = await factory.CreateDbContextAsync();
        Assert.StartsWith("haby_plan_", catalog.Database.GetDbConnection().Database, StringComparison.Ordinal);
        var deployment = Guid.Parse(accepted.DeploymentId.ToString());
        var checkpoint = await catalog.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == deployment && row.Generation == accepted.Generation.Value && row.Stage == ResourcesReadyCheckpoint.Stage);
        var rows = catalog.GenerationStageCheckpoints.Where(row => row.Id == checkpoint.Id && row.DeploymentId == deployment &&
            row.Generation == accepted.Generation.Value && row.Stage == ResourcesReadyCheckpoint.Stage);
        var immutable = await Assert.ThrowsAsync<PostgresException>(() => rows.ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceFingerprint, row => row.EvidenceFingerprint)));
        Assert.Equal("P0001", immutable.SqlState);
        DurableAggregateCompletion.VerifiedEmptyStage empty;
        DeploymentGenerationRow source;
        await using (var snapshot = await catalog.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            var verified = await DurableAggregateCompletion.VerifiedEmptyStage.ReadSubmitAsync(catalog, accepted, admission, default);
            source = verified.Source;
            empty = Assert.IsType<DurableAggregateCompletion.VerifiedEmptyStage>(verified.Empty);
            var detached = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Generation == accepted.Generation.Value);
            Assert.Same(source, empty.BindSubmitSource(catalog, detached));
            detached.Fingerprint = "different";
            Assert.Throws<InvalidDataException>(() => empty.BindSubmitSource(catalog, detached));
            await using var foreign = await factory.CreateDbContextAsync();
            await using var foreignSnapshot = await foreign.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            Assert.Throws<InvalidDataException>(() => empty.BindSubmitSource(foreign, source));
            await snapshot.RollbackAsync();
        }
        await using (var fault = await catalog.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            Assert.Throws<InvalidDataException>(() => empty.BindSubmitSource(catalog, source));
            await catalog.Database.ExecuteSqlRawAsync("SET LOCAL session_replication_role = replica");
            try
            {
                Assert.Equal(1, await rows.Where(row => row.EvidenceFingerprint == checkpoint.EvidenceFingerprint)
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.EvidenceFingerprint, new string('0', 64))));
                await Assert.ThrowsAsync<InvalidDataException>(() => DurableAggregateCompletion.VerifiedEmptyStage.ReadSubmitAsync(catalog, accepted, admission, default));
                Assert.Equal(1, await rows.ExecuteDeleteAsync());
                Assert.Null((await DurableAggregateCompletion.VerifiedEmptyStage.ReadSubmitAsync(catalog, accepted, admission, default)).Empty);
            }
            finally { await fault.RollbackAsync(); }
        }
        var restored = await rows.AsNoTracking().SingleAsync();
        Assert.Equal(checkpoint.EvidenceFingerprint, restored.EvidenceFingerprint);
        Assert.Equal(checkpoint.EvidenceJson, restored.EvidenceJson);
    }

    private static async Task VerifyAppliedFactWidthAsync(string connection, int width)
    {
        AppliedMemberFactRow[] facts;
        DeploymentGenerationRow source;
        await using (var catalog = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(connection).Options))
        {
            var owner = await catalog.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Equal(1, owner.AppliedGeneration);
            source = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == owner.Id && row.Generation == owner.AppliedGeneration);
            facts = (await AppliedMemberFacts.ReadAsync(catalog, source, default)).Where(fact => fact.Role == AppliedMemberFacts.PrimaryRole).OrderBy(fact => fact.ManagedWorkloadId).ToArray();
            Assert.Equal(width, facts.Length);
        }
        foreach (var count in new[] { 1, width })
        {
            var counter = new SelectedFactCommandCounter();
            await using var catalog = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(connection).AddInterceptors(counter).Options);
            var selected = facts.Take(count).ToArray();
            var started = Stopwatch.GetTimestamp();
            var actions = await AppliedMemberFacts.ReadActionsAsync(catalog, selected, default);
            Assert.Equal(count, actions.Count);
            Assert.All(selected, fact => Assert.Equal(fact.AttemptId, actions[(fact.ManagedWorkloadId, fact.Role)].Attempt.AttemptId));
            Console.WriteLine($"Selected Applied facts: width={count}; commands={counter.Count}; client-ms={Stopwatch.GetElapsedTime(started).TotalMilliseconds:F0}.");
            Assert.Equal(1, counter.Count);
        }
        await using var refusal = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(connection).Options);
        await Assert.ThrowsAsync<InvalidDataException>(() => AppliedMemberFacts.ReadActionsAsync(refusal, [facts[0], facts[0]], default));
        var first = facts[0];
        var mismatched = new AppliedMemberFactRow { DeploymentId = first.DeploymentId, Generation = first.Generation, ManagedWorkloadId = first.ManagedWorkloadId,
            Role = first.Role, FactGeneration = first.FactGeneration, OperationId = first.OperationId, OutputContract = first.OutputContract,
            AttemptId = Guid.NewGuid(), ConfirmationId = first.ConfirmationId };
        await Assert.ThrowsAsync<InvalidDataException>(() => AppliedMemberFacts.ReadActionsAsync(refusal, [mismatched], default));

        var proofReads = new SelectedFactCommandCounter();
        await using var completed = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(connection).AddInterceptors(proofReads).Options);
        var proof = await InitialRetirementCompletion.RequireProofAsync(completed, source, default);
        Assert.Equal(width, proof.FreshReady.Members.Length);
        Console.WriteLine($"Completed initial proof: width={width}; commands={proofReads.Count}; sampleAttempts={proofReads.SampleAttempts}; terminalAttempts={proofReads.TerminalAttempts}.");
        Assert.Equal(1, proofReads.SampleAttempts);
        Assert.Equal(1, proofReads.TerminalAttempts);
        Assert.Equal(1, proofReads.SizePreflights);
        Assert.Equal(2, proofReads.StageReads); // completion plus the exact prerequisite set
        Assert.Equal(4, proofReads.UnionAll);
    }

    private static async Task VerifyResourceTerminalWidthAsync(string connection, int width)
    {
        var counter = new SelectedFactCommandCounter();
        await using var catalog = new ManifestCatalogDbContext(new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(connection).AddInterceptors(counter).Options);
        await using (var snapshot = await catalog.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead))
        {
            var owner = await catalog.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Equal(1, owner.AppliedGeneration);
            var state = await DirectResourceAdmission.ReadAppliedStateAsync(catalog, owner, default);
            Assert.NotNull(state);
            Assert.Equal(width, state.Proof.Resources.Count);
            var managed = await catalog.CurrentResourceManagement.AsNoTracking().OrderBy(row => row.Resource).ToArrayAsync();
            Assert.Equal(width, managed.Length);
            foreach (var count in new[] { 1, width })
            {
                var admissions = await DirectResourceAdmission.ReadBatchAsync(catalog, managed.Take(count).ToArray(), default);
                var expected = state.Proof.Resources.Where(result => admissions.ContainsKey(result.ManagementId)).ToDictionary(result => result.ManagementId);
                var before = counter.Count;
                var started = Stopwatch.GetTimestamp();
                var rows = await DirectResourceAdmission.ReadTerminalRowsAsync(catalog, admissions, expected, default,
                    expected.Values.Sum(result => result.Operations.Sum(operation => operation.Outputs.Count)));
                var commands = counter.Count - before;
                var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                Assert.Equal(count, rows.Count);
                Assert.Equal(3, commands);
                foreach (var pair in admissions)
                {
                    var exact = rows[pair.Key];
                    Assert.NotNull(pair.Value.ValidateTerminalFacts(expected[pair.Key], exact.Operations, exact.Attempts, exact.Outputs));
                }
                var first = admissions.First();
                var original = rows[first.Key];
                var result = expected[first.Key];
                Assert.Null(first.Value.ValidateTerminalFacts(result, [], original.Attempts, original.Outputs));
                Assert.Null(first.Value.ValidateTerminalFacts(result, original.Operations, [], original.Outputs));
                Assert.Null(first.Value.ValidateTerminalFacts(result, original.Operations, original.Attempts, []));
                Assert.Null(first.Value.ValidateTerminalFacts(result, original.Operations, original.Attempts, [.. original.Outputs, original.Outputs[0]]));
                if (count > 1)
                {
                    var other = admissions.Skip(1).First();
                    Assert.Null(first.Value.ValidateTerminalFacts(result, original.Operations, rows[other.Key].Attempts, original.Outputs));
                    Assert.Null(first.Value.ValidateTerminalFacts(result, original.Operations, original.Attempts, rows[other.Key].Outputs));
                    var swapped = expected.ToDictionary();
                    swapped[first.Key] = expected[other.Key];
                    await Assert.ThrowsAsync<InvalidDataException>(() => DirectResourceAdmission.ReadTerminalRowsAsync(catalog, admissions, swapped, default));
                }
                Console.WriteLine($"Selected Resource terminals: width={count}; commands={commands}; rows={rows.Values.Sum(row => row.Operations.Length)}/{rows.Values.Sum(row => row.Attempts.Length)}/{rows.Values.Sum(row => row.Outputs.Length)}; client-ms={elapsed:F0}.");
            }
        }
    }

    private sealed class SelectedFactCommandCounter : DbCommandInterceptor
    {
        private readonly ConcurrentDictionary<Guid, byte> commands = new();
        internal int Count => commands.Count;
        internal int SizePreflights { get; private set; }
        internal int StageReads { get; private set; }
        internal int UnionAll { get; private set; }
        internal int SampleAttempts { get; private set; }
        internal int TerminalAttempts { get; private set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData,
            InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            if (commands.TryAdd(eventData.CommandId, 0))
            {
                if (command.CommandText.Contains("generation_stage_checkpoints", StringComparison.Ordinal)) StageReads++;
                if (command.CommandText.Contains("sum(", StringComparison.OrdinalIgnoreCase))
                {
                    SizePreflights++;
                    UnionAll += Regex.Matches(command.CommandText, @"\bUNION ALL\b", RegexOptions.IgnoreCase).Count;
                }
                if (command.CommandText.Contains("generation_observation_attempts", StringComparison.Ordinal)) SampleAttempts++;
                if (command.CommandText.Contains("durable_create_operation_attempts", StringComparison.Ordinal)) TerminalAttempts++;
            }
            return ValueTask.FromResult(result);
        }
    }

    private static void VerifyFrozenAcquisition()
    {
        var ordinary = ResourceAcquisitionIntentCodec.EncodeWorkloadMember(null);
        Assert.Equal("null", ordinary);
        Assert.Null(ResourceAcquisitionIntentCodec.DecodeWorkloadMember(ordinary));
        var member = new WorkloadAdoptionMember("api", "main", Guid.NewGuid(), 1, "test",
            [new("deployment", AdoptionObjectAction.Create), new("service-account", AdoptionObjectAction.Create)]);
        var explicitCreate = ResourceAcquisitionIntentCodec.EncodeWorkloadMember(member);
        Assert.NotEqual(ordinary, explicitCreate);
        Assert.Equal(explicitCreate, ResourceAcquisitionIntentCodec.EncodeWorkloadMember(ResourceAcquisitionIntentCodec.DecodeWorkloadMember(explicitCreate)));
        Assert.False(new WorkloadAdoptionIntent([ResourceAcquisitionIntentCodec.DecodeWorkloadMember(explicitCreate)!]).RequiresDependencies);
        var mixed = member with { Objects = [new("deployment", AdoptionObjectAction.Adopt), new("service-account", AdoptionObjectAction.Create), new("service:internal", AdoptionObjectAction.Create)] };
        var explicitMixed = ResourceAcquisitionIntentCodec.EncodeWorkloadMember(mixed);
        Assert.Equal(explicitMixed, ResourceAcquisitionIntentCodec.EncodeWorkloadMember(ResourceAcquisitionIntentCodec.DecodeWorkloadMember(explicitMixed)));
        Assert.True(new WorkloadAdoptionIntent([ResourceAcquisitionIntentCodec.DecodeWorkloadMember(explicitMixed)!]).RequiresDependencies);
        Assert.Throws<InvalidDataException>(() => ResourceAcquisitionIntentCodec.DecodeWorkloadMember("{}"));
        Assert.Throws<InvalidDataException>(() => ResourceAcquisitionIntentCodec.DecodeWorkloadMember(""));
        Assert.Throws<InvalidDataException>(() => ResourceAcquisitionIntentCodec.DecodeWorkloadMember(" null"));
    }

    // Test-only command classification. Count before execution, even if a query returns no rows.
    // Unknown broad historical-table shapes are refused, not silently counted as zero.
    internal sealed class SupersededGenerationReads : DbCommandInterceptor
    {
        private static readonly string[] HistoryTables = ["application_deployment_generations", "deployment_plans", "deployment_plan_commits", "generation_stage_checkpoints"];
        private readonly ConcurrentDictionary<Guid, string> violations = new();
        private readonly ConcurrentDictionary<Guid, string> commands = new();
        private readonly ConcurrentDictionary<Guid, string> outside = new();
        private TaskCompletionSource<bool> initialExpiry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal void ResetInitialExpiryObservation() => initialExpiry = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal async Task WaitForInitialEmptyExpiryAsync() =>
            Assert.True(await initialExpiry.Task.WaitAsync(TimeSpan.FromSeconds(15)), "Initial exact Plan expiry scan must be empty.");
        internal string OutsideSummary => string.Join(", ", outside.Values.GroupBy(value => value).OrderBy(group => group.Key).Select(group => $"{group.Key}={group.Count()}"));
        private readonly ConcurrentDictionary<Guid, byte> promotionCommands = new();
        public bool MeasurePromotion { get; set; }
        public int PromotionCount => promotionCommands.Count;
        private readonly IHttpContextAccessor accessor = new HttpContextAccessor();
        public long MinimumGeneration { get; set; }
        public bool MeasureInitialGeneration { get; set; }
        public string Phase { get; set; } = "Initial";
        public AsyncLocal<string?> DirectPhase { get; } = new();
        public HashSet<Guid> SupersededIds { get; set; } = [];
        public HashSet<long> SupersededGenerations { get; set; } = [];
        public int Count => violations.Count;
        public int Outside => outside.Count;
        private readonly ConcurrentDictionary<Guid, byte> currentExportHeadCommands = new();
        public int CurrentExportHeadQueries => currentExportHeadCommands.Count;
        private readonly ConcurrentDictionary<Guid, byte> currentAppliedPlanQueries = new();
        public int CurrentAppliedPlanQueries => currentAppliedPlanQueries.Count;
        private readonly ConcurrentDictionary<Guid, byte> directCorrectiveCheckpointCommands = new();
        public Guid? DirectCorrectiveCheckpoint { get; set; }
        public int DirectCorrectiveCheckpointQueries => directCorrectiveCheckpointCommands.Count;

        private readonly ConcurrentDictionary<Guid, byte> directHandoffSubmissionCommands = new();
        public Guid? DirectHandoffSubmission { get; set; }
        public int DirectHandoffSubmissionQueries => directHandoffSubmissionCommands.Count;

        private bool IsDirectCorrectiveCheckpoint(DbCommand command) => IsDirectCheckpoint(command, DirectCorrectiveCheckpoint);
        private bool IsDirectHandoffSubmission(DbCommand command) => IsDirectCheckpoint(command, DirectHandoffSubmission);

        private static bool IsDirectCheckpoint(DbCommand command, Guid? selected)
        {
            if (selected is not { } checkpoint) return false;
            var sql = Regex.Replace(command.CommandText.Trim(), @"\s+", " ");
            const string shape = @"^SELECT (?<row>\w+)\.\w+(?:, \k<row>\.\w+)* FROM generation_stage_checkpoints AS \k<row> WHERE \k<row>\.id = @(?<id>\w+)(?: LIMIT 2)?$";
            var match = Regex.Match(sql, shape);
            return match.Success && command.Parameters.Count == 1 && command.Parameters.Contains(match.Groups["id"].Value) &&
                command.Parameters[match.Groups["id"].Value].Value is Guid id && id == checkpoint;
        }
        internal AsyncLocal<long?> MeasureSubmitIntake { get; } = new();
        private readonly ConcurrentDictionary<Guid, byte> currentSubmitIntakeQueries = new();
        internal int CurrentSubmitIntakeQueries => currentSubmitIntakeQueries.Count;
        private readonly ConcurrentDictionary<Guid, byte> submitIntakeQueries = new();
        private readonly ConcurrentDictionary<DbTransaction, byte> submitIntakeTransactions = new(ReferenceEqualityComparer.Instance);
        internal int SubmitIntakeQueries => submitIntakeQueries.Count;
        internal int SubmitIntakeTransactions => submitIntakeTransactions.Count;

        private readonly ConcurrentDictionary<Guid, byte> partialSubmitCommands = new();
        private readonly ConcurrentDictionary<Guid, byte> partialSubmitReceiptQueries = new();
        private readonly ConcurrentDictionary<Guid, byte> partialSubmitObservationQueries = new();
        private readonly ConcurrentDictionary<Guid, byte> partialSubmitRecoveryQueries = new();
        internal int PartialSubmitRecoveryQueries => partialSubmitRecoveryQueries.Count;
        private readonly ConcurrentQueue<int> partialSubmitRecoveryBatchWidths = new();
        internal int[] PartialSubmitRecoveryBatchWidths => partialSubmitRecoveryBatchWidths.ToArray();
        private readonly ConcurrentDictionary<Guid, byte> partialSubmitProjectionQueries = new();
        internal int PartialSubmitProjectionQueries => partialSubmitProjectionQueries.Count;
        internal string? PartialSubmitOperation { get; set; }
        internal int PartialSubmitCommands => partialSubmitCommands.Count;
        internal int PartialSubmitReceiptQueries => partialSubmitReceiptQueries.Count;
        internal int PartialSubmitObservationQueries => partialSubmitObservationQueries.Count;
        private readonly ConcurrentDictionary<Guid, string> resourceGroupProofCommands = new();
        public bool MeasureResourceGroupProof { get; set; }
        private readonly ConcurrentDictionary<Guid, string> selectedGroupProofCommands = new();
        public int GroupProofQueries(string table) => resourceGroupProofCommands.Values.Count(value => value == table) +
            selectedGroupProofCommands.Values.Count(value => value == table);
        public void ResetGroupProofQueries()
        {
            resourceGroupProofCommands.Clear();
            selectedGroupProofCommands.Clear();
        }
        // Bounded test-only row accounting. HasRows is exact only for the closed
        // at-most-one-result queries. ReadCount is a count of read calls, not rows.
        private readonly ConcurrentDictionary<Guid, string> rowClasses = new();
        private readonly ConcurrentDictionary<Guid, int> returnedRows = new();
        private readonly ConcurrentDictionary<Guid, int> affectedRows = new();
        private readonly ConcurrentDictionary<Guid, int> readCalls = new();
        private readonly ConcurrentDictionary<Guid, string> lockSelections = new();
        internal bool MeasureRetirement { get; set; }
        private readonly ConcurrentDictionary<Guid, byte> obsoleteReads = new();
        internal int ObsoleteReads => obsoleteReads.Count;
        private readonly ConcurrentDictionary<Guid, DbTransaction> retirementCommands = new();
        private readonly ConcurrentDictionary<DbTransaction, byte> retirementPermissionWrites = new();
        private readonly ConcurrentDictionary<DbTransaction, byte> retirementReceiptWrites = new();
        internal string[] RetirementTransactionRows => retirementPermissionWrites.Keys.Intersect(retirementReceiptWrites.Keys)
            .Select(transaction =>
            {
                var ids = retirementCommands.Where(item => item.Value == transaction).Select(item => item.Key).ToArray();
                var selects = ids.Where(id => rowClasses.GetValueOrDefault(id) == "select").ToArray();
                var changes = ids.Where(id => rowClasses.GetValueOrDefault(id) == "dml").ToArray();
                var returned = selects.Where(returnedRows.ContainsKey).ToArray();
                var affected = changes.Where(affectedRows.ContainsKey).ToArray();
                var locks = ids.Where(lockSelections.ContainsKey).ToArray();
                var knownLocks = locks.Where(returnedRows.ContainsKey).ToArray();
                return $"commands={ids.Length}; returnedRows={returned.Sum(id => returnedRows[id])}/{returned.Length} known,{selects.Length-returned.Length} unknown; " +
                    $"affectedRows={affected.Sum(id => affectedRows[id])}/{affected.Length} known,{changes.Length-affected.Length} unknown; " +
                    $"readCalls={ids.Where(readCalls.ContainsKey).Sum(id => readCalls[id])}; lockSelections={locks.Length}," +
                    $"selectedRows={knownLocks.Sum(id => returnedRows[id])}/{knownLocks.Length} known,{locks.Length-knownLocks.Length} unknown,actualLocks=unknown";
            }).ToArray();
        public int ImmutableResourceLockQueries => lockSelections.Values.Count(kind => kind == "immutable-resource");
        internal static bool IsImmutableResourceLock(string sql) =>
            Regex.IsMatch(sql.Trim(), @"^SELECT (?:v\.id FROM secret_versions v|p\.secret_version_id FROM secret_payloads p|r\.id FROM resource_import_receipts r)\b") &&
            Regex.IsMatch(sql, @"\bFOR SHARE(?: OF [vpr])?\s*$");
        private readonly ConcurrentDictionary<Guid, byte> completionTerminalCommands = new();
        private bool publishingAppliedMembers;
        internal int CompletionTerminalQueries => completionTerminalCommands.Count;
        internal long? WaitFinalizationGeneration { get; set; }
        internal double WaitClientMilliseconds { get; set; }
        private UpdateCompletionStage waitFinalizationStage;
        private readonly ConcurrentDictionary<UpdateCompletionStage, int> waitFinalizationStages = new();
        private readonly ConcurrentDictionary<DbTransaction, byte> waitClosureTransactions = new();
        private readonly ConcurrentDictionary<Guid, UpdateCompletionStage> waitClosureSourceQueries = new();
        internal int WaitClosureTransactions => waitClosureTransactions.Count;
        private readonly ConcurrentDictionary<DbTransaction, byte> sampleTransactions = new();
        private readonly ConcurrentDictionary<Guid, byte> sampleSourceReads = new();
        internal int ReadyClosureSourceReads => sampleSourceReads.Count;
        internal int SubmittedClosureSourceReads => waitClosureSourceQueries.Values.Count(stage => stage == UpdateCompletionStage.CaptureSubmitted);
        internal int WaitFinalizationCount(UpdateCompletionStage stage) => waitFinalizationStages.GetValueOrDefault(stage);
        internal string WaitFinalizationSummary => $"closureTransactions={WaitClosureTransactions}; stages=" +
            string.Join(",", waitFinalizationStages.OrderBy(item => item.Key).Select(item => $"{item.Key}={item.Value}")) +
            "; currentAuthorityJoins=" + string.Join(",", waitClosureSourceQueries.Values.GroupBy(stage => stage).OrderBy(group => group.Key)
                .Select(group => $"{group.Key}={group.Count()}"));
        internal void ObserveCompletion(UpdateCompletionDiagnostic diagnostic)
        {
            publishingAppliedMembers = diagnostic.Stage == UpdateCompletionStage.SamplesHash;
            if (WaitFinalizationGeneration is null || Phase != "Wait") return;
            waitFinalizationStage = diagnostic.Stage;
            waitFinalizationStages.AddOrUpdate(diagnostic.Stage, 1, (_, count) => count + 1);
        }
        public bool MeasureRows { get; set; }
        public string RowSummary => string.Join("; ", commands.Values.Distinct().Order(StringComparer.Ordinal).Select(phase =>
        {
            var ids = commands.Where(item => item.Value == phase).Select(item => item.Key).ToHashSet();
            var selects = ids.Where(id => rowClasses.GetValueOrDefault(id) == "select").ToArray();
            var changes = ids.Where(id => rowClasses.GetValueOrDefault(id) == "dml").ToArray();
            var returned = selects.Where(returnedRows.ContainsKey).ToArray();
            var affected = changes.Where(affectedRows.ContainsKey).ToArray();
            var locks = ids.Where(lockSelections.ContainsKey).ToArray();
            var knownLocks = locks.Where(returnedRows.ContainsKey).ToArray();
            return $"{phase}: returnedRows={returned.Sum(id => returnedRows[id])}/{returned.Length} known,{selects.Length-returned.Length} unknown; " +
                $"affectedRows={affected.Sum(id => affectedRows[id])}/{affected.Length} known,{changes.Length-affected.Length} unknown; " +
                $"readCalls={ids.Where(readCalls.ContainsKey).Sum(id => readCalls[id])}; " +
                $"lockSelections={locks.Length},selectedRows={knownLocks.Sum(id => returnedRows[id])}/{knownLocks.Length} known,{locks.Length-knownLocks.Length} unknown,actualLocks=unknown; " +
                $"otherCommands={ids.Count-selects.Length-changes.Length}";
        }));
        private void MeasureReader(DbCommand command, CommandExecutedEventData eventData, DbDataReader reader)
        {
            if (!MeasureRows || rowClasses.GetValueOrDefault(eventData.CommandId) != "select") return;
            var limit = Regex.Match(command.CommandText.Trim(), @"\bLIMIT\s+(?<value>1|@\w+)\s*;?$", RegexOptions.IgnoreCase);
            if (!limit.Success) return;
            var parameter = limit.Groups["value"].Value;
            if (parameter == "1" || command.Parameters.Contains(parameter[1..]) &&
                command.Parameters[parameter[1..]].Value is 1)
                returnedRows.TryAdd(eventData.CommandId, reader.HasRows ? 1 : 0);
        }
        private void MeasureAffected(CommandEndEventData eventData, int count)
        {
            if (MeasureRows && count >= 0 && rowClasses.GetValueOrDefault(eventData.CommandId) == "dml")
                affectedRows.TryAdd(eventData.CommandId, count);
        }
        private void MeasureClosing(DataReaderClosingEventData eventData)
        {
            if (!MeasureRows || !rowClasses.ContainsKey(eventData.CommandId)) return;
            readCalls.TryAdd(eventData.CommandId, eventData.ReadCount);
            if (eventData.RecordsAffected >= 0 && rowClasses.GetValueOrDefault(eventData.CommandId) == "dml")
                affectedRows.TryAdd(eventData.CommandId, eventData.RecordsAffected);
        }
        public int CommandsFor(string phase) => commands.Values.Count(value => value == phase);
        public bool CompleteRpcCoverage => new[] { "Plan", "Commit", "Execute", "Submit", "Wait" }.All(phase => commands.Values.Contains(phase));
        public string Totals => string.Join(", ", commands.Values.GroupBy(value => value).OrderBy(group => group.Key).Select(group => $"{group.Key}={group.Count()}"));
        public string Summary => string.Join(", ", violations.Values.GroupBy(value => value).OrderBy(group => group.Key).Select(group => $"{group.Key}={group.Count()}"));

        private static bool IsCurrentExportHeads(DbCommand command)
        {
            var sql = Regex.Replace(command.CommandText.Trim(), @"\s+", " ");
            // Exact closed query from ApplicationExportDependencies.ReadAsync. Both
            // owners are environment-scoped and only current Applied/Desired may enter.
            const string inner = @"SELECT generation\.\* FROM application_deployment_generations generation JOIN application_deployments deployment ON deployment\.id = generation\.deployment_id WHERE deployment\.environment_record_id = @(?<owner>\w+) AND generation\.environment_record_id = @(?<source>\w+) AND generation\.application_record_id = deployment\.application_record_id AND generation\.generation IN \(deployment\.desired_generation, deployment\.applied_generation\) AND jsonb_exists\(generation\.configuration_json::jsonb, 'exportSources'\)";
            var match = Regex.Match(sql, "^(?:" + inner + @"|SELECT [^()]+ FROM \( ?" + inner + @" ?\) AS \w+)$");
            if (!match.Success || !command.Parameters.Contains(match.Groups["owner"].Value) || !command.Parameters.Contains(match.Groups["source"].Value)) return false;
            return command.Parameters[match.Groups["owner"].Value].Value is Guid owner &&
                command.Parameters[match.Groups["source"].Value].Value is Guid source && owner == source;
        }

        private static bool IsCurrentAppliedPlanLinks(DbCommand command)
        {
            var sql = Regex.Replace(command.CommandText.Trim(), @"\s+", " ");
            const string shape = @"^SELECT \w+\.\w+(?: AS ""?\w+""?)?(?:, \w+\.\w+(?: AS ""?\w+""?)?)* FROM application_deployments AS (?<owner>\w+) INNER JOIN application_deployment_generations AS (?<source>\w+) ON \k<owner>\.id = \k<source>\.deployment_id INNER JOIN deployment_plans AS (?<plan>\w+) ON \k<source>\.plan_id = \k<plan>\.id INNER JOIN deployment_plan_commits AS (?<commit>\w+) ON \k<plan>\.id = \k<commit>\.plan_id WHERE \k<owner>\.id = ANY ?\(@(?<ids>\w+)\) AND \k<source>\.generation = \k<owner>\.applied_generation AND \k<source>\.application_record_id = \k<owner>\.application_record_id AND \k<source>\.environment_record_id = \k<owner>\.environment_record_id AND \k<source>\.presence = 'Present'$";
            var match = Regex.Match(sql, shape);
            return match.Success && command.Parameters.Contains(match.Groups["ids"].Value) &&
                command.Parameters[match.Groups["ids"].Value].Value is Guid[] ids && ids.Length > 0 && ids.All(id => id != Guid.Empty) && ids.Distinct().Count() == ids.Length;
        }

        private string? Classify(DbCommand command)
        {
            var sql = command.CommandText;
            var families = HistoryTables.Where(table => Regex.IsMatch(sql, $@"\b(?:FROM|JOIN)\s+{table}\b")).ToArray();
            if (families.Length == 0) return null;
            if (families.SequenceEqual(new[] { "generation_stage_checkpoints" }) && (IsDirectCorrectiveCheckpoint(command) || IsDirectHandoffSubmission(command))) return null;
            if (families.SequenceEqual(new[] { "application_deployment_generations" }) && IsCurrentExportHeads(command)) return null;
            // Expired uncommitted Plan cleanup is bounded catalog maintenance, not reopening
            // accepted history for a current fact. Recognize only the actual closed query shape.
            if (families.SequenceEqual(new[] { "deployment_plans", "deployment_plan_commits" }) &&
                Regex.IsMatch(Regex.Replace(sql.Trim(), @"\s+", " "),
                    @"^SELECT p\.id AS ""Value"" FROM deployment_plans p WHERE p\.expires_at <= @\w+ AND p\.expires_at <= statement_timestamp\(\) AND NOT EXISTS \(SELECT 1 FROM deployment_plan_commits c WHERE c\.plan_id = p\.id\) ORDER BY p\.expires_at, p\.id LIMIT @\w+ FOR UPDATE OF p SKIP LOCKED$")) return null;
            if (command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value is Guid id && SupersededIds.Contains(id))) return "superseded-id";
            foreach (Match predicate in Regex.Matches(sql, @"\b\w+\.generation\s*(=|<=|<|>=|>)\s*@([\w]+)\b"))
            {
                if (command.Parameters[predicate.Groups[2].Value].Value is long generation &&
                    (predicate.Groups[1].Value switch { "<" or "<=" => true, ">" => generation < MinimumGeneration - 1, "=" => generation < MinimumGeneration || SupersededGenerations.Contains(generation), _ => generation < MinimumGeneration }))
                    return "historical-generation";
            }
            var generationSets = command.Parameters.Cast<DbParameter>().Where(parameter => parameter.Value is long[]).ToArray();
            if (generationSets.Any(parameter => ((long[])parameter.Value!).Any(generation => generation < MinimumGeneration || SupersededGenerations.Contains(generation)))) return "historical-generation-set";
            var exactGenerationSet = Regex.Matches(sql, @"\b\w+\.generation\s*=\s*ANY\s*\(@([\w]+)\)")
                .Any(match => generationSets.Any(parameter => parameter.ParameterName == match.Groups[1].Value));
            if (families.Contains("application_deployment_generations") || families.Contains("generation_stage_checkpoints") || families.Contains("deployment_plan_commits"))
            {
                // Require a recognizable exact generation, exact ID, or current pointer join.
                // Unscoped FOR SHARE and range/whole-history scans are never current authority.
                if (!exactGenerationSet && !Regex.IsMatch(sql, @"\b(?:\w+\.)?(generation|id|plan_id)\s*=\s*@\w+\b") &&
                    !Regex.IsMatch(sql, @"\b\w+\.generation\s*=\s*\w+\.(applied_generation|desired_generation)\b|\b\w+\.(applied_generation|desired_generation)\s*=\s*\w+\.generation\b"))
                    return "unbounded-history-shape";
            }
            if (families.Contains("deployment_plans") && !IsCurrentAppliedPlanLinks(command) && !Regex.IsMatch(sql, @"\b(?:\w+\.)?(id|plan_id|generation)\s*=\s*@\w+\b"))
                return "unbounded-plan-shape";
            return null;
        }

        internal (Guid Owner, long Generation)? MeasurePlanCompletion { get; set; }
        private readonly ConcurrentDictionary<DbTransaction, byte> planOwnerLocks = new();
        private readonly ConcurrentDictionary<Guid, (DbTransaction Transaction, string Caller)> planCompletionReads = new();
        internal int[] LockedPlanCompletionReads => planCompletionReads.Values.GroupBy(read => read.Transaction)
            .Select(group => group.Count()).Order().ToArray();
        internal string LockedPlanCompletionCallers => string.Join(",", planCompletionReads.Values.GroupBy(read => read.Caller)
            .OrderBy(group => group.Key, StringComparer.Ordinal).Select(group => $"{group.Key}={group.Count()}"));

        private static bool IsCaller(System.Reflection.MethodBase? method, Type owner, string name) =>
            method?.DeclaringType == owner && method.Name == name ||
            method?.DeclaringType?.DeclaringType == owner && method.DeclaringType.Name.StartsWith($"<{name}>", StringComparison.Ordinal);

        private void Observe(DbCommand command, CommandEventData eventData)
        {
            if (MeasurePlanCompletion is { } baseline && command.Transaction is { } planTransaction &&
                accessor.HttpContext?.Request.Path.Value?.EndsWith("/CreatePlan", StringComparison.Ordinal) == true &&
                command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value is Guid owner && owner == baseline.Owner))
            {
                if (Regex.IsMatch(command.CommandText.Trim(), @"^SELECT id FROM application_deployments WHERE id = @\w+ FOR SHARE$"))
                    planOwnerLocks.TryAdd(planTransaction, 0);
                else if (planOwnerLocks.ContainsKey(planTransaction) &&
                    Regex.IsMatch(command.CommandText, @"\bFROM\s+generation_stage_checkpoints\b") &&
                    command.CommandText.Contains("'RetirementCompleted'", StringComparison.Ordinal) &&
                    command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value is long generation && generation == baseline.Generation))
                {
                    var callers = new StackTrace(false).GetFrames().Select(frame => frame.GetMethod())
                        .Where(method => method?.DeclaringType?.Namespace == "Haby.Persistence.PostgreSql").ToArray();
                    if (IsCaller(callers.FirstOrDefault(), typeof(UpdateRetirementCompletion), "RequireProofAsync"))
                    {
                        // Async calls may include both the state machine and direct wrapper frame.
                        var caller = callers.Skip(1).FirstOrDefault(method =>
                            !IsCaller(method, typeof(UpdateRetirementCompletion), "RequireProofAsync") &&
                            !IsCaller(method, typeof(InitialRetirementCompletion), "RequireProofAsync"));
                        var completionCaller = IsCaller(caller, typeof(PostgreSqlDurableDeploymentPlanner), "HasAppliedBaselineProofAsync") ? "shape" :
                            IsCaller(caller, typeof(InternalGenerationAuthority), "RequireReadResultAsync") ? "authority" :
                            IsCaller(caller, typeof(InternalGenerationAuthority), "RequireCompletedBaselineAsync") ? "baseline-fresh" : "unknown";
                        planCompletionReads.TryAdd(eventData.CommandId, (planTransaction, completionCaller));
                    }
                }
            }
            if (MeasureSubmitIntake.Value is { } targetGeneration && command.Transaction is { IsolationLevel: System.Data.IsolationLevel.RepeatableRead } transaction &&
                Regex.IsMatch(command.CommandText, @"\bFROM\s+application_deployment_generations\b") &&
                Regex.IsMatch(command.CommandText, @"\bJOIN\s+application_deployments\b") &&
                Regex.IsMatch(command.CommandText, @"\bJOIN\s+deployment_plans\b") &&
                Regex.IsMatch(command.CommandText, @"\bJOIN\s+deployment_plan_commits\b") &&
                new StackTrace(false).GetFrames().Any(frame => frame.GetMethod()?.DeclaringType is { } type &&
                    type.DeclaringType == typeof(InternalGenerationAuthority) && type.Name.StartsWith("<RequireCoreAsync>", StringComparison.Ordinal)))
            {
                submitIntakeQueries.TryAdd(eventData.CommandId, 0);
                if (command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value is long generation && generation == targetGeneration))
                    currentSubmitIntakeQueries.TryAdd(eventData.CommandId, 0);
                submitIntakeTransactions.TryAdd(transaction, 0);
            }
            if (PartialSubmitOperation is { } operation && accessor.HttpContext?.Request.Path.Value?.EndsWith("/SubmitGeneration", StringComparison.Ordinal) == true)
            {
                partialSubmitCommands.TryAdd(eventData.CommandId, 0);
                if (Regex.IsMatch(command.CommandText, @"\bFROM\s+durable_action_intents\b|\bJOIN\s+durable_action_intents\b") &&
                    Regex.IsMatch(command.CommandText, @"\bJOIN\s+durable_create_operations\b") &&
                    Regex.IsMatch(command.CommandText, @"\bORDER BY\s+\w+\.created_at,\s*\w+\.operation_id\b") &&
                    command.CommandText.Contains("'Dispatching'", StringComparison.Ordinal) &&
                    command.CommandText.Contains("'NeedsAttention'", StringComparison.Ordinal) &&
                    partialSubmitRecoveryQueries.TryAdd(eventData.CommandId, 0) &&
                    command.CommandText.Contains("unnest(", StringComparison.OrdinalIgnoreCase))
                {
                    var widths = command.Parameters.Cast<DbParameter>().Where(parameter => parameter.Value is string[]).
                        Select(parameter => ((string[])parameter.Value!).Length).ToArray();
                    Assert.Equal(2, widths.Length);
                    Assert.Equal(widths[0], widths[1]);
                    partialSubmitRecoveryBatchWidths.Enqueue(widths[0]);
                }
                if (command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value is string value && value == operation))
                {
                    if (Regex.IsMatch(command.CommandText, @"\bFROM\s+operation_outputs\b"))
                        partialSubmitReceiptQueries.TryAdd(eventData.CommandId, 0);
                    if (Regex.IsMatch(command.CommandText, @"\bFROM\s+durable_operation_observations\b") &&
                        Regex.IsMatch(command.CommandText, @"\b\w+\.confirmed\b"))
                        partialSubmitObservationQueries.TryAdd(eventData.CommandId, 0);
                    if (command.Transaction?.IsolationLevel == System.Data.IsolationLevel.RepeatableRead &&
                        Regex.IsMatch(command.CommandText, @"\bFROM\s+durable_create_operations\b") &&
                        new StackTrace(false).GetFrames().Select(frame => frame.GetMethod()?.DeclaringType)
                            .FirstOrDefault(type => type?.Namespace == "Haby.Persistence.PostgreSql") is { } caller &&
                        caller.DeclaringType == typeof(InternalDurableActions) && caller.Name.StartsWith("<ReadSubmissionAsync>", StringComparison.Ordinal))
                        partialSubmitProjectionQueries.TryAdd(eventData.CommandId, 0);
                }
            }
            if (MeasureResourceGroupProof)
            {
                if (Regex.IsMatch(command.CommandText, @"\b(?:FROM|JOIN)\s+(?:operation_outputs|resource_management_heads)\b"))
                {
                    var callers = new StackTrace(false).GetFrames().Select(frame => frame.GetMethod()).ToArray();
                    var caller = callers.FirstOrDefault(method => method?.DeclaringType?.Namespace == "Haby.Persistence.PostgreSql");
                    if (IsCaller(caller, typeof(DurableAggregateCompletion), "ReadCurrentEvidenceAsync"))
                        selectedGroupProofCommands.TryAdd(eventData.CommandId, "empty-resource-output");
                    else if (callers.Any(method => method?.DeclaringType?.DeclaringType == typeof(ResourceObservationReceiptIntegrity) &&
                        method.DeclaringType.Name.StartsWith("<ReadMembersAsync>", StringComparison.Ordinal)))
                        selectedGroupProofCommands.TryAdd(eventData.CommandId, "group-terminal-member-query");
                    else if (callers.Any(method => method?.DeclaringType?.DeclaringType == typeof(AppliedMemberFacts) &&
                        method.DeclaringType.Name.StartsWith("<ReadTerminalActionsAsync>", StringComparison.Ordinal)))
                        selectedGroupProofCommands.TryAdd(eventData.CommandId,
                            callers.Any(method => IsCaller(method, typeof(InitialRetirementCompletion), "CatalogHashAsync")) ? "catalog-workload-terminal" :
                            callers.Any(method => IsCaller(method, typeof(InternalGenerationAuthority), "RequireUpdateBaselineAsync")) ? "baseline-workload-terminal" :
                            "selected-workload-terminal");
                    else if (caller?.DeclaringType == typeof(ResourceObservationReceiptIntegrity) && caller.Name == "IsActiveAsync" ||
                        caller?.DeclaringType?.DeclaringType == typeof(ResourceObservationReceiptIntegrity) &&
                        caller.DeclaringType.Name.StartsWith("<ReadActiveAssociationsAsync>", StringComparison.Ordinal))
                        selectedGroupProofCommands.TryAdd(eventData.CommandId, "active-association-selection");
                }
                var table = new[] { "resource_identity_claims", "resource_import_receipts", "protected_application_credentials", "operation_outputs", "applied_member_facts", "runtime_identity_bindings", "runtime_configuration_permissions" }
                    .FirstOrDefault(name => Regex.IsMatch(command.CommandText, $@"\b(?:FROM|JOIN)\s+{name}\b"));
                if (table is not null) resourceGroupProofCommands.TryAdd(eventData.CommandId, table);
                else if (Regex.IsMatch(command.CommandText, @"\b(?:FROM|JOIN)\s+durable_create_operations\b"))
                {
                    var caller = new StackTrace(false).GetFrames().Select(frame => frame.GetMethod()?.DeclaringType)
                        .FirstOrDefault(type => type?.Namespace == "Haby.Persistence.PostgreSql");
                    if (caller?.DeclaringType == typeof(DirectResourceAdmission) &&
                        (caller.Name.StartsWith("<ReadTerminalAsync>", StringComparison.Ordinal) ||
                         caller.Name.StartsWith("<ReadTerminalRowsAsync>", StringComparison.Ordinal)))
                        resourceGroupProofCommands.TryAdd(eventData.CommandId, "direct-terminal-operations");
                }
                else if (Regex.IsMatch(command.CommandText, @"\bFROM\s+durable_action_intents\b") &&
                    Regex.IsMatch(command.CommandText, @"\bORDER BY\s+\w+\.generation\b") &&
                    !Regex.IsMatch(command.CommandText, @"\b\w+\.generation\s*=\s*@\w+"))
                    resourceGroupProofCommands.TryAdd(eventData.CommandId, "corrective-member-history");
                else if (command.CommandText.Contains("unnest(", StringComparison.OrdinalIgnoreCase) &&
                    Regex.IsMatch(command.CommandText, @"\bJOIN\s+provider_configuration_revisions\b") &&
                    Regex.IsMatch(command.CommandText, @"\bJOIN\s+provider_instances\b"))
                    resourceGroupProofCommands.TryAdd(eventData.CommandId, "provider-selection");
                else if (Phase == "Execute" && accessor.HttpContext?.Request.Path.Value?.EndsWith("/ExecuteGeneration", StringComparison.Ordinal) == true &&
                    Regex.IsMatch(command.CommandText, @"\bFROM\s+application_deployment_generations\b"))
                {
                    var caller = new StackTrace(false).GetFrames().Select(frame => frame.GetMethod()?.DeclaringType)
                        .FirstOrDefault(type => type?.Namespace == "Haby.Persistence.PostgreSql");
                    if (caller?.DeclaringType == typeof(PostgreSqlDurableOperationJournal) && caller.Name.StartsWith("<ProgressAsync>", StringComparison.Ordinal))
                        resourceGroupProofCommands.TryAdd(eventData.CommandId, "execute-progress-source");
                }
                else if (Regex.IsMatch(command.CommandText, @"\bFROM\s+provider_instances\b"))
                {
                    var caller = new StackTrace(false).GetFrames().Select(frame => frame.GetMethod())
                        .FirstOrDefault(method => method?.DeclaringType?.Namespace == "Haby.Persistence.PostgreSql" &&
                            method.DeclaringType != typeof(ResourceProviderDispatch));
                    if (IsCaller(caller, typeof(PostgreSqlDurableDeploymentPlanner), "SelectInternalDocumentsAsync"))
                        resourceGroupProofCommands.TryAdd(eventData.CommandId, "document-selection-provider-instance");
                }
            }
            // In the unconfigured Resource-free width fixture, only the readiness
            // promotion's historical reuse check asks whether Applied >= requested.
            if (MeasurePromotion && accessor.HttpContext?.Request.Path.Value?.EndsWith("/WaitGeneration", StringComparison.Ordinal) == true &&
                Regex.IsMatch(command.CommandText, @"^\s*SELECT EXISTS\s*\(") && Regex.IsMatch(command.CommandText, @"\bFROM\s+application_deployments\b") &&
                Regex.IsMatch(command.CommandText, @"\bapplied_generation\s*>=\s*@\w+"))
                promotionCommands.TryAdd(eventData.CommandId, 0);
            if (MinimumGeneration <= 1 && !(MinimumGeneration == 1 && MeasureInitialGeneration)) return;
            var methodName = Phase switch { "Scale" or "ScaleBatch" or "ScaleReplay" => "MaintainWorkloads", "Plan" => "CreatePlan", "Check" => "CheckPlan", "Commit" => "CommitPlan", "Execute" => "ExecuteGeneration",
                "Submit" => "SubmitGeneration", "Wait" or "WaitPending" or "WaitReplay" => "WaitGeneration", "DeliverRuntime" => "DeliverRuntime", "Deliver" => "Deliver", "PreviewReconfigure" => "PreviewReconfigure", "MaterializeApplicationConfiguration" => "MaterializeApplicationConfiguration", "MaterializeConfiguration" => "MaterializeConfiguration", _ => "" };
            var explicitDirect = accessor.HttpContext is null && DirectPhase.Value == Phase;
            if (methodName.Length == 0 || !explicitDirect && accessor.HttpContext?.Request.Path.Value?.EndsWith("/" + methodName, StringComparison.Ordinal) != true)
            {
                var type = new StackTrace(false).GetFrames().Select(frame => frame.GetMethod()?.DeclaringType)
                    .FirstOrDefault(candidate => candidate?.Namespace == "Haby.Persistence.PostgreSql");
                outside.TryAdd(eventData.CommandId, type is null ? "async-boundary" : type.DeclaringType is { } enclosing ? enclosing.Name + "." + type.Name : type.Name);
                return;
            }
            commands.TryAdd(eventData.CommandId, Phase);
            if (WaitFinalizationGeneration is not null && Phase == "Wait" && command.Transaction is { } sample &&
                Regex.IsMatch(command.CommandText, @"(?im)^\s*UPDATE\s+generation_observation_records\b"))
                sampleTransactions.TryAdd(sample, 0);
            if (WaitFinalizationGeneration is { } finalizationGeneration && Phase == "Wait" &&
                command.Transaction is { } closureTransaction && (sampleTransactions.ContainsKey(closureTransaction) ||
                    waitFinalizationStage is UpdateCompletionStage.ClosureSource or UpdateCompletionStage.CaptureSubmitted))
            {
                if (waitFinalizationStage == UpdateCompletionStage.ClosureSource) waitClosureTransactions.TryAdd(closureTransaction, 0);
                if (Regex.IsMatch(command.CommandText, @"\bFROM\s+application_deployment_generations\b") &&
                    Regex.IsMatch(command.CommandText, @"\bJOIN\s+application_deployments\b") &&
                    Regex.IsMatch(command.CommandText, @"\bJOIN\s+deployment_plans\b") &&
                    Regex.IsMatch(command.CommandText, @"\bJOIN\s+deployment_plan_commits\b") &&
                    command.Parameters.Cast<DbParameter>().Any(parameter => parameter.Value is long generation && generation == finalizationGeneration) &&
                    new StackTrace(false).GetFrames().Any(frame => IsCaller(frame.GetMethod(), typeof(InternalGenerationAuthority), "RequireCoreAsync")))
                {
                    if (sampleTransactions.ContainsKey(closureTransaction)) sampleSourceReads.TryAdd(eventData.CommandId, 0);
                    else waitClosureSourceQueries.TryAdd(eventData.CommandId, waitFinalizationStage);
                }
            }
            if (WaitFinalizationGeneration is not null && Phase == "Wait" && waitFinalizationStage == UpdateCompletionStage.ObsoleteProgress)
                obsoleteReads.TryAdd(eventData.CommandId, 0);
            if (MeasureRetirement && Phase == "Wait" && command.Transaction is { } retirementTransaction)
            {
                retirementCommands.TryAdd(eventData.CommandId, retirementTransaction);
                if (Regex.IsMatch(command.CommandText, @"(?im)^\s*UPDATE\s+runtime_configuration_permissions\b"))
                    retirementPermissionWrites.TryAdd(retirementTransaction, 0);
                if (Regex.IsMatch(command.CommandText, @"(?im)^\s*INSERT\s+INTO\s+runtime_publication_receipts\b"))
                    retirementReceiptWrites.TryAdd(retirementTransaction, 0);
            }
            if (publishingAppliedMembers && Phase == "Wait" &&
                Regex.IsMatch(command.CommandText, @"\bdurable_action_intents\b") &&
                Regex.IsMatch(command.CommandText, @"\bdurable_create_operation_attempts\b") &&
                Regex.IsMatch(command.CommandText, @"\boperation_outputs\b") &&
                Regex.IsMatch(command.CommandText, @"\bdurable_operation_observations\b"))
                completionTerminalCommands.TryAdd(eventData.CommandId, 0);
            if (MeasureRows)
            {
                var kind = Regex.IsMatch(command.CommandText, @"(?im)^\s*(INSERT\s+INTO|UPDATE\s+|DELETE\s+FROM)\b") ? "dml" :
                    Regex.IsMatch(command.CommandText, @"^\s*SELECT\b", RegexOptions.IgnoreCase) ? "select" : "other";
                rowClasses.TryAdd(eventData.CommandId, kind);
                if (kind == "select" && Regex.IsMatch(command.CommandText, @"\bFOR\s+(?:(?:NO\s+KEY\s+)?UPDATE|(?:KEY\s+)?SHARE)\b", RegexOptions.IgnoreCase))
                    lockSelections.TryAdd(eventData.CommandId,
                        IsImmutableResourceLock(command.CommandText)
                            ? "immutable-resource" : "other");
            }
            if (IsCurrentExportHeads(command)) currentExportHeadCommands.TryAdd(eventData.CommandId, 0);
            if (IsCurrentAppliedPlanLinks(command)) currentAppliedPlanQueries.TryAdd(eventData.CommandId, 0);
            if (IsDirectCorrectiveCheckpoint(command)) directCorrectiveCheckpointCommands.TryAdd(eventData.CommandId, 0);
            if (IsDirectHandoffSubmission(command)) directHandoffSubmissionCommands.TryAdd(eventData.CommandId, 0);
            if (Classify(command) is not { } family) return;
            var tables = HistoryTables.Where(table => Regex.IsMatch(command.CommandText, $@"\b(?:FROM|JOIN)\s+{table}\b")).ToArray();
            // Fixed schema classifications and source method names only. Never log query text,
            // argument names/values, actual identifiers or detailed exception content.
            var method = new StackTrace(false).GetFrames().Select(frame => frame.GetMethod()?.DeclaringType)
                .FirstOrDefault(type => type?.Namespace == "Haby.Persistence.PostgreSql");
            var source = method is null ? "async-boundary" : method.DeclaringType is { } parent ? parent.Name + "." + method.Name : method.Name;
            var parameterClass = command.Parameters.Cast<DbParameter>().Where(parameter => parameter.Value is long generation && generation < MinimumGeneration)
                .Select(parameter => parameter.ParameterName.ToLowerInvariant() switch
                {
                    var name when name.Contains("baseline", StringComparison.Ordinal) => "baseline",
                    var name when name.Contains("origin", StringComparison.Ordinal) => "origin",
                    var name when name.Contains("source", StringComparison.Ordinal) => "source",
                    var name when name.Contains("generation", StringComparison.Ordinal) => "generation",
                    _ => "other"
                }).Distinct().Order(StringComparer.Ordinal);
            violations.TryAdd(eventData.CommandId, Phase + "/" + family + "/" + string.Join("+", tables) + "/" + source + "/" + string.Join("+", parameterClass));
        }

        public override InterceptionResult<DbDataReader> ReaderExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
        { Observe(command, eventData); return result; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        { Observe(command, eventData); return ValueTask.FromResult(result); }
        public override InterceptionResult<int> NonQueryExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<int> result)
        { Observe(command, eventData); return result; }
        public override ValueTask<InterceptionResult<int>> NonQueryExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        { Observe(command, eventData); return ValueTask.FromResult(result); }
        public override InterceptionResult<object> ScalarExecuting(DbCommand command, CommandEventData eventData, InterceptionResult<object> result)
        { Observe(command, eventData); return result; }
        public override ValueTask<InterceptionResult<object>> ScalarExecutingAsync(DbCommand command, CommandEventData eventData, InterceptionResult<object> result, CancellationToken cancellationToken = default)
        { Observe(command, eventData); return ValueTask.FromResult(result); }

        public override DbDataReader ReaderExecuted(DbCommand command, CommandExecutedEventData eventData, DbDataReader result)
        { MeasureReader(command, eventData, result); return result; }
        public override int NonQueryExecuted(DbCommand command, CommandExecutedEventData eventData, int result)
        { MeasureAffected(eventData, result); return result; }
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        { MeasureAffected(eventData, result); return ValueTask.FromResult(result); }
        public override InterceptionResult DataReaderClosing(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        { MeasureClosing(eventData); return result; }
        public override ValueTask<InterceptionResult> DataReaderClosingAsync(DbCommand command, DataReaderClosingEventData eventData, InterceptionResult result)
        { MeasureClosing(eventData); return ValueTask.FromResult(result); }
        public override ValueTask<DbDataReader> ReaderExecutedAsync(DbCommand command, CommandExecutedEventData eventData, DbDataReader result,
            CancellationToken cancellationToken = default)
        {
            MeasureReader(command, eventData, result);
            if (eventData.CommandSource == CommandSource.FromSqlQuery &&
                Regex.IsMatch(Regex.Replace(command.CommandText.Trim(), @"\s+", " "),
                    @"^SELECT p\.id AS ""Value"" FROM deployment_plans p WHERE p\.expires_at <= @\w+ AND p\.expires_at <= statement_timestamp\(\) AND NOT EXISTS \(SELECT 1 FROM deployment_plan_commits c WHERE c\.plan_id = p\.id\) ORDER BY p\.expires_at, p\.id LIMIT @\w+ FOR UPDATE OF p SKIP LOCKED$"))
                initialExpiry.TrySetResult(!result.HasRows);
            return ValueTask.FromResult(result);
        }

        internal static void VerifyDetector()
        {
            var old = Guid.NewGuid();
            var probe = new SupersededGenerationReads { MinimumGeneration = 2, SupersededIds = [old] };
            Check("SELECT * FROM application_deployment_generations AS g WHERE g.generation = @generation", 1L, "historical-generation");
            Check("SELECT * FROM application_deployment_generations AS g WHERE g.generation < @generation", 2L, "historical-generation");
            Check("SELECT * FROM application_deployments AS d JOIN application_deployment_generations AS g ON g.generation = d.applied_generation", 2L, null);
            Check("SELECT * FROM application_deployment_generations AS g WHERE g.generation = ANY (@generation)", new long[] {1, 2}, "historical-generation-set");
            Check("SELECT * FROM generation_stage_checkpoints AS c WHERE c.id = @generation", old, "superseded-id");
            Check("SELECT * FROM deployment_plan_commits AS c WHERE c.plan_id = @generation", old, "superseded-id");
            Check("SELECT * FROM deployment_plans AS p WHERE p.id = @generation", old, "superseded-id");
            Check("SELECT deployment_id FROM application_deployment_generations WHERE deployment_id = @generation FOR SHARE", Guid.NewGuid(), "unbounded-history-shape");
            Check("SELECT * FROM application_deployment_generations AS g WHERE g.generation = @generation", 2L, null);
            Check("SELECT * FROM operation_outputs AS o WHERE o.generation = @generation", 1L, null);
            Check("SELECT id FROM deployment_plans WHERE id = @generation FOR UPDATE", Guid.NewGuid(), null);
            Check("SELECT * FROM application_deployment_generations AS g WHERE g.generation = ANY (@generation)", new long[] {2, 3}, null);
            Check("""SELECT p.id AS "Value" FROM deployment_plans p WHERE p.expires_at <= @generation AND p.expires_at <= statement_timestamp() AND NOT EXISTS (SELECT 1 FROM deployment_plan_commits c WHERE c.plan_id = p.id) ORDER BY p.expires_at, p.id LIMIT @limit FOR UPDATE OF p SKIP LOCKED""", 2L, null);
            const string currentHeads = "SELECT generation.* FROM application_deployment_generations generation JOIN application_deployments deployment ON deployment.id = generation.deployment_id WHERE deployment.environment_record_id = @generation AND generation.environment_record_id = @generation AND generation.application_record_id = deployment.application_record_id AND generation.generation IN (deployment.desired_generation, deployment.applied_generation) AND jsonb_exists(generation.configuration_json::jsonb, 'exportSources')";
            Check(currentHeads, Guid.NewGuid(), null);
            Check("SELECT a.generation FROM ( " + currentHeads + " ) AS a", Guid.NewGuid(), null);
            Check(currentHeads + " OR true", Guid.NewGuid(), "unbounded-history-shape");
            Check(currentHeads.Replace("AND generation.application_record_id = deployment.application_record_id ", ""), Guid.NewGuid(), "unbounded-history-shape");
            Check(currentHeads.Replace("deployment.applied_generation)", "deployment.applied_generation, 1)"), Guid.NewGuid(), "unbounded-history-shape");
            const string planLinks = "SELECT g.deployment_id, g.generation, p.id, c.plan_id FROM application_deployments AS d INNER JOIN application_deployment_generations AS g ON d.id = g.deployment_id INNER JOIN deployment_plans AS p ON g.plan_id = p.id INNER JOIN deployment_plan_commits AS c ON p.id = c.plan_id WHERE d.id = ANY (@generation) AND g.generation = d.applied_generation AND g.application_record_id = d.application_record_id AND g.environment_record_id = d.environment_record_id AND g.presence = 'Present'";
            Check(planLinks, new[] { Guid.NewGuid() }, null);
            Check("SELECT p.id FROM deployment_plans AS p UNION " + planLinks, new[] { Guid.NewGuid() }, "unbounded-plan-shape");
            Check(planLinks, new[] { Guid.Empty }, "unbounded-plan-shape");
            Check(planLinks + " OR true", new[] { Guid.NewGuid() }, "unbounded-plan-shape");
            Check(planLinks.Replace(" AND g.environment_record_id = d.environment_record_id", ""), new[] { Guid.NewGuid() }, "unbounded-plan-shape");
            Check(planLinks.Replace("d.applied_generation", "d.desired_generation"), new[] { Guid.NewGuid() }, "unbounded-plan-shape");
            Check(planLinks.Replace("g.plan_id = p.id", "g.deployment_id = p.id"), new[] { Guid.NewGuid() }, "unbounded-plan-shape");
            Check(planLinks, new[] { 1L }, "historical-generation-set");
            probe.SupersededGenerations.Add(3);
            Check("SELECT * FROM application_deployment_generations AS g WHERE g.generation = @generation", 3L, "historical-generation");
            Check("SELECT * FROM application_deployment_generations AS g WHERE g.generation = ANY (@generation)", new long[] { 2, 3 }, "historical-generation-set");
            Check("SELECT * FROM application_deployment_generations AS g WHERE g.generation = @generation", 2L, null);
            probe.SupersededGenerations.Clear();
            probe.DirectCorrectiveCheckpoint = old;
            const string directCheckpoint = "SELECT c.id, c.evidence_json FROM generation_stage_checkpoints AS c WHERE c.id = @generation";
            Check(directCheckpoint, old, null);
            Check(directCheckpoint + " LIMIT 2", old, null);
            Check(directCheckpoint + " LIMIT 20", old, "superseded-id");
            Check(directCheckpoint + " OR true LIMIT 2", old, "superseded-id");
            Check(directCheckpoint.Replace("c.id =", "c.deployment_id =") + " LIMIT 2", old, "superseded-id");
            Check(directCheckpoint + " OR true", old, "superseded-id");
            Check(directCheckpoint.Replace("c.id =", "c.deployment_id ="), old, "superseded-id");
            Check(directCheckpoint.Replace("generation_stage_checkpoints", "deployment_plans"), old, "superseded-id");
            // Same closed exact-ID shape, separately selected accepted Submitted checkpoint.
            probe.DirectCorrectiveCheckpoint = null;
            probe.DirectHandoffSubmission = old;
            Check(directCheckpoint, old, null);
            Check(directCheckpoint + " LIMIT 2", old, null);
            Check(directCheckpoint + " LIMIT 20", old, "superseded-id");
            Check(directCheckpoint + " OR true", old, "superseded-id");
            Check(directCheckpoint.Replace("c.id =", "c.deployment_id ="), old, "superseded-id");
            Check(directCheckpoint.Replace("generation_stage_checkpoints", "deployment_plans"), old, "superseded-id");

            void Check(string sql, object value, string? expected)
            {
                using var command = new NpgsqlCommand(sql);
                command.Parameters.AddWithValue("generation", value);
                Assert.Equal(expected, probe.Classify(command));
            }
        }
    }
}