using Haby.Application;
using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Haby.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using System.Text.RegularExpressions;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class PostgreSqlPairImportTests
{
    [Fact]
    public async Task Correction_migration_preserves_confirmed_import_history_and_seeds_current_authority()
    {
        var pair = await ExistingPair();
        var setup = await Prepare(pair, PostgreSqlTransportMode.Disable);
        string receipt;
        string inputs;
        Guid[] management;
        await using (var execute = Services(setup.Connection))
        {
            Assert.Null((await execute.GetRequiredService<DurableGenerationRunner>().RunAsync(setup.Commit.DeploymentId, setup.Commit.Generation, default)).StopOutcome);
            await using var db = await execute.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            receipt = (await db.ResourceObservationReceipts.AsNoTracking().SingleAsync()).Document;
            inputs = (await db.DeploymentGenerations.AsNoTracking().SingleAsync()).ProviderInputsJson;
            management = await db.ResourceManagement.AsNoTracking().OrderBy(x => x.Resource).Select(x => x.Id).ToArrayAsync();
        }
        // ADR-033 requires a fresh catalog across the observation-model reset boundary.
        // Verify current-build restart and immutable correction authority instead of
        // downgrading confirmed history into a superseded alpha schema.
        await using (var up = Services(setup.Connection))
            await up.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        await using var restart = Services(setup.Connection);
        await using (var db = await restart.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            Assert.Equal(receipt, (await db.ResourceObservationReceipts.AsNoTracking().SingleAsync()).Document);
            Assert.Equal(inputs, (await db.DeploymentGenerations.AsNoTracking().SingleAsync()).ProviderInputsJson);
            Assert.Equal(management, await db.CurrentResourceManagement.AsNoTracking().OrderBy(x => x.Resource).Select(x => x.Id).ToArrayAsync());
            Assert.Equal(setup.Staged.Id, (await db.ProtectedCredentialOwners.AsNoTracking().SingleAsync()).Stage);
            Assert.Equal(1, (await db.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }
        Assert.NotNull(await restart.GetRequiredService<IResourceObservationAcceptance>().FindAsync(setup.Key, default));
        Assert.NotNull(await restart.GetRequiredService<IApplicationCredentialReader>().FindAsync(setup.Owner, setup.Staged.Reference, default));
        await DeliveredConnection(restart, setup, pair);
    }

    private static async Task AssertCurrentCorrectionSchemaStable(ServiceProvider services)
    {
        // Cross-alpha downgrades are outside ADR-033. Initialization of the current
        // model must preserve live correction state and the complete current schema.
        string[] applied;
        await using (var before = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            applied = (await before.Database.GetAppliedMigrationsAsync()).ToArray();
        await services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        await using var after = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(applied, (await after.Database.GetAppliedMigrationsAsync()).ToArray());
        Assert.Contains(applied, x => x.EndsWith("_ResourceObservationKernel", StringComparison.Ordinal));
        Assert.True(await after.DirectPlanImportGroups.AnyAsync());
    }

    [Fact]
    public async Task Failed_unconfirmed_import_corrects_to_next_generation_without_rewriting_history_or_external_state()
    {
        var pair = await ExistingPair();
        await using var passwordGuard = await PasswordGuard(pair);
        var before = await Snapshot(pair);
        await VerificationLogging();
        var rejected = Guid.NewGuid().ToString("N");
        var setup = await Prepare(pair, PostgreSqlTransportMode.Disable, password: rejected);
        string originalInputs;
        string originalGraph;
        await using (var fail = Services(setup.Connection))
        {
            Assert.Equal(DurableExecutionOutcome.Failed, (await fail.GetRequiredService<DurableGenerationRunner>()
                .RunAsync(setup.Commit.DeploymentId, setup.Commit.Generation, default)).StopOutcome);
            await using var db = await fail.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            var original = await db.DeploymentGenerations.AsNoTracking().SingleAsync();
            originalInputs = original.ProviderInputsJson; originalGraph = original.GraphJson;
        }
        await AssertNoUsableCredential(setup);
        PreparedResourceImportGroup binding;
        DurablePlanCommit corrected;
        ProtectedCredentialReference candidate;
        DurablePlan correctionPlan;
        await using (var create = Services(setup.Connection))
        {
            var prepared = await create.GetRequiredService<PrepareResourceImport>().ExecuteAsync(new(Guid.NewGuid(), setup.Owner.EnvironmentRecordId,
                setup.Plan.Inputs.Revision, PostgreSqlImportPreparer.Encode(new(pair.Database, pair.Login, pair.Input.Schema)))
            { CredentialSlot = "application-password", SelectedResources = [ManifestLocalId.Create("db"), ManifestLocalId.Create("app-login")] }, default);
            Assert.Equal(ResourceImportPreparationStatus.Prepared, prepared.Status);
            binding = Assert.IsType<PreparedResourceImportGroup>(prepared.Binding);
            using var material = Material(pair.Password);
            var planner = create.GetRequiredService<PostgreSqlDurableDeploymentPlanner>();
            var planned = await planner.CreateDirectPlanAsync(setup.Owner.EnvironmentRecordId, setup.Plan.Inputs.Revision,
                new DeploymentPrecondition.ExpectedGeneration(setup.Commit.Generation), "planning-operator", [], default,
                preparedImports: [(binding, material)], mode: DeploymentAdmissionMode.Operator);
            Assert.Equal(DurablePlanStatus.Planned, planned.Status);
            correctionPlan = Assert.IsType<DurablePlan>(planned.Plan);
            candidate = correctionPlan.Inputs.Acquisitions.Resource(setup.Owner.ResourceLocalId).Credential!;
            await AssertCurrentCorrectionSchemaStable(create);
            using var unavailable = await create.GetRequiredService<IProtectedApplicationCredentialIntake>().ResolveStagedAsync(candidate, setup.Owner, default);
            Assert.Null(unavailable);
            await using (var precommit = await create.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            {
                Assert.Equal(setup.Staged.Id, (await precommit.ProtectedCredentialOwners.AsNoTracking().SingleAsync()).Stage);
                Assert.Null((await precommit.ProtectedApplicationCredentials.AsNoTracking()
                    .SingleAsync(x => x.Id == setup.Staged.Id)).ConfirmedReceipt);
            }
            Assert.Equal(DurablePlanCurrentStatus.Current, await planner.CheckPlanAsync(correctionPlan.Id, default));
            corrected = Assert.IsType<DurableCommitResult.Committed>(await ((PostgreSqlDurableDesiredStateCommitter)
                create.GetRequiredService<IDurableDesiredStateCommitter>()).CommitDirectPlanAsync(
                    correctionPlan.Id, "committing-operator", default)).Commit;
            Assert.Equal(setup.Commit.DeploymentId, corrected.DeploymentId);
            Assert.Equal(2, corrected.Generation.Value);
        }
        await using (var restart = Services(setup.Connection))
        {
            await AssertCurrentCorrectionSchemaStable(restart);
            using var oldUnavailable = await restart.GetRequiredService<IProtectedApplicationCredentialIntake>().ResolveStagedAsync(setup.Staged, setup.Owner, default);
            Assert.Null(oldUnavailable);
            var replay = Assert.IsType<DurableCommitResult.Committed>(await ((PostgreSqlDurableDesiredStateCommitter)
                restart.GetRequiredService<IDurableDesiredStateCommitter>()).CommitDirectPlanAsync(
                    correctionPlan.Id, "retry-operator", default)).Commit;
            Assert.Equal(corrected, replay);
            Assert.Null((await restart.GetRequiredService<DurableGenerationRunner>().RunAsync(corrected.DeploymentId, corrected.Generation, default)).StopOutcome);
            var history = await restart.GetRequiredService<IDurableOperationJournal>().ProgressAsync(setup.Commit.DeploymentId, setup.Commit.Generation, default);
            Assert.NotNull(history);
            Assert.Null(history.ResourcesReady);
            Assert.Equal(2, history.DesiredGeneration);
            Assert.Equal(DurableExecutionOutcome.InputUnavailable, (await restart.GetRequiredService<DurableGenerationRunner>()
                .RunAsync(setup.Commit.DeploymentId, setup.Commit.Generation, default)).StopOutcome);
            using var oldConsumer = await restart.GetRequiredService<ISecretStore>().ResolveAsync(
                new(new SecretOwner.Resource(setup.Owner), SecretPurpose.ApplicationLogin), setup.Staged.Reference, default);
            Assert.Null(oldConsumer);
            Assert.Null(await restart.GetRequiredService<IApplicationCredentialReader>().FindAsync(setup.Owner, setup.Staged.Reference, default));
            Assert.NotNull(await restart.GetRequiredService<IApplicationCredentialReader>().FindAsync(setup.Owner, candidate.Reference, default));
            await DeliveredConnection(restart, new(setup.Connection, corrected, correctionPlan, setup.Owner, candidate, binding.GroupId), pair);
            await using var db = await restart.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Equal(2, await db.DeploymentGenerations.CountAsync());
            Assert.Equal(4, await db.ResourceManagement.CountAsync());
            Assert.Equal(2, await db.CurrentResourceManagement.CountAsync());
            Assert.All(await db.CurrentResourceManagement.ToArrayAsync(), x => Assert.Equal(2, x.SourceGeneration));
            var original = await db.DeploymentGenerations.AsNoTracking().SingleAsync(x => x.Generation == 1);
            Assert.Equal(originalInputs, original.ProviderInputsJson); Assert.Equal(originalGraph, original.GraphJson);
            Assert.False(await db.ProtectedApplicationCredentials.AsNoTracking().AnyAsync(x => x.Id == setup.Staged.Id));
            Assert.NotNull((await db.ProtectedApplicationCredentials.AsNoTracking().SingleAsync(x => x.Id == candidate.Id)).ConfirmedReceipt);
            Assert.Equal(2, (await db.ResourceObservationReceipts.AsNoTracking().SingleAsync()).Generation);
            var audit = await db.Set<UnusedWorkloadSupersessionRow>().AsNoTracking().SingleAsync();
            Assert.Equal(Guid.Parse(setup.Commit.DeploymentId.ToString()), audit.DeploymentId);
            Assert.Equal(1, audit.Generation);
            Assert.Equal(2, audit.SuccessorGeneration);
            var initialPlanId = Guid.Parse(setup.Plan.Id.ToString());
            var correctedPlanId = Guid.Parse(correctionPlan.Id.ToString());
            Assert.True(await db.DirectPlanImportGroups.AsNoTracking().AnyAsync(x => x.Plan == initialPlanId && x.Group == setup.Request));
            Assert.Equal("tester", (await db.DeploymentPlanCommits.AsNoTracking().SingleAsync(x => x.PlanId == initialPlanId)).ActorId);
            Assert.Equal("committing-operator", (await db.DeploymentPlanCommits.AsNoTracking().SingleAsync(x => x.PlanId == correctedPlanId)).ActorId);
            Assert.Equal(original.Fingerprint, (await db.DurablePlans.AsNoTracking().SingleAsync(x => x.Id == correctedPlanId)).DirectReplacementFingerprint);
            Assert.Equal(2, (await db.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
        }
        Assert.True(before == await Snapshot(pair), "Correction changed existing external identities, owners, ACLs or data.");
        Assert.True(await PasswordUnchanged(passwordGuard, pair), "Correction changed the existing external password verifier.");
        var logs = await fixture.ReadServerLogsAsync();
        Assert.False(logs.Contains(pair.Password, StringComparison.Ordinal) || logs.Contains(rejected, StringComparison.Ordinal), "Credential material appeared in server logs.");
        var verification = logs.Split('\n').Where(x => x.StartsWith(PostgreSqlImportVerifier.ApplicationName + "|" + pair.Database + "|", StringComparison.Ordinal)).ToArray();
        Assert.NotEmpty(verification);
        Assert.False(Regex.IsMatch(string.Join('\n', verification), @"(?:statement:|execute[^:]*:)\s*(?:CREATE|ALTER|GRANT|REVOKE|DROP|TRUNCATE|INSERT|UPDATE|DELETE)\b", RegexOptions.IgnoreCase),
            "Correction verification dispatched an external mutation command.");
        for (var attack = 0; attack < 3; attack++)
        {
            await using var guard = Services(setup.Connection);
            await using var db = await guard.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            if (attack == 0)
            {
                (await db.DeploymentPlanCommits.SingleAsync(x => x.Generation == 2)).ActorId = "must-not-rewrite-history";
                var refused = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
                var error = Assert.IsType<PostgresException>(refused.InnerException);
                Assert.Equal(PostgresErrorCodes.RaiseException, error.SqlState);
                Assert.Equal("Deployment planning records are immutable", error.MessageText);
            }
            else
            {
                if (attack == 1) (await db.ProtectedCredentialOwners.SingleAsync()).Request = Guid.NewGuid();
                else (await db.ResourceManagementHeads.FirstAsync()).Management = Guid.NewGuid();
                await Assert.ThrowsAsync<InvalidOperationException>(() => db.SaveChangesAsync());
            }
        }
    }
}
