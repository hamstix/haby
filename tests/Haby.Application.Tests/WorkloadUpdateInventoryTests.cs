using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Xunit;

namespace Haby.Application.Tests;

public sealed class WorkloadUpdateInventoryTests
{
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
