using System.Data.Common;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Google.Protobuf;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Haby.PostgreSql;
using System.Text.Json.Nodes;
using Haby.Operator.Contracts;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    [Fact]
    public async Task Public_precommit_import_correction_accepts_corrected_revision_after_failed_plan_and_preserves_history()
    {
        var pair = await ExistingPair();
        var setup = await Prepare(pair, Haby.PostgreSql.PostgreSqlTransportMode.Disable);
        var before = await Snapshot(pair);
        using var key = RSA.Create(2048);
        using var root = Root(key, "haby-cross-revision-" + Guid.NewGuid().ToString("N"));
        using var publicRoot = X509CertificateLoader.LoadCertificate(root.RawData);
        var (pem, privateKey) = Leaf(root, true);
        using var certificate = X509Certificate2.CreateFromPem(pem, privateKey);
        var path = Path.Combine(Path.GetTempPath(), "haby-cross-revision-" + Guid.NewGuid().ToString("N") + ".pfx");
        await File.WriteAllBytesAsync(path, certificate.Export(X509ContentType.Pfx, "test-only"));
        try
        {
            var application = "cross-revision-" + Guid.NewGuid().ToString("N")[..12];
            RevisionReference nextReference;
            string planId;
            CommitReply accepted;
            await using (var host = await StartPublicImportHost(setup.Connection, path, null))
            {
                using var channel = PublicImportChannel(host, publicRoot, false);
                var client = OperatorTestCredentials.Client(channel);
                var bad = Declaration(application);
                // The declaration is accepted but its named slot has no matching Profile decision.
                var binding = bad["manifest"]!["spec"]!["components"]!["worker"]!["bindings"]!["use"]!.AsObject();
                binding.Remove("documentProjections");
                binding["configurationSlot"] = "missing-layout";
                var imported = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFrom(PostgreSqlPairPlanningTests.Bytes(bad)) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
                var firstReference = imported.Created.Revision.Reference;
                var failed = await Plan(client, firstReference);
                Assert.Equal(PlanningStatus.ConfigurationRefused, failed.Status);
                Assert.Null(failed.Plan);
                var applicationId = Guid.Parse(firstReference.ApplicationRecordId);
                await using (var verify = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
                {
                    Assert.False(await verify.ProtectedCredentialOwners.AnyAsync(x => x.Application == applicationId));
                    Assert.False(await verify.ProtectedApplicationCredentials.AnyAsync(x => x.Application == applicationId));
                    Assert.False(await verify.DurablePlans.AnyAsync(x => x.ApplicationRecordId == applicationId));
                    Assert.False(await verify.ApplicationDeployments.AnyAsync(x => x.ApplicationRecordId == applicationId));
                }
                var good = Declaration(application);
                good["applicationVersion"] = "v2";
                var corrected = await client.ImportAsync(new() { OriginalEnvelope = ByteString.CopyFrom(PostgreSqlPairPlanningTests.Bytes(good)) });
                Assert.Equal(ImportReply.OutcomeOneofCase.Created, corrected.OutcomeCase);
                nextReference = corrected.Created.Revision.Reference;
                Assert.Equal(firstReference.ApplicationRecordId, nextReference.ApplicationRecordId);
                Assert.NotEqual(firstReference.RevisionNumber, nextReference.RevisionNumber);
                var plan = await Plan(client, nextReference);
                Assert.Equal(PlanningStatus.Planned, plan.Status);
                planId = plan.Plan.PlanId;
                Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = planId })).Status);
                accepted = await client.CommitPlanAsync(new() { PlanId = planId });
                Assert.Equal(CommitStatus.Committed, accepted.Status);
                Assert.Equal(nextReference, (await client.GetGenerationAsync(new() { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation })).DesiredGeneration.Reference);
                Assert.Equal(1, accepted.Commit.Generation);
                var execution = await client.ExecuteGenerationAsync(new() { DeploymentId = accepted.Commit.DeploymentId, Generation = accepted.Commit.Generation });
                Assert.Equal(GenerationExecutionStatus.Succeeded, execution.Status);
            }
            await using (var restart = await StartPublicImportHost(setup.Connection, path, null))
            {
                using var channel = PublicImportChannel(restart, publicRoot, false);
                var client = OperatorTestCredentials.Client(channel);
                Assert.Equal(nextReference, (await client.GetPlanAsync(new() { PlanId = planId })).Plan.Reference);
                var replay = await client.CommitPlanAsync(new() { PlanId = planId });
                Assert.Equal(accepted.Commit, replay.Commit);
                await using var verify = await restart.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
                var applicationId = Guid.Parse(nextReference.ApplicationRecordId);
                var owner = await verify.ProtectedCredentialOwners.AsNoTracking().SingleAsync(x => x.Application == applicationId);
                var credential = Assert.Single(await verify.ProtectedApplicationCredentials.AsNoTracking()
                    .Where(x => x.Application == applicationId).Select(x => new { x.Request, x.ConfirmedReceipt }).ToArrayAsync());
                Assert.Equal(owner.Request, credential.Request);
                Assert.NotNull(credential.ConfirmedReceipt);

            }
            Assert.Equal(before, await Snapshot(pair));

            async Task<PlanningReply> Plan(ManifestOperator.ManifestOperatorClient client, RevisionReference revision)
            {
                var request = DirectImportPlan(revision, pair);
                try { return await client.CreatePlanAsync(request); }
                finally { request.Acquisitions.ProtectedInputs.Clear(); }
            }
        }
        finally { File.Delete(path); }
    }
    private static async Task<ManifestRevisionRef> CorrectedRevision(ServiceProvider services, ManifestRevisionRef previous)
    {
        var accepted = (await services.GetRequiredService<IManifestRevisionQuery>().FindAsync(previous))!;
        var envelope = Declaration(accepted.ApplicationId.Value); envelope["applicationVersion"] = "v2";
        // A real immutable declaration change, not just a version label.
        envelope["manifest"]!["spec"]!["components"]!["worker"]!["documents"]!["settings"]!["template"] = new JsonObject { ["Corrected"] = true };
        return Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(services.GetRequiredService<IManifestImportStore>(),
            new([PostgreSqlDatabaseContract.Definition, PostgreSqlApplicationLoginContract.Definition], [], [], [new(PostgreSqlConnectionRendering.Renderer)]), TimeProvider.System)
            .ExecuteAsync(PostgreSqlPairPlanningTests.Bytes(envelope), "revision-author")).ManifestRevisionRef;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Private_competing_revisions_keep_first_exact_commit_after_transaction_failure(bool afterCommit)
    {
        var pair = await ExistingPair();
        var before = await Snapshot(pair);
        var (catalog, environment, revision) = await PrepareCatalog(PostgreSqlTransportMode.Disable, null, null);
        await using var inspect = Services(catalog);
        var next = await CorrectedRevision(inspect, revision);
        var original = await ProposePairRevision(inspect, pair, environment, revision);
        var corrected = await ProposePairRevision(inspect, pair, environment, next);
        Assert.NotEqual(original.Id, corrected.Id);
        var exact = Guid.Parse(corrected.Id.ToString());
        var fault = new CommitResponseFault(exact, afterCommit);
        await using (var act = Services(catalog, configure: services => services.AddSingleton<IDbContextFactory<ManifestCatalogDbContext>>(
            new CandidateFaultContextFactory(catalog, fault))))
        {
            var committer = (PostgreSqlDurableDesiredStateCommitter)act.GetRequiredService<IDurableDesiredStateCommitter>();
            await Assert.ThrowsAsync<IOException>(() => committer.CommitDirectPlanAsync(corrected.Id, "first", default).AsTask());
        }
        Assert.True(fault.Triggered);
        await using var restart = Services(catalog);
        await using var db = await restart.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(2, await db.DurablePlans.CountAsync());
        Assert.Equal(2, await db.ProtectedApplicationCredentials.CountAsync());
        Assert.Equal(afterCommit ? 1 : 0, await db.DeploymentPlanCommits.CountAsync());
        Assert.Equal(afterCommit ? 1 : 0, await db.ProtectedCredentialOwners.CountAsync());
        Assert.Equal(afterCommit ? 1 : 0, await db.DeploymentGenerations.CountAsync());
        var replay = (PostgreSqlDurableDesiredStateCommitter)restart.GetRequiredService<IDurableDesiredStateCommitter>();
        var winner = Assert.IsType<DurableCommitResult.Committed>(await replay.CommitDirectPlanAsync(corrected.Id, "retry", default)).Commit;
        Assert.Equal(corrected.Id, winner.PlanId);
        Assert.Equal(1, winner.Generation.Value);
        Assert.Equal(afterCommit ? "first" : "retry", winner.ActorId);
        Assert.Equal(winner, Assert.IsType<DurableCommitResult.Committed>(await replay.CommitDirectPlanAsync(corrected.Id, "later", default)).Commit);
        Assert.Equal(PlanCommitStaleReason.DeploymentPreconditionChanged,
            Assert.IsType<DurableCommitResult.PlanStale>(await replay.CommitDirectPlanAsync(original.Id, "late", default)).Reason);

        var owner = await db.ProtectedCredentialOwners.AsNoTracking().SingleAsync();
        var selected = corrected.Inputs.Acquisitions.Resources.Single(x => x.Credential is not null);
        Assert.Equal(selected.Credential!.Id, owner.Stage);
        Assert.Equal(selected.ImportGroupId, owner.Request);
        Assert.Equal(next.RevisionNumber.Value, (await db.DeploymentGenerations.AsNoTracking().SingleAsync()).RevisionNumber);
        Assert.Empty(await db.OperationOutputs.ToArrayAsync());
        Assert.Empty(await db.ResourceObservationReceipts.ToArrayAsync());
        Assert.False(await db.Secrets.AnyAsync(x => x.Purpose == nameof(SecretPurpose.ApplicationLogin)));
        var execution = await restart.GetRequiredService<DurableGenerationRunner>()
            .RunAsync(winner.DeploymentId, winner.Generation, default);
        Assert.Null(execution.StopOutcome);
        Assert.Equal(1, execution.Progress!.AppliedGeneration);
        Assert.Equal(next, (await replay.FindGenerationAsync(winner.DeploymentId, winner.Generation, default))!.Inputs.Revision);
        await DeliveredConnection(restart, new(catalog, winner, corrected,
            new(environment, next.ApplicationRecordId, selected.Resource), selected.Credential, owner.Request), pair);
        Assert.True(before == await Snapshot(pair), "Accepting and observing the corrected revision altered existing external resources.");
    }

    private static async Task<DurablePlan> ProposePairRevision(ServiceProvider services, Pair pair,
        EnvironmentRecordId environment, ManifestRevisionRef target, DeploymentPrecondition? precondition = null)
    {
        var args = new ResourceImportPreparationRequest(Guid.CreateVersion7(), environment, target,
            PostgreSqlImportPreparer.Encode(new(pair.Database, pair.Login, pair.Input.Schema)))
        { CredentialSlot = "application-password", SelectedResources = [ManifestLocalId.Create("db"), ManifestLocalId.Create("app-login")] };
        var prepared = await services.GetRequiredService<PrepareResourceImport>().ExecuteAsync(args, default);
        using var material = Material(pair.Password);
        var result = await services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>().CreateDirectPlanAsync(
            environment, target, precondition ?? new DeploymentPrecondition.ExpectedAbsence(), "planner", [], default,
            preparedImports: [(Assert.IsType<PreparedResourceImportGroup>(prepared.Binding), material)]);
        Assert.Equal(DurablePlanStatus.Planned, result.Status);
        return Assert.IsType<DurablePlan>(result.Plan);
    }

    private sealed class CommitResponseFault(Guid plan, bool afterCommit) : DbTransactionInterceptor
    {
        public bool Triggered { get; private set; }

        private bool Capture(DbContext? context) =>
            !Triggered && context is not null && context.ChangeTracker.Entries<DeploymentPlanCommitRow>().Any(x => x.Entity.PlanId == plan);

        public override ValueTask<InterceptionResult> TransactionCommittingAsync(DbTransaction transaction, TransactionEventData eventData,
            InterceptionResult result, CancellationToken cancellationToken = default)
        {
            if (!afterCommit && Capture(eventData.Context))
            {
                Triggered = true;
                throw new IOException("Injected direct Commit failure.");
            }
            return ValueTask.FromResult(result);
        }

        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (afterCommit && Capture(eventData.Context))
            {
                Triggered = true;
                throw new IOException("Injected lost direct Commit response.");
            }
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData("post-commit", DurablePlanStatus.PlanInputUnavailable)]
    [InlineData("stale-absence", DurablePlanStatus.PlanStale)]
    [InlineData("confirmed-import", DurablePlanStatus.UnsupportedShape)]
    [InlineData("other-application", DurablePlanStatus.InvalidInput)]
    [InlineData("other-environment", DurablePlanStatus.InvalidInput)]
    [InlineData("other-resource", DurablePlanStatus.InvalidInput)]
    [InlineData("invalid-successor", DurablePlanStatus.InvalidInput)]
    public async Task Cross_revision_correction_preserves_scope_and_failed_successor_does_not_take_ownership(string fault, DurablePlanStatus expected)
    {
        var pair = await ExistingPair();
        var (catalog, environment, previousRevision) = await PrepareCatalog(PostgreSqlTransportMode.Disable, null, null);
        await using var services = Services(catalog);
        var original = await ProposePairRevision(services, pair, environment, previousRevision);
        var committer = (PostgreSqlDurableDesiredStateCommitter)services.GetRequiredService<IDurableDesiredStateCommitter>();
        var winner = Assert.IsType<DurableCommitResult.Committed>(await committer.CommitDirectPlanAsync(original.Id, "first", default)).Commit;
        if (fault == "confirmed-import")
            Assert.Null((await services.GetRequiredService<DurableGenerationRunner>()
                .RunAsync(winner.DeploymentId, winner.Generation, default)).StopOutcome);

        var revision = fault is "post-commit" or "stale-absence" or "confirmed-import"
            ? await CorrectedRevision(services, previousRevision)
            : previousRevision;
        var prepared = await services.GetRequiredService<PrepareResourceImport>().ExecuteAsync(new(Guid.CreateVersion7(), environment, revision,
            PostgreSqlImportPreparer.Encode(new(pair.Database, pair.Login, pair.Input.Schema)))
        { CredentialSlot = "application-password", SelectedResources = [ManifestLocalId.Create("db"), ManifestLocalId.Create("app-login")] }, default);
        var binding = Assert.IsType<PreparedResourceImportGroup>(prepared.Binding);
        if (fault == "other-application")
            binding = binding with { Revision = ManifestRevisionRef.Create(ApplicationRecordId.New(), revision.RevisionNumber) };
        else if (fault == "other-environment")
            binding = binding with { Environment = EnvironmentRecordId.New() };
        else if (fault == "other-resource")
            binding = binding with { CredentialResource = ManifestLocalId.Create("unknown-resource") };
        else if (fault == "invalid-successor")
            binding = binding with { Input = new(binding.Input.Resources.Where(x => x.Resource != binding.CredentialResource)) };

        DeploymentPrecondition precondition = fault == "stale-absence" ? new DeploymentPrecondition.ExpectedAbsence()
            : new DeploymentPrecondition.ExpectedGeneration(winner.Generation);
        using var material = Material(pair.Password);
        var result = await services.GetRequiredService<PostgreSqlDurableDeploymentPlanner>().CreateDirectPlanAsync(environment, revision,
            precondition, "refused", [], default, preparedImports: [(binding, material)]);
        Assert.Equal(expected, result.Status);
        Assert.Null(result.Plan);
        await using var check = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var candidate = original.Inputs.Acquisitions.Resources.Single(x => x.Credential is not null);
        Assert.Equal(candidate.Credential!.Id, (await check.ProtectedCredentialOwners.AsNoTracking().SingleAsync()).Stage);
        Assert.Equal(Guid.Parse(original.Id.ToString()), (await check.DurablePlans.AsNoTracking().SingleAsync()).Id);
        Assert.False(await check.ProtectedApplicationCredentials.AsNoTracking().AnyAsync(x => x.Request == binding.GroupId));
        Assert.False(await check.DirectPlanImportGroups.AsNoTracking().AnyAsync(x => x.Group == binding.GroupId));
        Assert.Empty(await check.Set<UnusedWorkloadSupersessionRow>().ToArrayAsync());
        Assert.Equal(1, (await check.ApplicationDeployments.AsNoTracking().SingleAsync()).DesiredGeneration);
    }

    [Fact]
    public async Task Cross_revision_cancelled_commit_rolls_back_owner_and_supersession_before_retry()
    {
        var pair = await ExistingPair();
        var (catalog, environment, revision) = await PrepareCatalog(PostgreSqlTransportMode.Disable, null, null);
        await using var inspect = Services(catalog);
        var previous = await ProposePairRevision(inspect, pair, environment, revision);
        var replacement = await ProposePairRevision(inspect, pair, environment, await CorrectedRevision(inspect, revision));
        var exact = Guid.Parse(replacement.Id.ToString());
        using var cancel = new CancellationTokenSource();
        var fault = new CancelDirectBeforeCommit(exact, cancel);
        await using (var act = Services(catalog, configure: services => services.AddSingleton<IDbContextFactory<ManifestCatalogDbContext>>(
            new CandidateFaultContextFactory(catalog, fault))))
        {
            var committer = (PostgreSqlDurableDesiredStateCommitter)act.GetRequiredService<IDurableDesiredStateCommitter>();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => committer.CommitDirectPlanAsync(replacement.Id, "cancelled", cancel.Token).AsTask());
        }
        Assert.True(fault.Cancelled);

        await using var restart = Services(catalog);
        await using var check = await restart.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(2, await check.ProtectedApplicationCredentials.CountAsync());
        Assert.Empty(await check.ProtectedCredentialOwners.ToArrayAsync());
        Assert.Empty(await check.DeploymentPlanCommits.ToArrayAsync());
        Assert.Empty(await check.DeploymentGenerations.ToArrayAsync());
        Assert.Empty(await check.Set<UnusedWorkloadSupersessionRow>().ToArrayAsync());
        var replay = (PostgreSqlDurableDesiredStateCommitter)restart.GetRequiredService<IDurableDesiredStateCommitter>();
        var accepted = Assert.IsType<DurableCommitResult.Committed>(await replay.CommitDirectPlanAsync(replacement.Id, "retry", default)).Commit;
        Assert.Equal(replacement.Id, accepted.PlanId);
        Assert.Equal("retry", accepted.ActorId);
        var candidate = replacement.Inputs.Acquisitions.Resources.Single(x => x.Credential is not null);
        Assert.Equal(candidate.Credential!.Id, (await check.ProtectedCredentialOwners.AsNoTracking().SingleAsync()).Stage);
        Assert.IsType<DurableCommitResult.PlanStale>(await replay.CommitDirectPlanAsync(previous.Id, "late", default));
        Assert.Empty(await check.ResourceObservationReceipts.ToArrayAsync());
        Assert.Empty(await check.OperationOutputs.ToArrayAsync());
    }

    private sealed class CancelDirectBeforeCommit(Guid plan, CancellationTokenSource source) : SaveChangesInterceptor
    {
        internal bool Cancelled { get; private set; }

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (!Cancelled && eventData.Context!.ChangeTracker.Entries<DeploymentPlanCommitRow>().Any(x => x.Entity.PlanId == plan))
            {
                Cancelled = true;
                source.Cancel();
            }
            return ValueTask.FromResult(result);
        }
    }
}
