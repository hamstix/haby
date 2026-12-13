using System.Text;
using System.Text.Json.Nodes;
using Haby.Domain;
using Haby.Manifest;
using Xunit;

namespace Haby.Application.Tests;

public sealed class ApplicationParameterSnapshotTests
{
    [Fact]
    public void Parameter_inputs_round_trip_and_participate_in_exact_equality_and_diff()
    {
        const string parameter = """
            {"type":"object","default":{"raw":[null,[{},0.100000000000000000000000000001,1e999]],"secretRef":{"id":"ordinary"}}}
            """;
        const string document = """
            {"format":"json","fileName":"settings.json","template":{},"parameterProjections":[{"parameterRef":"batch","path":"/Batch"},{"parameterRef":"timeout","path":"/Timeout"}]}
            """;
        var envelope = Envelope();
        var spec = envelope["manifest"]!["spec"]!;
        spec["parameters"] = JsonNode.Parse("""{"timeout":{"type":"integer","default":30},"batch":""" + parameter + "}");
        var api = spec["components"]!["api"]!;
        api["parameterDefaults"] = JsonNode.Parse("""{"timeout":10,"batch":{"text":"{{ application.id }}"}}"""u8);
        api["documents"] = new JsonObject { ["settings"] = JsonNode.Parse(document) };
        var first = Prepare(envelope);
        Assert.IsType<CheckpointPlanningResolution.Blocked>(CheckpointPlanningRules.Resolve(first,
            _ => throw new InvalidOperationException("Parameter admission reached provider selection."), null));
        var snapshot = NormalizedSnapshotCodec.Encode(first);
        Assert.Equal(first, Decode(first, snapshot));
        var batch = Assert.IsType<NormalizedObjectDefault>(first.Spec.Parameters[ManifestLocalId.Create("batch")].Default);
        Assert.IsType<ConfigurationObject>(batch.Value.Members["secretRef"]);
        var array = Assert.IsType<ConfigurationArray>(Assert.IsType<ConfigurationArray>(batch.Value.Members["raw"]).Items[1]);
        Assert.Equal("1e999", Assert.IsType<ConfigurationNumber>(array.Items[2]).CanonicalText);
        var component = first.Spec.Components[ManifestLocalId.Create("api")];
        Assert.Equal(new ConfigurationString("{{ application.id }}"),
            Assert.IsType<ConfigurationObject>(component.ParameterDefaults[ManifestLocalId.Create("batch")]).Members["text"]);
        var json = Assert.IsType<NormalizedStructuredDocument>(component.Documents[ManifestLocalId.Create("settings")]);
        Assert.Equal(["/Batch", "/Timeout"], json.ParameterProjections.Select(p => p.Path.Value));

        var order = api["documents"]!["settings"]!["parameterProjections"]!.AsArray();
        order.Insert(0, order[1]!.DeepClone());
        order.RemoveAt(2);
        api["parameterDefaults"]!["timeout"] = JsonNode.Parse("1e1"u8);
        var equivalent = Prepare(envelope);
        Assert.Equal(first, equivalent);
        Assert.Equal(first.GetHashCode(), equivalent.GetHashCode());
        Assert.Empty(NormalizedManifestDiff.Compare(first, equivalent).Paths);

        api["parameterDefaults"]!["timeout"] = 20;
        spec["parameters"]!["batch"]!["default"]!["secretRef"]!["id"] = "another";
        order[0]!["path"] = "/NewTimeout";
        var changed = Prepare(envelope);
        Assert.NotEqual(first, changed);
        Assert.Equal([
            "/spec/components/api/documents/settings/parameterProjections",
            "/spec/components/api/parameterDefaults/timeout",
            "/spec/parameters/batch/default/secretRef/id"
        ], NormalizedManifestDiff.Compare(first, changed).Paths);
    }

    [Fact]
    public void Snapshot_supports_manifest_depth_and_preserves_parameter_free_encoding()
    {
        var envelope = Envelope();
        var declaration = Prepare(envelope);
        var parameterFree = NormalizedSnapshotCodec.Encode(declaration);
        Assert.DoesNotContain("parameterDefaults", parameterFree, StringComparison.Ordinal);
        Assert.Equal(declaration, Decode(declaration, parameterFree));
        Assert.IsType<CheckpointPlanningResolution.Resolved>(CheckpointPlanningRules.Resolve(declaration, _ => null, null));

        JsonNode nested = JsonValue.Create("leaf")!;
        for (var level = 0; level < 55; level++)
            nested = new JsonObject { ["nested"] = nested };
        envelope["manifest"]!["spec"]!["parameters"] = new JsonObject
        {
            ["nested"] = new JsonObject { ["type"] = "object", ["default"] = nested }
        };
        var deep = Prepare(envelope);
        Assert.Equal(deep, Decode(deep, NormalizedSnapshotCodec.Encode(deep)));
    }

    private static JsonObject Envelope() => JsonNode.Parse("""
        {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application",
          "metadata":{"id":"example"},"spec":{"components":{"api":{}}}}}
        """u8)!.AsObject();

    private static NormalizedApplicationManifest Prepare(JsonObject envelope) =>
        Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare(
            Encoding.UTF8.GetBytes(envelope.ToJsonString()), new ManifestContractCatalog([], [], [], []))).Candidate.Declaration;

    private static NormalizedApplicationManifest Decode(NormalizedApplicationManifest manifest, string snapshot) =>
        NormalizedSnapshotCodec.Decode(snapshot, manifest.InputApiVersion, manifest.NormalizedModelVersion,
            manifest.ApplicationId.Value, NormalizedSnapshotCodec.FormatVersion);
}
