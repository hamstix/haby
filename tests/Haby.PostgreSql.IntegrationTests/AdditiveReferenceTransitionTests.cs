using System.Text;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.EntityFrameworkCore;
using Haby.Persistence.PostgreSql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ResourceReferenceKernelTests
{
    [Fact]
    public async Task Applied_import_retains_server_acquisition_when_new_Reference_is_added()
    {
        var (connection, boundary, baseline, revision, secondProvider) = await AdditiveTransitionAsync("two-added");
        await using var services = Services(connection, boundary);
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var planned = await planner.CreateDirectPlanAsync(baseline.Environment, revision,
            new DeploymentPrecondition.ExpectedGeneration(baseline.Commit.Generation), "tester", [], default,
            requestedAcquisitions: new([new(ManifestLocalId.Create("added"), ResourceAcquisitionMode.Reference, Payload("added-service")),
                new(ManifestLocalId.Create("peer"), ResourceAcquisitionMode.Reference, Payload("peer-service"))]),
            mode: DeploymentAdmissionMode.ResourceOnly);
        Assert.Equal(DurablePlanStatus.Planned, planned.Status);
        var plan = planned.Plan!;
        Assert.Equal(baseline.Plan.Inputs.Acquisitions.Resource(Referenced), plan.Inputs.Acquisitions.Resource(Referenced));
        Assert.Equal(3, plan.Inputs.Acquisitions.Resources.Count);
        Assert.Equal(baseline.Plan.Inputs.Providers.Resource(Referenced), plan.Inputs.Providers.Resource(Referenced));
        Assert.Equal(secondProvider, plan.Inputs.Providers.Resource(ManifestLocalId.Create("added")).Instance);
        Assert.Equal(Referenced, Assert.Single(plan.Graph.ReusedResources).Resource);
        Assert.All(plan.Graph.Nodes, x => Assert.Contains(x.ResourceId.Value, new[] { "added", "peer" }));
        Assert.Equal(DurablePlanCurrentStatus.Current, await planner.CheckPlanAsync(plan.Id, default));
        var commit = Assert.IsType<DurableCommitResult.Committed>(await ((PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>())
            .CommitDirectPlanAsync(plan.Id, "tester", default)).Commit;
        await using (var before = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            Assert.Equal(1, (await before.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        await using var restart = Services(connection, boundary);
        var completed = await restart.GetRequiredService<DurableGenerationRunner>().RunAsync(commit.DeploymentId, commit.Generation, default);
        Assert.Null(completed.StopOutcome);
        Assert.Equal(2, completed.Progress!.AppliedGeneration);
        Assert.Null((await restart.GetRequiredService<DurableGenerationRunner>().RunAsync(commit.DeploymentId, commit.Generation, default)).StopOutcome);
        Assert.Equal(3, boundary.Observations);
        var acceptedGroup = (await restart.GetRequiredService<IResourceObservationAcceptance>().FindAsync(
            new(commit.DeploymentId, commit.Generation, OperationId.Create("added-first")), default))!;
        var exactReplay = new ResourceObservationAcceptance(acceptedGroup.Operations, [],
            [new(secondProvider, baseline.Environment, revision.ApplicationRecordId, ManifestLocalId.Create("added"), "test.service", "added-service")], acceptedGroup.Evidence);
        var checks = boundary.ReuseChecks;
        boundary.ReuseDrift = true;
        Assert.Equal(ResourceObservationAcceptanceStatus.Existing, (await restart.GetRequiredService<IResourceObservationAcceptance>()
            .CompleteAsync(exactReplay, DateTimeOffset.UtcNow, default)).Status);
        Assert.Equal(checks, boundary.ReuseChecks);
        boundary.ReuseDrift = false;
        var followupEnvelope = JsonNode.Parse("""
            {"applicationVersion":"v3","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"reference-app"},"spec":{"resources":{"referenced":{"type":"test.capability/v1","providerRef":"sample.primary","properties":{}},"added":{"type":"test.capability/v1","providerRef":"sample.secondary","properties":{}},"peer":{"type":"test.capability/v1","providerRef":"sample.secondary","properties":{}}}}}}
            """u8)!;
        var followup = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
            restart.GetRequiredService<IManifestImportStore>(), new([new(Type, "{\"type\":\"object\",\"additionalProperties\":false}")], [], [], []), TimeProvider.System)
            .ExecuteAsync(Encoding.UTF8.GetBytes(followupEnvelope.ToJsonString()), "tester")).ManifestRevisionRef;
        var nextPlanner = restart.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var nextPlan = (await nextPlanner.CreateDirectPlanAsync(baseline.Environment, followup,
            new DeploymentPrecondition.ExpectedGeneration(commit.Generation), "tester", [], default,
            mode: DeploymentAdmissionMode.ResourceOnly)).Plan!;
        Assert.Empty(nextPlan.Graph.Nodes);
        Assert.Equal(3, nextPlan.Graph.ReusedResources.Count);
        var nextCommit = Assert.IsType<DurableCommitResult.Committed>(await ((PostgreSqlDurableDesiredStateCommitter)restart.GetRequiredService<IDurableDesiredStateCommitter>())
            .CommitDirectPlanAsync(nextPlan.Id, "tester", default)).Commit;
        var nextRun = await restart.GetRequiredService<DurableGenerationRunner>().RunAsync(nextCommit.DeploymentId, nextCommit.Generation, default);
        Assert.Null(nextRun.StopOutcome);
        Assert.Equal(3, nextRun.Progress!.AppliedGeneration);
        Assert.Equal(3, boundary.Observations);
        await using var verify = await restart.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var retained = await verify.ResourceManagement.AsNoTracking().SingleAsync(x => x.Resource == Referenced.Value);
        Assert.Equal(ResourceOrigin.Referenced, retained.Origin);
        Assert.Equal(ResourceLifecycleAuthority.ConsumptionOnly, retained.Authority);
        Assert.Equal(1, retained.SourceGeneration);
        var checksBeforeAuthorityDrift = boundary.ReuseChecks;
        await DurableDeploymentPlanningTests.CorruptImmutableAsync(connection, commit, db =>
            db.ResourceManagementHeads.Where(row => row.Resource == "added").ExecuteDeleteAsync());
        Assert.Equal(ResourceObservationAcceptanceStatus.Existing, (await restart.GetRequiredService<IResourceObservationAcceptance>()
            .CompleteAsync(exactReplay, DateTimeOffset.UtcNow, default)).Status);
        Assert.Equal(checksBeforeAuthorityDrift, boundary.ReuseChecks);
    }
    private async Task<(string Connection, Boundary Boundary, Prepared Baseline, ManifestRevisionRef Revision, ProviderInstanceId AddedProvider)> AdditiveTransitionAsync(string? fault = null)
    {
        var connection = await CreateDatabaseAsync("additive_reference_");
        var boundary = new Boundary();
        var baseline = await PrepareAsync(connection, boundary, mixed: false, preparedSingle: true);
        await using (var apply = Services(connection, boundary))
        {
            Assert.Equal(DurableExecutionOutcome.Succeeded, (await apply.GetRequiredService<IDurableOperationExecutor>()
                .ExecuteAsync(Operation(baseline, "referenced-verify"), default)).Outcome);
            var baselineCompleted = await apply.GetRequiredService<DurableGenerationRunner>().RunAsync(baseline.Commit.DeploymentId, baseline.Commit.Generation, default);
            Assert.Equal(1, baselineCompleted.Progress!.AppliedGeneration);
        }
        await using var services = Services(connection, boundary);
        var configurations = services.GetRequiredService<IProviderConfigurationStore>();
        var configuration = new SampleConfiguration("verified-test-service", "sample.impl/v1");
        var secondProvider = await configurations.CreateInstanceAsync(baseline.Environment, configuration, default);
        await configurations.AddRevisionAsync(baseline.Environment, secondProvider, ProviderConfigurationRevisionNumber.Create(1), configuration, default);
        await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(baseline.Environment, ProviderAlias.Create("sample.secondary"), null,
            new(secondProvider, ProviderConfigurationRevisionNumber.Create(1)), "tester", default);
        var envelope = JsonNode.Parse("""
            {"applicationVersion":"v2","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"reference-app"},"spec":{"resources":{"referenced":{"type":"test.capability/v1","providerRef":"sample.primary","properties":{}},"added":{"type":"test.capability/v1","providerRef":"sample.secondary","properties":{}}}}}}
            """u8)!;
        var resources = envelope["manifest"]!["spec"]!["resources"]!.AsObject();
        if (fault == "two-added") resources["peer"] = JsonNode.Parse("""{"type":"test.capability/v1","providerRef":"sample.secondary","properties":{}}"""u8);
        if (fault == "changed-provider") resources["referenced"]!["providerRef"] = "sample.secondary";
        if (fault == "changed-lifecycle") resources["referenced"]!["lifecycle"] = JsonNode.Parse("""{"deletionPolicy":"orphan"}"""u8);
        if (fault == "removed") resources.Remove("referenced");
        if (fault == "renamed") { var renamed = resources["referenced"]!.DeepClone(); resources.Remove("referenced"); resources["renamed"] = renamed; }
        var revision = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
            services.GetRequiredService<IManifestImportStore>(), new([new(Type, "{\"type\":\"object\",\"additionalProperties\":false}")], [], [], []), TimeProvider.System)
            .ExecuteAsync(Encoding.UTF8.GetBytes(envelope.ToJsonString()), "tester")).ManifestRevisionRef;
        return (connection, boundary, baseline, revision, secondProvider);
    }

    [Theory]
    [InlineData("existing-input")]
    [InlineData("missing-capability")]
    [InlineData("baseline-race")]
    [InlineData("alias-race")]
    public async Task Additive_Reference_refuses_untrusted_existing_inputs_missing_capability_and_stale_baseline(string fault)
    {
        var (connection, boundary, baseline, revision, secondProvider) = await AdditiveTransitionAsync();
        await using var services = Services(connection, boundary, referenceEvidence: fault != "missing-capability");
        var planner = services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
        var requests = new List<ResourceAcquisitionRequest> { new(ManifestLocalId.Create("added"), ResourceAcquisitionMode.Reference, Payload("added-service")) };
        if (fault == "existing-input") requests.Add(new(Referenced, ResourceAcquisitionMode.Reference, Payload("replacement-origin")));
        var result = await planner.CreateDirectPlanAsync(baseline.Environment, revision,
            new DeploymentPrecondition.ExpectedGeneration(baseline.Commit.Generation), "tester", [], default,
            requestedAcquisitions: new(requests), mode: DeploymentAdmissionMode.ResourceOnly);
        if (fault is "existing-input" or "missing-capability")
        {
            // Losing evidence also invalidates the previously accepted producer, before the new Reference is described.
            if (fault == "missing-capability")
            {
                Assert.NotNull(baseline.Plan.Inputs.Acquisitions.Resource(Referenced).GroupId);
                Assert.DoesNotContain(services.GetServices<IExternalOperationOutputContract>(),
                    contract => contract.Producer == Key(ResourceAcquisitionMode.Reference));
            }
            Assert.Equal(fault == "existing-input" ? DurablePlanStatus.UnsupportedShape : DurablePlanStatus.ProviderRevisionUnavailable, result.Status);
            Assert.Null(result.Plan);
            await using var catalog = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Equal(Guid.Parse(baseline.Commit.PlanId.ToString()), (await catalog.DurablePlans.AsNoTracking().SingleAsync()).Id);
            Assert.Equal(1, (await catalog.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
            var retained = await catalog.ResourceManagement.AsNoTracking().SingleAsync();
            Assert.Equal(Guid.Parse(baseline.Commit.DeploymentId.ToString()), retained.Deployment);
            Assert.Equal(1, retained.SourceGeneration);
            Assert.Equal(ResourceOrigin.Referenced, retained.Origin);
            Assert.Equal(ResourceLifecycleAuthority.ConsumptionOnly, retained.Authority);
        }
        else
        {
            Assert.Equal(DurablePlanStatus.Planned, result.Status);
            var plan = result.Plan!;
            if (fault == "alias-race")
            {
                await services.GetRequiredService<IProviderConfigurationStore>().AddRevisionAsync(baseline.Environment, secondProvider,
                    ProviderConfigurationRevisionNumber.Create(2), new SampleConfiguration("verified-test-service", "sample.impl/v1"), default);
                Assert.Equal(ProviderAliasChangeOutcome.Changed, (await services.GetRequiredService<IProviderAliasStore>().ChangeAsync(baseline.Environment, ProviderAlias.Create("sample.secondary"),
                    new(secondProvider, ProviderConfigurationRevisionNumber.Create(1)), new(secondProvider, ProviderConfigurationRevisionNumber.Create(2)), "tester", default)).Outcome);
            }
            else
            {
                var competingRevision = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(
                    services.GetRequiredService<IManifestImportStore>(), new([new(Type, "{\"type\":\"object\",\"additionalProperties\":false}")], [], [], []), TimeProvider.System)
                    .ExecuteAsync("""
                    {"applicationVersion":"v3","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"reference-app"},"spec":{"resources":{"referenced":{"type":"test.capability/v1","providerRef":"sample.primary","properties":{}}}}}}
                    """u8.ToArray(), "tester")).ManifestRevisionRef;
                var other = (await planner.CreateDirectPlanAsync(baseline.Environment, competingRevision,
                    new DeploymentPrecondition.ExpectedGeneration(baseline.Commit.Generation), "tester", [], default,
                    mode: DeploymentAdmissionMode.ResourceOnly)).Plan!;
                Assert.IsType<DurableCommitResult.Committed>(await ((PostgreSqlDurableDesiredStateCommitter)services
                    .GetRequiredService<IDurableDesiredStateCommitter>()).CommitDirectPlanAsync(other.Id, "tester", default));
            }
            Assert.Equal(DurablePlanCurrentStatus.PlanStale, await planner.CheckPlanAsync(plan.Id, default));
            var committed = await ((PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>())
                .CommitDirectPlanAsync(plan.Id, "tester", default);
            Assert.Equal(fault == "alias-race" ? PlanCommitStaleReason.FrozenInputsChanged : PlanCommitStaleReason.DeploymentPreconditionChanged,
                Assert.IsType<DurableCommitResult.PlanStale>(committed).Reason);
        }
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        Assert.Single(await verify.ResourceManagement.AsNoTracking().ToArrayAsync());
        Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
        Assert.Equal(1, boundary.Observations);
    }

    [Theory]
    [InlineData("changed-provider")]
    [InlineData("changed-lifecycle")]
    [InlineData("removed")]
    [InlineData("renamed")]
    public async Task Additive_Reference_intake_refuses_changed_removed_or_renamed_existing_Resources(string fault)
    {
        var (connection, boundary, baseline, revision, _) = await AdditiveTransitionAsync(fault);
        var requests = new List<ResourceAcquisitionRequest>
        {
            new(ManifestLocalId.Create("added"), ResourceAcquisitionMode.Reference, Payload("added-service"))
        };
        if (fault == "renamed")
            requests.Add(new(ManifestLocalId.Create("renamed"), ResourceAcquisitionMode.Reference, Payload("shared-service")));
        await using var services = Services(connection, boundary);
        var result = await services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>().CreateDirectPlanAsync(baseline.Environment,
            revision, new DeploymentPrecondition.ExpectedGeneration(baseline.Commit.Generation), "tester", [], default,
            requestedAcquisitions: new(requests),
            mode: DeploymentAdmissionMode.ResourceOnly);
        Assert.Equal(DurablePlanStatus.UnsupportedShape, result.Status);
        Assert.Null(result.Plan);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
        Assert.Equal(1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        Assert.Single(await verify.ResourceManagement.AsNoTracking().ToArrayAsync());
        Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
    }

    [Theory]
    [InlineData("operation-deployment")]
    [InlineData("operation-generation")]
    [InlineData("reservation-environment")]
    [InlineData("reservation-application")]
    public async Task Accepted_Reference_replay_refuses_modified_complete_owner_scope(string fault)
    {
        var connection = await CreateDatabaseAsync("reference_replay_scope_");
        var boundary = new Boundary();
        var item = await PrepareAsync(connection, boundary, mixed: false);
        await using var services = Services(connection, boundary);
        var acceptance = services.GetRequiredService<IResourceObservationAcceptance>();
        var request = await StageAsync(services, item, Referenced);
        Assert.True((await acceptance.CompleteAsync(request, DateTimeOffset.UtcNow, default)).IsSuccess);
        var modified = fault.StartsWith("operation", StringComparison.Ordinal)
            ? request with { Operations = request.Operations.Select((x, i) => i == 0 ? x : x with { Key = fault == "operation-deployment"
                ? x.Key with { DeploymentId = ApplicationDeploymentId.New() } : x.Key with { Generation = DeploymentGeneration.Create(2) } }).ToArray() }
            : request with { Reservations = request.Reservations.Select(x => fault == "reservation-environment"
                ? x with { EnvironmentRecordId = EnvironmentRecordId.New() } : x with { ApplicationRecordId = ApplicationRecordId.New() }).ToArray() };
        Assert.Equal(ResourceObservationAcceptanceStatus.InputUnavailable, (await acceptance.CompleteAsync(modified, DateTimeOffset.UtcNow, default)).Status);
        Assert.Equal(ResourceObservationAcceptanceStatus.Existing, (await acceptance.CompleteAsync(request, DateTimeOffset.UtcNow, default)).Status);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Single(await verify.ResourceObservationReceipts.AsNoTracking().ToArrayAsync());
        Assert.Equal(2, await verify.OperationOutputs.CountAsync());
    }

}
