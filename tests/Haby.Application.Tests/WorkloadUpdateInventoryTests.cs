using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Xunit;

namespace Haby.Application.Tests;

public sealed class WorkloadUpdateInventoryTests
{
    [Fact]
    public void Composition_compares_verified_subjects_without_assigning_ownership_or_update_effects()
    {
        var api = Subject("api");
        var old = Subject("worker");
        var added = Subject("consumer");
        var renamed = Subject("api", "jobs");
        var release = WorkloadComposition.Compare([old, api], [api, old], [added, renamed, api], [api, renamed, added]);
        Assert.Equal(api, Assert.Single(release.Shared));
        Assert.Equal<ProviderInput.Workload>([renamed, added], release.Added);
        Assert.Equal(old, Assert.Single(release.Removed));

        var before = Enumerable.Range(1, 512).Select(i => Subject($"w{i}")).ToArray();
        var after = Enumerable.Range(1, 512).Select(i => Subject($"n{i}")).ToArray();
        var disjoint = WorkloadComposition.Compare(before, before, after, after);
        Assert.Empty(disjoint.Shared);
        Assert.Equal(512, disjoint.Removed.Length);
        Assert.Equal(512, disjoint.Added.Length);
        Assert.Equal(api, Assert.Single(WorkloadComposition.Compare([], [], [api], [api]).Added));
        Assert.Equal(api, Assert.Single(WorkloadComposition.Compare([api], [api], [], []).Removed));

        Assert.Throws<WorkloadUpdateRefusedException>(() => WorkloadComposition.Compare([old], [api], [api], [api]));
        Assert.Throws<WorkloadUpdateRefusedException>(() => WorkloadComposition.Compare([api], [api], [added], [api]));
        Assert.Throws<WorkloadUpdateRefusedException>(() => WorkloadComposition.Compare([api, api], [api], [], []));
        Assert.Throws<WorkloadUpdateRefusedException>(() => WorkloadComposition.Compare([api], [api, api], [], []));
        Assert.Throws<WorkloadUpdateRefusedException>(() => WorkloadComposition.Compare([], [], [api, api], [api]));
        Assert.Throws<WorkloadUpdateRefusedException>(() => WorkloadComposition.Compare([], [], [api], [api, api]));
        Assert.Throws<WorkloadUpdateRefusedException>(() => WorkloadComposition.Compare([.. before, old], [.. before, old], [], []));
        Assert.Throws<WorkloadUpdateRefusedException>(() => WorkloadComposition.Compare([], [], [.. after, old], [.. after, old]));

        static ProviderInput.Workload Subject(string component, string id = "main") =>
            new(ManifestLocalId.Create(component), ManifestLocalId.Create(id));
    }

