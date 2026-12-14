using System.Text.Json.Nodes;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Operator.Composition.Sample;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task Public_mixed_adoption_verifies_one_pair_and_atomically_marks_each_new_effect()
    {
        JsonNode? envelope = null;
        await Assert.ThrowsAsync<AdoptionPreviewFinished>(() => InternalScenarioAsync(initialOnly: true, twoComponents: true,
            configureManifest: value => envelope = value.DeepClone(), acceptGeneration: async (services, _, _) =>
            {
                var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                string connection;
                await using (var setup = await contexts.CreateDbContextAsync()) connection = setup.Database.GetConnectionString()!;
                var effects = new List<string>();
                var boundary = new SubmitBoundaryProbe();
                var fixture = new AdoptionPreviewReader { ExpectedResources = 3 };
                await using var host = OperatorHostApplication.BuildComposed(["--Haby:PostgreSql:ConnectionString=" + connection,
                    "--Haby:Port=0", "--Haby:Tls:Enabled=false"], (registrations, _) =>
                {
                    ReferenceAdapter.Register(registrations);
                    registrations.AddSingleton<IResourceManagementCapability, AdoptionFixtureManagement>();
                    registrations.RemoveAll<IInternalActionHandler>();
                    registrations.AddSingleton<IInternalActionHandler>(fixture);
                    registrations.AddSingleton<IInternalActionHandler>(new ConfirmingAdoptionService(effects, boundary));
                    registrations.AddSingleton<IInternalActionHandler>(new AdoptionJournalEffect("service-account", effects));
                    registrations.AddSingleton<IInternalActionHandler>(new AdoptionJournalTarget(effects));
                    registrations.AddSingleton<IPostgreSqlImportFaultHooks>(boundary);
                    registrations.AddSingleton<InternalDurableActions>(provider => new(
                        provider.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), provider.GetServices<IInternalActionHandler>(),
                        provider.GetServices<IProviderConfigurationCodec>(), provider.GetServices<IExternalOperationOutputContract>(),
                        provider.GetRequiredService<DurableActionAdmission>(), provider.GetRequiredService<DurableOperationSerialization>(),
                        provider.GetRequiredService<TimeProvider>(), boundary.Interrupt, provider.GetRequiredService<InternalWorkloadConfiguration>(),
                        reuseVerifiers: provider.GetServices<IDurableResourceReuseVerifier>()));
                });
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                await WithMixedDatabasePairAsync(connection, async (database, login, material, control) =>
                {
                    var plan = await PrepareMixedAdoptionPlanAsync(client, envelope!, connection, database, login, material, workloadCount: 2);
                    var accepted = await client.CommitPlanAsync(plan);
                    Assert.Equal(CommitStatus.Committed, accepted.Status);
                    var target = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
                    Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(target)).Status);
                    await AssertDistinctSubmitObservationGroupsAsync(host.Services, Guid.Parse(target.DeploymentId), target.Generation);
                    target.AdoptionManagerHandoff = true;
                    boundary.Armed = true;
                    var interrupted = await client.SubmitGenerationAsync(target);
                    boundary.Armed = false;
                    Assert.True(boundary.MarkerReached);
                    Assert.Equal("stopped", interrupted.Outcome);
                    Assert.Empty(effects);
                    var deployment = Guid.Parse(target.DeploymentId);
                    await using (var afterRollback = await contexts.CreateDbContextAsync())
                    {
                        Assert.False(await afterRollback.ActionIntents.AsNoTracking().AnyAsync(row =>
                            row.DeploymentId == deployment && row.Generation == target.Generation));
                        Assert.False(await afterRollback.DurableOperationAttempts.AsNoTracking().AnyAsync(row =>
                            row.DeploymentId == deployment && row.Generation == target.Generation && row.OperationId.StartsWith("effect-")));
                    }
                    boundary.LoseWorkerServiceResponse = true;
                    var blocked = await client.SubmitGenerationAsync(target);
                    Assert.Equal("stopped", blocked.Outcome);
                    Assert.Equal(new[] { "execute:service", "execute:service" }, effects);
                    await using (var beforeDependencies = await contexts.CreateDbContextAsync())
                    {
                        var intents = await beforeDependencies.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == deployment &&
                            row.Generation == target.Generation).ToArrayAsync();
                        Assert.Equal(2, intents.Length);
                        Assert.All(intents, row => Assert.Equal("fixture.adopt-service/v1", row.ActionContract));
                    }
                    var beforeSubmit = boundary.Observations;
                    boundary.AfterObservation = async () => await ExecuteMixedFixtureSqlAsync(control,
                        $"ALTER ROLE {login} PASSWORD 'synthetic-drift-after-submit-observation'");
                    try
                    {
                        var submitted = await client.SubmitGenerationAsync(target);
                        Assert.Equal("submitted", submitted.Outcome);
                        Assert.NotEmpty(submitted.Progress.SubmittedId);
                        Assert.Equal(1, boundary.Observations - beforeSubmit);
                        Assert.False(submitted.Progress.HasAppliedGeneration);
                        var denied = await Wait("adoption-submit-drift");
                        Assert.False(denied.CurrentApplied);
                        await using var unavailable = await contexts.CreateDbContextAsync();
                        Assert.Null(await unavailable.ApplicationDeployments.AsNoTracking().Where(row => row.Id == deployment)
                            .Select(row => row.AppliedGeneration).SingleAsync());
                    }
                    finally { await ExecuteMixedFixtureSqlAsync(control, $"ALTER ROLE {login} PASSWORD '{material}'"); }
                    var ready = await Wait("adoption-submit-ready");
                    Assert.True(ready.CurrentReady && ready.CurrentApplied && ready.RetirementCompleted);
                    Assert.Equal(new[] { "execute:service", "execute:service", "observe:service",
                        "execute:service-account", "execute:service-account", "execute:target", "execute:target" }, effects);
                    await using var verify = await contexts.CreateDbContextAsync();
                    Assert.Equal(target.Generation, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == deployment)).AppliedGeneration);

                    async Task<GenerationReadinessReply> Wait(string requestId) => await client.WaitGenerationAsync(new()
                    {
                        DeploymentId = target.DeploymentId, Generation = target.Generation, RequestId = requestId,
                        Settings = new() { MaximumRounds = 1 }
                    });
                });
                throw new AdoptionPreviewFinished();
            }));
    }

    private static async Task AssertDistinctSubmitObservationGroupsAsync(IServiceProvider services, Guid deployment, long generation)
    {
        await using var db = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var capture = await PostgreSqlReuseVerificationScopes.ReadAsync(db, deployment, generation, null,
            services.GetRequiredService<DurableActionAdmission>(), services.GetServices<IExternalOperationOutputContract>().ToArray(),
            services.GetServices<IProviderConfigurationCodec>().ToArray(), CancellationToken.None, validateMaterial: true,
            internalResourceStage: true);
        Assert.NotNull(capture);
        var original = Assert.Single(capture.Originals.Select(item => item.Receipt).DistinctBy(item => item.Id));
        Assert.Equal(2, capture.Originals.Count);
        var differentGeneration = DeploymentGeneration.Create(generation + 1);
        var second = original with
        {
            Id = Guid.NewGuid(),
            Operations = original.Operations.Select(operation => operation with
            {
                Key = operation.Key with { Generation = differentGeneration }
            }).ToArray()
        };
        var firstMember = capture.Originals[0];
        var verifier = new GroupObservationProbe(firstMember.Accepted.Node.Action.Admission);
        var differentOrigin = capture.Originals.Select(item => item with
        {
            Key = item.Key with { Generation = differentGeneration },
            Receipt = second
        }).ToArray();
        Assert.Equal(ResourceReuseValidationStatus.Confirmed, await WorkloadSubmitInvocation.ObserveGroupsAsync(
            [.. capture.Originals, .. differentOrigin], [verifier], CancellationToken.None));
        Assert.Equal(new[] { original.Id, second.Id }, verifier.Observed);
        verifier.Observed.Clear();
        var foreign = firstMember with { Key = firstMember.Key with { Generation = differentGeneration } };
        Assert.Equal(ResourceReuseValidationStatus.InputUnavailable, await WorkloadSubmitInvocation.ObserveGroupsAsync(
            [foreign, .. capture.Originals.Skip(1)], [verifier], CancellationToken.None));
        Assert.Empty(verifier.Observed);
    }

    private sealed class GroupObservationProbe(DurableActionAdmissionKey key) : IDurableResourceReuseVerifier
    {
        public DurableActionAdmissionKey Key => key;
        public List<Guid> Observed { get; } = [];
        public bool Supports(DurableActionAdmissionKey admission) => true;
        public ValueTask<ResourceReuseValidationStatus> VerifyAsync(AcceptedOperation original, ResourceObservationReceipt receipt,
            CancellationToken cancellationToken) => throw new InvalidOperationException("The whole exact group must be observed together.");
        public ValueTask<ResourceReuseValidationStatus> VerifyGroupAsync(IReadOnlyList<AcceptedOperation> members,
            ResourceObservationReceipt receipt, CancellationToken cancellationToken)
        {
            Assert.Equal(2, members.Count);
            Observed.Add(receipt.Id);
            return ValueTask.FromResult(ResourceReuseValidationStatus.Confirmed);
        }
    }

    private sealed class ConfirmingAdoptionService(List<string> effects, SubmitBoundaryProbe boundary) : AdoptionJournalEffect("service", effects)
    {
        public override async ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token)
        {
            var uncertain = await base.ExecuteAsync(context, payload, token);
            return boundary.LoseWorkerServiceResponse && context.Subject is ProviderInput.Workload { Component.Value: "worker" }
                ? uncertain : new(InternalActionOutcome.Confirmed, "fixture-confirmed", "confirmed:" + payload);
        }
    }

    private sealed class SubmitBoundaryProbe : IPostgreSqlImportFaultHooks
    {
        internal bool Armed { get; set; }
        internal bool LoseWorkerServiceResponse { get; set; }
        internal bool MarkerReached { get; private set; }
        internal int Observations { get; private set; }
        internal Func<Task>? AfterObservation { get; set; }

        public async ValueTask AfterReuseVerificationAsync(CancellationToken token)
        {
            Observations++;
            var change = AfterObservation;
            AfterObservation = null;
            if (change is not null) await change();
        }

        internal void Interrupt(InternalActionFault boundary)
        {
            if (!Armed || boundary != InternalActionFault.BeforeMarkerCommit) return;
            MarkerReached = true;
            throw new InvalidDataException("Test interruption at the uncommitted Workload dispatch marker.");
        }
    }
}
