using Haby.Application;
using Haby.Domain;
using Haby.Kubernetes;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class DurableDeploymentPlanningTests
{
    private sealed class PendingContextFactory(DbContextOptions<ManifestCatalogDbContext> options,
        IDbContextTransaction transaction) : IDbContextFactory<ManifestCatalogDbContext>
    {
        public ManifestCatalogDbContext CreateDbContext() => throw new NotSupportedException();

        public async Task<ManifestCatalogDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default)
        {
            var reader = new ManifestCatalogDbContext(options);
            await reader.Database.UseTransactionAsync(transaction.GetDbTransaction(), cancellationToken);
            return reader;
        }
    }

    // This transaction exercises pending membership and withdrawal reconstruction only. The catalog rows below
    // are synthetic and never become a committed generation, an executable intent or a grant.
    private static async Task CheckPendingMembershipAsync(IDbContextFactory<ManifestCatalogDbContext> factory,
        AppliedResourceState applied, DurablePlanningInputs inputs, DurableOperationGraph graph, IInternalActionHandler identity,
        InternalDurableActions actions, InternalActionContract create, InternalActionContract updateContract,
        InternalDurableActions stock, DurableActionRegistry registry, InternalWorkloadConfiguration configuration)
    {
        // No uncommitted successor is visible on the fresh connection. Exercise the
        // standalone catalog scope on real G1, then reuse the enrolled G2 scope below.
        await using (var independent = await factory.CreateDbContextAsync())
        {
            Assert.Null(independent.Database.CurrentTransaction);
            var baseline = await InternalGenerationAuthority.WithReleaseSnapshotAsync(independent, async () =>
            {
                Assert.Equal(System.Data.IsolationLevel.RepeatableRead,
                    independent.Database.CurrentTransaction!.GetDbTransaction().IsolationLevel);
                return await InternalGenerationAuthority.RequireCompletedBaselineAsync(independent, applied.Source, default);
            }, default);
            Assert.Equal(applied.Completion!.Id, baseline.Completion.Id);
            Assert.Null(independent.Database.CurrentTransaction);
            await Assert.ThrowsAsync<InvalidDataException>(() => InternalGenerationAuthority.WithReleaseSnapshotAsync(independent,
                () => Task.FromException<bool>(new InvalidDataException("rejected release")), default));
            Assert.Null(independent.Database.CurrentTransaction);
        }
        await using var arrange = await factory.CreateDbContextAsync();
        await using var transaction = await arrange.Database.BeginTransactionAsync(System.Data.IsolationLevel.RepeatableRead);
        var options = new DbContextOptionsBuilder<ManifestCatalogDbContext>().UseNpgsql(arrange.Database.GetDbConnection()).Options;
        var prior = applied.Source;
        var update = graph.WorkloadUpdate!.Document;
        var addition = Assert.Single(update.Release!.Added);
        var member = addition.Member;
        var subject = new ProviderInput.Workload(ManifestLocalId.Create(member.Component), ManifestLocalId.Create(member.Workload));
        var at = prior.AcceptedAt.AddSeconds(1);
        var plan = new DurablePlanRow
        {
            InternalEffects = true, Id = Guid.CreateVersion7(), DirectExpectedGeneration = prior.Generation,
            EnvironmentRecordId = prior.EnvironmentRecordId, EnvironmentKey = prior.EnvironmentKey,
            ApplicationRecordId = prior.ApplicationRecordId, RevisionNumber = inputs.Revision.RevisionNumber.Value,
            SnapshotFormatVersion = DurableInputStorage.Version, ProviderInputsJson = ExactProviderResolutionSetCodec.Encode(inputs.Providers),
            GraphJson = DurableOperationGraphCodec.Encode(graph), ConfigurationJson = ConfigurationPlanningSnapshotCodec.Encode(inputs.Configuration!),
            Fingerprint = DurableOperationGraphCodec.Fingerprint(inputs, graph), CreatedAt = at, ExpiresAt = at.AddMinutes(1), ActorId = prior.ActorId
        };
        var desired = new DeploymentGenerationRow
        {
            InternalEffects = true, DeploymentId = prior.DeploymentId, Generation = update.TargetGeneration, PlanId = plan.Id,
            Presence = prior.Presence, EnvironmentRecordId = plan.EnvironmentRecordId, EnvironmentKey = plan.EnvironmentKey,
            ApplicationRecordId = plan.ApplicationRecordId, RevisionNumber = plan.RevisionNumber, SnapshotFormatVersion = plan.SnapshotFormatVersion,
            ProviderInputsJson = plan.ProviderInputsJson, GraphJson = plan.GraphJson, ConfigurationJson = plan.ConfigurationJson,
            Fingerprint = plan.Fingerprint, AcceptedAt = at, ActorId = plan.ActorId
        };
        arrange.DurablePlans.Add(plan);
        foreach (var exact in inputs.Providers.Entries.Values)
            arrange.InternalPlanInputs.Add(new()
            {
                PlanId = plan.Id, Subject = exact.Input is ProviderInput.Workload w ? $"Workload/{w.Component.Value}/{w.Id.Value}" :
                    "Resource/" + ((ProviderInput.Resource)exact.Input).Id.Value,
                ProviderId = Guid.Parse(exact.Instance.ToString()), ConfigurationRevision = exact.Configuration.Value,
                PlacementId = exact.Placement is { } p ? InternalPlacementInput.Decode(p).Id : null
            });
        arrange.DeploymentGenerations.Add(desired);
        arrange.DeploymentPlanCommits.Add(new()
        {
            PlanId = plan.Id, DeploymentId = prior.DeploymentId, Generation = desired.Generation, ActorId = plan.ActorId, CommittedAt = at
        });
        await arrange.SaveChangesAsync();
        Assert.Equal(1, await arrange.ApplicationDeployments.Where(row => row.Id == prior.DeploymentId &&
            row.DesiredGeneration == prior.Generation && row.AppliedGeneration == prior.Generation)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.DesiredGeneration, desired.Generation)));

        async Task Read(bool explicitSource = true, bool complete = false)
        {
            await using var act = new ManifestCatalogDbContext(options);
            await using var enlisted = await act.Database.UseTransactionAsync(transaction.GetDbTransaction());
            if (complete)
            {
                var verified = await InternalGenerationAuthority.RequireCompletedBaselineAsync(act, prior, default);
                Assert.Equal(applied.Completion!.Id, verified.Completion.Id);
                Assert.Equal(applied.Completion.CatalogHash, verified.Completion.CatalogHash);
            }
            var roster = await AppliedMemberFacts.ReadRosterAsync(act, prior, default, explicitSource ? desired : null);
            Assert.Equal(applied.Roster!.Managed.Select(row => row.Id).Order(), roster.Managed.Select(row => row.Id).Order());
        }
        await Read(complete: true);
        // An issued, terminal G1 request remains readable while only Desired has
        // advanced. Its bytes do not themselves authorize a later same-name row.
        async Task<(string Input, string Result, string Anchor)> ReadOriginalAsync(ManifestCatalogDbContext db)
        {
            var record = await db.ObservationRecords.AsNoTracking().SingleAsync(row => row.DeploymentId == prior.DeploymentId &&
                row.Generation == prior.Generation && row.Kind == "Request" && row.Request == "initial-profile-applied");
            var completed = applied.Completion!;
            var anchor = await db.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row => row.Id == completed.Id &&
                row.DeploymentId == prior.DeploymentId && row.Generation == prior.Generation && row.Stage == InitialRetirementCompletion.Stage);
            Assert.Equal(applied.Roster!.Anchor.EvidenceFingerprint, ResourcesReadyCheckpointCodec.Hash(anchor.EvidenceJson));
            var request = System.Text.Json.JsonSerializer.Deserialize(record.InputJson, RolloutMetadata.Default.RolloutRequest)!;
            Assert.Equal(("Observe", completed.Actor), (request.Action, request.Actor));
            var saved = RolloutJson.Decode(Assert.IsType<string>(record.Payload), affectedWorkloads: 2);
            Assert.True(saved.Applied && saved.Ready);
            Assert.Equal(completed.Submitted, saved.Submitted);
            Assert.Equal(completed.SavedReady, saved.SavedReady);
            Assert.Equal(completed.Id, saved.Retirement);
            Assert.Equal(prior.Generation, saved.AppliedGeneration);
            return (record.InputJson, record.Payload!, anchor.EvidenceJson);
        }
        (string Input, string Result, string Anchor) original;
        await using (var history = new ManifestCatalogDbContext(options))
        {
            await using var tx = await history.Database.UseTransactionAsync(transaction.GetDbTransaction());
            original = await ReadOriginalAsync(history);
            var exact = await InternalGenerationAuthority.RequireStageReadAsync(history, prior, default);
            var terminal = await InitialRetirementCompletion.RequireProofAsync(history, exact, default);
            Assert.Equal(applied.Completion!.Id, terminal.Id);
            var progress = await actions.ReadSubmissionAsync(history, exact, configuration, default);
            Assert.Equal("submitted", progress.Submission);
            Assert.Equal(terminal.Submitted, progress.Submitted);
        }
        // Even a frozen, accepted removal cannot release a name or withdraw
        // access before submission, observation and the final Applied CAS.
        var withdrawn = Assert.Single(update.Release.Removed).ManagedIdentity;
        async Task Denied(Func<ManifestCatalogDbContext, Task<int>> delete, string expected)
        {
            await transaction.CreateSavepointAsync("before_delete");
            await using var act = new ManifestCatalogDbContext(options);
            await using var enlist = await act.Database.UseTransactionAsync(transaction.GetDbTransaction());
            var refusal = await Assert.ThrowsAsync<Npgsql.PostgresException>(() => delete(act));
            Assert.Equal("P0001", refusal.SqlState);
            Assert.Equal(expected, refusal.MessageText);
            await transaction.RollbackToSavepointAsync("before_delete");
        }
        await Denied(db => db.ManagedWorkloads.Where(x => x.Id == withdrawn).ExecuteDeleteAsync(),
            "No current Workload withdrawal");
        await Denied(db => db.OwnedObjects.Where(x => x.ManagedWorkloadId == withdrawn).ExecuteDeleteAsync(),
            "No current Workload withdrawal");
        await Denied(db => db.RuntimeIdentityBindings.Where(x => x.ManagedWorkloadId == withdrawn).ExecuteDeleteAsync(),
            "Active runtime identity");
        await Denied(db => db.RuntimeConfigurationPermissions.Where(x => db.RuntimeIdentityBindings.Any(binding =>
            binding.Id == x.BindingId && binding.ManagedWorkloadId == withdrawn)).ExecuteDeleteAsync(),
            "Active configuration permission");
        await Read(complete: true);
        await using (var premature = new ManifestCatalogDbContext(options))
        {
            await using var enrolled = await premature.Database.UseTransactionAsync(transaction.GetDbTransaction());
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                actions.RevokeWithdrawalAccessAsync(premature, desired, "operator", default));
        }
        // No child delete trigger fires at all when an entire removed workload
        // is omitted. Guard that path on the owner advance itself.
        await transaction.CreateSavepointAsync("before_omitted_removal");
        await using (var omitted = new ManifestCatalogDbContext(options))
        {
            await using var enrolled = await omitted.Database.UseTransactionAsync(transaction.GetDbTransaction());
            Assert.Equal(1, await omitted.ApplicationDeployments.Where(row => row.Id == desired.DeploymentId)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.AppliedGeneration, desired.Generation)));
            var conflict = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                omitted.Database.ExecuteSqlRawAsync("SET CONSTRAINTS verify_workload_withdrawal IMMEDIATE"));
            Assert.Equal("Workload withdrawal still has active membership", conflict.MessageText);
        }
        await transaction.RollbackToSavepointAsync("before_omitted_removal");
        await using (var beforeCheckpoint = new ManifestCatalogDbContext(options))
        {
            await using var enrolled = await beforeCheckpoint.Database.UseTransactionAsync(transaction.GetDbTransaction());
            await Assert.ThrowsAsync<InvalidDataException>(() => actions.ReadPendingDeletionAsync(beforeCheckpoint, desired, default));
        }
        var request = InternalDurableActions.RuntimeRequest(subject);
        var operation = new DurableOperationRow
        {
            DeploymentId = prior.DeploymentId, Generation = desired.Generation, OperationId = "effect-" + request,
            CreatedAt = at, State = nameof(DurableOperationState.Pending)
        };
        arrange.DurableOperations.Add(operation);
        await arrange.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => Read());
        var proof = new ResourcesReadyCheckpoint(Guid.CreateVersion7(), prior.DeploymentId, desired.Generation, desired.Fingerprint,
            at, applied.Proof.Resources);
        var json = ResourcesReadyCheckpointCodec.Encode(proof);
        arrange.GenerationStageCheckpoints.Add(new()
        {
            Id = proof.Id, DeploymentId = prior.DeploymentId, Generation = desired.Generation, Stage = ResourcesReadyCheckpoint.Stage,
            FormatVersion = ResourcesReadyCheckpoint.FormatVersion, InputFingerprint = desired.Fingerprint,
            EvidenceJson = json, EvidenceFingerprint = ResourcesReadyCheckpointCodec.Hash(json), ConfirmedAt = at
        });
        await arrange.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => Read());
        var managed = new ManagedWorkloadRow
        {
            Id = Guid.CreateVersion7(), DeploymentId = prior.DeploymentId, EnvironmentId = prior.EnvironmentRecordId,
            ApplicationId = prior.ApplicationRecordId, Component = member.Component, Workload = member.Workload,
            ProviderId = member.Provider, TargetContract = addition.Target.Contract, TargetFormat = addition.Target.Format,
            TargetPayload = addition.Target.Payload, InitialAcquisitionJson = ResourceAcquisitionIntentCodec.EncodeWorkloadMember(member)
        };
        arrange.ManagedWorkloads.Add(managed);
        await arrange.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => Read(false));
        var contract = identity.Contract;
        var marker = Guid.CreateVersion7();
        var key = new DurableOperationKey(ApplicationDeploymentId.Parse(desired.DeploymentId.ToString()),
            DeploymentGeneration.Create(desired.Generation), OperationId.Create(operation.OperationId));
        InternalActionContext prepared;
        await using (var preparation = new ManifestCatalogDbContext(options))
        {
            await using var shared = await preparation.Database.UseTransactionAsync(transaction.GetDbTransaction());
            prepared = (await actions.ReadActionContextPinsAsync(preparation, desired, key, subject, contract.Action,
                marker, managed.Id, inputs, graph, default, joinFrozen: true, requireInstallation: true)).Context;
        }
        var intent = new DurableActionIntentRow
        {
            DeploymentId = prior.DeploymentId, Generation = desired.Generation, OperationId = operation.OperationId,
            RequestId = request, Marker = marker, Actor = "initial-actor", ManagedIdentity = managed.Id, FormatVersion = 1, SubjectKind = "Workload",
            Component = member.Component, LocalId = member.Workload, SubjectContract = contract.Subject, ProviderId = member.Provider,
            ConfigurationRevision = member.Configuration, ProviderKind = contract.ProviderKind, ConfigurationContract = contract.Configuration,
            Implementation = contract.Implementation, ActionContract = contract.Action, InputFormat = contract.InputFormat,
            OutputContract = contract.OutputContract, ObservationRecovery = identity.ObservationRecovery, CheckpointId = applied.Proof.Id,
            InputFingerprint = desired.Fingerprint, PlacementId = InternalPlacementInput.Decode(inputs.Providers.Entries[subject].Placement!).Id,
            CreatedAt = at, Payload = identity.Prepare(prepared)
        };
        await transaction.CreateSavepointAsync("before_intent");
        arrange.ActionIntents.Add(intent);
        await arrange.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => Read());
        await transaction.RollbackToSavepointAsync("before_intent");
        arrange.Entry(intent).State = EntityState.Detached;
        intent.CheckpointId = proof.Id;
        arrange.ActionIntents.Add(intent);
        await arrange.SaveChangesAsync();
        await Read();
        await Read(false, complete: true);
        await using (var selection = new ManifestCatalogDbContext(options))
        {
            await using var shared = await selection.Database.UseTransactionAsync(transaction.GetDbTransaction());
            var api = new ProviderInput.Workload(ManifestLocalId.Create("api"), ManifestLocalId.Create("main"));
            Assert.Equal(updateContract.Action, await actions.DeploymentSubmissionActionAsync(selection, desired, api, create.Action, default));
            Assert.Equal(create.Action, await actions.DeploymentSubmissionActionAsync(selection, desired, subject, create.Action, default));
            Assert.Equal(identity.Contract.Action, await actions.RuntimeIdentitySubmissionActionAsync(selection, desired, subject,
                identity.Contract.Action, default));
            Assert.Equal(desired.PlanId, (await InternalGenerationAuthority.RequireStageAsync(selection, desired, default)).PlanId);
            var pinned = await actions.ReadActionContextPinsAsync(selection, desired, key, subject, identity.Contract.Action,
                intent.Marker, managed.Id, inputs, graph, default, joinFrozen: true, requireInstallation: true);
            Assert.Same(identity, pinned.Handler);
            Assert.Equal(managed.Id, pinned.Context.ManagedIdentity);
            var controller = new DurableOperationKey(key.DeploymentId, key.Generation,
                OperationId.Create("effect-" + InternalDurableActions.DeploymentRequest(subject)));
            var target = await actions.ReadActionContextPinsAsync(selection, desired, controller, subject, create.Action,
                Guid.CreateVersion7(), managed.Id, inputs, graph, default, joinFrozen: false, requireInstallation: true);
            Assert.Equal(create, target.Handler.Contract);
            await Assert.ThrowsAsync<InvalidDataException>(() => actions.ReadActionContextPinsAsync(selection, desired, controller,
                subject, updateContract.Action, Guid.CreateVersion7(), managed.Id, inputs, graph, default, joinFrozen: true));
            await Assert.ThrowsAsync<InvalidDataException>(() => actions.ReadActionContextPinsAsync(selection, desired, key,
                subject, create.Action, intent.Marker, managed.Id, inputs, graph, default, joinFrozen: true));
            var foreign = new DurableOperationKey(key.DeploymentId, DeploymentGeneration.Create(prior.Generation), key.OperationId);
            await Assert.ThrowsAsync<InvalidDataException>(() => actions.ReadActionContextPinsAsync(selection, desired, foreign,
                subject, identity.Contract.Action, intent.Marker, managed.Id, inputs, graph, default, joinFrozen: true));
            await Assert.ThrowsAsync<InvalidDataException>(() => actions.ReadActionContextPinsAsync(selection, desired, key,
                subject, identity.Contract.Action, intent.Marker, managed.Id, inputs, graph, default, joinFrozen: true, actionMember: "service:peer"));
            var retirement = Assert.Single(update.Release.Removed);
            var roster = await AppliedMemberFacts.ReadRosterAsync(selection, prior, default, desired);
            var terminal = await AppliedMemberFacts.ReadActionsAsync(selection, roster.Facts, default);
            void Check(WorkloadRemoval item) =>
                InternalDurableActions.RequireReleaseOrigins(prior, roster, [item], [], terminal, Guid.Empty);
            Check(retirement);
            var first = retirement.Facts[0];
            foreach (var invalid in new[]
            {
                first with { Retired = !first.Retired }, first with { Attempt = Guid.CreateVersion7() },
                first with { ReceiptHash = new string('0', 64) }
            })
                Assert.Throws<InvalidDataException>(() => Check(retirement with { Facts = [invalid, .. retirement.Facts.Skip(1)] }));
            Assert.Throws<InvalidDataException>(() => Check(retirement with { PlacementId = Guid.NewGuid() }));
            Assert.Throws<InvalidDataException>(() => Check(retirement with { Target = addition.Target }));
            Assert.Throws<InvalidDataException>(() => Check(retirement with { Facts = retirement.Facts.Skip(1).ToArray() }));
        }
        Assert.False(await arrange.RuntimeIdentityBindings.AsNoTracking().AnyAsync(row => row.ManagedWorkloadId == managed.Id));
        // Arrange a terminal account confirmation only inside the rollback boundary. No
        // delivery permission, external action or submitted checkpoint is created.
        var receipt = RuntimeIdentityCodec.Encode(new RuntimeAccountReceipt(RuntimeIdentityCodec.Decode(intent.Payload),
            "account-" + managed.Id.ToString("N"), false, ConfirmationSource.Response));
        Assert.True(identity.ValidateReceipt(prepared, intent.Payload, receipt, false));
        var confirmation = Assert.IsType<InternalIdentityConfirmation>(identity.IdentityConfirmation(prepared, intent.Payload, receipt));
        var attempt = Guid.CreateVersion7();
        arrange.DurableOperationAttempts.Add(new()
        {
            DeploymentId = desired.DeploymentId, Generation = desired.Generation, OperationId = operation.OperationId,
            AttemptId = attempt, AttemptNumber = 1, Actor = "dispatch-actor", StartedAt = at,
            DispatchedAt = at, FinishedAt = at, Outcome = nameof(DurableAttemptOutcome.Succeeded)
        });
        operation.CurrentAttemptId = attempt;
        operation.AttemptNumber = 1;
        operation.DispatchedAt = operation.FinalizedAt = operation.UpdatedAt = at;
        operation.State = nameof(DurableOperationState.Succeeded);
        arrange.OperationOutputs.Add(new()
        {
            DeploymentId = desired.DeploymentId, Generation = desired.Generation, OperationId = operation.OperationId,
            Contract = intent.OutputContract, Key = "receipt", Payload = receipt
        });
        arrange.OwnedObjects.Add(new()
        {
            DeploymentId = desired.DeploymentId, Generation = desired.Generation, OperationId = operation.OperationId,
            ManagedWorkloadId = managed.Id, Role = confirmation.Role, Contract = confirmation.InventoryContract,
            Format = confirmation.Format, Payload = confirmation.InventoryPayload
        });
        await arrange.SaveChangesAsync();

        async Task ReadStage()
        {
            await using var reader = new ManifestCatalogDbContext(options);
            await using var enlisted = await reader.Database.UseTransactionAsync(transaction.GetDbTransaction());
            var stage = await InternalGenerationAuthority.WithReleaseSnapshotAsync(reader,
                () => InternalGenerationAuthority.RequireStageAsync(reader, desired, default), default);
            Assert.Equal(desired.PlanId, stage.PlanId);
            Assert.Same(transaction.GetDbTransaction(), reader.Database.CurrentTransaction!.GetDbTransaction());
        }

        await Assert.ThrowsAsync<InvalidDataException>(ReadStage);
        var bindingId = Guid.CreateVersion7();
        arrange.RuntimeIdentityBindings.Add(new()
        {
            Id = bindingId, InstallationId = prepared.InstallationId, EnvironmentId = desired.EnvironmentRecordId,
            ManagedWorkloadId = managed.Id, ProviderId = member.Provider, ConfigurationRevision = member.Configuration,
            Authenticator = confirmation.Authenticator, Audience = confirmation.Audience, Status = "Prepared",
            Role = confirmation.Role, Contract = confirmation.ValidationContract, Format = confirmation.Format,
            ValidationPayload = confirmation.ValidationPayload
        });
        await arrange.SaveChangesAsync();
        await ReadStage();
        InternalDurableActions.PendingDeletion next;
        await using (var reader = new ManifestCatalogDbContext(options))
        {
            await using var enlisted = await reader.Database.UseTransactionAsync(transaction.GetDbTransaction());
            var binding = await reader.RuntimeIdentityBindings.AsNoTracking().SingleAsync(item => item.Id == bindingId);
            next = Assert.IsType<InternalDurableActions.PendingDeletion>(
                await actions.ReadPendingDeletionAsync(reader, desired, default));
            var removal = Assert.Single(update.Release.Removed);
            Assert.Equal(removal.ManagedIdentity, next.Context.ManagedIdentity);
            Assert.Equal("deployment", next.Context.Deletion!.Step.Origin.Role);
            Assert.Equal(desired.Generation, next.Context.Key.Generation.Value);
            Assert.Equal(prior.Generation, next.Context.Deletion.Original.Key.Generation.Value);
            Assert.Null(next.Tip);
            Assert.True(next.Handler.Validate(next.Context, next.Payload));
            Assert.False(await reader.ActionIntents.AnyAsync(row => row.Generation == desired.Generation &&
                row.ActionMember.StartsWith("retire:")));
            var documents = await Assert.ThrowsAsync<InvalidDataException>(() => actions.RequireIdentityOriginAsync(reader, binding, default));
            Assert.Equal("Complete exact configuration preparation required.", documents.Message);
            await actions.RequireAuthenticationIdentityOriginAsync(reader, binding, default);
            Assert.False(await reader.RuntimeConfigurationPermissions.AnyAsync(item => item.BindingId == bindingId));
            foreach (var active in applied.Completion!.Publications)
            {
                Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(reader, active.Binding, active.Revision, default));
                Assert.Null(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(reader, bindingId, active.Revision, default));
            }
            foreach (var change in new Action<RuntimeIdentityBindingRow>[]
            {
                item => item.Audience = "foreign", item => item.ValidationPayload = "{}",
                item => item.Id = applied.Completion.Publications.First().Binding, item => item.ConcurrencyToken = Guid.CreateVersion7(),
                item => item.InstallationId = Guid.CreateVersion7(), item => item.ConfigurationRevision++
            })
            {
                var altered = await reader.RuntimeIdentityBindings.AsNoTracking().SingleAsync(item => item.Id == bindingId);
                change(altered);
                await Assert.ThrowsAsync<InvalidDataException>(() => actions.RequireAuthenticationIdentityOriginAsync(reader, altered, default));
            }
        }
        // Exercise the journal reader with synthetic marker and observation rows.
        // No object was changed, and these rows are never committed.
        async Task<InternalDurableActions.PendingDeletion> ReadNext()
        {
            await using var reader = new ManifestCatalogDbContext(options);
            await using var enrolled = await reader.Database.UseTransactionAsync(transaction.GetDbTransaction());
            return Assert.IsType<InternalDurableActions.PendingDeletion>(await actions.ReadPendingDeletionAsync(reader, desired, default));
        }
        await using (var freshCheck = new ManifestCatalogDbContext(options))
        {
            await using var enrolled = await freshCheck.Database.UseTransactionAsync(transaction.GetDbTransaction());
            var rebound = Assert.IsType<InternalDurableActions.PendingDeletion>(
                await actions.ReadPendingDeletionAsync(freshCheck, desired, default, next.Context.Marker));
            InternalDurableActions.RequireSameWithdrawal(next, rebound);
            foreach (var altered in new[]
            {
                rebound with { Context = rebound.Context with { Marker = Guid.CreateVersion7() } },
                rebound with { Context = rebound.Context with { InstallationId = Guid.CreateVersion7() } },
                rebound with { Context = rebound.Context with { ManagedIdentity = managed.Id } },
                rebound with { Handler = new InternalReleaseDelete(null!) },
                rebound with { Payload = "{}" }
            })
                Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireSameWithdrawal(next, altered));
        }
        // Isolate the persistence boundary from the eligibility decision. A fresh
        // context must see both writes in the transaction, and neither after rollback.
        await transaction.CreateSavepointAsync("before_closure");
        await using (var closure = new ManifestCatalogDbContext(options))
        {
            await using var enrolled = await closure.Database.UseTransactionAsync(transaction.GetDbTransaction());
            var executionId = Guid.CreateVersion7();
            var deployment = ApplicationDeploymentId.Parse(desired.DeploymentId.ToString());
            var generation = DeploymentGeneration.Create(desired.Generation);
            async Task VerifyExecution(bool currentStage = false)
            {
                await using var reader = new ManifestCatalogDbContext(options);
                await using var read = await reader.Database.UseTransactionAsync(transaction.GetDbTransaction());
                if (currentStage) await InternalGenerationAuthority.RequireCurrentStageAsync(reader, desired, default);
                else await WorkloadSubmitInvocation.RequireReleaseExecutionAsync(reader, desired, graph, default);
            }
            await Assert.ThrowsAsync<InvalidDataException>(() => VerifyExecution());
            using (new DeploymentExecutionScope(deployment, generation, executionId))
                await Assert.ThrowsAsync<InvalidDataException>(() => VerifyExecution());
            await Assert.ThrowsAsync<InvalidDataException>(() => VerifyExecution(currentStage: true));
            closure.DeploymentExecutions.Add(new()
            {
                Id = executionId, DeploymentId = desired.DeploymentId, Generation = desired.Generation,
                Actor = "operator", AcceptedAt = at
            });
            await closure.SaveChangesAsync();
            var continuation = new PostgreSqlDeploymentExecutionAdmission(new PendingContextFactory(options, transaction), TimeProvider.System, registry);
            await Assert.ThrowsAsync<InvalidDataException>(() => VerifyExecution());
            using (new DeploymentExecutionScope(deployment, generation, Guid.CreateVersion7()))
                await Assert.ThrowsAsync<InvalidDataException>(() => VerifyExecution());
            using (new DeploymentExecutionScope(deployment, DeploymentGeneration.Create(prior.Generation), executionId))
                await Assert.ThrowsAsync<InvalidDataException>(() => VerifyExecution());
            using (new DeploymentExecutionScope(ApplicationDeploymentId.New(), generation, executionId))
                await Assert.ThrowsAsync<InvalidDataException>(() => VerifyExecution());
            using (new DeploymentExecutionScope(deployment, generation, executionId))
            {
                await VerifyExecution();
                await VerifyExecution(currentStage: true);
                await transaction.CreateSavepointAsync("before_owner_advance");
                await using (var advance = new ManifestCatalogDbContext(options))
                {
                    await using var tx = await advance.Database.UseTransactionAsync(transaction.GetDbTransaction());
                    Assert.Equal(1, await advance.ApplicationDeployments.Where(row => row.Id == desired.DeploymentId)
                        .ExecuteUpdateAsync(set => set.SetProperty(row => row.AppliedGeneration, desired.Generation)));
                }
                await Assert.ThrowsAsync<InvalidDataException>(() => VerifyExecution());
                Assert.Null(await continuation.FindAsync(deployment, generation, default));
                await transaction.RollbackToSavepointAsync("before_owner_advance");
                await VerifyExecution();
            }
            Assert.Equal(new DeploymentExecutionContinuation(executionId, true),
                await continuation.FindAsync(deployment, generation, default));
            var id = Guid.CreateVersion7();
            closure.GenerationStageCheckpoints.Add(new()
            {
                Id = id, DeploymentId = desired.DeploymentId, Generation = desired.Generation, Stage = "WorkloadsSubmitted",
                FormatVersion = 1, InputFingerprint = desired.Fingerprint, EvidenceJson = "{}",
                EvidenceFingerprint = ResourcesReadyCheckpointCodec.Hash("{}"), ConfirmedAt = at
            });
            await PostgreSqlDeploymentExecutionAdmission.ReleaseAsync(closure, desired.DeploymentId, desired.Generation, at, default);
            await InternalDurableActions.SaveWithdrawalCheckpointAsync(closure, desired, id, default);
            Assert.True(await continuation.FindAsync(deployment, generation, default) is { Active: false });
            using (new DeploymentExecutionScope(deployment, generation, executionId))
                await Assert.ThrowsAsync<InvalidDataException>(() => VerifyExecution());
            await using var inspect = new ManifestCatalogDbContext(options);
            await using var joined = await inspect.Database.UseTransactionAsync(transaction.GetDbTransaction());
            Assert.True(await inspect.DeploymentExecutions.AsNoTracking().AnyAsync(row => row.DeploymentId == desired.DeploymentId &&
                row.Generation == desired.Generation && row.ReleasedAt != null));
            Assert.True(await inspect.GenerationStageCheckpoints.AsNoTracking().AnyAsync(row => row.Id == id && row.Stage == "WorkloadsSubmitted"));
        }
        await transaction.RollbackToSavepointAsync("before_closure");
        Assert.NotSame(actions, stock);
        await using (var stockReader = new ManifestCatalogDbContext(options))
        {
            await using var enrolled = await stockReader.Database.UseTransactionAsync(transaction.GetDbTransaction());
            var actual = Assert.IsType<InternalDurableActions.PendingDeletion>(
                await stock.ReadPendingDeletionAsync(stockReader, desired, default, next.Context.Marker));
            InternalDurableActions.RequireSameWithdrawal(next, actual);
        }
        await using (var inspect = new ManifestCatalogDbContext(options))
        {
            await using var enrolled = await inspect.Database.UseTransactionAsync(transaction.GetDbTransaction());
            Assert.False(await inspect.DeploymentExecutions.AsNoTracking().AnyAsync(row => row.DeploymentId == desired.DeploymentId &&
                row.Generation == desired.Generation));
            Assert.False(await inspect.GenerationStageCheckpoints.AsNoTracking().AnyAsync(row => row.DeploymentId == desired.DeploymentId &&
                row.Generation == desired.Generation && row.Stage == "WorkloadsSubmitted"));
        }
        var (withdraw, dispatch) = InternalDurableActions.PrepareDeletionJournal(next, desired, proof, at, "dispatch-actor");
        arrange.ActionIntents.Add(withdraw);
        arrange.DurableOperations.Add(dispatch);
        await arrange.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadNext());
        var marked = new DurableOperationAttemptRow
        {
            DeploymentId = desired.DeploymentId, Generation = desired.Generation, OperationId = dispatch.OperationId,
            AttemptId = Guid.CreateVersion7(), AttemptNumber = 1, Actor = withdraw.Actor, StartedAt = at, DispatchedAt = at
        };
        arrange.DurableOperationAttempts.Add(marked);
        dispatch.AttemptNumber = 1;
        dispatch.CurrentAttemptId = marked.AttemptId;
        dispatch.State = nameof(DurableOperationState.Dispatching);
        dispatch.UpdatedAt = dispatch.DispatchedAt = at;
        await arrange.SaveChangesAsync();
        var observing = await ReadNext();
        Assert.Equal(next.Payload, observing.Payload);
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireSameWithdrawal(next, observing));
        Assert.Equal(marked.AttemptId, observing.Tip!.CurrentAttemptId);
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.PrepareDeletionJournal(observing, desired, proof, at, "operator"));

        dispatch.State = nameof(DurableOperationState.NeedsAttention);
        dispatch.ReasonCode = nameof(DurableOperationReason.UncertainAfterDispatch);
        dispatch.FinalizedAt = dispatch.UpdatedAt = marked.FinishedAt = at.AddSeconds(1);
        marked.Outcome = nameof(DurableAttemptOutcome.Uncertain);
        await arrange.SaveChangesAsync();
        var resumed = await ReadNext();
        InternalDurableActions.RequireSameWithdrawal(observing, resumed);
        Assert.Equal(next.Payload, resumed.Payload);
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireSameWithdrawal(resumed, next));
        var observed = RemovalJournal.Receipt(withdraw.Payload, observed: true);
        dispatch.State = nameof(DurableOperationState.Succeeded);
        dispatch.ReasonCode = null;
        dispatch.FinalizedAt = dispatch.UpdatedAt = at.AddSeconds(2);
        arrange.ActionObservations.Add(new()
        {
            Id = Guid.CreateVersion7(), DeploymentId = desired.DeploymentId, Generation = desired.Generation, OperationId = dispatch.OperationId,
            AttemptId = marked.AttemptId, Ordinal = 1, Actor = "observer", At = dispatch.FinalizedAt.Value,
            Confirmed = true, FormatVersion = 1, Outcome = nameof(InternalActionOutcome.Confirmed), Code = "confirmed", Receipt = observed
        });
        arrange.OperationOutputs.Add(new()
        {
            DeploymentId = desired.DeploymentId, Generation = desired.Generation, OperationId = dispatch.OperationId,
            Contract = withdraw.OutputContract, Key = "receipt", Payload = observed
        });
        await arrange.SaveChangesAsync();
        var account = await ReadNext();
        Assert.Null(account.Tip);
        Assert.Equal("runtime-identity", account.Context.Deletion!.Step.Origin.Role);
        Assert.Equal(dispatch.OperationId, Assert.Single(account.Context.Deletion.Predecessors));
        await transaction.CreateSavepointAsync("before_account");
        await using (var journal = new ManifestCatalogDbContext(options))
        {
            await using var enrolled = await journal.Database.UseTransactionAsync(transaction.GetDbTransaction());
            var finished = at.AddSeconds(3);
            var (accountIntent, accountOperation) = InternalDurableActions.PrepareDeletionJournal(account, desired, proof, finished, "dispatch-actor");
            journal.ActionIntents.Add(accountIntent);
            journal.DurableOperations.Add(accountOperation);
            await journal.SaveChangesAsync();
            var sent = Guid.CreateVersion7();
            journal.DurableOperationAttempts.Add(new()
            {
                AttemptId = sent, DeploymentId = desired.DeploymentId, Generation = desired.Generation, OperationId = accountOperation.OperationId,
                Actor = accountIntent.Actor, StartedAt = finished, DispatchedAt = finished, FinishedAt = finished, AttemptNumber = 1,
                Outcome = nameof(DurableAttemptOutcome.Succeeded)
            });
            accountOperation.CurrentAttemptId = sent;
            accountOperation.AttemptNumber = 1;
            accountOperation.DispatchedAt = accountOperation.FinalizedAt = accountOperation.UpdatedAt = finished;
            accountOperation.State = nameof(DurableOperationState.Succeeded);
            var accepted = RemovalJournal.Receipt(accountIntent.Payload, observed: false);
            journal.OperationOutputs.Add(new()
            {
                DeploymentId = desired.DeploymentId, Generation = desired.Generation, OperationId = accountOperation.OperationId,
                Contract = accountIntent.OutputContract, Key = "receipt", Payload = accepted
            });
            await journal.SaveChangesAsync();
            await using var verifyJournal = new ManifestCatalogDbContext(options);
            await using var linked = await verifyJournal.Database.UseTransactionAsync(transaction.GetDbTransaction());
            Assert.Null(await actions.ReadPendingDeletionAsync(verifyJournal, desired, default));

            // Synthetic checkpoints isolate database guards. No readiness authorization
            // or real release is implied by these rollback-only rows.
            var confirmed = await verifyJournal.ActionObservations.AsNoTracking().SingleAsync(row => row.AttemptId == marked.AttemptId);
            var removal = Assert.Single(update.Release.Removed);
            var name = $"Workload/{removal.Component}/{removal.Workload}";
            var deletions = update.Release.Deletions().Select(step => step.Operation == dispatch.OperationId
                ? new RolloutOrigin(name, withdrawn, step.Operation, marked.AttemptId, confirmed.Id, withdraw.OutputContract,
                    ResourcesReadyCheckpointCodec.Hash(observed))
                : new RolloutOrigin(name, withdrawn, step.Operation, sent, null, accountIntent.OutputContract,
                    ResourcesReadyCheckpointCodec.Hash(accepted))).ToArray();
            Guid Stage(string stage, string evidence)
            {
                var stageId = Guid.CreateVersion7();
                journal.GenerationStageCheckpoints.Add(new()
                {
                    Id = stageId, DeploymentId = desired.DeploymentId, Generation = desired.Generation, Stage = stage,
                    FormatVersion = 1, InputFingerprint = desired.Fingerprint, EvidenceJson = evidence,
                    EvidenceFingerprint = ResourcesReadyCheckpointCodec.Hash(evidence), ConfirmedAt = finished
                });
                return stageId;
            }
            var submitted = Stage("WorkloadsSubmitted", RolloutJson.Encode(new SubmittedProof(1, "WorkloadsSubmitted",
                desired.DeploymentId, desired.Generation, desired.Fingerprint, []) { Deletions = deletions }));
            Stage("RolloutReady", RolloutJson.Encode(new ReadyProof(1, "RolloutReady",
                desired.DeploymentId, desired.Generation, desired.Fingerprint, submitted, [])));
            await journal.SaveChangesAsync();
            await using var catalog = new ManifestCatalogDbContext(options);
            await using var linkedCatalog = await catalog.Database.UseTransactionAsync(transaction.GetDbTransaction());
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                actions.ReadWithdrawalVacanciesAsync(catalog, desired, Guid.CreateVersion7(), default));
            var final = Assert.Single(await actions.ReadWithdrawalVacanciesAsync(catalog, desired, submitted, default));
            Assert.Equal(accountIntent.Payload, final.Intent);
            Assert.Equal(accountIntent.Marker, final.Context.Marker);
            Assert.Equal(Assert.Single(UpdateRetirementCompletion.VacancyEvidence(update.Release, deletions)), final.Expected);
            Assert.Equal(dispatch.OperationId, Assert.Single(final.Context.Deletion!.Predecessors));
            Assert.Equal(accountOperation.OperationId, final.Context.Key.OperationId.Value);
            Assert.Equal(17, final.Handler.VacancyCalls(final.Context.Deletion.Step, new()));
        }
        await using (var cleanup = new ManifestCatalogDbContext(options))
        {
            await using var enrolled = await cleanup.Database.UseTransactionAsync(transaction.GetDbTransaction());
            var oldBinding = Assert.Single(update.RetainedBindings, row => row.ManagedIdentity == withdrawn);
            var permissions = update.ObsoletePublications.Where(row => row.Binding == oldBinding.Id).ToArray();
            Assert.NotEmpty(permissions);
            var boundary = await actions.RevokeWithdrawalAccessAsync(cleanup, desired, "operator", default);
            Assert.Equal(applied.Completion!.Id, boundary.Prior.Anchor.Id);
            Assert.Equal(managed.Id, Assert.Single(boundary.Prior.PendingIds));
            await using (var after = new ManifestCatalogDbContext(options))
            {
                await using var joinedAfter = await after.Database.UseTransactionAsync(transaction.GetDbTransaction());
                var revoked = await after.RuntimeIdentityBindings.AsNoTracking().SingleAsync(row => row.Id == oldBinding.Id);
                Assert.Equal("Revoked", revoked.Status);
                Assert.NotEqual(oldBinding.Token, revoked.ConcurrencyToken);
                var bindingReceipt = InternalRuntimePublication.ReadReceipt(await after.RuntimePublicationReceipts.AsNoTracking()
                    .SingleAsync(row => row.BindingId == oldBinding.Id && row.RevisionId == null));
                Assert.Equal(RuntimePublicationOperation.RevokeBinding, bindingReceipt.Request.Operation);
                Assert.Equal(oldBinding.Token, bindingReceipt.Request.ExpectedToken);
                Assert.Equal(InternalRuntimePublication.BindingState(revoked), bindingReceipt.Binding);
                Assert.Equal("operator", bindingReceipt.Request.Actor);
                foreach (var permission in permissions)
                {
                    var revokedGrant = await after.RuntimeConfigurationPermissions.AsNoTracking().SingleAsync(row => row.Id == permission.Permission);
                    Assert.Equal("Revoked", revokedGrant.Status);
                    var revoke = InternalRuntimePublication.ReadReceipt(await after.RuntimePublicationReceipts.AsNoTracking()
                        .SingleAsync(row => row.RequestKey == revokedGrant.LastRequest));
                    Assert.Equal(RuntimePublicationOperation.RevokePermission, revoke.Request.Operation);
                    Assert.Equal(permission.PermissionToken, revoke.Request.ExpectedToken);
                    Assert.Equal(InternalRuntimePublication.PermissionState(revokedGrant), revoke.After);
                    Assert.Equal("Prepared", revoke.Binding.Status);
                    Assert.Equal(oldBinding.Token, revoke.Binding.Token);
                    Assert.Null(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(after, oldBinding.Id, permission.Revision, default));
                }
                Assert.NotEmpty(update.RetainedPublications);
                foreach (var retained in update.RetainedPublications)
                    Assert.NotNull(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(after, retained.Binding, retained.Revision, default));
            }
            await transaction.CreateSavepointAsync("before_partial");
            Assert.Equal(permissions.Length, await cleanup.RuntimeConfigurationPermissions.Where(row => row.BindingId == oldBinding.Id).ExecuteDeleteAsync());
            var partial = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                cleanup.Database.ExecuteSqlRawAsync("SET CONSTRAINTS verify_workload_withdrawal IMMEDIATE"));
            Assert.Equal("Partial Workload binding withdrawal", partial.MessageText);
            await transaction.RollbackToSavepointAsync("before_partial");
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                InternalDurableActions.RemoveWithdrawnMembersAsync(cleanup, desired, boundary with { Transaction = Guid.NewGuid() }, default));
            await InternalDurableActions.RemoveWithdrawnMembersAsync(cleanup, desired, boundary, default);
            await using var inspect = new ManifestCatalogDbContext(options);
            await using var joined = await inspect.Database.UseTransactionAsync(transaction.GetDbTransaction());
            Assert.False(await inspect.ManagedWorkloads.AnyAsync(row => row.Id == withdrawn));
            Assert.False(await inspect.OwnedObjects.AnyAsync(row => row.ManagedWorkloadId == withdrawn));
            Assert.False(await inspect.RuntimeIdentityBindings.AnyAsync(row => row.Id == oldBinding.Id));
            Assert.False(await inspect.RuntimeConfigurationPermissions.AnyAsync(row => row.BindingId == oldBinding.Id));
            Assert.Equal(new[] { "api", "consumer" },
                await inspect.ManagedWorkloads.Where(row => row.DeploymentId == desired.DeploymentId)
                    .OrderBy(row => row.Component).Select(row => row.Component).ToArrayAsync());
            Assert.True(await inspect.RuntimePublicationReceipts.AnyAsync(row => row.BindingId == oldBinding.Id));
            Assert.True(await inspect.AppliedMemberFacts.AnyAsync(row => row.ManagedWorkloadId == withdrawn));
            // An uncommitted same-name insertion is not a new authorized release. Give it
            // identical static targets so only the installed identity distinguishes it.
            await transaction.CreateSavepointAsync("before_substitution");
            var former = Assert.Single(boundary.Prior.Managed, item => item.Id == withdrawn);
            var substitute = Guid.CreateVersion7();
            await using (var inject = new ManifestCatalogDbContext(options))
            {
                await using var tx = await inject.Database.UseTransactionAsync(transaction.GetDbTransaction());
                inject.ManagedWorkloads.Add(new()
                {
                    Id = substitute, DeploymentId = former.DeploymentId, EnvironmentId = former.EnvironmentId,
                    ApplicationId = former.ApplicationId, Component = former.Component, Workload = former.Workload,
                    ProviderId = former.ProviderId, TargetContract = former.TargetContract, TargetFormat = former.TargetFormat,
                    TargetPayload = former.TargetPayload, InitialAcquisitionJson = former.InitialAcquisitionJson
                });
                await inject.SaveChangesAsync();
            }
            await using (var replay = new ManifestCatalogDbContext(options))
            {
                await using var tx = await replay.Database.UseTransactionAsync(transaction.GetDbTransaction());
                var live = await replay.ManagedWorkloads.AsNoTracking().Where(item => item.DeploymentId == desired.DeploymentId).ToArrayAsync();
                Assert.Equal(substitute, Assert.Single(live, row => row.Component == former.Component && row.Workload == former.Workload).Id);
                Assert.Throws<InvalidDataException>(() => AppliedMemberFacts.RequireReleaseRoster(update,
                    boundary.Prior.Managed.Select(row => row.Id).ToArray(), boundary.Prior.PendingIds,
                    live.Select(row => (row.Id, row.Component, row.Workload)).ToArray()));
                await Assert.ThrowsAsync<InvalidDataException>(() => actions.ReadPendingDeletionAsync(replay, desired, default));
                Assert.Equal(original, await ReadOriginalAsync(replay));
                await Assert.ThrowsAsync<InvalidDataException>(() => InitialRetirementCompletion.RequireProofAsync(replay, prior, default));
                await Assert.ThrowsAsync<InvalidDataException>(() => InternalGenerationAuthority.RequireStageReadAsync(replay, prior, default));
                await Assert.ThrowsAsync<InvalidDataException>(() => actions.ReadSubmissionAsync(replay, prior, configuration, default));
                Assert.Equal(original, await ReadOriginalAsync(replay));
                var savedSubmission = await replay.GenerationStageCheckpoints.AsNoTracking().SingleAsync(row =>
                    row.DeploymentId == desired.DeploymentId && row.Generation == desired.Generation && row.Stage == "WorkloadsSubmitted");
                await Assert.ThrowsAsync<InvalidDataException>(() =>
                    actions.ReadWithdrawalVacanciesAsync(replay, desired, savedSubmission.Id, default));
                foreach (var old in permissions)
                    Assert.Null(await RuntimePublicationAuthorization.AuthorizeInSnapshotAsync(replay, oldBinding.Id, old.Revision, default));
                Assert.False(await replay.OwnedObjects.AnyAsync(row => row.ManagedWorkloadId == substitute));
                Assert.False(await replay.RuntimeIdentityBindings.AnyAsync(row => row.ManagedWorkloadId == substitute));
            }
            await transaction.RollbackToSavepointAsync("before_substitution");
            var missingCas = await Assert.ThrowsAsync<Npgsql.PostgresException>(() =>
                inspect.Database.ExecuteSqlRawAsync("SET CONSTRAINTS verify_workload_withdrawal IMMEDIATE"));
            Assert.Equal("Workload withdrawal was not applied", missingCas.MessageText);
        }
        await transaction.RollbackToSavepointAsync("before_account");
        await Read(complete: true);
        arrange.DurableOperationAttempts.Add(new()
        {
            DeploymentId = desired.DeploymentId, Generation = desired.Generation, OperationId = dispatch.OperationId,
            AttemptId = Guid.CreateVersion7(), AttemptNumber = 2, Actor = "foreign", StartedAt = at, FinishedAt = at,
            Outcome = nameof(DurableAttemptOutcome.AbandonedBeforeDispatch)
        });
        await arrange.SaveChangesAsync();
        await Assert.ThrowsAsync<InvalidDataException>(() => ReadNext());
        await transaction.RollbackAsync();

        await using var verify = await factory.CreateDbContextAsync();
        Assert.False(await verify.DeploymentGenerations.AnyAsync(row => row.DeploymentId == prior.DeploymentId && row.Generation == desired.Generation));
        Assert.False(await verify.ManagedWorkloads.AnyAsync(row => row.Id == managed.Id));
        Assert.False(await verify.DurablePlans.AnyAsync(row => row.Id == plan.Id));
        Assert.False(await verify.DeploymentPlanCommits.AnyAsync(row => row.PlanId == plan.Id));
        Assert.False(await verify.DurableOperations.AnyAsync(row => row.DeploymentId == prior.DeploymentId && row.Generation == desired.Generation));
        var owner = await verify.ApplicationDeployments.AsNoTracking().SingleAsync(row => row.Id == prior.DeploymentId);
        Assert.Equal(prior.Generation, owner.DesiredGeneration);
        Assert.Equal(prior.Generation, owner.AppliedGeneration);
        Assert.Equal(applied.Completion!.Publications.Select(item => item.Permission).Order(),
            (await verify.RuntimeConfigurationPermissions.AsNoTracking().Where(row => row.Status == "Published").Select(row => row.Id).ToArrayAsync()).Order());
    }
}
