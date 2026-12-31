using System.Text.Json;
using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Core;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Configuration.Contracts;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Haby.Tests;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    internal static async Task<(DeploymentReceipt Receipt, JsonObject Annotations)> StageRemovalAsync(
        ManifestCatalogDbContext catalog, WorkloadPlanAbsenceFixture kubernetes, RuntimeAccountReceipt account)
    {
        var retiringId = account.Intent.ManagedWorkload;
        var retiring = await catalog.OwnedObjects.AsNoTracking().SingleAsync(row => row.Role == "deployment" &&
            row.ManagedWorkloadId == retiringId);
        var priorIntent = await catalog.ActionIntents.AsNoTracking().SingleAsync(row =>
            row.ManagedIdentity == retiring.ManagedWorkloadId && row.OperationId == retiring.OperationId);
        var retiringDeploymentReceipt = DeploymentIntents.DecodeReceipt(retiring.Payload);
        var live = DeploymentObjects.Read(DeploymentObjects.Create(DeploymentIntents.Decode(priorIntent.Payload)));
        live["metadata"]!["uid"] = retiringDeploymentReceipt.Uid;
        live["metadata"]!["resourceVersion"] = "23";
        live["metadata"]!["generation"] = retiringDeploymentReceipt.KubernetesGeneration;
        kubernetes.RetiringDeployment = live;
        var priorAccount = account.Intent;
        var annotations = new JsonObject
        {
            [DeploymentIntents.OperationKey] = priorAccount.Operation.ToString("N"),
            [DeploymentIntents.GenerationKey] = priorAccount.Generation.ToString(System.Globalization.CultureInfo.InvariantCulture)
        };
        kubernetes.RetiringAccount = new JsonObject
        {
            ["apiVersion"] = "v1", ["kind"] = "ServiceAccount", ["automountServiceAccountToken"] = false,
            ["metadata"] = new JsonObject
            {
                ["namespace"] = priorAccount.Namespace, ["name"] = priorAccount.Name, ["uid"] = account.Uid,
                ["resourceVersion"] = "37", ["annotations"] = annotations,
                ["labels"] = new JsonObject
                {
                    [DeploymentIntents.OwnerKey] = priorAccount.Owner.ToString("N"),
                    [DeploymentIntents.ManagedKey] = retiringId.ToString("N")
                }
            }
        };
        return (retiringDeploymentReceipt, annotations);
    }

    [Fact]
    public Task Public_same_revision_Profile_rollout_preserves_the_unaffected_Workload() => ProfileRolloutAsync(false);

    [Fact]
    public Task Public_mixed_release_plans_add_update_and_retirement_without_mutating_current_delivery() => ProfileRolloutAsync(true);

    private sealed class ReleaseReviewProbe : IWorkloadPlanDescriber, IWorkloadReleaseDescriber, IWorkloadUpdateDescriber
    {
        private readonly KubernetesWorkloadPlanDescriber adapter = new();
        public bool Refuse;
        public int RemovalReviews;
        public (DurablePlanningInputs Inputs, WorkloadUpdateDocument Update, string Version)? Candidate;
        public string ImplementationId => adapter.ImplementationId;
        public string ManagedTargetContract => ((IWorkloadReleaseDescriber)adapter).ManagedTargetContract;
        public WorkloadPlanItem Describe(ManifestRevision revision, DurablePlanningInputs inputs, ProviderInput.Workload subject) =>
            adapter.Describe(revision, inputs, subject);
        public WorkloadUpdateReview DescribeUpdate(ManifestRevision revision, DurablePlanningInputs inputs, ProviderInput.Workload subject,
            WorkloadUpdateDocument update, WorkloadUpdateMember member)
        {
            if (update.Release is not null) Candidate = (inputs, update, revision.ApplicationVersion.Value);
            return ((IWorkloadUpdateDescriber)adapter).DescribeUpdate(revision, inputs, subject, update, member);
        }
        public WorkloadReleaseView DescribeAddition(ManifestRevision revision, DurablePlanningInputs inputs,
            ProviderInput.Workload subject, WorkloadAddition addition) =>
            ((IWorkloadReleaseDescriber)adapter).DescribeAddition(revision, inputs, subject, addition);
        public WorkloadPlanItem DescribeRemoval(WorkloadRemoval removal)
        {
            Interlocked.Increment(ref RemovalReviews);
            if (Refuse) throw new InvalidDataException("Review unavailable.");
            return ((IWorkloadReleaseDescriber)adapter).DescribeRemoval(removal);
        }
    }

    private async Task ProfileRolloutAsync(bool mixedRelease)
    {
        await using var kubernetes = new WorkloadPlanAbsenceFixture();
        await kubernetes.StartAsync();
        var reviewProbe = new ReleaseReviewProbe();
        var create = new ConfiguredSubmissionFixture { DistinctOwnedUids = true };
        var identity = new IdentityFixture { DistinctAccounts = mixedRelease };
        var update = new UpdateSubmissionFixture();
        var retirementProbe = new SupersededGenerationReads { MeasureRows = true };
        string? application = null;
        string? workerAssignment = null;
        JsonNode? installedManifest = null;
        ManifestRevisionRef? mixedRevision = null;
        var scenario = await InternalScenarioAsync(combinedInitial: true, twoComponents: true,
            suppliedConfiguration: kubernetes.ConfigureAsync, actualKubernetesProbe: kubernetes.CheckFixtureBindingAsync,
            configureManifest: envelope =>
            {
                application = envelope["manifest"]!["metadata"]!["id"]!.GetValue<string>();
                ConfiguredDocuments(envelope);
                var components = envelope["manifest"]!["spec"]!["components"]!;
                components["worker"]!["documents"] = components["api"]!["documents"]!.DeepClone();
                components["worker"]!["workloads"]!["main"]!["properties"]!["configuration"] =
                    components["api"]!["workloads"]!["main"]!["properties"]!["configuration"]!.DeepClone();
                installedManifest = envelope.DeepClone();
                foreach (var component in mixedRelease ? new[] { "api", "consumer" } : new[] { "api", "worker" })
                {
                    kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{application}-{component}-main");
                    kubernetes.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/{application}-{component}-main-runtime");
                }
            },
            acceptGeneration: async (services, environment, revision) =>
            {
                var factory = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
                await using var read = await factory.CreateDbContextAsync();
                var key = (await read.Environments.AsNoTracking().SingleAsync(row => row.Id == Guid.Parse(environment.ToString()))).EnvironmentId;
                await using var host = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + read.Database.GetConnectionString(),
                    "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
                await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
                using var channel = GrpcChannel.ForAddress(host.Urls.Single());
                var client = OperatorTestCredentials.Client(channel);
                var secrets = services.GetRequiredService<SecretAdministration>();
                using var firstSecret = new SecretMaterial("fixture-before"u8.ToArray());
                using var secondSecret = new SecretMaterial("fixture-after"u8.ToArray());
                Assert.Equal(SecretOutcome.Created, (await secrets.CreateAsync(key, "profile-secret-before", Guid.NewGuid(),
                    firstSecret, "tester", default, SecretPurpose.Configuration)).Outcome);
                Assert.Equal(SecretOutcome.Created, (await secrets.CreateAsync(key, "profile-secret-after", Guid.NewGuid(),
                    secondSecret, "tester", default, SecretPurpose.Configuration)).Outcome);
                await ImportProfileAsync(client, "logging", 1, "normal", "/Logging", new JsonObject
                { ["Level"] = "Information", ["TimeoutSeconds"] = 10 });
                await ImportProfileAsync(client, "logging", 2, "debug", "/Logging", new JsonObject
                { ["Level"] = "Debug", ["TimeoutSeconds"] = 20 });
                await ImportProfileAsync(client, "unrelated", 1, "stable", "/Annotation", JsonValue.Create("preserved")!);
                await ImportProfileAsync(client, "conflict", 1, "duplicate", "/Logging", new JsonObject { ["Level"] = "Conflict" });
                await Choose(client, key, new() { ["kind"] = "environment" }, "normal",
                    additionalProfile: ("unrelated", "stable"));
                if (!mixedRelease)
                    workerAssignment = await Choose(client, key, new() { ["kind"] = "component", ["applicationId"] = application, ["componentRef"] = "worker" },
                        "normal", "internal-target");
                if (mixedRelease)
                {
                    var manifest = installedManifest!.DeepClone();
                    var components = manifest["manifest"]!["spec"]!["components"]!.AsObject();
                    components["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] = "registry.example/app:v2";
                    components["consumer"] = components["worker"]!.DeepClone();
                    Assert.True(components.Remove("worker"));
                    mixedRevision = await ImportUpdate(services, manifest, "mixed-release");
                    Assert.Equal(revision.ApplicationRecordId, mixedRevision.ApplicationRecordId);
                    Assert.NotEqual(revision.RevisionNumber, mixedRevision.RevisionNumber);

                    // A separate read-only preview establishes that both new target names can be observed.
                    // It supplies no authority for the later transition from the original installed revision.
                    var preview = await client.CreatePlanAsync(new()
                    {
                        EnvironmentId = key,
                        Reference = Reference(mixedRevision),
                        Precondition = PlanningPrecondition.ExpectedAbsence
                    });
                    Assert.Equal(PlanningStatus.Planned, preview.Status);
                    Assert.Equal(Reference(mixedRevision), preview.Plan.Reference);
                    kubernetes.AssertReads(1);
                    await using var absent = await factory.CreateDbContextAsync();
                    Assert.False(await absent.ApplicationDeployments.AnyAsync());
                    Assert.False(await absent.ActionIntents.AnyAsync());
                    Assert.False(await absent.DurableOperationAttempts.AnyAsync());
                    Assert.Equal((0, 0, 0), (create.Writes, identity.Writes, update.Writes));
                    kubernetes.ExpectMissing($"/apis/apps/v1/namespaces/test/deployments/{application}-worker-main");
                    kubernetes.ExpectMissing($"/api/v1/namespaces/test/serviceaccounts/{application}-worker-main-runtime");
                }
                var firstPlan = await client.CreatePlanAsync(new()
                {
                    EnvironmentId = key,
                    Reference = Reference(revision),
                    Precondition = PlanningPrecondition.ExpectedAbsence
                });
                Assert.Equal(PlanningStatus.Planned, firstPlan.Status);
                var accepted = await client.CommitPlanAsync(new() { PlanId = firstPlan.Plan.PlanId });
                Assert.Equal(CommitStatus.Committed, accepted.Status);
                var request = new GenerationRequest { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation };
                Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await client.ExecuteGenerationAsync(request)).Status);
                var submitted = await client.SubmitGenerationAsync(request);
                Assert.Equal("submitted", submitted.Outcome);
                var ready = await client.WaitGenerationAsync(new()
                {
                    DeploymentId = request.DeploymentId,
                    Generation = request.Generation,
                    RequestId = "initial-profile-applied"
                });
                Assert.True(ready.CurrentApplied, ready.Outcome + "/" + ready.CompletionReason);
                Assert.Equal(2, create.Writes);
                return new(DeploymentPlanId.Parse(accepted.Commit.PlanId), ApplicationDeploymentId.Parse(request.DeploymentId),
                    DeploymentGeneration.Create(request.Generation), DateTimeOffset.Parse(accepted.Commit.CommittedAtUtc), accepted.Commit.TechnicalActorId);
            });

        await using var next = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(next);
        using var nextChannel = GrpcChannel.ForAddress(next.Urls.Single());
        var current = OperatorTestCredentials.Client(nextChannel);
        await using var catalog = await next.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var environmentKey = (await catalog.Environments.AsNoTracking().SingleAsync()).EnvironmentId;
        var priorGeneration = scenario.Commit.Generation.Value;
        var deployment = Guid.Parse(scenario.Commit.DeploymentId.ToString());
        var priorDocuments = await catalog.ConfigurationDocuments.AsNoTracking().Where(row => row.DeploymentId == deployment &&
            row.Generation == priorGeneration).ToDictionaryAsync(row => row.Component, row => row.Id);
        Assert.Equal(2, priorDocuments.Count);
        var priorApiPermission = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.RevisionId == priorDocuments["api"]);
        var priorWorkerPermission = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.RevisionId == priorDocuments["worker"]);
        Assert.Equal("Published", priorApiPermission.Status);
        Assert.Equal("Published", priorWorkerPermission.Status);
        await ExpectDeliveryAsync(nextChannel, "worker", priorDocuments["worker"], "Information");
        await ExpectDeliveryAsync(nextChannel, "api", priorDocuments["api"], "Information");
        if (mixedRelease)
        {
            var accounts = (await catalog.OwnedObjects.AsNoTracking().Where(row => row.Role == RuntimeIdentityCodec.Role)
                .ToArrayAsync()).Select(row => RuntimeIdentityCodec.Receipt(row.Payload)).ToArray();
            Assert.Equal(2, accounts.Length);
            Assert.Equal(2, accounts.Select(account => account.Intent.ManagedWorkload).Distinct().Count());
            Assert.Equal(2, accounts.Select(account => account.Intent.Name).Distinct().Count());
            Assert.Equal(2, accounts.Select(account => account.Uid).Distinct().Count());
            Assert.NotEqual(priorApiPermission.BindingId, priorWorkerPermission.BindingId);
            await CheckPeersAsync();
            AssertConsumerReads(1);
            var priorReads = new[] { "api", "worker" }.SelectMany(component => new[]
            {
                $"/apis/apps/v1/namespaces/test/deployments/{application}-{component}-main",
                $"/api/v1/namespaces/test/serviceaccounts/{application}-{component}-main-runtime"
            }).ToDictionary(path => path, kubernetes.NamedReads);
            var previousResource = await catalog.ResourceManagementHeads.AsNoTracking().SingleAsync();
            var actions = await catalog.ActionIntents.CountAsync();
            var attempts = await catalog.DurableOperationAttempts.CountAsync();
            var writes = (create.Writes, identity.Writes, update.Writes);
            var active = await catalog.ManagedWorkloads.AsNoTracking().Where(row => row.DeploymentId == deployment)
                .OrderBy(row => row.Component).Select(row => row.Id).ToArrayAsync();
            Assert.Equal(2, active.Length);
            var proposal = Proposal(priorGeneration);
            proposal.Reference = Reference(mixedRevision!);
            var savedPlans = await catalog.DurablePlans.CountAsync();
            var retiringId = await catalog.ManagedWorkloads.AsNoTracking().Where(row => row.Component == "worker")
                .Select(row => row.Id).SingleAsync();
            var account = accounts.Single(x => x.Intent.ManagedWorkload == retiringId);
            var priorAccount = account.Intent;
            var (retiringDeploymentReceipt, annotations) = await StageRemovalAsync(catalog, kubernetes, account);
            var accountPath = $"/api/v1/namespaces/test/serviceaccounts/{priorAccount.Name}";
            var workerPath = $"/apis/apps/v1/namespaces/test/deployments/{retiringDeploymentReceipt.Name}";
            reviewProbe.Refuse = true;
            var unavailable = await current.CreatePlanAsync(proposal);
            reviewProbe.Refuse = false;
            await using (var unchanged = await next.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            {
                Assert.Equal(savedPlans, await unchanged.DurablePlans.CountAsync());
                Assert.Equal(actions, await unchanged.ActionIntents.CountAsync());
                Assert.Equal(attempts, await unchanged.DurableOperationAttempts.CountAsync());
                Assert.Equal(writes, (create.Writes, identity.Writes, update.Writes));
            }
            AssertConsumerReads(2);
            kubernetes.AssertNamedReads(workerPath, priorReads[workerPath] + 1);
            kubernetes.AssertNamedReads(accountPath, priorReads[accountPath] + 1);
            Assert.Equal(1, reviewProbe.RemovalReviews);
            Assert.Equal(PlanningStatus.PlanInputUnavailable, unavailable.Status);
            var mixed = await current.CreatePlanAsync(proposal);

            await ExpectDeliveryAsync(nextChannel, "worker", priorDocuments["worker"], "Information");
            await ExpectDeliveryAsync(nextChannel, "api", priorDocuments["api"], "Information");
            await using var check = await next.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var retained = await check.ResourceManagementHeads.AsNoTracking().SingleAsync();
            await CheckPeersAsync();
            kubernetes.AssertTokenReviewed(12);
            Assert.Equal("db", previousResource.Resource);
            Assert.Equal((previousResource.Environment, previousResource.Application, previousResource.Resource, previousResource.Management),
                (retained.Environment, retained.Application, retained.Resource, retained.Management));
            Assert.Equal(actions, await check.ActionIntents.CountAsync());
            Assert.Equal(attempts, await check.DurableOperationAttempts.CountAsync());
            Assert.Equal(writes, (create.Writes, identity.Writes, update.Writes));
            Assert.Equal(active, await check.ManagedWorkloads.AsNoTracking().Where(row => row.DeploymentId == deployment)
                .OrderBy(row => row.Component).Select(row => row.Id).ToArrayAsync());
            var owner = await check.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Equal(priorGeneration, owner.DesiredGeneration);
            Assert.Equal(priorGeneration, owner.AppliedGeneration);
            var published = await check.RuntimeConfigurationPermissions.AsNoTracking().Where(row => row.Status == "Published").ToListAsync();
            Assert.Equal(2, published.Count);
            Assert.Contains(published, row => row.Id == priorWorkerPermission.Id && row.RevisionId == priorDocuments["worker"]);
            Assert.Contains(published, row => row.Id == priorApiPermission.Id && row.RevisionId == priorDocuments["api"]);

            var state = await DirectResourceAdmission.ReadAppliedStateAsync(check, owner, default);
            var baseline = Assert.IsType<AppliedResourceState>(state);
            var worker = new ProviderInput.Workload(ManifestLocalId.Create("worker"), ManifestLocalId.Create("main"));
            var workerId = Assert.Single(baseline.Roster!.Managed, row => row.Component == "worker").Id;
            var codecs = next.Services.GetServices<IProviderConfigurationCodec>().ToArray();
            var proofs = await InternalDurableActions.ReadRemovalFactsAsync(check, baseline, [worker], [create, identity, update], codecs, default);
            var facts = Assert.Single(proofs).Value;
            Assert.Equal(workerId, Assert.Single(proofs.Keys));
            Assert.Equal(new[] { "deployment", "primary-action", "runtime-identity" }, facts.Select(item => item.Role));
            Assert.All(facts, item => Assert.False(item.Retired));
            var targetName = $"{application}-worker-main";
            Assert.Equal(new WorkloadObjectTarget("test", "Deployment", targetName, $"deployment-{workerId:N}"), facts[0].Target);
            Assert.Null(facts[1].Target);
            Assert.Equal(new WorkloadObjectTarget("test", "ServiceAccount", targetName + "-runtime", $"account-{workerId:N}"), facts[2].Target);
            Assert.Equal(facts[0].Operation, facts[1].Operation);
            Assert.Equal(facts[0].ReceiptHash, facts[1].ReceiptHash);
            Assert.NotEqual(facts[0].Operation, facts[2].Operation);
            var accepted = baseline.Completion!;
            var peerReceipt = Assert.Single(accepted.Publications, item => item.Permission == priorApiPermission.Id);
            var workerReceipt = Assert.Single(accepted.Publications, item => item.Permission == priorWorkerPermission.Id);
            var foreign = baseline with
            {
                Completion = accepted with
                {
                    Publications = [peerReceipt, workerReceipt with { ReceiptHash = peerReceipt.ReceiptHash }]
                }
            };
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                InternalDurableActions.ReadRemovalFactsAsync(check, foreign, [worker], [create, identity, update], codecs, default));
            identity.MismatchAudience = true;
            try
            {
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    InternalDurableActions.ReadRemovalFactsAsync(check, baseline, [worker], [create, identity, update], codecs, default));
            }
            finally { identity.MismatchAudience = false; }
            // Exercise the catalog-only rebind directly. No synthetic Plan or generation is stored.
            Assert.NotNull(reviewProbe.Candidate);
            var (releaseInputs, transition, version) = reviewProbe.Candidate.Value;
            var planner = next.Services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            var handlers = next.Services.GetServices<IInternalActionHandler>().ToArray();
            await using var catalogSnapshot = await check.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            var database = await check.CurrentResourceManagement.AsNoTracking().SingleAsync();
            var evidence = await ResourceContinuity.EvidenceAsync(check, database, default);
            Assert.NotNull(evidence);
            var graph = new DurableOperationGraph([], [new(ManifestLocalId.Create("db"), database.Id, database.SourceGeneration, evidence)],
                new(ApplicationDeploymentId.Parse(owner.Id.ToString()), priorGeneration, baseline.Source.Fingerprint))
            { Acquisitions = releaseInputs.Acquisitions };
            async Task<bool> Rebind(WorkloadUpdateDocument candidate)
            {
                var proposedGraph = graph.WithWorkloadUpdate(new WorkloadUpdateInventory(candidate));
                return await planner.AdmitInternalWorkloadsAsync(check, releaseInputs, version, handlers, default,
                    DurableOperationGraphCodec.Decode(DurableOperationGraphCodec.Encode(proposedGraph)));
            }
            var inventory = new WorkloadUpdateInventory(transition);
            var frozen = DurableOperationGraphCodec.Decode(DurableOperationGraphCodec.Encode(graph.WithWorkloadUpdate(inventory)));
            var verifyAdditions = await planner.PrepareReleaseAdditionCheckAsync(check, releaseInputs, version, handlers, frozen, default);
            var removal = Assert.Single(transition.Release!.Removed);
            var addition = Assert.Single(transition.Release.Added);
            Assert.NotEqual(removal.Target, addition.Target);
            Assert.Equal(new[] { "deployment", "service-account" }, addition.Member.Objects.Select(item => item.Role));
            Assert.Equal(new[]
            {
                WorkloadAddition.Pin("deployment", create.Contract, create.ObservationRecovery),
                WorkloadAddition.Pin("service-account", identity.Contract, identity.ObservationRecovery)
            }, addition.ActionPins);
            Assert.False(await Rebind(transition with
            {
                Release = transition.Release with { Added = [addition with { ActionPins = addition.ActionPins.Reverse().ToArray() }] }
            }));
            Assert.False(await Rebind(transition with
            {
                Release = transition.Release with { Added = [addition with { Target = removal.Target }] }
            }));
            var retirement = new List<InternalDurableActions.RemovalProbe>();
            await InternalDurableActions.ReadRemovalFactsAsync(check, baseline, [worker], handlers, codecs, default, retirement);
            var probe = Assert.Single(retirement);
            var delete = Assert.IsType<InternalReleaseDelete>(Assert.Single(next.Services.GetServices<IInternalDeletionHandler>()));
            Assert.DoesNotContain(handlers, handler => handler is IInternalDeletionHandler);
            var ordered = InternalDurableActions.DeletionSchedule(transition.Release.Deletions().ToArray(),
                step => delete.DeletionStage(step) ?? throw new InvalidDataException());
            Assert.Equal(new[] { "deployment", "runtime-identity" }, ordered.Select(step => step.Origin.Role));
            InternalActionContext Prepare(WorkloadDeletion step, params string[] earlier) =>
                probe.BindDeletion(step, new(probe.Context.Key.DeploymentId, DeploymentGeneration.Create(transition.TargetGeneration),
                    OperationId.Create(step.Operation)), Guid.NewGuid(), earlier);
            var controller = Prepare(ordered[0]);
            var accountDelete = Prepare(ordered[1], ordered[0].Operation);
            Assert.True(delete.Validate(controller, delete.Prepare(controller)));
            Assert.True(delete.Validate(accountDelete, delete.Prepare(accountDelete)));
            Assert.Throws<InvalidDataException>(() => delete.Prepare(Prepare(ordered[1])));
            Assert.Throws<InvalidDataException>(() => Prepare(ordered[0] with { Owner = removal with { ManagedIdentity = Guid.NewGuid() } }));
            var changedAction = ordered[0].Origin with { Attempt = Guid.NewGuid() };
            Assert.Throws<InvalidDataException>(() => Prepare(new(removal with
            {
                Facts = removal.Facts.Select(item => item == ordered[0].Origin ? changedAction : item).ToArray()
            }, changedAction)));
            var swapped = removal.Observation with
            {
                Json = removal.Observation.Json.Replace(retiringDeploymentReceipt.Uid, "peer-uid", StringComparison.Ordinal)
            };
            Assert.NotEqual(removal.Observation, swapped);
            Assert.False(await Rebind(transition with
            {
                Release = transition.Release with { Removed = [removal with { Observation = swapped }] }
            }));
            var altered = removal with { Facts = removal.Facts.Select(fact => fact.Role == "runtime-identity"
                ? fact with { Target = fact.Target! with { Identity = "foreign" } } : fact).ToArray() };
            Assert.False(await Rebind(transition with { Release = transition.Release with { Removed = [altered] } }));
            Assert.False(await Rebind(transition with { ObsoletePublications = [] }));
            // The removed subject no longer has a proposed Provider entry. Its original
            // Applied Plan must still carry the exact Placement, even during rebind.
            Assert.Equal(1, await check.InternalPlanInputs.Where(row => row.PlanId == baseline.Source.PlanId &&
                row.Subject == "Workload/worker/main" && row.PlacementId != null)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.PlacementId, (Guid?)null)));
            Assert.False(await Rebind(transition));
            await catalogSnapshot.RollbackAsync();
            // The frozen catalog fingerprint alone does not establish current vacancy.
            Assert.True(await verifyAdditions(default));
            AssertConsumerReads(4);
            kubernetes.RemovalNamespace = "recreated";
            Assert.False(await verifyAdditions(default));
            kubernetes.RemovalNamespace = "scope-uid";
            AssertConsumerReads(5);
            annotations[DeploymentIntents.OperationKey] = Guid.NewGuid().ToString("N");
            await Assert.ThrowsAsync<InvalidDataException>(() => verifyAdditions(default));
            annotations[DeploymentIntents.OperationKey] = priorAccount.Operation.ToString("N");
            AssertConsumerReads(6);
            kubernetes.OccupiedAccount = $"/api/v1/namespaces/test/serviceaccounts/{application}-consumer-main-runtime";
            await Assert.ThrowsAsync<InvalidDataException>(() => verifyAdditions(default));
            kubernetes.OccupiedAccount = null;
            AssertConsumerReads(7);
            kubernetes.OccupiedDeployment = $"/apis/apps/v1/namespaces/test/deployments/{application}-consumer-main";
            var occupied = await Assert.ThrowsAsync<InvalidDataException>(() => verifyAdditions(default));
            Assert.Equal("Required creation name occupied.", occupied.Message);
            kubernetes.OccupiedDeployment = null;
            var saved = Assert.Single(baseline.Roster.Facts, item => item.ManagedWorkloadId == workerId && item.Role == "deployment");
            var original = saved.OperationId;
            saved.OperationId = Assert.Single(baseline.Roster.Facts, item => item.ManagedWorkloadId != workerId && item.Role == "deployment").OperationId;
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                InternalDurableActions.ReadRemovalFactsAsync(check, baseline, [worker], [create, identity, update], codecs, default));
            saved.OperationId = original;
            saved.Role = "unowned";
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                InternalDurableActions.ReadRemovalFactsAsync(check, baseline, [worker], [create, identity, update], codecs, default));

            saved.Role = "deployment";
            await CheckPendingMembershipAsync(next.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(),
                baseline, releaseInputs, frozen, identity, next.Services.GetRequiredService<InternalDurableActions>(), create.Contract, update.Contract,
                next.Services.GetServices<InternalDurableActions>().First(), next.Services.GetRequiredService<DurableActionRegistry>(),
                next.Services.GetRequiredService<InternalWorkloadConfiguration>());

            // The earlier absence preview never authorizes a later release.
            AssertConsumerReads(8);
            Assert.True(reviewProbe.RemovalReviews >= 2);
            foreach (var (path, reads) in priorReads)
                kubernetes.AssertNamedReads(path, path == workerPath || path == accountPath ? reads + 5 : reads);
            Assert.Equal(PlanningStatus.Planned, mixed.Status);
            Assert.Equal(Reference(mixedRevision!), mixed.Plan.Reference);
            Assert.Equal(priorGeneration, mixed.Plan.ExpectedGeneration);
            var items = mixed.Plan.WorkloadDescription.Items;
            Assert.All(items, item => Assert.Equal("main", item.WorkloadId));
            Assert.Equal(new[] { "api", "consumer", "worker" }, items.Select(item => item.ComponentId));
            Assert.Equal(new[] { WorkloadReleaseAction.Update, WorkloadReleaseAction.Create, WorkloadReleaseAction.Delete },
                items.Select(item => item.Release.Action));
            Assert.Equal(facts.Where(fact => fact.Target is not null).Select(fact => fact.Target),
                items[2].Release.Targets.Select(item => new WorkloadObjectTarget(item.Scope, item.Kind, item.Name, item.Identity)));
            Assert.Equal(mixed.Plan.WorkloadDescription, (await current.GetPlanAsync(new() { PlanId = mixed.Plan.PlanId })).Plan.WorkloadDescription);
            var changed = Assert.Single(items, item => item.ComponentId == "api");
            Assert.Equal(WorkloadDeploymentEffect.TemplateRollout, changed.DeploymentEffect);
            Assert.Equal(WorkloadDeliveryEffect.Reuse, changed.DeliveryEffect);
            Assert.Equal(WorkloadDeliveryEffect.Prepare, Assert.Single(items, item => item.ComponentId == "consumer").DeliveryEffect);
            annotations[DeploymentIntents.OperationKey] = Guid.NewGuid().ToString("N");
            Assert.Equal(PlanningStatus.PlanInputUnavailable, (await current.CheckPlanAsync(new() { PlanId = mixed.Plan.PlanId })).Status);
            annotations[DeploymentIntents.OperationKey] = priorAccount.Operation.ToString("N");
            Assert.Equal(PlanningStatus.Current, (await current.CheckPlanAsync(new() { PlanId = mixed.Plan.PlanId })).Status);
            var beforeCommitReviews = reviewProbe.RemovalReviews;
            var commitMixed = new PlanRequest { PlanId = mixed.Plan.PlanId };
            var acceptedMixed = await current.CommitPlanAsync(commitMixed);
            Assert.Equal(CommitStatus.Committed, acceptedMixed.Status);
            Assert.Equal(mixed.Plan.WorkloadDescription, acceptedMixed.DesiredGeneration.WorkloadDescription);
            Assert.Equal(priorGeneration + 1, acceptedMixed.Commit.Generation);
            // External preflight, catalog recheck, final locked admission and reply projection.
            Assert.Equal(beforeCommitReviews + 4, reviewProbe.RemovalReviews);
            var replayMixed = await current.CommitPlanAsync(commitMixed);
            Assert.Equal(acceptedMixed.Commit, replayMixed.Commit);
            Assert.Equal(acceptedMixed.DesiredGeneration.WorkloadDescription, replayMixed.DesiredGeneration.WorkloadDescription);
            Assert.Equal(beforeCommitReviews + 5, reviewProbe.RemovalReviews);
            await using var after = await next.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Equal(savedPlans + 1, await after.DurablePlans.CountAsync());
            var desiredOwner = await after.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Equal(acceptedMixed.Commit.DeploymentId, desiredOwner.Id.ToString());
            Assert.Equal(acceptedMixed.Commit.Generation, desiredOwner.DesiredGeneration);
            Assert.Equal(priorGeneration, desiredOwner.AppliedGeneration);
            Assert.False(await after.DeploymentExecutions.AnyAsync(item => item.Generation == acceptedMixed.Commit.Generation));
            Assert.Equal(actions, await after.ActionIntents.CountAsync());
            Assert.Equal(attempts, await after.DurableOperationAttempts.CountAsync());
            Assert.Equal(writes, (create.Writes, identity.Writes, update.Writes));
            await CheckWithdrawalTransportAsync(controller, accountDelete, kubernetes, workerPath, accountPath);
            var releaseTarget = new GenerationRequest { DeploymentId = deployment.ToString(), Generation = acceptedMixed.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await current.ExecuteGenerationAsync(releaseTarget)).Status);
            kubernetes.AcceptWithdrawal = true;
            update.PendingReadiness = true;
            var waiting = await current.SubmitGenerationAsync(releaseTarget);
            Assert.True(waiting.Outcome == "stopped" && waiting.Reason == "release-readiness-pending",
                waiting.Outcome + "/" + waiting.Stage + "/" + waiting.Reason);
            Assert.Equal(1, waiting.Progress.RemovedWorkloads);
            Assert.Equal(2, waiting.Progress.Total);
            Assert.False(waiting.Progress.HasSubmittedId);
            Assert.True(update.ReadinessReads > 0);
            kubernetes.AssertWithdrawal();
            Assert.Equal((writes.Item1 + 1, writes.Item2 + 1, writes.Item3 + 1), (create.Writes, identity.Writes, update.Writes));
            var consumerDocument = await catalog.ConfigurationDocuments.AsNoTracking().SingleAsync(item =>
                item.DeploymentId == deployment && item.Generation == releaseTarget.Generation && item.Component == "consumer");
            await ExpectDeliveryAsync(nextChannel, "worker", priorDocuments["worker"], "Information");
            await ExpectDeliveryAsync(nextChannel, "api", priorDocuments["api"], "Information");
            await ExpectDeliveryAsync(nextChannel, "consumer", consumerDocument.Id, "Information");
            await ExpectDeliveryAsync(nextChannel, "consumer", priorDocuments["worker"], null);
            await ExpectDeliveryAsync(nextChannel, "worker", consumerDocument.Id, null);
            Assert.Equal(priorGeneration, (await catalog.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
            Assert.True(await catalog.RuntimeConfigurationPermissions.AsNoTracking().AnyAsync(row =>
                row.Id == priorWorkerPermission.Id && row.Status == "Published" && row.ConcurrencyToken == priorWorkerPermission.ConcurrencyToken));
            Assert.False(await catalog.GenerationStageCheckpoints.AnyAsync(item => item.Generation == releaseTarget.Generation && item.Stage == "WorkloadsSubmitted"));

            // A different projection between live readiness and the locked decision cannot authorize retirement.
            var confirmedWrites = (create.Writes, identity.Writes, update.Writes);
            var priorAttempts = await catalog.DurableOperationAttempts.CountAsync();
            update.PendingReadiness = false;
            update.OnReady = () => update.SubstituteProjection = true;
            var alteredProjection = await current.SubmitGenerationAsync(releaseTarget);
            Assert.True(update.SubstituteProjection);
            Assert.Equal(("stopped", "Deployment", "input-unavailable"),
                (alteredProjection.Outcome, alteredProjection.Stage, alteredProjection.Reason));
            kubernetes.AssertWithdrawal();
            Assert.Equal(priorAttempts, await catalog.DurableOperationAttempts.CountAsync());
            Assert.False(await catalog.ActionIntents.AnyAsync(row => row.Generation == releaseTarget.Generation &&
                row.ManagedIdentity == workerId));
            update.OnReady = null;
            update.SubstituteProjection = false;
            kubernetes.AmbiguousControllerResult = true;
            var interrupted = await current.SubmitGenerationAsync(releaseTarget);
            Assert.True(interrupted.Outcome == "stopped" && interrupted.Reason == "release-vacancy-unconfirmed",
                interrupted.Outcome + "/" + interrupted.Stage + "/" + interrupted.Reason);
            Assert.True(interrupted.RequiresInspection);
            kubernetes.AssertWithdrawal(workerPath);
            var marked = await catalog.DurableOperationAttempts.AsNoTracking().SingleAsync(item =>
                item.Generation == releaseTarget.Generation && item.OperationId == ordered[0].Operation);
            Assert.Equal(nameof(DurableAttemptOutcome.Uncertain), marked.Outcome);
            Assert.Equal(priorAttempts + 1, await catalog.DurableOperationAttempts.CountAsync());
            Assert.Equal(confirmedWrites, (create.Writes, identity.Writes, update.Writes));
            await ExpectDeliveryAsync(nextChannel, "worker", priorDocuments["worker"], "Information");
            await next.StopAsync();
            await using var recoveryHost = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
                "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
            await OperatorTestCredentials.StartWithIssuedOperatorAsync(recoveryHost);
            using var recoveryChannel = GrpcChannel.ForAddress(recoveryHost.Urls.Single());
            var recovery = OperatorTestCredentials.Client(recoveryChannel);
            var resumedRelease = await recovery.SubmitGenerationAsync(releaseTarget);
            Assert.True(resumedRelease.Outcome == "submitted",
                resumedRelease.Outcome + "/" + resumedRelease.Stage + "/" + resumedRelease.Reason);
            Assert.Equal(1, resumedRelease.Progress.RemovedWorkloads);
            Assert.Equal(2, resumedRelease.Progress.Completed);
            kubernetes.AssertWithdrawal(workerPath, accountPath);
            Assert.Equal(priorAttempts + 2, await catalog.DurableOperationAttempts.CountAsync());
            Assert.Single(await catalog.ActionObservations.AsNoTracking().Where(item => item.AttemptId == marked.AttemptId).ToArrayAsync());
            var mixedWaitRequest = new GenerationWaitRequest
            {
                DeploymentId = releaseTarget.DeploymentId, Generation = releaseTarget.Generation, RequestId = "release-mixed"
            };
            var appliedRelease = await recovery.WaitGenerationAsync(mixedWaitRequest);
            Assert.True(appliedRelease.CurrentReady && appliedRelease.CurrentApplied && appliedRelease.RetirementCompleted,
                appliedRelease.Outcome + "/" + appliedRelease.CompletionReason);
            Assert.Equal(1, appliedRelease.RemovedWorkloads);
            Assert.Equal(resumedRelease.Progress.SubmittedId, appliedRelease.SubmittedId);
            var replayedRelease = await recovery.SubmitGenerationAsync(releaseTarget);
            Assert.Equal("submitted", replayedRelease.Outcome);
            Assert.Equal(resumedRelease.Progress.SubmittedId, replayedRelease.Progress.SubmittedId);
            Assert.Equal(1, replayedRelease.Progress.RemovedWorkloads);
            var replayedWait = await recovery.WaitGenerationAsync(mixedWaitRequest);
            Assert.True(replayedWait.Replayed && replayedWait.OriginalRequestApplied && replayedWait.OriginalRequestReady);
            Assert.Equal(appliedRelease.SavedReadyId, replayedWait.SavedReadyId);
            Assert.Equal(appliedRelease.RetirementId, replayedWait.RetirementId);
            Assert.Equal(1, replayedWait.RemovedWorkloads);
            var completedOwner = await catalog.ApplicationDeployments.AsNoTracking().SingleAsync();
            Assert.Equal(releaseTarget.Generation, completedOwner.AppliedGeneration);
            Assert.Equal(completedOwner.DesiredGeneration, completedOwner.AppliedGeneration);
            var installedMembers = await catalog.ManagedWorkloads.AsNoTracking().OrderBy(row => row.Component).ToArrayAsync();
            Assert.Equal(new[] { "api", "consumer" }, installedMembers.Select(row => row.Component));
            Assert.Equal(Assert.Single(baseline.Roster.Managed, row => row.Component == "api").Id, installedMembers[0].Id);
            Assert.DoesNotContain(installedMembers[1].Id, active);
            Assert.False(await catalog.OwnedObjects.AnyAsync(row => row.ManagedWorkloadId == workerId));
            Assert.False(await catalog.RuntimeIdentityBindings.AnyAsync(row => row.ManagedWorkloadId == workerId));
            Assert.False(await catalog.RuntimeConfigurationPermissions.AnyAsync(row => row.BindingId == priorWorkerPermission.BindingId));
            Assert.True(await catalog.RuntimeConfigurationPermissions.AnyAsync(row => row.Id == priorApiPermission.Id &&
                row.ConcurrencyToken == priorApiPermission.ConcurrencyToken && row.Status == "Published"));
            Assert.Equal(previousResource.Management, (await catalog.ResourceManagementHeads.SingleAsync()).Management);
            await ExpectDeliveryAsync(recoveryChannel, "api", priorDocuments["api"], "Information");
            await ExpectDeliveryAsync(recoveryChannel, "consumer", consumerDocument.Id, "Information");
            await ExpectDeliveryAsync(recoveryChannel, "consumer", priorDocuments["worker"], null);
            Assert.Equal(priorAttempts + 2, await catalog.DurableOperationAttempts.CountAsync());
            Assert.Equal(confirmedWrites, (create.Writes, identity.Writes, update.Writes));
            kubernetes.AssertWithdrawal(workerPath, accountPath);
            return;
        }

        await ImportProfileAsync(current, "logging", 3, "trace", "/Logging", new JsonObject
        { ["Level"] = "Trace", ["TimeoutSeconds"] = 30 });
        var unchangedImpact = await current.PreviewReconfigureAsync(new() { Environment = environmentKey, Profile = "logging" });
        Assert.Equal(ReconfigureImpactStatus.Found, unchangedImpact.Status);
        Assert.Equal(Haby.Operator.Contracts.ReconfigureImpactAction.Current, Assert.Single(unchangedImpact.Applications).Action);
        Assert.All(Assert.Single(unchangedImpact.Applications).Components, component =>
            Assert.Equal("normal", Assert.Single(component.CurrentProfiles, choice => choice.Winning && choice.ProfileId == "logging").Variant));
        var appScope = new JsonObject { ["kind"] = "application", ["applicationId"] = application };
        var debug = await Choose(current, environmentKey, appScope, "debug");
        var laterManifest = installedManifest!;
        laterManifest["manifest"]!["spec"]!["components"]!["api"]!["workloads"]!["main"]!["properties"]!["image"]!["reference"] =
            "registry.example/app:uninstalled";
        await using (var importer = InternalServices(scenario.Connection, scenario.Time))
        {
            var laterRevision = await ImportUpdate(importer, laterManifest, "uninstalled-rollout-test");
            Assert.NotEqual(scenario.Revision.RevisionNumber, laterRevision.RevisionNumber);
        }
        var impact = await current.PreviewReconfigureAsync(new() { Environment = environmentKey, Profile = "logging" });
        Assert.Equal(ReconfigureImpactStatus.Found, impact.Status);
        var applicationImpact = Assert.Single(impact.Applications);
        Assert.Equal(application, applicationImpact.ApplicationId);
        Assert.Equal(Haby.Operator.Contracts.ReconfigureImpactAction.Restart, applicationImpact.Action);
        var affected = Assert.Single(applicationImpact.Components, component => component.Component == "api");
        Assert.Equal(Haby.Operator.Contracts.ReconfigureImpactAction.Restart, affected.Action);
        Assert.Equal("main", Assert.Single(affected.Workloads));
        var unaffected = Assert.Single(applicationImpact.Components, component => component.Component == "worker");
        Assert.Equal(Haby.Operator.Contracts.ReconfigureImpactAction.Current, unaffected.Action);
        Assert.Empty(unaffected.Workloads);
        Assert.Empty(unaffected.Documents);
        Assert.Equal(0, update.Writes);
        var expectedSelection = new Haby.Operator.Contracts.ReconfigurePlanExpectation
        {
            DeploymentId = applicationImpact.DeploymentId,
            AppliedGeneration = applicationImpact.AppliedGeneration,
            Revision = applicationImpact.TargetRevision.Clone(),
            SelectionToken = applicationImpact.SelectionToken
        };
        Assert.Equal(64, expectedSelection.SelectionToken.Length);
        var installedRequest = new CreatePlanRequest { EnvironmentId = environmentKey, InstalledApplicationId = application!, ReconfigureExpectation = expectedSelection };
        var changedSelection = await Choose(current, environmentKey, appScope, "normal", expectedToken: debug);
        var beforeStale = await catalog.DurablePlans.CountAsync();
        Assert.Equal(PlanningStatus.PlanStale, (await current.CreatePlanAsync(installedRequest)).Status);
        Assert.Equal(beforeStale, await catalog.DurablePlans.CountAsync());
        Assert.Equal(0, update.Writes);
        debug = await Choose(current, environmentKey, appScope, "debug", expectedToken: changedSelection);
        // A new explicit selection is required even if the choices return to the same effective values.
        Assert.Equal(PlanningStatus.PlanStale, (await current.CreatePlanAsync(installedRequest)).Status);
        var selectedAgain = Assert.Single((await current.PreviewReconfigureAsync(new() { Environment = environmentKey, Applications = { application! } })).Applications);
        Assert.NotEqual(expectedSelection.SelectionToken, selectedAgain.SelectionToken);
        installedRequest.ReconfigureExpectation.SelectionToken = selectedAgain.SelectionToken;
        var proposed = await current.CreatePlanAsync(installedRequest);
        Assert.Equal(PlanningStatus.Planned, proposed.Status);
        Assert.Equal(Reference(scenario.Revision), proposed.Plan.Reference);
        Assert.Equal(priorGeneration, proposed.Plan.ExpectedGeneration);

        var committed = await current.CommitPlanAsync(new() { PlanId = proposed.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, committed.Status);
        Assert.Equal(scenario.Commit.DeploymentId.ToString(), committed.Commit.DeploymentId);
        Assert.Equal(priorGeneration + 1, committed.Commit.Generation);
        Assert.Equal(PlanningStatus.DeploymentPending, (await current.CreatePlanAsync(installedRequest)).Status);
        Assert.Equal(PlanningStatus.InvalidRequest, (await current.CreatePlanAsync(new()
        {
            EnvironmentId = environmentKey,
            InstalledApplicationId = application!,
            ExpectedGeneration = priorGeneration,
            Precondition = PlanningPrecondition.ExpectedGeneration
        })).Status);
        Assert.Equal(PlanningStatus.NoAppliedDeployment, (await current.CreatePlanAsync(new()
        { EnvironmentId = environmentKey, InstalledApplicationId = "uninstalled-application" })).Status);
        var successor = new GenerationRequest { DeploymentId = committed.Commit.DeploymentId, Generation = committed.Commit.Generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await current.ExecuteGenerationAsync(successor)).Status);
        var submittedUpdate = await current.SubmitGenerationAsync(successor);
        Assert.True(submittedUpdate.Outcome == "submitted", $"{submittedUpdate.Outcome}/{submittedUpdate.Stage}/{submittedUpdate.Reason}");
        Assert.Equal(1, submittedUpdate.Progress.RetainedWorkloads);
        Assert.Single(submittedUpdate.Progress.Members);
        Assert.Equal(1, update.Writes);
        Assert.Equal(2, create.Writes);
        var updatedDocument = await catalog.ConfigurationDocuments.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == deployment && row.Generation == successor.Generation);
        Assert.Equal("api", updatedDocument.Component);
        update.PendingReadiness = true;
        var notReady = await current.WaitGenerationAsync(new()
        {
            DeploymentId = successor.DeploymentId,
            Generation = successor.Generation,
            RequestId = "debug-profile-not-ready",
            Settings = new() { MaximumRounds = 1 }
        });
        Assert.False(notReady.CurrentReady);
        Assert.False(notReady.CurrentApplied);
        await ExpectDeliveryAsync(nextChannel, "api", priorDocuments["api"], "Information");
        update.PendingReadiness = false;
        retirementProbe.MinimumGeneration = 1;
        retirementProbe.MeasureInitialGeneration = true;
        retirementProbe.Phase = "Wait";
        retirementProbe.MeasureRetirement = true;
        var readyUpdate = await current.WaitGenerationAsync(new()
        {
            DeploymentId = successor.DeploymentId,
            Generation = successor.Generation,
            RequestId = "debug-profile-applied"
        });
        retirementProbe.MeasureRetirement = false;
        retirementProbe.MinimumGeneration = 0;
        Console.WriteLine($"Retirement permission transaction: {Assert.Single(retirementProbe.RetirementTransactionRows)}.");
        Assert.True(readyUpdate.CurrentApplied, readyUpdate.Outcome + "/" + readyUpdate.CompletionReason);
        Assert.True(readyUpdate.RetirementCompleted);
        await ExpectDeliveryAsync(nextChannel, "api", updatedDocument.Id, "Debug");
        await ExpectDeliveryAsync(nextChannel, "worker", priorDocuments["worker"], "Information");
        await ExpectDeliveryAsync(nextChannel, "api", priorDocuments["api"], null);
        await AssertRetiredMembershipAsync(successor.Generation, updatedDocument.Id);
        var api = await catalog.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment &&
            row.Component == "api" && row.Workload == "main");
        var apiOwned = await catalog.OwnedObjects.AsNoTracking().SingleAsync(row =>
            row.ManagedWorkloadId == api.Id && row.Role == "deployment");
        var apiCurrent = await catalog.ManagedObjectStates.AsNoTracking().SingleAsync(row =>
            row.ManagedWorkloadId == api.Id && row.Role == "deployment");
        var oldReceipt = DeploymentIntents.DecodeReceipt(apiOwned.Payload);
        var debugReceipt = DeploymentIntents.DecodeReceipt(apiCurrent.Payload);
        Assert.Equal(oldReceipt.Uid, debugReceipt.Uid);
        Assert.Equal(oldReceipt.Projection.Image, debugReceipt.Projection.Image);
        Assert.Equal(successor.Generation, apiCurrent.Generation);
        Assert.Equal(apiOwned.OperationId, apiCurrent.OriginOperation);
        Assert.Empty(await catalog.ActionIntents.AsNoTracking().Where(row =>
            row.DeploymentId == deployment && row.Generation == successor.Generation && row.Component == "worker").ToArrayAsync());

        var noChange = await current.CreatePlanAsync(Proposal(successor.Generation));
        Assert.Equal(PlanningStatus.Planned, noChange.Status);
        Assert.Equal(successor.Generation, (await current.CommitPlanAsync(new() { PlanId = noChange.Plan.PlanId })).Commit.Generation);
        Assert.Equal(1, update.Writes);

        var conflict = await Choose(current, environmentKey, appScope, "debug", expectedToken: debug,
            additionalProfile: ("conflict", "duplicate"));
        var refusedConfiguration = await current.CreatePlanAsync(Proposal(successor.Generation));
        Assert.Equal(PlanningStatus.ConfigurationRefused, refusedConfiguration.Status);
        Assert.Contains("render.projection.path-conflict", refusedConfiguration.ConfigurationErrorCodes);
        Assert.Null(refusedConfiguration.Plan);
        Assert.Equal(1, update.Writes);

        var inherit = await Choose(current, environmentKey, appScope, null, expectedToken: conflict);
        var inherited = await current.CreatePlanAsync(Proposal(successor.Generation));
        Assert.Equal(PlanningStatus.Planned, inherited.Status);
        var restored = await current.CommitPlanAsync(new() { PlanId = inherited.Plan.PlanId });
        Assert.Equal(CommitStatus.Committed, restored.Status);
        Assert.Equal(successor.Generation + 1, restored.Commit.Generation);
        var reversion = new GenerationRequest { DeploymentId = restored.Commit.DeploymentId, Generation = restored.Commit.Generation };
        Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await current.ExecuteGenerationAsync(reversion)).Status);

        // Independent Host resumes the accepted generation without replanning.
        await using var resumed = OperatorHostApplication.Build(["--Haby:PostgreSql:ConnectionString=" + scenario.Connection,
            "--Haby:Tls:Enabled=false", "--Haby:Port=0"], Compose);
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(resumed);
        using var resumedChannel = GrpcChannel.ForAddress(resumed.Urls.Single());
        var continuation = OperatorTestCredentials.Client(resumedChannel);
        await ExpectDeliveryAsync(resumedChannel, "api", priorDocuments["api"], null);
        var submittedRestore = await continuation.SubmitGenerationAsync(reversion);
        Assert.True(submittedRestore.Outcome == "submitted", $"{submittedRestore.Outcome}/{submittedRestore.Stage}/{submittedRestore.Reason}");
        Assert.Equal(2, update.Writes);
        update.OldRecipients = true;
        var pending = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = reversion.DeploymentId,
            Generation = reversion.Generation,
            RequestId = "normal-profile-pending",
            Settings = new() { MaximumRounds = 1 }
        });
        Assert.False(pending.CurrentApplied);
        Assert.Equal("old-recipients-present", pending.CompletionReason);
        await ExpectDeliveryAsync(resumedChannel, "api", updatedDocument.Id, "Debug");
        update.OldRecipients = false;
        var readyRestore = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = reversion.DeploymentId,
            Generation = reversion.Generation,
            RequestId = "normal-profile-applied"
        });
        Assert.True(readyRestore.CurrentApplied, readyRestore.Outcome + "/" + readyRestore.CompletionReason);
        // G2 is historical now. This unchanged membership permits replay of the exact
        // saved request, without reporting the old readiness as a new G3 observation.
        var priorEffects = (create.Writes, identity.Writes, update.Writes, update.ReadinessReads,
            update.RecipientReads, create.ReadinessReads, create.RecipientReads);
        var originalReply = await current.WaitGenerationAsync(new()
        {
            DeploymentId = successor.DeploymentId, Generation = successor.Generation, RequestId = "debug-profile-applied"
        });
        var originalSubmission = await current.SubmitGenerationAsync(successor);
        Assert.Equal(priorEffects, (create.Writes, identity.Writes, update.Writes, update.ReadinessReads,
            update.RecipientReads, create.ReadinessReads, create.RecipientReads));
        Assert.True(originalReply.Replayed, originalReply.Outcome + "/" + originalReply.CompletionReason + "/" +
            originalSubmission.Outcome + "/" + originalSubmission.Reason);
        Assert.True(originalReply.OriginalRequestReady && originalReply.OriginalRequestApplied);
        Assert.False(originalReply.CurrentReady);
        Assert.False(originalReply.CurrentApplied);
        Assert.Equal((readyUpdate.SubmittedId, readyUpdate.SavedReadyId, readyUpdate.RetirementId),
            (originalReply.SubmittedId, originalReply.SavedReadyId, originalReply.RetirementId));
        Assert.Equal("submitted", originalSubmission.Outcome);
        Assert.Equal(submittedUpdate.Progress.SubmittedId, originalSubmission.Progress.SubmittedId);
        var normal = await catalog.ConfigurationDocuments.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == deployment && row.Generation == reversion.Generation);
        Assert.Equal("api", normal.Component);
        await ExpectDeliveryAsync(resumedChannel, "api", normal.Id, "Information");
        await ExpectDeliveryAsync(resumedChannel, "worker", priorDocuments["worker"], "Information");
        await ExpectDeliveryAsync(resumedChannel, "api", updatedDocument.Id, null);
        kubernetes.AssertTokenReviewed(11);
        Assert.Equal(reversion.Generation, await catalog.ApplicationDeployments.AsNoTracking().Where(row => row.Id == deployment)
            .Select(row => row.AppliedGeneration).SingleAsync());
        Assert.Equal(2, update.Writes);
        Assert.Equal(2, create.Writes);

        // A new winning pin with equal document inputs records an ordinary generation
        // without preparing documents, dispatching Workloads or renewing recipients.
        var normalPin = await Choose(continuation, environmentKey, appScope, "normal", expectedToken: inherit);
        var refresh = await PlanAndExecuteAsync(reversion.Generation);
        var preSubmit = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = refresh.DeploymentId,
            Generation = refresh.Generation,
            RequestId = "pin-refresh-premature",
            Settings = new() { MaximumRounds = 1 }
        });
        Assert.False(preSubmit.CurrentApplied);
        var submitRefresh = await continuation.SubmitGenerationAsync(refresh);
        Assert.True(submitRefresh.Outcome == "submitted", $"{submitRefresh.Outcome}/{submitRefresh.Stage}/{submitRefresh.Reason}");
        var readyRefresh = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = refresh.DeploymentId,
            Generation = refresh.Generation,
            RequestId = "normal-pin-applied"
        });
        Assert.True(readyRefresh.CurrentApplied, readyRefresh.Outcome + "/" + readyRefresh.CompletionReason);
        Assert.Empty(readyRefresh.Members);
        Assert.Equal(2, readyRefresh.RetainedWorkloads);
        Assert.Equal(2, update.Writes);
        Assert.Empty(await catalog.ActionIntents.AsNoTracking().Where(row => row.DeploymentId == deployment &&
            row.Generation == refresh.Generation).ToArrayAsync());
        Assert.Empty(await catalog.ConfigurationDocuments.AsNoTracking().Where(row => row.DeploymentId == deployment &&
            row.Generation == refresh.Generation).ToArrayAsync());

        var workerScope = new JsonObject { ["kind"] = "component", ["applicationId"] = application, ["componentRef"] = "worker" };
        var workerDebug = await Choose(continuation, environmentKey, workerScope, "debug", "internal-target", workerAssignment);
        var stale = await continuation.CreatePlanAsync(Proposal(refresh.Generation));
        Assert.Equal(PlanningStatus.Planned, stale.Status);
        await Choose(continuation, environmentKey, appScope, null, expectedToken: normalPin);
        var refused = await continuation.CommitPlanAsync(new() { PlanId = stale.Plan.PlanId });
        Assert.Equal(CommitStatus.PlanStale, refused.Status);
        Assert.Equal(CommitPlanStaleReason.FrozenInputsChanged, refused.StaleReason);
        Assert.Equal(2, update.Writes);

        // Only now does the always-retained worker change. Its prior action comes
        // from the original Applied generation, while api's latest permission stays current.
        var workerUpdate = await PlanAndExecuteAsync(refresh.Generation);
        var submitWorker = await continuation.SubmitGenerationAsync(workerUpdate);
        Assert.True(submitWorker.Outcome == "submitted", $"{submitWorker.Outcome}/{submitWorker.Stage}/{submitWorker.Reason}");
        var readyWorker = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = workerUpdate.DeploymentId,
            Generation = workerUpdate.Generation,
            RequestId = "worker-debug-applied"
        });
        Assert.True(readyWorker.CurrentApplied, readyWorker.Outcome + "/" + readyWorker.CompletionReason);
        Assert.Equal(3, update.Writes);
        var workerDocument = await catalog.ConfigurationDocuments.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == deployment && row.Generation == workerUpdate.Generation);
        Assert.Equal("worker", workerDocument.Component);
        await ExpectDeliveryAsync(resumedChannel, "worker", workerDocument.Id, "Debug");
        await ExpectDeliveryAsync(resumedChannel, "api", normal.Id, "Information");
        await ExpectDeliveryAsync(resumedChannel, "worker", priorDocuments["worker"], null);
        kubernetes.AssertTokenReviewed(14);

        // The same static contribution and image with a different exact secret
        // changes only the worker's effective document.
        await ImportProfileAsync(continuation, "logging", 4, "debug-secret", "/Logging", new JsonObject
        { ["Level"] = "Debug", ["TimeoutSeconds"] = 20 }, secretName: "profile-secret-after");
        await Choose(continuation, environmentKey, workerScope, "debug-secret", "internal-target", workerDebug);
        var secretUpdate = await PlanAndExecuteAsync(workerUpdate.Generation);
        var submittedSecret = await continuation.SubmitGenerationAsync(secretUpdate);
        Assert.True(submittedSecret.Outcome == "submitted", submittedSecret.Reason);
        Assert.Equal(1, submittedSecret.Progress.RetainedWorkloads);
        Assert.Equal(4, update.Writes);
        var readySecret = await continuation.WaitGenerationAsync(new()
        {
            DeploymentId = secretUpdate.DeploymentId,
            Generation = secretUpdate.Generation,
            RequestId = "worker-secret-applied"
        });
        Assert.True(readySecret.CurrentApplied, readySecret.CompletionReason);
        var secretDocument = await catalog.ConfigurationDocuments.AsNoTracking().SingleAsync(row =>
            row.DeploymentId == deployment && row.Generation == secretUpdate.Generation);
        Assert.Equal("worker", secretDocument.Component);
        Assert.NotEqual(workerDocument.Id, secretDocument.Id);
        await ExpectDeliveryAsync(resumedChannel, "worker", secretDocument.Id, "Debug", "fixture-after");
        await ExpectDeliveryAsync(resumedChannel, "api", normal.Id, "Information");
        await ExpectDeliveryAsync(resumedChannel, "worker", workerDocument.Id, null);
        kubernetes.AssertTokenReviewed(17);
        Assert.Equal("submitted", (await continuation.SubmitGenerationAsync(secretUpdate)).Outcome);
        Assert.Equal(4, update.Writes);
        Assert.Equal(2, create.Writes);

        // Explicit revocation independently denies a still-current revision before any cleanup.
        var livePermission = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.RevisionId == secretDocument.Id);
        var liveOriginal = InternalRuntimePublication.ReadReceipt(await catalog.RuntimePublicationReceipts.AsNoTracking().SingleAsync(row => row.RequestKey == livePermission.LastRequest));
        Assert.Equal("Published", livePermission.Status);
        var explicitRevoke = await resumed.Services.GetRequiredService<InternalRuntimePublication>().ApplyAsync(liveOriginal.Request with
        {
            Key = "worker-current-explicit-revoke",
            Operation = RuntimePublicationOperation.RevokePermission,
            ExpectedToken = livePermission.ConcurrencyToken,
            Origin = null
        }, default);
        Assert.Equal(RuntimePublicationOutcome.Revoked, explicitRevoke.Receipt.Outcome);
        await ExpectDeliveryAsync(resumedChannel, "worker", secretDocument.Id, null);
        await ExpectDeliveryAsync(resumedChannel, "api", normal.Id, "Information");
        Assert.True(await catalog.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == deployment &&
            row.AppliedGeneration == secretUpdate.Generation && row.DesiredGeneration == secretUpdate.Generation));
        kubernetes.AssertTokenReviewed(19);

        async Task AssertRetiredMembershipAsync(long generation, Guid currentDocument)
        {
            var owner = await catalog.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == deployment);
            Assert.Equal(generation, owner.AppliedGeneration);
            Assert.Equal(generation, owner.DesiredGeneration);
            var accepted = await catalog.DeploymentGenerations.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment && row.Generation == generation);
            var transition = DurableOperationGraphCodec.Decode(accepted.GraphJson).WorkloadUpdate!.Document;
            var obsolete = Assert.Single(transition.ObsoletePublications);
            Assert.Equal(priorApiPermission.Id, obsolete.Permission);
            Assert.Contains(transition.RetainedPublications, item => item.Permission == priorWorkerPermission.Id);
            Assert.True(await catalog.GenerationStageCheckpoints.AsNoTracking().AnyAsync(row => row.DeploymentId == deployment &&
                row.Generation == generation && row.Stage == UpdateRetirementCompletion.Started));
            _ = await InitialRetirementCompletion.RequireProofAsync(catalog, accepted, default);
            var originalRow = await catalog.RuntimePublicationReceipts.AsNoTracking().SingleAsync(row => row.RequestKey == priorApiPermission.LastRequest);
            var original = InternalRuntimePublication.ReadReceipt(originalRow);
            var retired = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.Id == priorApiPermission.Id);
            var revoke = InternalRuntimePublication.ReadReceipt(await catalog.RuntimePublicationReceipts.AsNoTracking().SingleAsync(row => row.RequestKey == retired.LastRequest));
            Assert.Equal(UpdateRetirementCompletion.Key(accepted, retired.Id), revoke.Request.Key);
            Assert.Equal(RuntimePublicationOperation.RevokePermission, revoke.Request.Operation);
            Assert.Equal(RuntimePublicationOutcome.Revoked, revoke.Outcome);
            Assert.Equal(priorApiPermission.ConcurrencyToken, revoke.Request.ExpectedToken);
            Assert.Equal(original.After, revoke.Before);
            Assert.Equal(InternalRuntimePublication.PermissionState(retired), revoke.After);
            Assert.Equal("Revoked", retired.Status);
            var currentPermission = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.RevisionId == currentDocument);
            Assert.True(await catalog.ConfigurationDocuments.AsNoTracking().AnyAsync(row => row.Id == priorApiPermission.RevisionId));
            Assert.True(await catalog.WorkloadConfigurationRecipients.AsNoTracking().AnyAsync(row => row.RevisionId == priorApiPermission.RevisionId));

            // A rollback-only fault restores just the original mutable grant state. The
            // actual Applied owner, immutable origin, receipt, document and recipient remain.
            await using var fault = await next.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.StartsWith("haby_plan_", fault.Database.GetDbConnection().Database, StringComparison.Ordinal);
            await using var transaction = await fault.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
            try
            {
                await DurableAggregateCompletion.LockAsync(fault, deployment, default);
                Assert.True(await fault.ApplicationDeployments.AsNoTracking().AnyAsync(row => row.Id == deployment &&
                    row.AppliedGeneration == generation && row.DesiredGeneration == generation));
                Assert.Equal(1, await fault.RuntimeConfigurationPermissions.Where(row => row.Id == retired.Id && row.BindingId == retired.BindingId &&
                    row.RevisionId == retired.RevisionId && row.ConcurrencyToken == retired.ConcurrencyToken && row.LastRequest == retired.LastRequest && row.Status == "Revoked")
                    .ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, priorApiPermission.Status)
                        .SetProperty(row => row.ConcurrencyToken, priorApiPermission.ConcurrencyToken)
                        .SetProperty(row => row.ChangedBy, priorApiPermission.ChangedBy).SetProperty(row => row.ChangedAt, priorApiPermission.ChangedAt)
                        .SetProperty(row => row.LastRequest, priorApiPermission.LastRequest)));
                var published = await fault.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.Id == retired.Id);
                Assert.Equal(original.After, InternalRuntimePublication.PermissionState(published));
                Assert.Equal(priorApiPermission.OriginPayload, published.OriginPayload);
                Assert.Equal("Published", published.Status);
                Assert.Equal("Prepared", await fault.RuntimeIdentityBindings.AsNoTracking().Where(row => row.Id == published.BindingId).Select(row => row.Status).SingleAsync());
                Assert.Null(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(fault, published.BindingId, published.RevisionId, default));
                Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(fault, priorWorkerPermission.BindingId, priorWorkerPermission.RevisionId, default));
                Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(fault, currentPermission.BindingId, currentPermission.RevisionId, default));
            }
            finally { await transaction.RollbackAsync(); }
            var restored = await catalog.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.Id == retired.Id);
            Assert.Equal(revoke.After, InternalRuntimePublication.PermissionState(restored));
            Assert.Equal(originalRow.Payload, await catalog.RuntimePublicationReceipts.AsNoTracking().Where(row => row.Id == originalRow.Id).Select(row => row.Payload).SingleAsync());
            _ = await InitialRetirementCompletion.RequireProofAsync(catalog, accepted, default);
        }

        async Task<GenerationRequest> PlanAndExecuteAsync(long baseline)
        {
            var plan = await continuation.CreatePlanAsync(Proposal(baseline));
            Assert.Equal(PlanningStatus.Planned, plan.Status);
            var commit = await continuation.CommitPlanAsync(new() { PlanId = plan.Plan.PlanId });
            Assert.Equal(CommitStatus.Committed, commit.Status);
            Assert.Equal(baseline + 1, commit.Commit.Generation);
            var request = new GenerationRequest { DeploymentId = commit.Commit.DeploymentId, Generation = commit.Commit.Generation };
            Assert.Equal(GenerationExecutionStatus.ResourcesReady, (await continuation.ExecuteGenerationAsync(request)).Status);
            return request;
        }

        CreatePlanRequest Proposal(long generation) => new()
        {
            EnvironmentId = environmentKey,
            Reference = Reference(scenario.Revision),
            Precondition = PlanningPrecondition.ExpectedGeneration,
            ExpectedGeneration = generation
        };

        void AssertConsumerReads(int expected)
        {
            kubernetes.AssertNamedReads($"/apis/apps/v1/namespaces/test/deployments/{application}-consumer-main", expected);
            kubernetes.AssertNamedReads($"/api/v1/namespaces/test/serviceaccounts/{application}-consumer-main-runtime", expected);
        }

        async Task CheckPeersAsync()
        {
            foreach (var (component, peer) in new[] { ("api", "worker"), ("worker", "api") })
            {
                // A valid caller cannot use its own binding to read a peer revision, or impersonate its peer.
                await ExpectDeliveryAsync(nextChannel, component, priorDocuments[peer], null);
                await ExpectDeliveryAsync(nextChannel, component, priorDocuments[peer], null, otherBinding:
                    peer == "api" ? priorApiPermission.BindingId : priorWorkerPermission.BindingId);
            }
        }

        async Task ExpectDeliveryAsync(GrpcChannel deliveryChannel, string component, Guid document, string? expectedLevel,
            string expectedSecret = "fixture-before", Guid? otherBinding = null)
        {
            var workload = await catalog.ManagedWorkloads.AsNoTracking().SingleAsync(row => row.DeploymentId == deployment &&
                row.Component == component && row.Workload == "main");
            var binding = await catalog.RuntimeIdentityBindings.AsNoTracking().SingleAsync(row => row.ManagedWorkloadId == workload.Id);
            var accountRow = await catalog.OwnedObjects.AsNoTracking().SingleAsync(row =>
                row.ManagedWorkloadId == workload.Id && row.Role == RuntimeIdentityCodec.Role);
            var account = RuntimeIdentityCodec.Receipt(accountRow.Payload);
            var tokenDocument = mixedRelease ? priorDocuments.GetValueOrDefault(component, binding.Id) : document;
            var pod = $"fixture-{component}-{tokenDocument:N}";
            var token = pod + "-token";
            kubernetes.ExpectTokenReview(binding.Audience, account.Intent.Namespace, account.Intent.Name, account.Uid, token, pod);
            var delivery = new ConfigurationDelivery.ConfigurationDeliveryClient(deliveryChannel);
            var request = new DeliverRuntimeConfigurationRequest { BindingId = (otherBinding ?? binding.Id).ToString("D"), RevisionId = document.ToString("D") };
            var headers = new Metadata { { "authorization", "Bearer " + token } };
            if (expectedLevel is null)
            {
                var denied = await Assert.ThrowsAsync<RpcException>(async () => await delivery.DeliverRuntimeAsync(request, headers));
                Assert.Equal(otherBinding is null ? StatusCode.PermissionDenied : StatusCode.Unauthenticated, denied.StatusCode);
                return;
            }

            var response = await delivery.DeliverRuntimeAsync(request, headers);
            Assert.Equal(request.RevisionId, response.RevisionId);
            using var json = JsonDocument.Parse(response.Json.Memory);
            var logging = json.RootElement.GetProperty("Logging"u8);
            Assert.Equal(expectedLevel, logging.GetProperty("Level"u8).GetString());
            Assert.Equal(expectedLevel == "Debug" ? 20 : 10, logging.GetProperty("TimeoutSeconds"u8).GetInt32());
            Assert.Equal(expectedSecret, logging.GetProperty("Password"u8).GetString());
            Assert.Equal("preserved", json.RootElement.GetProperty("Annotation"u8).GetString());
        }

        void Compose(IServiceCollection services)
        {
            if (mixedRelease)
            {
                services.Remove(Assert.Single(services, registration => registration.ServiceType == typeof(IWorkloadPlanDescriber)));
                services.AddSingleton<IWorkloadPlanDescriber>(reviewProbe);
            }
            services.Remove(Assert.Single(services, registration => registration.ServiceType == typeof(Microsoft.Extensions.Hosting.IHostedService) &&
                registration.ImplementationType == typeof(DirectPlanExpiryService)));
            services.AddDbContextFactory<ManifestCatalogDbContext>(options => options.AddInterceptors(retirementProbe));
            services.Remove(Assert.Single(services, registration =>
                registration.ServiceType == typeof(IProviderPreflightHandler) && registration.ImplementationType == typeof(KubernetesPreflightHandler)));
            services.AddInternalKubernetesFixturePreflight(provider => new InternalKubernetesFixturePreflight(
                provider.GetRequiredService<KubernetesProviderConfigurationCodec>(), provider.GetRequiredService<ISecretStore>(),
                kubernetes.CheckFixtureConfigurationAsync));
            services.AddSingleton<InternalDurableActions>(provider => new(
                provider.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(),
                [create, identity, update],
                provider.GetServices<IProviderConfigurationCodec>(), provider.GetServices<IExternalOperationOutputContract>(),
                provider.GetRequiredService<DurableActionAdmission>(), provider.GetRequiredService<DurableOperationSerialization>(),
                provider.GetRequiredService<TimeProvider>(), configurationPreparation: provider.GetRequiredService<InternalWorkloadConfiguration>(),
                reuseVerifiers: provider.GetServices<IDurableResourceReuseVerifier>(),
                deletionRegistrations: mixedRelease ? provider.GetServices<IInternalDeletionHandler>() : []));
        }

        static RevisionReference Reference(ManifestRevisionRef revision) => new()
        {
            ApplicationRecordId = revision.ApplicationRecordId.ToString(),
            RevisionNumber = revision.RevisionNumber.Value
        };

        static async Task ImportProfileAsync(ManifestOperator.ManifestOperatorClient client, string profile, int revision,
            string variant, string path, JsonNode value, string secretName = "profile-secret-before")
        {
            var document = new JsonObject
            {
                ["apiVersion"] = "haby.dev/v1alpha1",
                ["kind"] = "ConfigurationProfile",
                ["metadata"] = new JsonObject { ["id"] = profile, ["revision"] = revision, ["variant"] = variant },
                ["spec"] = new JsonObject
                {
                    ["staticContributions"] = new JsonObject
                    {
                        ["settings"] = new JsonObject { ["documentRef"] = "settings", ["path"] = path, ["value"] = value }
                    }
                }
            };
            if (profile == "logging")
                document["spec"]!["staticContributions"]!["settings"]!["secretProjections"] = new JsonArray(new JsonObject
                {
                    ["path"] = "/Password", ["format"] = "string",
                    ["secretRef"] = new JsonObject { ["name"] = secretName, ["version"] = 1 }
                });
            Assert.Equal(ProfileStatus.Created, (await client.ImportProfileAsync(new()
            { Payload = ByteString.CopyFromUtf8(document.ToJsonString()) })).Status);
        }

        static async Task<string> Choose(ManifestOperator.ManifestOperatorClient client, string environment, JsonObject target,
            string? variant, string? version = null, string? expectedToken = null,
            (string Id, string Variant)? additionalProfile = null)
        {
            var decisions = new JsonArray();
            if (variant is not null) decisions.Add(Use("logging", variant));
            if (additionalProfile is { } another) decisions.Add(Use(another.Id, another.Variant));
            var payload = new JsonObject
            {
                ["apiVersion"] = "haby.dev/v1alpha1",
                ["kind"] = "ConfigurationProfileAssignment",
                ["spec"] = new JsonObject
                {
                    ["target"] = target.DeepClone(),
                    ["decisions"] = decisions
                }
            };
            var request = new ApplyProfileAssignmentRequest
            {
                Environment = environment,
                Payload = ByteString.CopyFromUtf8(payload.ToJsonString())
            };
            if (version is not null) request.ApplicationVersion = version;
            if (expectedToken is null) request.ExpectedAbsence = true;
            else request.ExpectedConcurrencyToken = expectedToken;
            var reply = await client.ApplyProfileAssignmentAsync(request);
            Assert.Equal(expectedToken is null ? ProfileAssignmentStatus.Created : ProfileAssignmentStatus.Updated, reply.Status);
            return reply.Assignment.ConcurrencyToken;

            static JsonObject Use(string profile, string variant) => new()
            {
                ["kind"] = "use",
                ["profileRef"] = new JsonObject { ["profileId"] = profile, ["variant"] = variant }
            };
        }
    }
}
