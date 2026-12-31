using System.Text.Json;
using Haby.Application;
using Haby.Domain;
using Haby.Persistence.PostgreSql;
using Xunit;

namespace Haby.Persistence.PostgreSql.Tests;

public sealed class NamedActionMemberEvidenceTests
{
    [Fact]
    public void Only_the_current_accepted_release_can_separate_pending_from_applied_members()
    {
        var owner = new ApplicationDeploymentRow
        {
            Id = Guid.NewGuid(),
            ApplicationRecordId = Guid.NewGuid(),
            EnvironmentRecordId = Guid.NewGuid(),
            DesiredGeneration = 3,
            AppliedGeneration = 2
        };
        DeploymentGenerationRow Generation(long number) => new()
        {
            DeploymentId = owner.Id,
            EnvironmentRecordId = owner.EnvironmentRecordId,
            ApplicationRecordId = owner.ApplicationRecordId,
            Generation = number,
            Fingerprint = "generation-" + number,
            Presence = "Present",
            EnvironmentKey = "test",
            InternalEffects = true,
            PlanId = Guid.NewGuid(),
            ActorId = "operator",
            GraphJson = "{}",
            ConfigurationJson = "{}",
            ProviderInputsJson = "{}"
        };
        var prior = Generation(2);
        var desired = Generation(3);
        var anchor = new GenerationStageCheckpointRow
        {
            Id = Guid.NewGuid(),
            DeploymentId = owner.Id,
            Generation = prior.Generation,
            InputFingerprint = prior.Fingerprint,
            Stage = InitialRetirementCompletion.Stage,
            EvidenceFingerprint = new string('C', 64)
        };
        var baseline = new WorkloadAppliedBaseline(2, prior.PlanId, prior.Fingerprint, anchor.Id, anchor.EvidenceFingerprint,
            WorkloadAppliedBaselineKind.Workload);
        void Require(WorkloadAppliedBaseline pin) =>
            AppliedMemberFacts.RequirePendingBaseline(owner, prior, anchor, desired, pin);
        Require(baseline);
        foreach (var damaged in new[]
        {
            baseline with { Generation = 1 }, baseline with { Plan = Guid.NewGuid() }, baseline with { Completion = Guid.NewGuid() },
            baseline with { Fingerprint = desired.Fingerprint }, baseline with { CompletionHash = new string('D', 64) }
        })
            Assert.Throws<InvalidDataException>(() => Require(damaged));
        owner.DesiredGeneration++;
        Assert.Throws<InvalidDataException>(() => Require(baseline));
        desired.Generation++;
        Assert.Throws<InvalidDataException>(() => Require(baseline));
        owner.DesiredGeneration = desired.Generation = 3;
        owner.AppliedGeneration = 3;
        Assert.Throws<InvalidDataException>(() => Require(baseline));
        owner.AppliedGeneration = 2;
        desired.InternalEffects = false;
        Assert.Throws<InvalidDataException>(() => Require(baseline));
        desired.InternalEffects = true;
        desired.EnvironmentRecordId = Guid.NewGuid();
        Assert.Throws<InvalidDataException>(() => Require(baseline));
        desired.EnvironmentRecordId = owner.EnvironmentRecordId;
        desired.ApplicationRecordId = Guid.NewGuid();
        Assert.Throws<InvalidDataException>(() => Require(baseline));
        desired.ApplicationRecordId = owner.ApplicationRecordId;
        desired.DeploymentId = Guid.NewGuid();
        Assert.Throws<InvalidDataException>(() => Require(baseline));
    }