    [Fact]
    public void Release_inventory_pins_exact_additions_and_removals_without_transferring_the_old_identity()
    {
        var original = Valid();
        var provider = Guid.NewGuid();
        var addition = new WorkloadAddition(new("consumer", "main", provider, 1, "test",
            [new("deployment", AdoptionObjectAction.Create)]), new("sample.acquisition/v1", "{}"), ["settings"],
            new("sample.target/v1", 1, "{}"), [new string('B', 64)]);
        var primary = new WorkloadRemovalFact("primary-action", 1, "previous", Guid.NewGuid(), null,
            "sample.deployment/v1", 0, new string('C', 64), false);
        var target = new WorkloadObjectTarget("testing", "Deployment", "worker", "worker-uid");
        var deployment = primary with { Role = "deployment", Format = 1, Target = target };
        var removal = new WorkloadRemoval("worker", "main", Guid.NewGuid(), provider, 1, new("sample.target/v1", 1, "{}"),
            new("worker-uid", "example/worker:v1"), [deployment, primary], null)
        { PlacementId = Guid.NewGuid(), Observation = new("sample/v1", "{}") };
        var release = new WorkloadRelease([addition], [removal]);
        var document = original with { Release = release };
        var accepted = new WorkloadUpdateInventory(document);
        var graph = new DurableOperationGraph([], baseline: new(ApplicationDeploymentId.Parse(document.Deployment.ToString()), 1, document.Fingerprint))
            .WithWorkloadUpdate(accepted);
        var encoded = DurableOperationGraphCodec.Encode(graph);
        var decoded = DurableOperationGraphCodec.Decode(encoded).WorkloadUpdate!;
        foreach (var invalid in new[] { addition.Target with { Contract = " " }, addition.Target with { Payload = " " },
            addition.Target with { Contract = new string('é', 65) }, addition.Target with { Payload = new string('é', 8193) } })
            Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with
            {
                Release = release with { Added = [addition with { Target = invalid }] }
            }));
        var withoutPlacement = JsonNode.Parse(encoded)!;
        withoutPlacement["WorkloadUpdate"]!["Release"]!["Removed"]![0]!.AsObject().Remove("PlacementId");
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(withoutPlacement.ToJsonString()));
        var withoutContracts = JsonNode.Parse(encoded)!;
        withoutContracts["WorkloadUpdate"]!["Release"]!["Added"]![0]!.AsObject().Remove("ActionPins");
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(withoutContracts.ToJsonString()));
        var withoutAddedTarget = JsonNode.Parse(encoded)!;
        Assert.True(withoutAddedTarget["WorkloadUpdate"]!["Release"]!["Added"]![0]!.AsObject().Remove("Target"));
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(withoutAddedTarget.ToJsonString()));
        var withoutTarget = JsonNode.Parse(encoded)!;
        withoutTarget["WorkloadUpdate"]!["Release"]!["Removed"]![0]!["Facts"]![0]!.AsObject().Remove("Target");
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(withoutTarget.ToJsonString()));
        var unpinned = JsonNode.Parse(encoded)!;
        unpinned["WorkloadUpdate"]!["Release"]!["Removed"]![0]!.AsObject().Remove("Confirmation");
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(unpinned.ToJsonString()));
        Assert.Equal(accepted.Fingerprint, decoded.Fingerprint);
        Assert.Equal("consumer", Assert.Single(decoded.Document.Release!.Added).Member.Component);
        Assert.Equal(removal.ManagedIdentity, Assert.Single(decoded.Document.Release.Removed).ManagedIdentity);
        Assert.NotEqual(accepted.Fingerprint, new WorkloadUpdateInventory(original).Fingerprint);
        var last = document with { Members = [], Release = new([], [removal]) };
        Assert.Empty(new WorkloadUpdateInventory(last).Document.Members);
        Assert.Equal(1, decoded.Document.Release!.RemovedWorkloads);
        Assert.Equal(1, new WorkloadUpdateInventory(last).Document.Release!.RemovedWorkloads);
        var declaration = Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare(
            """{"applicationVersion":"2","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"example"},"spec":{}}}"""u8.ToArray(),
            new([], [], [], []))).Candidate.Declaration;
        var environment = EnvironmentRecordId.New();
        var revision = ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(2));
        var empty = new DurablePlanningInputs(environment, EnvironmentId.Create("pilot"), revision, new(declaration, environment, []))
        {
            Configuration = ConfigurationPlanningSnapshot.Prepare(revision, declaration,
                ConfigurationPlanningSnapshot.Targets(declaration).Select(target => new ConfigurationPlanningScope(target, null, new(target, []))).ToArray(),
                [], Haby.Tests.ConfigurationRenderingSamples.Catalog(), Haby.Tests.ConfigurationRenderingSamples.Producers(declaration.Spec)).Snapshot
        };
        Assert.NotNull(empty.Configuration);
        var baselineOnly = new DurableOperationGraph([], baseline: graph.Baseline);
        Assert.False(InternalResourceStage.IsEmpty(empty, new([])));
        Assert.False(InternalResourceStage.IsEmpty(empty, baselineOnly));
        Assert.False(InternalResourceStage.IsEmpty(empty, graph));
        Assert.True(InternalResourceStage.IsEmpty(empty, baselineOnly.WithWorkloadUpdate(new(last))));
        Assert.False(InternalResourceStage.IsEmpty(empty, new DurableOperationGraph([], baseline: graph.Baseline! with
        { Deployment = ApplicationDeploymentId.New() }).WithWorkloadUpdate(new(last))));
        Assert.Null(new WorkloadUpdateInventory(document with { Release = new([addition], []) }).Document.Release!.RemovedWorkloads);
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(last with { Release = null }));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with { TargetGeneration = 1 }));
        var orphan = new WorkloadUpdateBinding(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "sample.binding/v1", 1, "{}");
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with { RetainedBindings = [orphan] }));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with
        {
            RetainedObjects = [new(removal.ManagedIdentity, "service", "sample.service/v1", 1, "{}", 1, "missing")]
        }));
        var bound = orphan with { ManagedIdentity = removal.ManagedIdentity };
        var obsolete = new WorkloadUpdatePublication(Guid.NewGuid(), bound.Id, Guid.NewGuid(), Guid.NewGuid(),
            bound.Token, "release-worker", Guid.NewGuid(), new string('A', 64));
        var identity = deployment with
        {
            Role = "runtime-identity",
            Operation = "account",
            Attempt = Guid.NewGuid(),
            Target = target with { Kind = "ServiceAccount", Name = "worker-runtime", Identity = "account-uid" }
        };
        var configured = removal with { Facts = [deployment, primary, identity] };
        Assert.Equal(1, (release with { Removed = [configured] }).RemovedWorkloads);
        var delivery = document with
        {
            RetainedBindings = [bound],
            ObsoletePublications = [obsolete],
            Release = new([addition], [configured])
        };
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(delivery with { Release = release }));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(delivery with
        {
            RetainedBindings = [],
            ObsoletePublications = []
        }));
        var deletions = new WorkloadUpdateInventory(delivery).Document.Release!.Deletions().ToArray();
        Assert.Equal(new[] { "deployment", "runtime-identity" }, deletions.Select(x => x.Origin.Role));
        Assert.Equal(2, deletions.Select(x => x.Operation).Distinct().Count());
        var previous = deployment with { Role = "adopted-service:old", Operation = "old", Attempt = Guid.NewGuid(), Retired = true, Target = null };
        var archived = delivery with { Release = new([addition], [configured with { Facts = [previous, deployment, primary, identity] }]) };
        Assert.Equal(deletions.Select(x => x.Operation),
            new WorkloadUpdateInventory(archived).Document.Release!.Deletions().Select(x => x.Operation));
        Assert.NotEqual(deletions[0].Operation, (deletions[0] with { Origin = deployment with { Attempt = Guid.NewGuid() } }).Operation);
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(delivery with
        {
            Release = new([addition], [configured with { Facts = [deployment, primary, identity with { Operation = deployment.Operation }] }])
        }));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(delivery with
        {
            Release = new([addition], [configured with { Facts = [deployment, primary, identity with { Attempt = deployment.Attempt }] }])
        }));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(delivery with
        {
            RetainedPublications = [obsolete],
            ObsoletePublications = []
        }));
        foreach (var invalid in new[]
        {
            obsolete with { Request = "" }, obsolete with { Receipt = Guid.Empty }, obsolete with { ReceiptHash = "invalid" },
            obsolete with { BindingToken = Guid.NewGuid() }, obsolete with { OriginHash = "invalid" }
        })
            Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(delivery with { ObsoletePublications = [invalid] }));
        var another = obsolete with { Permission = Guid.NewGuid(), Revision = Guid.NewGuid() };
        foreach (var duplicate in new[] { another with { Request = "another" }, another with { Receipt = Guid.NewGuid() } })
            Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(delivery with { ObsoletePublications = [obsolete, duplicate] }));
        foreach (var invalid in new[]
        {
            deployment with { Attempt = Guid.NewGuid() }, deployment with { Observation = Guid.NewGuid() },
            deployment with { Operation = "foreign" }, deployment with { ReceiptHash = new string('D', 64) },
            deployment with { Contract = "sample.other/v1" }, deployment with { Target = null },
            deployment with { Target = target with { Name = "bad\nname" } },
            deployment with { Target = target with { Identity = "foreign" } }
        })
            Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with
            {
                Release = new([], [removal with { Facts = [invalid, primary] }])
            }));
        foreach (var invalid in new WorkloadRelease[]
        {
            new([], []), new([addition, addition], []), new([], [removal, removal]),
            new([addition], [removal with { Component = "consumer" }]),
            new([addition with { Member = addition.Member with { Component = "api" } }], []),
            new([addition with { Member = addition.Member with { Objects = [new("deployment", AdoptionObjectAction.Replace)] } }], []),
            new([addition with { PrepareDocuments = ["settings", "settings"] }], []),
            new([], [removal with { ManagedIdentity = original.Members[0].ManagedIdentity }]),
            new([], [removal with { Confirmation = new("", "image") }]),
            new([], [removal with { Confirmation = new("id", "") }]),
            new([], [removal with { Facts = [] }]),
            new([], [removal with { Facts = [deployment, primary with { Target = target }] }]),
            new([], [removal with { Facts = [deployment, primary, deployment with { Role = "runtime-identity" }] }]),
            new([], [removal with { Facts = [deployment, primary, deployment with
            {
                Role = "runtime-identity", Operation = "account", Attempt = Guid.NewGuid(),
                Target = target with { Kind = "ServiceAccount", Name = "worker-runtime" }
            }] }]),
            new([], [removal with { Facts = [primary] }]),
            new([], [removal with { Facts = [deployment] }]),
            new([], [removal with { Facts = [deployment, primary with { Format = 1 }] }]),
            new([], [removal with { Facts = [deployment, primary with { Retired = true }] }]),
            new([], [removal with { Facts = [deployment, primary with { OriginGeneration = 2 }] }]),
            new([], [removal with { Facts = [deployment, primary with { ReceiptHash = "invalid" }] }])
        })
            Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with { Release = invalid }));
    }

    private static WorkloadUpdateDocument Valid() => new(2, Guid.CreateVersion7(), 2, new(1, Guid.CreateVersion7(),
        "v6:" + new string('A', 64), Guid.CreateVersion7(), new string('B', 64), WorkloadAppliedBaselineKind.Workload),
        [new("api", "main", Guid.CreateVersion7(), "sample.target/v1", 1, "{}", "original", Guid.CreateVersion7(), null,
            new("sample.delta/v1", "{}"), ["settings"])], [], [], [], []);

    [Fact]
    public void Update_inventory_roundtrip_is_defensive_and_distinct_from_initial_retirement_authority()
    {
        var document = Valid(); var inventory = new WorkloadUpdateInventory(document);
        var baseline = new ResourceReuseBaseline(ApplicationDeploymentId.Parse(document.Deployment.ToString()), 1, document.Fingerprint);
        var graph = new DurableOperationGraph([], baseline: baseline).WithWorkloadUpdate(inventory);
        var encoded = DurableOperationGraphCodec.Encode(graph);
        document.Members[0].PrepareDocuments[0] = "changed";
        inventory.Document.Members[0].PrepareDocuments[0] = "changed-again";
        var loaded = DurableOperationGraphCodec.Decode(encoded);
        Assert.Null(loaded.Retirement);
        Assert.Equal(inventory.Fingerprint, loaded.WorkloadUpdate!.Fingerprint);
        Assert.Equal("settings", Assert.Single(Assert.Single(loaded.WorkloadUpdate.Document.Members).PrepareDocuments));
        Assert.Equal(encoded, DurableOperationGraphCodec.Encode(graph));
        var retired = JsonNode.Parse(encoded)!;
        var update = retired["WorkloadUpdate"]!.AsObject();
        Assert.False(update.ContainsKey("ChangeSet"));
        Assert.Equal(document.Plan, update["Applied"]!["Plan"]!.GetValue<Guid>());
        update["ChangeSet"] = null;
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(retired.ToJsonString()));
        Assert.NotEqual(encoded, DurableOperationGraphCodec.Encode(new([], baseline: baseline)));
        var member = document.Members[0];
        var retained = member with { RetainsDeployment = true, PrepareDocuments = [], OriginGeneration = 1 };
        var later = document with { Applied = document.Applied! with { Generation = 2 }, TargetGeneration = 3, Members = [retained] };
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(later));
        var original = "v6:" + new string('C', 64);
        retained = retained with { RetainedOriginFingerprint = original };
        later = later with { Members = [retained] };
        foreach (var invalid in new[]
        {
            retained with { RetainedOriginFingerprint = "v6:bad" },
            retained with { OriginGeneration = null },
            retained with { RetainsDeployment = false }
        })
            Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(later with { Members = [invalid] }));
        var hold = new WorkloadMaintenanceBaseline(Guid.NewGuid(), Guid.NewGuid(), "uid", 1, 0);
        var suspended = retained with { Maintenance = hold, StartReplicas = 4 };
        var frozen = new WorkloadUpdateInventory(later with { Members = [suspended] });
        Assert.Equal(4, Assert.Single(frozen.Document.Members).StartReplicas);
        foreach (var invalid in new[]
        {
            suspended with { Maintenance = null },
            suspended with { StartReplicas = null },
            suspended with { StartReplicas = -1 },
            suspended with { StartReplicas = 10001 },
            suspended with { Maintenance = hold with { StopReference = null } }
        })
            Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(later with { Members = [invalid] }));
        var laterBaseline = new ResourceReuseBaseline(baseline.Deployment, 2, document.Fingerprint);
        var retainedGraph = new DurableOperationGraph([], baseline: laterBaseline).WithWorkloadUpdate(new(later));
        var retainedRoundTrip = DurableOperationGraphCodec.Decode(DurableOperationGraphCodec.Encode(retainedGraph));
        var retainedMember = Assert.Single(retainedRoundTrip.WorkloadUpdate!.Document.Members);
        Assert.True(retainedMember.RetainsDeployment);
        Assert.Equal(1, retainedMember.OriginGeneration);
        Assert.Equal(original, retainedMember.RetainedOriginFingerprint);
        Assert.Empty(retainedMember.PrepareDocuments);
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(later with
        { Members = [retained with { PrepareDocuments = ["settings"] }] }));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(later with
        { Members = [retained with { OriginGeneration = later.BaselineGeneration }] }));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("baseline")]
    [InlineData("target")]
    [InlineData("completion")]
    [InlineData("members")]
    [InlineData("duplicate")]
    [InlineData("publications")]
    public void Incomplete_or_unsupported_update_inventory_is_refused(string fault)
    {
        var document = Valid();
        document = fault switch
        {
            "version" => document with { Version = 1 },
            "baseline" => document with { Applied = document.Applied! with { Generation = 0 } },
            "target" => document with { TargetGeneration = 3 },
            "completion" => document with { Applied = document.Applied! with { CompletionHash = "unproven" } },
            "members" => document with { Members = [] },
            "duplicate" => document with { Members = [document.Members[0], document.Members[0]] },
            "publications" => document with { ObsoletePublications = null! },
            _ => throw new InvalidOperationException()
        };
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document));
    }
    [Fact]
    public void Corrective_inventory_cannot_promote_unconfirmed_members_or_mutate_saved_authority()
    {
        var deployment = Guid.CreateVersion7(); var checkpoint = Guid.CreateVersion7(); var fingerprint = "v6:" + new string('A', 64);
        var hash = new string('B', 64);
        var member = new PositiveNeverDispatchedInitial("api", "main", "sample.create/v1", "sample.receipt/v1", null, null, null, null,
            new("registry.example/app:bad", "registry.example/app:fixed"), ["settings"],
            new("Workload/api/main", "sample.workload/v1", Guid.CreateVersion7(), 1, new string('C', 64)));
        var pending = new WorkloadIncompleteSupersession(Guid.CreateVersion7(), fingerprint, checkpoint, hash, 1, fingerprint, [member], []);
        var document = new WorkloadUpdateDocument(2, deployment, 2, null, [], [], [], [], [])
        { ReplacedDesiredGeneration = 1, SupersededIncomplete = pending };
        var inventory = new WorkloadUpdateInventory(document);
        var graph = new DurableOperationGraph([], baseline: new(ApplicationDeploymentId.Parse(deployment.ToString()), 1, fingerprint)).WithWorkloadUpdate(inventory);
        var encoded = DurableOperationGraphCodec.Encode(graph);
        member.Documents[0] = "changed"; inventory.Document.SupersededIncomplete!.InitialMembers[0].Documents[0] = "changed-again";
        var read = DurableOperationGraphCodec.Decode(encoded);
        Assert.Null(read.Retirement);
        Assert.Equal("settings", Assert.Single(read.WorkloadUpdate!.Document.SupersededIncomplete!.InitialMembers).Documents[0]);
        Assert.Equal(inventory.Fingerprint, read.WorkloadUpdate.Fingerprint);
        Assert.Equal(encoded, DurableOperationGraphCodec.Encode(read));
        var legacy = JsonNode.Parse(encoded)!;
        legacy["Correction"] = new JsonObject { ["Version"] = 2 };
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(legacy.ToJsonString()));
        legacy["Correction"] = null;
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(legacy.ToJsonString()));
        var retired = JsonNode.Parse(encoded)!;
        var incomplete = retired["WorkloadUpdate"]!["SupersededIncomplete"]!.AsObject();
        Assert.False(incomplete.ContainsKey("OriginalChangeSet"));
        Assert.False(incomplete.ContainsKey("InheritedInventoryHashes"));
        Assert.False(incomplete.ContainsKey("ResourceProof"));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with { Version = 1 }));
        incomplete["InheritedInventoryHashes"] = new JsonArray();
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(retired.ToJsonString()));
        incomplete.Remove("InheritedInventoryHashes");
        Assert.Equal(pending.Plan, incomplete["Plan"]!.GetValue<Guid>());
        incomplete["OriginalChangeSet"] = null;
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(retired.ToJsonString()));
        incomplete.Remove("OriginalChangeSet");
        incomplete["InitialMembers"]![0]!["Confirmation"] = new JsonObject { ["Identity"] = "foreign-uid", ["Image"] = "registry.example/app:bad" };
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(retired.ToJsonString()));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with
        { Members = [Valid().Members[0] with { OriginGeneration = 1 }], SupersededIncomplete = pending with { InitialMembers = [] } }));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with
        { SupersededIncomplete = pending with { InitialMembers = [member with { Operation = "unproven" }] } }));
        // Shape decoding permits a direct older Resource producer. Current catalog acceptance independently authenticates it.
        var descendant = new WorkloadUpdateInventory(document with { TargetGeneration = 3, ReplacedDesiredGeneration = 2 });
        Assert.Equal(checkpoint, descendant.Document.SupersededIncomplete!.Checkpoint);
        Assert.Equal(hash, descendant.Document.SupersededIncomplete.CheckpointHash);
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with { ReplacedDesiredGeneration = 0 }));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with { SupersededIncomplete = pending with { Checkpoint = Guid.Empty } }));
        Assert.Throws<InvalidDataException>(() => new WorkloadUpdateInventory(document with { Applied = Valid().Applied }));
    }

}
