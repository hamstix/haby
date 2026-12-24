using Haby.Application;
using Haby.Persistence.PostgreSql;
using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    private static InternalRuntimePublication Publications(ServiceProvider services, IInternalActionHandler handler) =>
        new(services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(), ConfigurationPreparation(services).Preparation,
            IdentityActions(services, handler), services.GetRequiredService<TimeProvider>());
    private static RuntimePublicationRequest Revoke(RuntimePublicationRequest published, Guid? token, string? key = null) =>
        published with { Key = key ?? "revoke-" + Guid.NewGuid().ToString("N"), Operation = RuntimePublicationOperation.RevokePermission, ExpectedToken = token, Origin = null };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Runtime_publication_uses_actual_initial_and_mixed_preparation_and_survives_restore(bool initial)
    {
        var scenario = await InternalScenarioAsync(initialOnly: initial, configureManifest: e => ConfiguredDocuments(e, secondDocument: true, shared: true));
        var handler = new IdentityFixture(); RuntimePublicationRequest[] requests; RuntimePublicationResult[] first;
        await using (var services = InternalServices(scenario.Connection, scenario.Time))
        {
            await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
            Assert.Equal(2, (await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default)).Count);
            var publication = Publications(services, handler);
            requests = await publication.PreparationRequestsAsync(scenario.Commit, "tester", default);
            Assert.Equal(4, requests.Length); Assert.Equal(2, requests.Select(x => x.Binding).Distinct().Count());
            var batch = await new InternalRuntimePublicationPreparation(publication).PrepareAsync(scenario.Commit, "tester", default);
            Assert.Null(batch.Failed); Assert.Null(batch.Reason); first = batch.Completed.ToArray();
            Assert.All(first, x => Assert.Equal(RuntimePublicationOutcome.Published, x.Receipt.Outcome));
            foreach (var request in requests)
            {
                var authority = await publication.AuthorizeMetadataAsync(request.Binding, request.Revision!.Value, default);
                Assert.NotNull(authority); Assert.Equal(request.Origin!.Workload, authority.Workload);
            }
            var revocation = await publication.ApplyAsync(Revoke(requests[0], first[0].CurrentPermission!.Token), default);
            Assert.Equal("Revoked", revocation.CurrentPermission!.Status);
            Assert.NotNull(await publication.AuthorizeMetadataAsync(requests[1].Binding, requests[1].Revision!.Value, default));
        }
        var restored = await RestoreRuntimeCatalog(scenario.Connection);
        await using var restarted = InternalServices(restored, scenario.Time);
        await restarted.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        var saved = await Publications(restarted, handler).ApplyAsync(requests[0], default);
        Assert.Equal(first[0].Receipt, saved.Receipt); Assert.Equal("Revoked", saved.CurrentPermission!.Status);
        Assert.Null(await Publications(restarted, handler).AuthorizeMetadataAsync(requests[0].Binding, requests[0].Revision!.Value, default));
        await using var verify = await restarted.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(4, await verify.RuntimeConfigurationPermissions.CountAsync());
        Assert.Equal(5, await verify.RuntimePublicationReceipts.CountAsync()); Assert.Empty(await verify.ConfigurationAccess.AsNoTracking().ToArrayAsync());
        Assert.Equal(initial ? null : (long?)1, (await verify.ApplicationDeployments.AsNoTracking().SingleAsync()).AppliedGeneration);
    }

    [Fact]
    public async Task Old_publication_and_automatic_preparation_cannot_repair_revoke_or_reactivate_binding()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        var publication = Publications(services, handler); var request = Assert.Single(await publication.PreparationRequestsAsync(scenario.Commit, "tester", default));
        Assert.Null(await publication.AuthorizeMetadataAsync(request.Binding, request.Revision!.Value, default));
        var first = await publication.ApplyAsync(request, default);
        var alreadyAuthorized = await publication.AuthorizeMetadataAsync(request.Binding, request.Revision.Value, default);
        Assert.NotNull(alreadyAuthorized);
        var revoked = await publication.ApplyAsync(Revoke(request, first.CurrentPermission!.Token), default);
        var old = await publication.ApplyAsync(request, default);
        Assert.Equal(first.Receipt, old.Receipt); Assert.Equal(revoked.CurrentPermission, old.CurrentPermission);
        Assert.Null(await publication.AuthorizeMetadataAsync(request.Binding, request.Revision.Value, default));
        Assert.Equal(request.Revision.Value, alreadyAuthorized.Revision); // An earlier context is not retroactively erased.
        var batch = await new InternalRuntimePublicationPreparation(publication).PrepareAsync(scenario.Commit, "tester", default);
        Assert.NotNull(batch.Failed); Assert.Empty(batch.Completed);
        var republished = await publication.ApplyAsync(request with { Key = "explicit-republish", ExpectedToken = revoked.CurrentPermission!.Token }, default);
        Assert.Equal(RuntimePublicationOutcome.Published, republished.Receipt.Outcome);
        var bindingRevoke = new RuntimePublicationRequest("binding-revoke", RuntimePublicationOperation.RevokeBinding, request.Binding,
            null, republished.CurrentBinding.Token, "operator");
        var blocked = await publication.ApplyAsync(bindingRevoke, default);
        var identityReplay = Assert.Single(await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default));
        Assert.Equal(InternalActionOutcome.Refused, identityReplay.Result.Outcome); Assert.Equal("Revoked", identityReplay.CurrentBinding!.Status);
        Assert.Equal(1, handler.Writes);
        Assert.Null(await publication.AuthorizeMetadataAsync(request.Binding, request.Revision.Value, default));
        var attempt = await publication.ApplyAsync(request with { Key = "cannot-override-binding", ExpectedToken = republished.CurrentPermission!.Token }, default);
        Assert.Equal(RuntimePublicationOutcome.BindingRevoked, attempt.Receipt.Outcome);
        Assert.Equal(blocked.CurrentBinding, attempt.CurrentBinding);
        Assert.Equal(first.Receipt, (await publication.ReadAsync(request.Key, default))!.Receipt);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Single(await verify.RuntimeIdentityBindings.AsNoTracking().ToArrayAsync()); Assert.Single(await verify.OwnedObjects.AsNoTracking().ToArrayAsync());
        Assert.Single(await verify.ManagedWorkloads.AsNoTracking().ToArrayAsync()); Assert.Empty(await verify.ConfigurationAccess.AsNoTracking().ToArrayAsync());
        Assert.Equal("Revoked", (await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync()).Status);
        Assert.Equal(first.Receipt.Request.Origin, RuntimePublicationCodec.Origin((await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync()).OriginPayload));
        var restored = await RestoreRuntimeCatalog(scenario.Connection);
        await using var restarted = InternalServices(restored, scenario.Time);
        var restoredReplay = await Publications(restarted, handler).ApplyAsync(request, default);
        Assert.Equal(first.Receipt, restoredReplay.Receipt); Assert.Equal(blocked.CurrentBinding, restoredReplay.CurrentBinding);
        Assert.Null(await Publications(restarted, handler).AuthorizeMetadataAsync(request.Binding, request.Revision.Value, default));
    }

    [Theory]
    [InlineData("binding")]
    [InlineData("revision")]
    [InlineData("component")]
    [InlineData("workload")]
    [InlineData("environment")]
    [InlineData("fingerprint")]
    [InlineData("checkpoint")]
    [InlineData("origin")]
    public async Task New_publication_refuses_foreign_or_changed_exact_authority_without_a_permission(string mismatch)
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        var publication = Publications(services, handler); var request = Assert.Single(await publication.PreparationRequestsAsync(scenario.Commit, "tester", default));
        var changed = mismatch switch
        {
            "binding" => request with { Binding = Guid.NewGuid() },
            "revision" => request with { Revision = Guid.NewGuid() },
            "component" => request with { Origin = request.Origin! with { Component = "foreign" } },
            "workload" => request with { Origin = request.Origin! with { Workload = "foreign" } },
            "environment" => request with { Origin = request.Origin! with { Environment = Guid.NewGuid() } },
            "fingerprint" => request with { Origin = request.Origin! with { Fingerprint = "changed" } },
            "checkpoint" => request with { Origin = request.Origin! with { Checkpoint = Guid.NewGuid() } },
            _ => request with { Origin = request.Origin! with { IdentityOperation = "effect-foreign" } }
        };
        await Assert.ThrowsAsync<InvalidDataException>(() => publication.ApplyAsync(changed, default));
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Empty(await verify.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.RuntimePublicationReceipts.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public async Task Publication_revalidates_all_recipient_and_identity_evidence_inside_each_acceptance()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e, secondDocument: true));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        var publication = Publications(services, handler);
        await Assert.ThrowsAsync<InvalidDataException>(() => publication.PreparationRequestsAsync(scenario.Commit, "tester", default));
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await Assert.ThrowsAsync<InvalidDataException>(() => publication.PreparationRequestsAsync(scenario.Commit, "tester", default));
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        var request = (await publication.PreparationRequestsAsync(scenario.Commit, "tester", default))[0];
        await CorruptPublicationFixtureAsync(scenario, arrange => arrange.WorkloadConfigurationRecipients.Where(x => x.Document == "z-last").ExecuteUpdateAsync(s => s.SetProperty(x => x.InputFingerprint, "corrupt")));
        await Assert.ThrowsAsync<InvalidDataException>(() => publication.ApplyAsync(request, default));
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Empty(await verify.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.RuntimePublicationReceipts.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public async Task Same_key_races_converge_and_conflicting_replay_cannot_redirect_current_state()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e, secondDocument: true));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        var publication = Publications(services, handler); var requests = await publication.PreparationRequestsAsync(scenario.Commit, "tester", default);
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<RuntimePublicationResult?> Compete(RuntimePublicationRequest member)
        {
            await start.Task;
            try { return await Publications(services, handler).ApplyAsync(member, default); }
            catch (InvalidDataException) { return null; }
        }
        var first = Compete(requests[0]); var second = Compete(requests[1] with { Key = requests[0].Key }); start.SetResult();
        var winner = Assert.Single((await Task.WhenAll(first, second)).OfType<RuntimePublicationResult>());
        var winningRequest = winner.Receipt.Request;
        var other = requests.Single(x => x.Revision != winningRequest.Revision) with { Key = winningRequest.Key };
        var winners = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Publications(services, handler).ApplyAsync(winningRequest, default)));
        Assert.All(winners, x => Assert.Equal(winners[0], x));
        await Assert.ThrowsAsync<InvalidDataException>(() => publication.ApplyAsync(other, default));
        Assert.Null(await publication.AuthorizeMetadataAsync(other.Binding, other.Revision!.Value, default));
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Single(await verify.RuntimePublicationReceipts.AsNoTracking().ToArrayAsync());
        var permission = Assert.Single(await verify.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync());
        Assert.Equal(winners[0].CurrentPermission!.Token, permission.ConcurrencyToken);
        Assert.Equal(winners[0].Receipt.Request.Key, permission.LastRequest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publish_revoke_and_republish_binding_revoke_races_have_persisted_linearizable_outcomes(bool bindingRevoke)
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        var publication = Publications(services, handler); var request = Assert.Single(await publication.PreparationRequestsAsync(scenario.Commit, "tester", default));
        var initial = await publication.ApplyAsync(request, default);
        if (bindingRevoke) initial = await publication.ApplyAsync(Revoke(request, initial.CurrentPermission!.Token), default);
        var update = request with { Key = "race-publish", ExpectedToken = initial.CurrentPermission!.Token };
        var revoke = bindingRevoke ? new RuntimePublicationRequest("race-binding-revoke", RuntimePublicationOperation.RevokeBinding,
            request.Binding, null, initial.CurrentBinding.Token, "operator") : Revoke(request, initial.CurrentPermission.Token, "race-revoke");
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<RuntimePublicationResult> Run(RuntimePublicationRequest member)
        { await start.Task; return await Publications(services, handler).ApplyAsync(member, default); }
        var publishTask = Run(update); var revokeTask = Run(revoke); start.SetResult();
        var results = await Task.WhenAll(publishTask, revokeTask);
        Assert.Equal(RuntimePublicationOutcome.Revoked, results[1].Receipt.Outcome);
        Assert.Contains(results[0].Receipt.Outcome, bindingRevoke ? [RuntimePublicationOutcome.Published, RuntimePublicationOutcome.BindingRevoked] :
            new[] { RuntimePublicationOutcome.Unchanged, RuntimePublicationOutcome.PreconditionFailed });
        Assert.Null(await publication.AuthorizeMetadataAsync(request.Binding, request.Revision!.Value, default));
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var permission = await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
        var binding = await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync();
        Assert.Equal(bindingRevoke ? "Revoked" : "Prepared", binding.Status);
        if (!bindingRevoke) { Assert.Equal("Revoked", permission.Status); Assert.Equal(results[1].CurrentPermission!.Token, permission.ConcurrencyToken); }
        foreach (var result in results)
        {
            var persisted = RuntimePublicationCodec.Receipt((await verify.RuntimePublicationReceipts.AsNoTracking().SingleAsync(x => x.RequestKey == result.Receipt.Request.Key)).Payload);
            Assert.Equal(result.Receipt, persisted);
        }
    }

    [Fact]
    public async Task Stale_preconditions_precede_equality_and_valid_noops_keep_token_and_audit()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        var publication = Publications(services, handler); var request = Assert.Single(await publication.PreparationRequestsAsync(scenario.Commit, "tester", default));
        var first = await publication.ApplyAsync(request, default);
        var stale = await publication.ApplyAsync(request with { Key = "stale-absence" }, default);
        Assert.Equal(RuntimePublicationOutcome.PreconditionFailed, stale.Receipt.Outcome);
        var noop = await publication.ApplyAsync(request with { Key = "current-noop", ExpectedToken = first.CurrentPermission!.Token }, default);
        Assert.Equal(RuntimePublicationOutcome.Unchanged, noop.Receipt.Outcome); Assert.Equal(first.CurrentPermission, noop.CurrentPermission);
        var revoked = await publication.ApplyAsync(Revoke(request, first.CurrentPermission!.Token), default);
        var staleRevoke = await publication.ApplyAsync(Revoke(request, first.CurrentPermission.Token), default);
        Assert.Equal(RuntimePublicationOutcome.PreconditionFailed, staleRevoke.Receipt.Outcome);
        Assert.Equal(revoked.CurrentPermission, staleRevoke.CurrentPermission);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var persisted = await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
        Assert.Equal(revoked.CurrentPermission!.Token, persisted.ConcurrencyToken); Assert.Equal(revoked.Receipt.Request.Key, persisted.LastRequest);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Publication_batch_cancellation_and_response_loss_preserve_exact_committed_prefix(bool loseResponse)
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e, secondDocument: true));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        using var cancellation = new CancellationTokenSource();
        var calls = 0;
        var publication = new InternalRuntimePublication(services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>(),
            ConfigurationPreparation(services).Preparation, IdentityActions(services, handler), scenario.Time, _ =>
            {
                calls++;
                if (loseResponse) throw new IOException("injected-response-loss");
                cancellation.Cancel();
            });
        var partial = await new InternalRuntimePublicationPreparation(publication).PrepareAsync(scenario.Commit, "tester", cancellation.Token);
        Assert.NotNull(partial.Failed); Assert.Equal(1, calls); Assert.Equal(loseResponse ? 0 : 1, partial.Completed.Count);
        Assert.Equal(!loseResponse, partial.Cancelled);
        RuntimePublicationReceipt saved;
        await using (var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            saved = RuntimePublicationCodec.Receipt(Assert.Single(await verify.RuntimePublicationReceipts.AsNoTracking().ToArrayAsync()).Payload);
            Assert.Single(await verify.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync());
        }
        var resumed = await new InternalRuntimePublicationPreparation(Publications(services, handler)).PrepareAsync(scenario.Commit, "tester", default);
        Assert.Null(resumed.Failed); Assert.Equal(2, resumed.Completed.Count); Assert.Equal(saved, resumed.Completed[0].Receipt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Corrupt_identity_origin_or_lifecycle_cannot_authorize_a_new_publication(bool lifecycle)
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        var publication = Publications(services, handler); var request = Assert.Single(await publication.PreparationRequestsAsync(scenario.Commit, "tester", default));
        await using (var arrange = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            if (lifecycle) await arrange.RuntimeIdentityBindings.ExecuteUpdateAsync(s => s.SetProperty(x => x.Status, "Revoked")
                .SetProperty(x => x.RevokedBy, "").SetProperty(x => x.RevokedAt, scenario.Time.GetUtcNow()));
            else await CorruptImmutableAsync(scenario, db => db.OwnedObjects.ExecuteUpdateAsync(s => s.SetProperty(x => x.Payload, "{}")));
        }
        await Assert.ThrowsAsync<InvalidDataException>(() => publication.ApplyAsync(request, default));
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Empty(await verify.RuntimePublicationReceipts.AsNoTracking().ToArrayAsync());
        Assert.Empty(await verify.RuntimeConfigurationPermissions.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public async Task Historical_receipt_replay_remains_readable_but_cannot_accept_a_new_publish_without_current_authority()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        var publication = Publications(services, handler); var request = Assert.Single(await publication.PreparationRequestsAsync(scenario.Commit, "tester", default));
        var first = await publication.ApplyAsync(request, default);
        await publication.ApplyAsync(Revoke(request, first.CurrentPermission!.Token), default);
        await using (var arrange = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
            await arrange.ApplicationDeployments.ExecuteUpdateAsync(s => s.SetProperty(x => x.DesiredGeneration, scenario.Commit.Generation.Value + 1));
        var replay = await publication.ApplyAsync(request, default);
        Assert.Equal(first.Receipt, replay.Receipt); Assert.Equal("Revoked", replay.CurrentPermission!.Status);
        Assert.Equal(replay, await publication.ReadAsync(request.Key, default));
        await Assert.ThrowsAsync<InvalidDataException>(() => publication.ApplyAsync(request with { Key = "new-historical-intent", ExpectedToken = replay.CurrentPermission.Token }, default));
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(2, await verify.RuntimePublicationReceipts.CountAsync());
        Assert.Equal("Revoked", (await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync()).Status);
    }

    [Fact]
    public async Task Current_schema_Prepared_binding_replay_retains_origin_without_another_effect()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        var first = Assert.Single(await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default));
        string inventory;
        await using (var arrange = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            inventory = (await arrange.OwnedObjects.AsNoTracking().SingleAsync()).Payload;
        }
        await services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        var replay = Assert.Single(await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default));
        Assert.Equal(first.Binding, replay.Binding); Assert.Equal(first.Result, replay.Result); Assert.Equal(1, handler.Writes);
        await using var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(inventory, (await verify.OwnedObjects.AsNoTracking().SingleAsync()).Payload);
        var binding = await verify.RuntimeIdentityBindings.AsNoTracking().SingleAsync();
        Assert.NotEqual(Guid.Empty, binding.ConcurrencyToken); Assert.Equal("Prepared", binding.Status);
        Assert.Null(binding.RevokedAt); Assert.Null(binding.RevokedBy); Assert.Empty(await verify.RuntimePublicationReceipts.AsNoTracking().ToArrayAsync());
    }

    [Fact]
    public async Task Prepared_binding_with_prior_format_requires_explicit_fresh_catalog_without_rewriting_origin()
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        var first = Assert.Single(await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default));
        var contexts = services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        (Guid Id, string Operation, string? Outcome)[] originalAttempts;
        (string Operation, string State, Guid? Attempt)[] originalStates;
        string originalFingerprint;
        long? originalApplied;
        int originalOutputs;
        await using (var snapshot = await contexts.CreateDbContextAsync())
        {
            originalFingerprint = await snapshot.DeploymentGenerations.AsNoTracking().Select(x => x.Fingerprint).SingleAsync();
            originalApplied = await snapshot.ApplicationDeployments.AsNoTracking().Select(x => x.AppliedGeneration).SingleAsync();
            originalOutputs = await snapshot.OperationOutputs.CountAsync();
            originalAttempts = await snapshot.DurableOperationAttempts.AsNoTracking().OrderBy(x => x.AttemptId)
                .Select(x => new { x.AttemptId, x.OperationId, x.Outcome })
                .Select(x => new ValueTuple<Guid, string, string?>(x.AttemptId, x.OperationId, x.Outcome)).ToArrayAsync();
            originalStates = await snapshot.DurableOperations.AsNoTracking().OrderBy(x => x.OperationId)
                .Select(x => new { x.OperationId, x.State, x.CurrentAttemptId })
                .Select(x => new ValueTuple<string, string, Guid?>(x.OperationId, x.State, x.CurrentAttemptId)).ToArrayAsync();
        }
        Assert.NotEmpty(originalAttempts);
        await using var source = await contexts.CreateDbContextAsync();
        var inventory = (await source.OwnedObjects.AsNoTracking().SingleAsync()).Payload;

        // A modern direct Plan must not downgrade. Seed its observed Prepared
        // origin into an independently initialized catalog in the historical schema.
        var historicalConnection = await NewDatabaseAsync();
        await using var historicalServices = InternalServices(historicalConnection, scenario.Time);
        var historicalContexts = historicalServices.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>();
        await using (var historical = await historicalContexts.CreateDbContextAsync())
        {
            await historical.GetService<IMigrator>().MigrateAsync("20261116130234_InitialRetirementCompletion");
            await using var transaction = await historical.Database.BeginTransactionAsync();
            async Task Copy(string table, string? originalTable = null, string? projection = null)
            {
                // Both table names and projections are fixed by the fixture.
                var select = $"""SELECT coalesce(jsonb_agg(to_jsonb(row){projection}), '[]'::jsonb)::text AS "Value" FROM {originalTable ?? table} row""";
                var rows = await source.Database.SqlQueryRaw<string>(select).SingleAsync();
                var insert = $"INSERT INTO {table} SELECT * FROM jsonb_populate_recordset(NULL::{table}, CAST({{0}} AS jsonb))";
                await historical.Database.ExecuteSqlRawAsync(insert, rows);
            }

            foreach (var table in new[] { "environments", "applications", "manifest_revisions", "provider_instances",
                "placement_revisions", "installation_identity" })
                await Copy(table);
            // The format refusal never resolves Provider secrets. Copy the pinned metadata only.
            await Copy("provider_configuration_revisions", projection: " || jsonb_build_object('is_sealed', false)");
            await historical.Database.ExecuteSqlRawAsync("UPDATE provider_configuration_revisions SET is_sealed = true");
            var change = Guid.CreateVersion7();
            var environment = Guid.Parse(scenario.Environment.ToString());
            var application = Guid.Parse(scenario.Revision.ApplicationRecordId.ToString());
            await historical.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO deployment_change_sets (id, environment_record_id, application_record_id, revision_number, expected_absence, created_at, actor_id)
                VALUES ({change}, {environment}, {application}, {scenario.Revision.RevisionNumber.Value}, true, {scenario.Commit.CommittedAt}, {scenario.Commit.ActorId})
                """);
            var ownedByHistorical = $" || jsonb_build_object('change_set_id', '{change:D}')";
            await Copy("deployment_plans", projection: ownedByHistorical);
            await Copy("application_deployments", projection: " || jsonb_build_object('concurrency_token', 1)");
            await Copy("application_deployment_generations", projection: ownedByHistorical);
            await Copy("change_set_commits", "deployment_plan_commits", ownedByHistorical);
            var checkpoint = await source.GenerationStageCheckpoints.AsNoTracking().SingleAsync();
            var ready = ResourcesReadyCheckpointCodec.Decode(checkpoint.EvidenceJson);
            Assert.Empty(ready.Resources);
            var prior = System.Text.Json.JsonSerializer.Serialize(new
            {
                Version = 1, Stage = ResourcesReadyCheckpoint.Stage, ready.Id, Deployment = ready.DeploymentId,
                ready.Generation, ready.InputFingerprint, ready.ConfirmedAt, Resources = Array.Empty<object>()
            });
            await historical.Database.ExecuteSqlInterpolatedAsync($"""
                INSERT INTO generation_stage_checkpoints (deployment_id, generation, stage, confirmed_at, evidence_fingerprint,
                    evidence_json, format_version, id, input_fingerprint)
                VALUES ({ready.DeploymentId}, {ready.Generation}, 'ResourcesReady', {ready.ConfirmedAt},
                    {ResourcesReadyCheckpointCodec.Hash(prior)}, {prior}, 1, {ready.Id}, {ready.InputFingerprint})
                """);
            foreach (var table in new[] { "managed_workloads", "durable_create_operations",
                "durable_create_operation_attempts", "durable_action_intents", "operation_outputs", "owned_objects", "runtime_identity_bindings" })
                await Copy(table);
            await transaction.CommitAsync();
        }
        string[] before;
        await using (var inspect = await historicalContexts.CreateDbContextAsync()) before = (await inspect.Database.GetAppliedMigrationsAsync()).ToArray();
        var refusal = await Assert.ThrowsAsync<InvalidOperationException>(() => historicalServices.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync());
        Assert.Equal("Superseded Resource provenance requires an explicitly initialized fresh catalog; external resources remain unchanged.", refusal.Message);
        await using var verify = await historicalContexts.CreateDbContextAsync();
        Assert.Equal(before, (await verify.Database.GetAppliedMigrationsAsync()).ToArray());
        Assert.Equal(originalFingerprint, await verify.DeploymentGenerations.AsNoTracking().Select(x => x.Fingerprint).SingleAsync());
        Assert.Equal(originalApplied, await verify.ApplicationDeployments.AsNoTracking().Select(x => x.AppliedGeneration).SingleAsync());
        Assert.Equal(originalOutputs, await verify.OperationOutputs.CountAsync());
        Assert.Equal(inventory, (await verify.OwnedObjects.AsNoTracking().SingleAsync()).Payload);
        Assert.Equal(first.Binding, (Guid?)await verify.RuntimeIdentityBindings.AsNoTracking().Select(x => x.Id).SingleAsync());
        Assert.Equal(originalAttempts, await verify.DurableOperationAttempts.AsNoTracking().OrderBy(x => x.AttemptId)
            .Select(x => new { x.AttemptId, x.OperationId, x.Outcome })
            .Select(x => new ValueTuple<Guid, string, string?>(x.AttemptId, x.OperationId, x.Outcome)).ToArrayAsync());
        Assert.Equal(originalStates, await verify.DurableOperations.AsNoTracking().OrderBy(x => x.OperationId)
            .Select(x => new { x.OperationId, x.State, x.CurrentAttemptId })
            .Select(x => new ValueTuple<string, string, Guid?>(x.OperationId, x.State, x.CurrentAttemptId)).ToArrayAsync());
        Assert.Equal(1, handler.Writes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Later_member_database_failure_preserves_prefix_and_requires_exact_intent_inspection(bool afterCommit)
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e, secondDocument: true));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        var fault = new PublicationStorageFault(afterCommit);
        await using var failing = Services(scenario.Connection, scenario.Time, saveInterceptor: fault,
            commandInterceptor: new PublicationCommitFault(fault), internalActions: true);
        var partial = await new InternalRuntimePublicationPreparation(Publications(failing, handler)).PrepareAsync(scenario.Commit, "tester", default);
        var first = Assert.Single(partial.Completed);
        Assert.NotNull(partial.Failed); Assert.Equal(fault.SecondKey, partial.Failed.Key);
        Assert.Equal("storage-unavailable", partial.Reason); Assert.True(partial.RequiresInspection); Assert.False(partial.Cancelled);
        Assert.DoesNotContain("private-storage-diagnostic", partial.ToString(), StringComparison.Ordinal);
        RuntimePublicationReceipt? second;
        await using (var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            Assert.Equal(afterCommit ? 2 : 1, await verify.RuntimeConfigurationPermissions.CountAsync());
            var receipts = await verify.RuntimePublicationReceipts.AsNoTracking().ToArrayAsync();
            Assert.Equal(afterCommit ? 2 : 1, receipts.Length);
            Assert.Equal(first.Receipt, RuntimePublicationCodec.Receipt(receipts.Single(x => x.RequestKey == first.Receipt.Request.Key).Payload));
            second = receipts.SingleOrDefault(x => x.RequestKey == partial.Failed.Key) is { } row ? RuntimePublicationCodec.Receipt(row.Payload) : null;
            Assert.Equal(afterCommit, second is not null);
        }
        var inspected = await Publications(services, handler).ReadAsync(partial.Failed.Key, default);
        Assert.Equal(second, inspected?.Receipt);
        var resumed = await new InternalRuntimePublicationPreparation(Publications(services, handler)).PrepareAsync(scenario.Commit, "tester", default);
        Assert.Null(resumed.Failed); Assert.False(resumed.RequiresInspection); Assert.Equal(2, resumed.Completed.Count);
        Assert.Equal(first.Receipt, resumed.Completed[0].Receipt);
        if (second is not null) Assert.Equal(second, resumed.Completed[1].Receipt);
        await using var final = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        Assert.Equal(2, await final.RuntimePublicationReceipts.CountAsync());
        var permission = await final.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(x => x.RevisionId == first.CurrentPermission!.Revision);
        Assert.Equal(first.CurrentPermission!.Token, permission.ConcurrencyToken);
        Assert.Equal(first.CurrentPermission.CreatedAt, permission.CreatedAt); Assert.Equal(first.CurrentPermission.LastRequest, permission.LastRequest);
    }

    private sealed class PublicationStorageFault(bool afterCommit) : SaveChangesInterceptor
    {
        private int members;
        internal string? SecondKey;
        internal bool FailCommitted;
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var receipt = eventData.Context!.ChangeTracker.Entries<RuntimePublicationReceiptRow>().SingleOrDefault(x => x.State == EntityState.Added);
            if (receipt is not null && ++members == 2)
            {
                SecondKey = receipt.Entity.RequestKey;
                if (!afterCommit) throw new DbUpdateException("private-storage-diagnostic");
                FailCommitted = true;
            }
            return ValueTask.FromResult(result);
        }
    }
    private sealed class PublicationCommitFault(PublicationStorageFault fault) : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData, CancellationToken cancellationToken = default)
        {
            if (fault.FailCommitted) throw new Npgsql.NpgsqlException("private-storage-diagnostic");
            return Task.CompletedTask;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task First_publish_and_revoked_permission_republish_race_with_permission_revoke(bool republish)
    {
        var scenario = await InternalScenarioAsync(initialOnly: true, configureManifest: e => ConfiguredDocuments(e));
        var handler = new IdentityFixture(); await using var services = InternalServices(scenario.Connection, scenario.Time);
        await ConfigurationPreparation(services).Preparation.PrepareAsync(scenario.Commit, "tester", default);
        await IdentityPreparation(services, handler).PrepareAsync(scenario.Commit, default);
        var publication = Publications(services, handler);
        var selected = Assert.Single(await publication.PreparationRequestsAsync(scenario.Commit, "tester", default));
        Guid? expected = null;
        if (republish)
        {
            var original = await publication.ApplyAsync(selected, default);
            var revoked = await publication.ApplyAsync(Revoke(selected, original.CurrentPermission!.Token), default);
            expected = revoked.CurrentPermission!.Token;
        }
        var publishRequest = selected with { Key = "permission-race-publish", ExpectedToken = expected, Actor = "publisher" };
        var revokeRequest = Revoke(selected, expected, "permission-race-revoke") with { Actor = "revoker" };
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<RuntimePublicationResult> Run(RuntimePublicationRequest request)
        { await start.Task; return await Publications(services, handler).ApplyAsync(request, default); }
        var publishTask = Run(publishRequest); var revokeTask = Run(revokeRequest); start.SetResult();
        var results = await Task.WhenAll(publishTask, revokeTask);
        Assert.Equal(RuntimePublicationOutcome.Published, results[0].Receipt.Outcome);
        Assert.Contains(results[1].Receipt.Outcome, new[] { RuntimePublicationOutcome.Unchanged, RuntimePublicationOutcome.PreconditionFailed });
        if (results[1].Receipt.Outcome == RuntimePublicationOutcome.Unchanged)
        {
            if (republish) Assert.Equal("Revoked", results[1].Receipt.After!.Status);
            else Assert.Null(results[1].Receipt.After);
        }
        await using (var verify = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            var permission = await verify.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
            Assert.Equal("Published", permission.Status); Assert.Equal(results[0].CurrentPermission!.Token, permission.ConcurrencyToken);
            Assert.Equal(publishRequest.Key, permission.LastRequest); Assert.Equal("publisher", permission.ChangedBy);
            Assert.Equal(republish ? "tester" : "publisher", permission.CreatedBy);
            Assert.Equal(republish ? 4 : 2, await verify.RuntimePublicationReceipts.CountAsync());
            foreach (var result in results)
            {
                var saved = await verify.RuntimePublicationReceipts.AsNoTracking().SingleAsync(x => x.RequestKey == result.Receipt.Request.Key);
                Assert.Equal(result.Receipt, RuntimePublicationCodec.Receipt(saved.Payload));
                Assert.Equal(expected, result.Receipt.Request.ExpectedToken);
            }
        }
        var finalRevoke = await publication.ApplyAsync(Revoke(selected, results[0].CurrentPermission!.Token, "permission-race-final-revoke"), default);
        Assert.Equal(RuntimePublicationOutcome.Revoked, finalRevoke.Receipt.Outcome);
        var oldPublish = await publication.ApplyAsync(publishRequest, default);
        var oldRevoke = await publication.ApplyAsync(revokeRequest, default);
        Assert.Equal(results[0].Receipt, oldPublish.Receipt); Assert.Equal(results[1].Receipt, oldRevoke.Receipt);
        Assert.Equal(finalRevoke.CurrentPermission, oldPublish.CurrentPermission); Assert.Equal(finalRevoke.CurrentPermission, oldRevoke.CurrentPermission);
        Assert.Null(await publication.AuthorizeMetadataAsync(selected.Binding, selected.Revision!.Value, default));
        await using var final = await services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
        var persisted = await final.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync();
        Assert.Equal("Revoked", persisted.Status); Assert.Equal(finalRevoke.CurrentPermission!.Token, persisted.ConcurrencyToken);
        Assert.Equal("permission-race-final-revoke", persisted.LastRequest); Assert.Equal(republish ? 5 : 3, await final.RuntimePublicationReceipts.CountAsync());
    }
}