    [Fact]
    public void A_pending_addition_requires_its_exact_managed_row_intent_and_operation()
    {
        var source = new DeploymentGenerationRow
        {
            DeploymentId = Guid.NewGuid(),
            EnvironmentRecordId = Guid.NewGuid(),
            ApplicationRecordId = Guid.NewGuid(),
            Generation = 3,
            Fingerprint = "current",
            Presence = "Present",
            EnvironmentKey = "test",
            InternalEffects = true,
            ActorId = "operator",
            GraphJson = "{}",
            ConfigurationJson = "{}",
            ProviderInputsJson = "{}"
        };
        var checkpoint = Guid.NewGuid();
        var placement = Guid.NewGuid();
        var managed = Guid.NewGuid();
        var member = new WorkloadAdoptionMember("consumer", "main", Guid.NewGuid(), 2, "test",
            [new("deployment", AdoptionObjectAction.Create), new("service-account", AdoptionObjectAction.Create)]);
        var contract = new InternalActionContract("deployment", "adapter", "config", "installed", "create", "v1", "receipt");
        var addition = new WorkloadAddition(member, new("acquisition", "{}"), ["settings"], new("target/v1", 1, "consumer"),
            [WorkloadAddition.Pin("deployment", contract, true), WorkloadAddition.Pin("service-account", contract with { Action = "identity" }, true)]);
        var request = "submit-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("v1|consumer|main")));
        var subject = new ProviderInput.Workload(ManifestLocalId.Create("consumer"), ManifestLocalId.Create("main"));
        var document = new WorkloadUpdateDocument(2, source.DeploymentId, source.Generation, null, [], [], [], [], [])
        {
            Release = new([addition], [])
        };
        ManagedWorkloadRow Bind(ManagedWorkloadRow? existing, ProviderInput.Workload selected, InternalManagedTarget target) =>
            InternalDurableActions.BindManaged(source, selected, target, member.Provider, existing, true, null, document);
        var inserted = Bind(null, subject, addition.Target);
        Assert.Equal(ResourceAcquisitionIntentCodec.EncodeWorkloadMember(member), inserted.InitialAcquisitionJson);
        Assert.Same(inserted, Bind(inserted, subject, addition.Target));
        Assert.Throws<InvalidDataException>(() => Bind(null, subject, addition.Target with { Payload = "foreign" }));
        Assert.Throws<InvalidDataException>(() => Bind(null, subject with { Component = ManifestLocalId.Create("peer") }, addition.Target));
        inserted.InitialAcquisitionJson = "null";
        Assert.Throws<InvalidDataException>(() => Bind(inserted, subject, addition.Target));
        var at = DateTimeOffset.UtcNow;
        ManagedWorkloadRow Row() => new()
        {
            Id = managed,
            DeploymentId = source.DeploymentId,
            Component = "consumer",
            Workload = "main",
            ApplicationId = source.ApplicationRecordId,
            EnvironmentId = source.EnvironmentRecordId,
            ProviderId = member.Provider,
            TargetContract = "target/v1",
            TargetFormat = 1,
            TargetPayload = "consumer",
            InitialAcquisitionJson = ResourceAcquisitionIntentCodec.EncodeWorkloadMember(member)
        };
        DurableActionIntentRow Intent() => new()
        {
            DeploymentId = source.DeploymentId,
            Generation = source.Generation,
            InputFingerprint = source.Fingerprint,
            CheckpointId = checkpoint,
            SubjectKind = "Workload",
            Component = "consumer",
            LocalId = "main",
            ProviderId = member.Provider,
            ConfigurationRevision = 2,
            PlacementId = placement,
            CreatedAt = at,
            ManagedIdentity = managed,
            OperationId = "effect-" + request,
            RequestId = request,
            FormatVersion = 1,
            Marker = Guid.NewGuid(),
            ObservationRecovery = true,
            Payload = "{}",
            SubjectContract = contract.Subject,
            ProviderKind = contract.ProviderKind,
            ConfigurationContract = contract.Configuration,
            Implementation = contract.Implementation,
            ActionContract = contract.Action,
            InputFormat = contract.InputFormat,
            OutputContract = contract.OutputContract
        };
        DurableOperationRow Operation() => new()
        {
            DeploymentId = source.DeploymentId,
            Generation = 3,
            OperationId = "effect-" + request,
            CreatedAt = at,
            State = nameof(DurableOperationState.Pending)
        };
        void Require(ManagedWorkloadRow row, DurableActionIntentRow intent, DurableOperationRow operation) =>
            InternalDurableActions.RequireAddedWitness(source, checkpoint, addition, placement, "deployment", row, intent, operation);
        Require(Row(), Intent(), Operation());
        var sharedSubject = subject with { Component = ManifestLocalId.Create("worker") };
        var old = InternalDurableActions.BindManaged(source, sharedSubject, addition.Target, member.Provider, null,
            true, null, null);
        var shared = new WorkloadUpdateMember("worker", "main", old.Id, old.TargetContract, old.TargetFormat,
            old.TargetPayload, "original", Guid.NewGuid(), null, new("delta/v1", "{}"), []);
        var sharedDocument = document with { Members = [shared] };
        var targets = InitialRetirementCompletion.CompletionMembers(sharedDocument).OrderBy(item => item.Component, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "consumer", "worker" }, targets.Select(item => item.Component));
        Assert.Equal("settings", Assert.Single(targets[0].Documents));
        Assert.Empty(targets[1].Documents);
        Assert.Equal("consumer", Assert.Single(InitialRetirementCompletion.CompletionMembers(
            sharedDocument with { Members = [shared with { RetainsDeployment = true }] })).Component);
        Assert.Equal("worker", Assert.Single(InitialRetirementCompletion.CompletionMembers(sharedDocument with { Release = null })).Component);
        var withoutDelivery = addition with
        {
            Member = member with { Objects = [member.Objects[0]] },
            PrepareDocuments = [],
            ActionPins = [addition.ActionPins[0]]
        };
        var withoutDocuments = Assert.Single(InitialRetirementCompletion.CompletionMembers(document with { Release = new([withoutDelivery], []) }));
        Assert.Equal(("consumer", "main"), (withoutDocuments.Component, withoutDocuments.Workload));
        Assert.Empty(withoutDocuments.Documents);
        var inspection = new WorkloadGenerationInspection(null, [sharedSubject, subject], Release: sharedDocument.Release);
        Assert.Null(inspection.HandoffRefusal(false));
        Assert.Equal("unsupported-shape", inspection.HandoffRefusal(true));
        Assert.Null(inspection.DependenciesFor(sharedSubject));
        Assert.Null(inspection.DependenciesFor(subject));
        var ownedService = addition with
        {
            Member = member with { Objects = [.. member.Objects, new("service", AdoptionObjectAction.Adopt)] },
            ActionPins = [.. addition.ActionPins, WorkloadAddition.Pin("service", contract with { Action = "adopt" }, true)]
        };
        var withAdoption = inspection with { Release = new([ownedService], []) };
        Assert.Equal("adoption-manager-handoff-required", withAdoption.HandoffRefusal(false));
        Assert.Null(withAdoption.HandoffRefusal(true));
        Assert.Equal(ownedService.Member, withAdoption.DependenciesFor(subject));
        Assert.Null(withAdoption.DependenciesFor(sharedSubject));
        Assert.Equal("unsupported-shape", (withAdoption with { Adoption = new([member]) }).HandoffRefusal(true));
        Assert.Equal("adoption-manager-handoff-required", (inspection with { CompanionHandoff = true }).HandoffRefusal(false));
        var noAddedSubject = withAdoption with { Subjects = [sharedSubject] };
        Assert.Equal("unsupported-shape", noAddedSubject.HandoffRefusal(true));
        var creatingService = ownedService with
        {
            Member = ownedService.Member with { Objects = [.. member.Objects, new("service", AdoptionObjectAction.Create)] }
        };
        var cohort = Enumerable.Range(1, 33).Select(index => creatingService with
        {
            Member = creatingService.Member with { Component = $"consumer-{index}" }
        }).ToArray();
        var many = inspection with
        {
            Subjects = cohort.Select(item => subject with { Component = ManifestLocalId.Create(item.Member.Component) }).ToArray(),
            Release = new(cohort, [])
        };
        Assert.Null(many.HandoffRefusal(false));
        Assert.Equal("unsupported-shape", many.HandoffRefusal(true));
        Assert.All(many.Subjects, item => Assert.Equal(item.Component.Value, many.DependenciesFor(item)?.Component));
        // A release can introduce more than one initial acquisition window.
        var installed = cohort.Select((item, index) =>
        {
            var frozen = index == 32 ? item.Member : member with { Component = item.Member.Component };
            return InternalDurableActions.BindManaged(source, many.Subjects[index], item.Target, member.Provider, null,
                true, null, document with { Release = new([item with { Member = frozen }], []) });
        }).ToArray();
        Assert.Throws<ArgumentException>(() => new WorkloadAdoptionIntent(cohort.Select(item => item.Member).ToArray()));
        Assert.Null(PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(installed[..32]));
        // A first Workload on a Resource-only baseline has no adoption request.
        // Its direct Create must remain distinguishable from a lost acquisition.
        var direct = InternalDurableActions.BindManaged(source, sharedSubject, addition.Target, member.Provider, null,
            true, null, null);
        Assert.Null(PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies([direct]));
        var origin = new WorkloadInitialOriginTarget("Workload/worker/main", "deployment", member.Provider, 2, new string('A', 64));
        var pending = new PositiveNeverDispatchedInitial("worker", "main", "create", "receipt", null, null, null, null,
            new("before", "after"), [], origin);
        ManagedWorkloadRow Correct(PositiveNeverDispatchedInitial initial) => InternalDurableActions.BindManaged(source,
            sharedSubject, addition.Target, member.Provider, null, true, null, document with
            {
                Release = null,
                SupersededIncomplete = new(Guid.NewGuid(), "prior", Guid.NewGuid(), "checkpoint", 2, "previous", [initial], [])
            });
        Assert.Null(PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies([Correct(pending)]));
        Assert.Throws<InvalidDataException>(() => Correct(pending with { ManagedIdentity = old.Id }));
        Assert.Throws<InvalidDataException>(() => Correct(pending with { InitialTarget = origin with { Provider = Guid.NewGuid() } }));
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.BindManaged(source, sharedSubject, addition.Target,
            member.Provider, null, true, null, sharedDocument with { Release = null }));
        Assert.Null(PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies([direct, installed[0]]));
        Assert.Throws<InvalidDataException>(() =>
            PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies([direct, direct]));
        var displaced = InternalDurableActions.BindManaged(source, sharedSubject, addition.Target, member.Provider, null,
            true, null, null);
        displaced.InitialAcquisitionJson = direct.InitialAcquisitionJson;
        Assert.Throws<InvalidDataException>(() =>
            PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies([displaced, installed[0]]));
        direct.TargetPayload = "changed";
        Assert.Throws<InvalidDataException>(() =>
            PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies([direct, installed[0]]));
        direct.TargetPayload = addition.Target.Payload;
        var mixed = PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies([direct, installed[32]])!;
        Assert.Null(mixed.MemberFor(sharedSubject));
        Assert.Contains(mixed.MemberFor(many.Subjects[32])!.Objects, item => item.Role == "service");
        Assert.Throws<InvalidDataException>(() => mixed.MemberFor(many.Subjects[1]));
        foreach (var damage in new Action<ManagedWorkloadRow>[]
        {
            row => row.Id = Guid.NewGuid(), row => row.DeploymentId = Guid.NewGuid(),
            row => row.EnvironmentId = Guid.NewGuid(), row => row.ApplicationId = Guid.NewGuid(),
            row => row.ProviderId = Guid.NewGuid(), row => row.Component = "consumer",
            row => row.Workload = "other", row => row.TargetContract = "other", row => row.TargetFormat++,
            row => row.InitialAcquisitionJson = "null", row => row.InitialAcquisitionJson += " "
        })
        {
            var damaged = InternalDurableActions.BindManaged(source, sharedSubject, addition.Target, member.Provider,
                null, true, null, null);
            damage(damaged);
            Assert.Throws<InvalidDataException>(() => PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies([damaged]));
        }
        var retained = PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(installed)!;
        Assert.Equal("consumer-1", retained.MemberFor(many.Subjects[0])!.Component);
        Assert.Contains(retained.MemberFor(many.Subjects[32])!.Objects, item => item.Role == "service");
        Assert.Throws<InvalidDataException>(() =>
            PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies([.. installed, installed[0]]));
        installed[0].InitialAcquisitionJson = installed[1].InitialAcquisitionJson;
        Assert.Throws<InvalidDataException>(() => PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(installed));
        installed[0].InitialAcquisitionJson = "null";
        Assert.Throws<InvalidDataException>(() => PostgreSqlDurableDeploymentPlanner.FrozenWorkloadDependencies(installed));
        var selected = ReleaseDependencies.For(many.Release, many.Subjects[12])!;
        Assert.Equal(33, selected.Cohort.Count());
        Assert.Equal("consumer-13", Assert.Single(selected.Local.Members).Component);
        Assert.Equal(cohort[12].Proof, selected.Proof);
        Assert.Null(ReleaseDependencies.For(many.Release, sharedSubject));
        Assert.Null(ReleaseDependencies.For(document.Release, subject));
        var partition = InternalDurableActions.RequireReleaseComposition(sharedDocument, [sharedSubject], [subject, sharedSubject]);
        Assert.Equal(sharedSubject, Assert.Single(partition.Shared));
        Assert.Equal(subject, Assert.Single(partition.Added));
        Assert.Empty(partition.Removed);
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireReleaseComposition(sharedDocument, [subject], [subject, sharedSubject]));
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireReleaseComposition(sharedDocument, [sharedSubject], [sharedSubject]));
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireReleaseComposition(sharedDocument, [sharedSubject, subject], [sharedSubject, subject]));
        Assert.True(InternalDurableActions.UsesCurrentIdentityAction(sharedDocument, subject));
        Assert.False(InternalDurableActions.UsesCurrentIdentityAction(sharedDocument, sharedSubject));
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.UsesCurrentIdentityAction(sharedDocument, many.Subjects[0]));
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.UsesCurrentIdentityAction(
            document with { Release = new([withoutDelivery], []) }, subject));
        ManagedWorkloadRow Shared(ManagedWorkloadRow? row) => InternalDurableActions.BindManaged(source,
            sharedSubject, addition.Target, member.Provider, row, true, null, sharedDocument);
        Assert.Throws<InvalidDataException>(() => Shared(null));
        Assert.Same(old, Shared(old));
        old.InitialAcquisitionJson = "null";
        Assert.Throws<InvalidDataException>(() => Shared(old));
        Assert.Throws<InvalidDataException>(() => Shared(Row()));
        ManagedWorkloadRow[] Select(ManagedWorkloadRow[] rows, DurableActionIntentRow[] intents, DurableOperationRow[] operations) =>
            InternalDurableActions.SelectAppliedMembers(source, checkpoint, [(addition, placement)], [old.Id], rows, intents, operations);
        Assert.Same(old, Assert.Single(Select([old], [], [])));
        Assert.Same(old, Assert.Single(Select([old, Row()], [Intent()], [Operation()])));
        Assert.Throws<InvalidDataException>(() => Select([old, Row()], [], []));
        Assert.Throws<InvalidDataException>(() => Select([old], [Intent()], [Operation()]));
        Assert.Throws<InvalidDataException>(() => Select([old], [], [Operation()]));
        Assert.Throws<InvalidDataException>(() => Select([old, Row()], [Intent()], []));
        Assert.Throws<InvalidDataException>(() => Select([old, Row()], [Intent(), Intent()], [Operation()]));
        Assert.Throws<InvalidDataException>(() => Select([old, Row()], [Intent()], [Operation(), Operation()]));
        Assert.Throws<InvalidDataException>(() => Select([Row()], [Intent()], [Operation()]));
        Assert.Throws<InvalidDataException>(() => Select([old, Row(), Row()], [Intent()], [Operation()]));
        var detached = Intent();
        detached.ManagedIdentity = old.Id;
        Assert.Throws<InvalidDataException>(() => Select([old, Row()], [detached], [Operation()]));
        var orphan = Row();
        orphan.Id = Guid.NewGuid();
        orphan.Component = "foreign";
        Assert.Throws<InvalidDataException>(() => Select([old, orphan], [Intent()], [Operation()]));
        var identity = Intent();
        identity.RequestId = "runtime-" + Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(
            System.Text.Encoding.UTF8.GetBytes("consumer/main")));
        var identityOperation = Operation();
        identityOperation.OperationId = identity.OperationId = "effect-" + identity.RequestId;
        identity.ActionContract = "identity";
        void Admit(DurableActionIntentRow intent, DurableOperationRow operation) =>
            InternalDurableActions.RequireAdditionAdmission(source, checkpoint, addition, subject, placement, Row(), intent, operation);
        Admit(identity, identityOperation);
        Admit(Intent(), Operation());
        var wrongRole = Intent();
        wrongRole.RequestId = identity.RequestId;
        wrongRole.OperationId = identity.OperationId;
        Assert.Throws<InvalidDataException>(() => Admit(wrongRole, identityOperation));
        var unrelated = Intent();
        unrelated.RequestId = "other";
        unrelated.OperationId = "effect-other";
        var unrelatedState = Operation();
        unrelatedState.OperationId = unrelated.OperationId;
        Assert.Throws<InvalidDataException>(() => Admit(unrelated, unrelatedState));
        Assert.Same(old, Assert.Single(Select([old, Row()], [identity], [identityOperation])));
        Assert.Same(old, Assert.Single(Select([Row(), old], [identity, Intent()], [Operation(), identityOperation])));
        foreach (Action<ManagedWorkloadRow> damage in new Action<ManagedWorkloadRow>[]
        {
            row => row.Id = Guid.NewGuid(), row => row.DeploymentId = Guid.NewGuid(), row => row.EnvironmentId = Guid.NewGuid(),
            row => row.ApplicationId = Guid.NewGuid(), row => row.Component = "worker", row => row.Workload = "other",
            row => row.ProviderId = Guid.NewGuid(), row => row.TargetContract = "other", row => row.TargetFormat++,
            row => row.TargetPayload = "worker", row => row.InitialAcquisitionJson = "null"
        })
        {
            var row = Row();
            damage(row);
            Assert.Throws<InvalidDataException>(() => Require(row, Intent(), Operation()));
        }
        foreach (Action<DurableActionIntentRow> damage in new Action<DurableActionIntentRow>[]
        {
            row => row.ManagedIdentity = Guid.NewGuid(), row => row.DeploymentId = Guid.NewGuid(), row => row.Generation--,
            row => row.Component = "worker", row => row.LocalId = "other", row => row.SubjectKind = "Resource",
            row => row.InputFingerprint = "older", row => row.CheckpointId = Guid.NewGuid(), row => row.Marker = Guid.Empty,
            row => row.ProviderId = Guid.NewGuid(), row => row.ConfigurationRevision++, row => row.PlacementId = Guid.NewGuid(),
            row => row.Implementation = "other", row => row.ActionContract = "update", row => row.ObservationRecovery = false,
            row => row.RequestId = "foreign", row => row.ActionMember = "service:extra", row => row.OperationId = "foreign"
        })
        {
            var intent = Intent();
            damage(intent);
            Assert.Throws<InvalidDataException>(() => Require(Row(), intent, Operation()));
        }
        foreach (Action<DurableOperationRow> damage in new Action<DurableOperationRow>[]
        {
            row => row.DeploymentId = Guid.NewGuid(), row => row.Generation--, row => row.OperationId = "foreign",
            row => row.CreatedAt = at.AddSeconds(1), row => row.State = "unknown"
        })
        {
            var operation = Operation();
            damage(operation);
            Assert.Throws<InvalidDataException>(() => Require(Row(), Intent(), operation));
        }
        var foreign = Intent();
        foreign.ActionContract = "foreign";
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireAddedWitness(source, checkpoint, addition,
            placement, "deployment", Row(), foreign, Operation()));
        var substitute = Intent();
        var paired = Operation();
        substitute.RequestId = "submit-" + new string('a', 64);
        substitute.OperationId = paired.OperationId = "effect-" + substitute.RequestId;
        Assert.Throws<InvalidDataException>(() => Require(Row(), substitute, paired));
    }

    [Fact]
    public void A_release_requires_the_exact_current_deletion_intent_for_each_removed_object()
    {
        var owner = Guid.NewGuid();
        var checkpoint = Guid.NewGuid();
        var provider = Guid.NewGuid();
        var managed = Guid.NewGuid();
        var source = new DeploymentGenerationRow
        {
            DeploymentId = owner,
            Generation = 3,
            Fingerprint = "current",
            Presence = "Present",
            EnvironmentKey = "test",
            ActorId = "operator",
            GraphJson = "{}",
            ConfigurationJson = "{}",
            ProviderInputsJson = "{}"
        };
        var deployment = new WorkloadRemovalFact("deployment", 1, "origin", Guid.NewGuid(), null,
            "original/v1", 1, new string('A', 64), false)
        { Target = new("test", "Deployment", "worker", "old") };
        var account = deployment with
        {
            Role = "runtime-identity",
            Attempt = Guid.NewGuid(),
            Operation = "account",
            Target = new("test", "ServiceAccount", "worker-runtime", "old-account")
        };
        var removal = new WorkloadRemoval("worker", "main", managed, provider, 2, new("target/v1", 1, "{}"),
            new("old", "example/worker:v1"), [deployment, deployment with { Role = "primary-action", Format = 0, Target = null }, account], null)
        { PlacementId = Guid.NewGuid(), Observation = new("sample/v1", "{}") };
        var release = new WorkloadRelease([], [removal]);
        var update = new WorkloadUpdateDocument(2, owner, 3, null, [], [], [], [], []) { Release = release };
        InternalDurableActions.RequireWithdrawalCohort(update, [], []);
        var shared = new WorkloadUpdateMember("api", "main", Guid.NewGuid(), "target", 1, "api", "original",
            Guid.NewGuid(), null, new("delta/v1", "{}"), []);
        var consumer = new WorkloadAddition(new("consumer", "main", provider, 2, "test",
            [new("deployment", AdoptionObjectAction.Create)]), new("acquisition", "{}"), [], new("target", 1, "consumer"), ["pin"]);
        var mixed = update with { Members = [shared], Release = release with { Added = [consumer] } };
        Assert.Equal(2, UpdateRetirementCompletion.Inputs(mixed, "inventory").MemberCount);
        Assert.Equal(0, UpdateRetirementCompletion.Inputs(update, "inventory").MemberCount);
        var pendingId = Guid.NewGuid();
        var originalIds = new[] { managed, shared.ManagedIdentity };
        AppliedMemberFacts.RequireReleaseRoster(mixed, originalIds, [pendingId],
            [(shared.ManagedIdentity, "api", "main"), (pendingId, "consumer", "main")]);
        foreach (var bad in new (Guid, string, string)[][]
        {
            [(shared.ManagedIdentity, "api", "main")],
            [(shared.ManagedIdentity, "api", "main"), (managed, "consumer", "main")],
            [(pendingId, "api", "main"), (shared.ManagedIdentity, "consumer", "main")],
            [(shared.ManagedIdentity, "api", "main"), (pendingId, "consumer", "main"), (managed, "worker", "main")]
        }) Assert.Throws<InvalidDataException>(() => AppliedMemberFacts.RequireReleaseRoster(mixed, originalIds, [pendingId], bad));
        Assert.False(WorkloadUpdateDocument.EmptyAfterWithdrawal(update));
        var last = update with
        {
            Applied = new(2, Guid.NewGuid(), "prior", Guid.NewGuid(), "sealed", WorkloadAppliedBaselineKind.Workload)
        };
        AppliedMemberFacts.RequireReleaseRoster(last, [managed], [], []);
        foreach (var baseline in new WorkloadMaintenanceBaseline[]
        {
            new(Guid.NewGuid(), null, "old", 2, 4),
            new(Guid.NewGuid(), Guid.NewGuid(), "old", 2, 0)
        })
        {
            var held = release with { Removed = [removal with { Maintenance = baseline }] };
            var current = new Dictionary<Guid, WorkloadMaintenanceBaseline> { [managed] = baseline };
            InternalDurableActions.RequireMaintenanceRoster(last.Members, held, current);
            InternalDurableActions.RequireMaintenanceRoster(mixed.Members, held, current);
            Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireMaintenanceRoster(mixed.Members, release, current));
            Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireMaintenanceRoster(last.Members, held, new()));
            current[managed] = baseline with { Request = Guid.NewGuid() };
            Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireMaintenanceRoster(last.Members, held, current));
            current.Clear();
            current.Add(shared.ManagedIdentity, baseline);
            Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireMaintenanceRoster(mixed.Members, held, current));
        }
        Assert.True(WorkloadUpdateDocument.EmptyAfterWithdrawal(last));
        var empty = new RolloutResult(true, Guid.NewGuid(), Guid.NewGuid(), RolloutStop.Complete, [],
            Retirement: Guid.NewGuid(), Applied: true, AppliedGeneration: 3, CompletionReason: "applied");
        var encoded = RolloutJson.Encode(empty);
        Assert.Throws<InvalidDataException>(() => RolloutJson.Decode(encoded, 0, 0));
        Assert.True(RolloutJson.Decode(encoded, 0, 0, last).Applied);
        foreach (var reason in new[] { "prerequisite-incomplete", "reference-retirement-blocked", "recipient-evidence-incomplete" })
        {
            var pending = empty with { Applied = false, Retirement = null, AppliedGeneration = last.BaselineGeneration, CompletionReason = reason };
            Assert.Equal(reason, RolloutJson.Decode(RolloutJson.Encode(pending), 0, 0, last).CompletionReason);
            Assert.Throws<InvalidDataException>(() => RolloutJson.Decode(RolloutJson.Encode(pending with { AppliedGeneration = 1 }), 0, 0, last));
        }
        foreach (var invalid in new[] { update, last with { Release = null }, last with { TargetGeneration = 4 }, mixed with { Applied = last.Applied } })
            Assert.Throws<InvalidDataException>(() => RolloutJson.Decode(encoded, 0, 0, invalid));
        foreach (var invalid in new[] { empty with { AppliedGeneration = 2 }, empty with { Submitted = Guid.Empty },
            empty with { SavedReady = Guid.Empty }, empty with { RetainedWorkloads = 1 } })
            Assert.Throws<InvalidDataException>(() => RolloutJson.Decode(RolloutJson.Encode(invalid), invalid.RetainedWorkloads, 0, last));
        Assert.False(WorkloadUpdateDocument.EmptyAfterWithdrawal(last with { Release = null }));
        Assert.False(WorkloadUpdateDocument.EmptyAfterWithdrawal(last with { TargetGeneration = 4 }));
        Assert.False(WorkloadUpdateDocument.EmptyAfterWithdrawal(mixed with { Applied = last.Applied }));
        var completed = release.Deletions().Select(step => new RolloutOrigin("Workload/worker/main", managed, step.Operation,
            Guid.NewGuid(), null, "receipt/v1", new string('A', 64))).ToArray();
        var vacancy = Assert.Single(UpdateRetirementCompletion.VacancyEvidence(release, completed));
        Assert.Equal("Workload/worker/main", vacancy.Subject);
        Assert.True(vacancy.Observation.Absent);
        var obligations = UpdateRetirementCompletion.Inputs(mixed, "inventory");
        var removedBinding = new WorkloadUpdateBinding(Guid.NewGuid(), managed, Guid.NewGuid(), "binding", 1, "{}");
        var oldPublication = new WorkloadUpdatePublication(Guid.NewGuid(), removedBinding.Id, Guid.NewGuid(),
            Guid.NewGuid(), removedBinding.Token, "publish", Guid.NewGuid(), new string('A', 64));
        var sharedPublication = oldPublication with { Permission = Guid.NewGuid(), Binding = Guid.NewGuid() };
        var cleanup = UpdateRetirementCompletion.Inputs(mixed with
        {
            RetainedBindings = [removedBinding],
            ObsoletePublications = [oldPublication, sharedPublication]
        }, "inventory");
        Assert.Equal(removedBinding, Assert.Single(cleanup.WithdrawnBindings));
        Assert.Equal(sharedPublication, Assert.Single(cleanup.IncrementalPublications));
        var revokeAt = DateTimeOffset.UtcNow;
        var revokeKey = UpdateRetirementCompletion.BindingKey(source, removedBinding.Id);
        var revoked = new RuntimePublicationReceipt(Guid.NewGuid(),
            new(revokeKey, RuntimePublicationOperation.RevokeBinding, removedBinding.Id, null, removedBinding.Token, "operator"),
            RuntimePublicationOutcome.Revoked, revokeAt, null, null, new(removedBinding.Id, "Revoked", Guid.NewGuid(), "operator", revokeAt));
        UpdateRetirementCompletion.RequireBindingReceipt(source, removedBinding, revoked);
        foreach (var invalid in new[]
        {
            revoked with { Request = revoked.Request with { ExpectedToken = Guid.NewGuid() } },
            revoked with { Request = revoked.Request with { Actor = "other" } },
            revoked with { Binding = revoked.Binding with { Token = removedBinding.Token } },
            revoked with { Binding = revoked.Binding with { Id = Guid.NewGuid() } },
            revoked with { Binding = revoked.Binding with { RevokedAt = null } }
        }) Assert.Throws<InvalidDataException>(() => UpdateRetirementCompletion.RequireBindingReceipt(source, removedBinding, invalid));
        var first = vacancy with { Subject = "Workload/api/main" };
        var second = vacancy with { Subject = "Workload/consumer/main" };
        UpdateRetirementCompletion.RequireRecipientOrder(obligations, [first, second, vacancy], [vacancy]);
        foreach (RetirementRecipient[] incorrect in new RetirementRecipient[][]
        {
            [first, second], [vacancy, first, second], [second, first, vacancy], [first, second, first],
            [first, second, vacancy with { Observation = new(true, "withdrawal-confirmed", new("format", "{}")) }]
        }) Assert.Throws<InvalidDataException>(() =>
            UpdateRetirementCompletion.RequireRecipientOrder(obligations, incorrect, [vacancy]));
        Assert.NotEqual(vacancy, Assert.Single(UpdateRetirementCompletion.VacancyEvidence(release,
            [completed[0], completed[1] with { DispatchAttempt = Guid.NewGuid() }])));
        foreach (var malformed in new RolloutOrigin[]?[]
        {
            null, [], [completed[0]], [completed[1], completed[0]],
            [completed[0], completed[1] with { Managed = Guid.NewGuid() }],
            [completed[0], completed[1] with { DispatchAttempt = completed[0].DispatchAttempt }],
            [completed[0], completed[1] with { Subject = "Workload/api/main" }]
        }) Assert.Throws<InvalidDataException>(() => UpdateRetirementCompletion.VacancyEvidence(release, malformed));
        Assert.Equal(new[] { "Workload/api/main", "Workload/consumer/main", "Workload/worker/main" },
            UpdateRetirementCompletion.RecipientSubjects(mixed));
        Assert.Equal("Workload/worker/main", Assert.Single(UpdateRetirementCompletion.RecipientSubjects(update)));
        Assert.Equal("Workload/api/main", Assert.Single(UpdateRetirementCompletion.RecipientSubjects(mixed with { Release = null })));
        Assert.Throws<InvalidDataException>(() => UpdateRetirementCompletion.RecipientSubjects(
            mixed with { Members = [shared with { Component = "worker" }] }));
        RolloutOrigin Receipt(string component, Guid id) => new("Workload/" + component + "/main", id,
            "effect-" + InternalDurableActions.DeploymentRequest(new(ManifestLocalId.Create(component), ManifestLocalId.Create("main"))),
            Guid.NewGuid(), null, "receipt", new string('A', 64));
        var api = Receipt("api", shared.ManagedIdentity);
        var added = Receipt("consumer", Guid.NewGuid());
        void Check(params RolloutOrigin[] values) => InternalDurableActions.RequireWithdrawalCohort(mixed, values, [api, added]);
        Check(api, added);
        Assert.Throws<InvalidDataException>(() => Check(api));
        Assert.Throws<InvalidDataException>(() => Check(added, api));
        Assert.Throws<InvalidDataException>(() => Check(api, added with { DispatchAttempt = Guid.NewGuid() }));
        Assert.Throws<InvalidDataException>(() => Check(api, added with { ReceiptHash = new string('B', 64) }));
        foreach (var invalid in new[] { added with { Managed = managed }, added with { Managed = shared.ManagedIdentity },
            added with { Operation = api.Operation }, added with { Subject = api.Subject }, added with { DispatchAttempt = api.DispatchAttempt } })
            Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireWithdrawalCohort(mixed, [api, invalid], null));
        InternalDurableActions.RequireWithdrawalCohort(mixed with { Members = [shared with { RetainsDeployment = true }] }, [added], null);
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireWithdrawalCohort(update with { Release = null }, [], null));
        var steps = release.Deletions().ToArray();
        DurableActionIntentRow Row(WorkloadDeletion step) => new()
        {
            DeploymentId = owner,
            Generation = 3,
            InputFingerprint = source.Fingerprint,
            CheckpointId = checkpoint,
            SubjectKind = "Workload",
            Component = "worker",
            LocalId = "main",
            ProviderId = provider,
            ConfigurationRevision = 2,
            ManagedIdentity = managed,
            PlacementId = removal.PlacementId,
            OperationId = step.Operation,
            RequestId = step.Request,
            ActionMember = step.Member,
            FormatVersion = 1,
            Marker = Guid.NewGuid(),
            ObservationRecovery = true,
            Payload = "{}"
        };
        bool Complete(params DurableActionIntentRow[] intents) =>
            InternalDurableActions.HasDeletionIntents(source, checkpoint, steps, intents);
        var route = new WorkloadDeletion(removal with { Component = "peer", ManagedIdentity = Guid.NewGuid() },
            deployment with { Role = "adopted-ingress", Attempt = Guid.NewGuid() });
        var service = new WorkloadDeletion(route.Owner, account with { Role = "adopted-service", Attempt = Guid.NewGuid() });
        Assert.Equal(new[] { route, service, steps[0], steps[1] },
            InternalDurableActions.DeletionSchedule([steps[1], service, steps[0], route], step => step.Origin.Role switch
            {
                "deployment" => WorkloadDeletionStage.Controller,
                "runtime-identity" => WorkloadDeletionStage.RuntimeIdentity,
                "adopted-service" => WorkloadDeletionStage.Network,
                "adopted-ingress" => WorkloadDeletionStage.Route,
                _ => throw new InvalidDataException()
            }));
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.DeletionSchedule(steps, _ => (WorkloadDeletionStage)99));
        var states = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            [steps[0].Operation] = nameof(DurableOperationState.Dispatching),
            [steps[1].Operation] = nameof(DurableOperationState.Succeeded)
        };
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.ConfirmedDeletionCount(steps, states));
        states[steps[0].Operation] = nameof(DurableOperationState.Succeeded);
        Assert.Equal(2, InternalDurableActions.ConfirmedDeletionCount(steps, states));
        states[steps[1].Operation] = nameof(DurableOperationState.NeedsAttention);
        Assert.Equal(1, InternalDurableActions.ConfirmedDeletionCount(steps, states));
        foreach (var invalid in new[] { "Pending", "Preparing", "Failed" })
        {
            states[steps[1].Operation] = invalid;
            Assert.Throws<InvalidDataException>(() => InternalDurableActions.ConfirmedDeletionCount(steps, states));
        }
        var intent = Row(steps[1]);
        var at = DateTimeOffset.UtcNow;
        intent.CreatedAt = at;
        intent.Actor = "operator";
        var operation = new DurableOperationRow
        {
            DeploymentId = owner,
            Generation = 3,
            OperationId = intent.OperationId,
            State = "Dispatching",
            CreatedAt = at,
            CurrentAttemptId = Guid.NewGuid(),
            AttemptNumber = 1,
            DispatchedAt = at,
            UpdatedAt = at
        };
        var attempt = new DurableOperationAttemptRow
        {
            DeploymentId = owner,
            Generation = 3,
            OperationId = intent.OperationId,
            AttemptId = operation.CurrentAttemptId.Value,
            StartedAt = at,
            DispatchedAt = at,
            Actor = intent.Actor,
            AttemptNumber = 1
        };
        void Tip() => InternalDurableActions.RequireDeletionTip(intent, operation, attempt);
        Tip();
        operation.State = "NeedsAttention";
        Assert.Throws<InvalidDataException>(Tip);
        operation.ReasonCode = nameof(DurableOperationReason.UncertainAfterDispatch);
        operation.FinalizedAt = operation.UpdatedAt = attempt.FinishedAt = at.AddSeconds(1);
        attempt.Outcome = nameof(DurableAttemptOutcome.Uncertain);
        Tip();
        foreach (Action<DurableOperationAttemptRow> change in new Action<DurableOperationAttemptRow>[]
        {
            value => value.Actor = "other", value => value.Generation++, value => value.OperationId = steps[0].Operation,
            value => value.DeploymentId = Guid.NewGuid(), value => value.AttemptId = Guid.NewGuid(), value => value.AttemptNumber++,
            value => value.DispatchedAt = null, value => value.StartedAt = at.AddSeconds(1),
            value => value.FinishedAt = at, value => value.Outcome = "Succeeded"
        })
        {
            var damaged = new DurableOperationAttemptRow
            {
                DeploymentId = owner,
                Generation = 3,
                OperationId = intent.OperationId,
                AttemptId = attempt.AttemptId,
                StartedAt = at,
                DispatchedAt = at,
                Actor = intent.Actor,
                AttemptNumber = 1,
                FinishedAt = attempt.FinishedAt,
                Outcome = attempt.Outcome
            };
            change(damaged);
            Assert.Throws<InvalidDataException>(() => InternalDurableActions.RequireDeletionTip(intent, operation, damaged));
        }
        operation.State = nameof(DurableOperationState.Succeeded);
        operation.ReasonCode = null;
        operation.UpdatedAt = operation.FinalizedAt = at.AddSeconds(2);
        void Terminal() => InternalDurableActions.RequireDeletionDispatch(intent, operation, attempt);
        Terminal();
        attempt.Actor = "substitute";
        Assert.Throws<InvalidDataException>(Terminal);
        attempt.Actor = intent.Actor;
        operation.AttemptNumber = attempt.AttemptNumber = 2;
        Assert.Throws<InvalidDataException>(Terminal);
        operation.AttemptNumber = attempt.AttemptNumber = 1;
        attempt.FinishedAt = at.AddSeconds(-1);
        Assert.Throws<InvalidDataException>(Terminal);
        attempt.FinishedAt = at.AddSeconds(2);
        attempt.Outcome = nameof(DurableAttemptOutcome.Succeeded);
        Terminal();
        states.Remove(steps[1].Operation);
        Assert.Equal(1, InternalDurableActions.ConfirmedDeletionCount(steps, states));
        states[steps[0].Operation] = "unknown";
        Assert.Throws<InvalidDataException>(() => InternalDurableActions.ConfirmedDeletionCount(steps, states));
        Assert.False(Complete());
        Assert.False(Complete(Row(steps[0])));
        Assert.Throws<InvalidDataException>(() => Complete(Row(steps[1])));
        Assert.True(Complete(Row(steps[1]), Row(steps[0])));
        Assert.Throws<InvalidDataException>(() => Complete(Row(steps[0]), Row(steps[0])));
        foreach (Action<DurableActionIntentRow> damage in new Action<DurableActionIntentRow>[]
        {
            row => row.Generation--, row => row.DeploymentId = Guid.NewGuid(), row => row.ProviderId = Guid.NewGuid(),
            row => row.ManagedIdentity = Guid.NewGuid(), row => row.LocalId = "peer", row => row.Component = "peer",
            row => row.PlacementId = Guid.NewGuid(), row => row.PlacementId = null, row => row.ActionMember = steps[1].Member, row => row.Marker = Guid.Empty, row => row.ConfigurationRevision++,
            row => row.ObservationRecovery = false, row => row.CheckpointId = Guid.NewGuid(), row => row.InputFingerprint = "foreign",
            row => row.RequestId = steps[1].Request, row => row.OperationId = steps[1].Operation
        })
        {
            var damaged = Row(steps[0]);
            damage(damaged);
            Assert.Throws<InvalidDataException>(() => Complete(damaged, Row(steps[1])));
        }
        Assert.Throws<InvalidDataException>(() =>
            InternalDurableActions.HasDeletionIntents(source, checkpoint, [], [Row(steps[0])]));
        var extra = Row(steps[0]);
        extra.OperationId = "unreviewed";
        Assert.Throws<InvalidDataException>(() => Complete(Row(steps[0]), Row(steps[1]), extra));
    }

    [Fact]
    public void Corrective_handoff_cannot_discard_deletion_origins_from_a_submitted_release()
    {
        var row = new GenerationStageCheckpointRow
        {
            Id = Guid.NewGuid(),
            DeploymentId = Guid.NewGuid(),
            Stage = "WorkloadsSubmitted",
            FormatVersion = 1,
            Generation = 2,
            InputFingerprint = "current",
            ConfirmedAt = DateTimeOffset.UtcNow
        };
        var target = new RolloutOrigin("Workload/api/main", Guid.NewGuid(), "api", Guid.NewGuid(), null, "receipt/v1", new string('A', 64));
        var original = new SubmittedProof(1, row.Stage, row.DeploymentId, row.Generation, row.InputFingerprint, [target]);
        RolloutOrigin[] Read(SubmittedProof proof)
        {
            row.EvidenceJson = RolloutJson.Encode(proof);
            row.EvidenceFingerprint = ResourcesReadyCheckpointCodec.Hash(row.EvidenceJson);
            return UnusedWorkloadReplacement.DecodeSubmitted(row, row.DeploymentId, row.Generation, row.InputFingerprint, row.Id,
                row.EvidenceFingerprint, row.ConfirmedAt);
        }
        Assert.Equal(target, Assert.Single(Read(original)));
        Assert.DoesNotContain("Deletions", row.EvidenceJson, StringComparison.OrdinalIgnoreCase);
        var removed = target with { Subject = "Workload/worker/main", Managed = Guid.NewGuid(), Operation = "remove", DispatchAttempt = Guid.NewGuid() };
        Assert.Throws<InvalidDataException>(() => Read(original with { Deletions = [removed] }));
        Assert.Throws<InvalidDataException>(() => Read(original with { Deletions = [] }));
    }

    [Fact]
    public void Singleton_completion_json_omits_member_and_named_completion_authenticates_it()
    {
        var intent = new DurableActionIntentRow();
        var action = new CompletedActionEvidence(intent, new() { OperationId = "effect", State = "Succeeded" },
            new() { OperationId = "effect" }, null, new() { OperationId = "effect", Contract = "fixture/v1", Key = "fixture", Payload = "{}" });
        var catalog = new CompletedCatalogEvidence([action], [], [], [], [], [], []);
        var original = JsonSerializer.Serialize(catalog, InitialCompletionMetadata.Default.CompletedCatalogEvidence);
        Assert.DoesNotContain("ActionMember", original, StringComparison.Ordinal);
        intent.ActionMember = "service:primary";
        var named = JsonSerializer.Serialize(catalog with { Actions = [action with { ActionMember = intent.ActionMember }] },
            InitialCompletionMetadata.Default.CompletedCatalogEvidence);
        Assert.Contains("\"ActionMember\":\"service:primary\"", named, StringComparison.Ordinal);
        Assert.Equal(original, named.Replace(",\"ActionMember\":\"service:primary\"", "", StringComparison.Ordinal));
    }
}
