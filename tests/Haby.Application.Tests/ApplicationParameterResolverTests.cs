using Haby.Domain;
using Haby.Manifest;
using Xunit;

namespace Haby.Application.Tests;

public sealed class ApplicationParameterResolverTests
{
    private static readonly ManifestLocalId Timeout = ManifestLocalId.Create("timeout");
    private static readonly ManifestLocalId Batch = ManifestLocalId.Create("batch");
    private static readonly EnvironmentId Environment = EnvironmentId.Create("lab");
    private static readonly IReadOnlyDictionary<ManifestLocalId, ConfigurationValue> None =
        new Dictionary<ManifestLocalId, ConfigurationValue>();

    [Fact]
    public void Resolves_four_priorities_and_replaces_objects_as_whole_values()
    {
        var manifest = Manifest();
        var application = new Dictionary<ManifestLocalId, ConfigurationValue>
        {
            [Timeout] = ConfigurationNumber.Parse("120"),
            [Batch] = new ConfigurationObject([KeyValuePair.Create<string, ConfigurationValue>("Size", ConfigurationNumber.Parse("500"))])
        };
        var worker = new Dictionary<ManifestLocalId, ConfigurationValue> { [Timeout] = ConfigurationNumber.Parse("600") };

        ResolvedApplicationParameter[] Resolve(string component, bool includeApplication, bool includeComponent = false) =>
            ApplicationParameterResolver.Resolve(manifest, Environment, ManifestLocalId.Create(component),
                includeApplication ? application : None, includeComponent ? worker : None).ToArray();
        void Expect(string component, bool includeApplication, bool includeComponent, string value, ApplicationParameterOrigin origin)
        {
            var resolved = Resolve(component, includeApplication, includeComponent).Single(item => item.Parameter == Timeout);
            Assert.Equal(new ApplicationParameterLayer(origin, ConfigurationNumber.Parse(value), true), resolved.Effective);
        }

        Expect("scheduler", false, false, "30", ApplicationParameterOrigin.ApplicationDefault);
        Expect("api", false, false, "10", ApplicationParameterOrigin.ComponentDefault);
        Expect("worker", false, false, "300", ApplicationParameterOrigin.ComponentDefault);
        Expect("api", true, false, "120", ApplicationParameterOrigin.ApplicationAssignment);
        Expect("worker", true, true, "600", ApplicationParameterOrigin.ComponentAssignment);
        Expect("worker", true, false, "120", ApplicationParameterOrigin.ApplicationAssignment);
        var resolved = Resolve("worker", true, true);
        Assert.Equal(Enum.GetValues<ApplicationParameterOrigin>(), resolved.Single(item => item.Parameter == Timeout).Layers.Select(layer => layer.Origin));
        Assert.Equal(new ConfigurationString("lab_sample"), resolved.Single(item => item.Parameter.Value == "prefix").Effective!.Value);
        Assert.Equal(application[Batch], resolved.Single(item => item.Parameter == Batch).Effective!.Value);
        Assert.Null(resolved.Single(item => item.Parameter.Value == "required").Effective);
    }

    [Fact]
    public void Inspection_retains_obsolete_incompatible_and_literal_layers()
    {
        var manifest = Manifest();
        var obsolete = ManifestLocalId.Create("removed");
        var prefix = ManifestLocalId.Create("prefix");
        var assignments = new Dictionary<ManifestLocalId, ConfigurationValue>
        {
            [Timeout] = ConfigurationNumber.Parse("1e-999"),
            [obsolete] = new ConfigurationBoolean(true),
            [prefix] = new ConfigurationString("{{ environment.key }}")
        };
        var inspection = ApplicationParameterResolver.Resolve(manifest, Environment, ManifestLocalId.Create("api"), assignments, None);
        var bad = inspection.Single(item => item.Parameter == Timeout);
        Assert.False(bad.Layers[^1].IsCompatible);
        Assert.Null(bad.Effective);
        var orphan = inspection.Single(item => item.Parameter == obsolete);
        Assert.False(orphan.IsDeclared);
        Assert.Equal(assignments[obsolete], Assert.Single(orphan.Layers).Value);
        Assert.Null(orphan.Effective);
        Assert.Equal(assignments[prefix], inspection.Single(item => item.Parameter == prefix).Effective!.Value);
        Assert.False(ApplicationParameterResolver.AcceptsLiteral(manifest.Spec.Parameters[Batch], ConfigurationNull.Instance));
        Assert.False(ApplicationParameterResolver.AcceptsLiteral(manifest.Spec.Parameters[Batch], new ConfigurationArray([])));
        var removedComponent = ApplicationParameterResolver.Resolve(manifest, Environment, ManifestLocalId.Create("removed-worker"), None, assignments);
        Assert.All(removedComponent.SelectMany(item => item.Layers).Where(layer => layer.Origin == ApplicationParameterOrigin.ComponentAssignment),
            layer => Assert.False(layer.IsCompatible));
    }

    private static NormalizedApplicationManifest Manifest() =>
        Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"sample"},"spec":{
              "parameters":{
                "timeout":{"type":"integer","minimum":1,"maximum":3600,"default":30},
                "prefix":{"type":"string","defaultExpression":"{{ environment.key }}_{{ application.id }}"},
                "batch":{"type":"object","default":{"Size":100,"Enabled":true}},
                "required":{"type":"boolean"}
              },
              "components":{"api":{"parameterDefaults":{"timeout":10}},"worker":{"parameterDefaults":{"timeout":300}},"scheduler":{}}
            }}}
            """u8.ToArray(), new ManifestContractCatalog([], [], [], []))).Candidate.Declaration;
}
