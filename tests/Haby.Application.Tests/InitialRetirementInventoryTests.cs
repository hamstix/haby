using System.Text.Json.Nodes;
using Haby.Application;
using Xunit;

namespace Haby.Application.Tests;

public sealed class InitialRetirementInventoryTests
{
    private static InitialRetirementDocument Valid() => new(2, "Initial", null,
        [new("Workload/api/main", "sample.workload/v1", Guid.NewGuid(), 1, new string('A', 64), [], false)], [], []);

    [Fact]
    public void Inventory_is_defensively_frozen_and_part_of_the_graph_fingerprint_bytes()
    {
        var document = Valid(); var inventory = new InitialRetirementInventory(document);
        var graph = new DurableOperationGraph([]).WithRetirement(inventory);
        var encoded = DurableOperationGraphCodec.Encode(graph); var hash = inventory.Fingerprint;
        document.Targets[0] = document.Targets[0] with { Documents = ["other"], RuntimeIdentity = true };
        inventory.Document.Targets[0] = document.Targets[0];
        Assert.Equal(hash, inventory.Fingerprint); Assert.Equal(encoded, DurableOperationGraphCodec.Encode(graph));
        Assert.Equal(hash, DurableOperationGraphCodec.Decode(encoded).Retirement!.Fingerprint);
        Assert.NotEqual(encoded, DurableOperationGraphCodec.Encode(new([])));

        var legacy = JsonNode.Parse(encoded)!["Retirement"]!.AsObject();
        legacy["Version"] = 1;
        legacy.Remove("ResourceOnly");
        legacy["PriorApplied"] = null;
        legacy["History"] = new JsonArray();
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(legacy.Root.ToJsonString()));
    }

    [Theory]
    [InlineData(256)]
    [InlineData(257)]
    public void Resource_baseline_pins_one_current_accepted_generation(long generation)
    {
        var prior = new WorkloadAppliedBaseline(generation, Guid.NewGuid(), "v6:" + new string('A', 64),
            Guid.NewGuid(), new string('B', 64), WorkloadAppliedBaselineKind.ResourceOnly, 3);
        var document = Valid() with { Shape = "ResourceBaseline", ResourceOnly = prior };
        var resourceBaseline = new InitialRetirementInventory(document);
        foreach (var invalid in new[] { prior with { Revision = null }, prior with { Revision = 0 }, prior with { Generation = 0 },
                     prior with { Plan = Guid.Empty }, prior with { Completion = Guid.Empty }, prior with { Kind = WorkloadAppliedBaselineKind.Workload } })
            Assert.Throws<InvalidDataException>(() => new InitialRetirementInventory(document with { ResourceOnly = invalid }));
        var baselineGraph = DurableOperationGraphCodec.Encode(new DurableOperationGraph([]).WithRetirement(resourceBaseline));
        Assert.Equal(resourceBaseline.Fingerprint, DurableOperationGraphCodec.Decode(baselineGraph).Retirement!.Fingerprint);
        var retired = JsonNode.Parse(baselineGraph)!;
        var saved = retired["Retirement"]!["ResourceOnly"]!.AsObject();
        Assert.False(saved.ContainsKey("ChangeSet"));
        Assert.Equal(prior.Plan, saved["Plan"]!.GetValue<Guid>());
        retired["Retirement"]!["History"] = new JsonArray();
        Assert.Throws<InvalidDataException>(() => DurableOperationGraphCodec.Decode(retired.ToJsonString()));
    }

    [Theory]
    [InlineData("version")]
    [InlineData("shape")]
    [InlineData("missing-targets")]
    [InlineData("duplicate-target")]
    [InlineData("missing-obsolete")]
    [InlineData("baseline-without-anchor")]
    public void Incomplete_or_unknown_inventory_cannot_be_accepted(string fault)
    {
        var valid = Valid();
        var invalid = fault switch
        {
            "version" => valid with { Version = 1 },
            "shape" => valid with { Shape = "Update" },
            "missing-targets" => valid with { Targets = [] },
            "duplicate-target" => valid with { Targets = [valid.Targets[0], valid.Targets[0]] },
            "missing-obsolete" => valid with { ObsoleteObjects = null! },
            "baseline-without-anchor" => valid with { Shape = "ResourceBaseline" },
            _ => throw new InvalidOperationException()
        };
        Assert.Throws<InvalidDataException>(() => new InitialRetirementInventory(invalid));
    }
}
