using System.Text.Json;
using System.Text.Json.Nodes;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    [Fact]
    public async Task Public_adoption_plans_freeze_both_sources_and_refuse_commit_or_drift()
    {
        await Assert.ThrowsAsync<AdoptionPreviewFinished>(() => InternalScenarioAsync(initialOnly: true, acceptGeneration: async (services, environment, revision) =>
        {
            var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
            string connection;
            Guid provider;
            await using (var setup = await contexts.CreateDbContextAsync())
            {
                connection = setup.Database.GetConnectionString()!;
                provider = (await setup.ProviderInstances.AsNoTracking().SingleAsync()).Id;
            }
            var fixture = new AdoptionPreviewReader();
            await using var host = OperatorHostApplication.BuildComposed(["--Haby:PostgreSql:ConnectionString=" + connection,
                "--Haby:Port=0", "--Haby:Tls:Enabled=false"], (registrations, _) =>
                registrations.Replace(ServiceDescriptor.Singleton<IOperatorDeploymentAdmission>(sp => new PostgreSqlOperatorDeploymentAdmission(
                    sp.GetRequiredService<PostgreSqlDurableDeploymentPlanner>(), (PostgreSqlDurableDesiredStateCommitter)sp.GetRequiredService<IDurableDesiredStateCommitter>(),
                    sp.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), [fixture]))));
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
            using var channel = GrpcChannel.ForAddress(host.Urls.Single());
            var client = OperatorTestCredentials.Client(channel);
            foreach (var source in new[] { AdoptionSource.PreviousSource, AdoptionSource.HabyDelivery })
            {
                fixture.Uid = "original";
                var request = new CreateChangeSetRequest
                {
                    EnvironmentId = "initial",
                    Precondition = PlanningPrecondition.ExpectedAbsence,
                    Reference = new() { ApplicationRecordId = revision.ApplicationRecordId.ToString(), RevisionNumber = revision.RevisionNumber.Value },
                    Acquisitions = new() { WorkloadAdoption = new() { Source = source } }
                };
                var member = new AdoptionWorkloadRequest
                {
                    Component = "api", Workload = "main", ProviderInstanceId = provider.ToString(),
                    ProviderConfigurationRevision = 1, Scope = "test"
                };
                member.Objects.AddRange([new() { Role = "deployment", Action = AdoptionAction.Adopt }, new() { Role = "service", Action = AdoptionAction.Adopt },
                    new() { Role = "service-account", Action = AdoptionAction.Create }]);
                request.Acquisitions.WorkloadAdoption.Members.Add(member);
                var malformed = request.Clone();
                malformed.Acquisitions.WorkloadAdoption.Source = AdoptionSource.Unspecified;
                Assert.Equal(PlanningStatus.InvalidRequest, (await client.CreateChangeSetAsync(malformed)).Status);
                await OperatorHostIntegrationTests.AuthDenied(async () => await new ManifestOperator.ManifestOperatorClient(channel).CreateChangeSetAsync(request));
                var change = await client.CreateChangeSetAsync(request);
                Assert.Equal(PlanningStatus.Created, change.Status);
                var planned = await client.CreatePlanAsync(new() { ChangeSetId = change.ChangeSet.ChangeSetId });
                Assert.Equal(PlanningStatus.Planned, planned.Status);
                Assert.Equal(request.Reference, planned.Plan.Reference);
                var key = new PlanRequest { PlanId = planned.Plan.PlanId };
                var loaded = await client.GetPlanAsync(key);
                Assert.Equal(planned.Plan, loaded.Plan);
                Assert.Contains(source.ToString(), Assert.Single(loaded.Plan.WorkloadAdoption).Json, StringComparison.Ordinal);
                Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(key)).Status);
                var refused = await client.CommitDesiredStateAsync(new() { ChangeSetId = change.ChangeSet.ChangeSetId, PlanId = key.PlanId });
                Assert.Equal(CommitStatus.PlanInputUnavailable, refused.Status);
                fixture.Uid = "replacement";
                Assert.Equal(PlanningStatus.PlanStale, (await client.CheckPlanAsync(key)).Status);
            }
            await using var verify = await contexts.CreateDbContextAsync();
            Assert.Equal(2, await verify.DurablePlans.AsNoTracking().CountAsync());
            Assert.Empty(await verify.ChangeSetCommits.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.DeploymentGenerations.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.ActionIntents.AsNoTracking().ToArrayAsync());
            Assert.Empty(await verify.GenerationStageCheckpoints.AsNoTracking().ToArrayAsync());
            throw new AdoptionPreviewFinished();
        }));
    }

    private sealed class AdoptionPreviewFinished : Exception;

    private sealed class AdoptionPreviewReader : IInternalActionHandler, IInternalWorkloadAdoptionPlanner
    {
        internal string Uid { get; set; } = "original";
        public InternalActionContract Contract { get; } = new("kubernetes.workload/v1alpha1", KubernetesProviderConfigurationCodec.Kind,
            KubernetesProviderConfigurationCodec.Shape, KubernetesProviderConfigurationCodec.Implementation, InternalDeploymentAction.Create,
            "fixture.intent/v1", "fixture.result/v1");
        public bool ObservationRecovery => false;
        public ValueTask<DurableActionPayload> ObserveAdoptionAsync(InternalActionContext context, AdoptionConfigurationSource source,
            WorkloadAdoptionMember request, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            Assert.Empty(context.Inputs.Providers.Declaration.Spec.Resources);
            Assert.Equal("test", request.Scope);
            return ValueTask.FromResult(new DurableActionPayload("fixture.adoption/v1",
                new JsonObject { ["uid"] = Uid, ["source"] = source.ToString() }.ToJsonString()));
        }
        public string Prepare(InternalActionContext context) => throw new InvalidOperationException("Runtime path reached.");
        public bool Validate(InternalActionContext context, string payload) => throw new InvalidOperationException("Runtime path reached.");
        public bool ValidateReceipt(InternalActionContext context, string payload, string receipt, bool observation) => throw new InvalidOperationException("Runtime path reached.");
        public ValueTask<InternalActionResult> ExecuteAsync(InternalActionContext context, string payload, CancellationToken token) => throw new InvalidOperationException("Runtime path reached.");
        public ValueTask<InternalActionResult> ObserveAsync(InternalActionContext context, string payload, CancellationToken token) => throw new InvalidOperationException("Runtime path reached.");
    }
}
