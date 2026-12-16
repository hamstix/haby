using System.Text;
using Haby.Domain;
using Xunit;

namespace Haby.Manifest.Tests;

public sealed class ApplicationParameterTests
{
    [Fact]
    public void Imports_three_component_consumers_and_ordinary_object_data()
    {
        const string spec = """
            {
              "parameters": {
                "timeout": {"type":"integer","minimum":1,"maximum":3600,"default":30},
                "prefix": {"type":"string","defaultExpression":"{{ environment.key }}_{{ application.id }}"},
                "batch": {"type":"object","default":{"items":[{},[null,1e999]],"literal":"{{ ignored }}","secretRef":{"id":"ordinary"}}},
                "empty": {"type":"object","default":{}},
                "required": {"type":"boolean"}
              },
              "components": {
                "api": {"parameterDefaults":{"timeout":10},"documents":{"settings":{
                  "format":"json","fileName":"settings.json","template":{},
                  "parameterProjections":[{"parameterRef":"timeout","path":"/Client/Timeout"},{"parameterRef":"prefix","path":"/Prefix"},{"parameterRef":"batch","path":"/Batch"},{"parameterRef":"required","path":"/Required"}]
                }}},
                "worker": {"parameterDefaults":{"timeout":300},"documents":{"settings":{
                  "format":"json","fileName":"settings.json","template":{},"parameterProjections":[{"parameterRef":"timeout","path":"/Client/Timeout"}]
                }}},
                "scheduler": {"documents":{"settings":{
                  "format":"json","fileName":"settings.json","template":{},"parameterProjections":[{"parameterRef":"timeout","path":"/Client/Timeout"}]
                }}}
              }
            }
            """;

        var parsed = Assert.IsType<ManifestParseResult.Valid>(Parse(spec));
        var declaration = NormalizedApplicationManifestMapper.Map(parsed.Manifest);
        var api = ManifestLocalId.Create("api");
        var worker = ManifestLocalId.Create("worker");
        var scheduler = ManifestLocalId.Create("scheduler");
        var timeout = ManifestLocalId.Create("timeout");
        Assert.Equal(ConfigurationNumber.Parse("10"), declaration.Spec.Components[api].ParameterDefaults[timeout]);
        Assert.Equal(ConfigurationNumber.Parse("300"), declaration.Spec.Components[worker].ParameterDefaults[timeout]);
        Assert.Empty(declaration.Spec.Components[scheduler].ParameterDefaults);
        Assert.Empty(Assert.IsType<NormalizedObjectDefault>(declaration.Spec.Parameters[ManifestLocalId.Create("empty")].Default).Value.Members);
        Assert.Null(declaration.Spec.Parameters[ManifestLocalId.Create("required")].Default);
    }

    [Theory]
    [InlineData("""{"parameters":{"p":{"type":"number","defaultExpression":"{{ environment.key }}"}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"string","defaultExpression":"{{ environment.key | upper }}"}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"integer","minimum":1,"default":0}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"object","default":{"nested":{"duplicate":1,"duplicate":2}}}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"object","default":[]}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"boolean"}},"components":{"api":{"parameterDefaults":{"p":null}}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"integer","allowedValues":[1]}},"components":{"api":{"parameterDefaults":{"p":2}}}}""")]
    [InlineData("""{"components":{"api":{"parameterDefaults":{"missing":true}}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"boolean"}},"components":{"api":{"documents":{"settings":{"format":"json","fileName":"settings.json","template":{"reserved":1},"parameterProjections":[{"parameterRef":"p","path":"/reserved"}]}}}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"boolean"}},"components":{"api":{"documents":{"settings":{"format":"json","fileName":"settings.json","template":{},"parameterProjections":[{"parameterRef":"p","path":"/a"},{"parameterRef":"p","path":"/a/b"}]}}}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"number","minimum":-1e999,"maximum":1e-999,"default":1e-998}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"integer"}},"components":{"api":{"parameterDefaults":{"p":1e-999}}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"boolean"}},"components":{"api":{"documents":{"settings":{"format":"json","fileName":"settings.json","template":{},"parameterProjections":[{"parameterRef":"absent","path":"/a"}]}}}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"boolean"}},"components":{"api":{"documents":{"settings":{"format":"json","fileName":"settings.json","template":{},"parameterProjections":[{"parameterRef":"p","path":"/a~2"}]}}}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"boolean"}},"components":{"api":{"documents":{"settings":{"format":"yaml","fileName":"settings.yaml","template":{},"parameterProjections":[]}}}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"boolean"}},"components":{"api":{"documents":{"settings":{"format":"json","fileName":"settings.json","template":{"a":[]},"parameterProjections":[{"parameterRef":"p","path":"/a/0"}]}}}}}""")]
    [InlineData("""{"parameters":{"p":{"type":"boolean"}},"components":{"api":{"documents":{"settings":{"format":"json","fileName":"settings.json","template":{},"parameterProjections":[{"parameterRef":"p","path":"/a/b"}]}},"bindings":{"b":{"target":{"kind":"application-export","applicationId":"other","exportRef":"out","contract":"a/v1"},"documentProjections":[{"documentRef":"settings","path":"/a","rendererRef":"raw/v1"}]}}}}}""")]
    public void Rejects_statically_invalid_parameter_declarations(string spec) =>
        Assert.IsType<ManifestParseResult.InvalidManifest>(Parse(spec));

    private static ManifestParseResult Parse(string spec) =>
        ManifestPayloadParser.Parse(Encoding.UTF8.GetBytes(
            """{"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"example"},"spec":""" +
            spec + "}}"), TestManifestCatalog.Instance);
}
