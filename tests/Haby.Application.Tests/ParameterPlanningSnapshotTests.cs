using Haby.Domain;
using Haby.Manifest;
using Xunit;

namespace Haby.Application.Tests;

public sealed class ParameterPlanningSnapshotTests
{
    [Fact]
    public void Freezes_only_consumed_values_and_refuses_missing_or_incompatible_inputs()
    {
        var manifest = Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"sample"},"spec":{
              "parameters":{
                "name":{"type":"string","defaultExpression":"{{ environment.key }}/{{ application.id }}"},
                "options":{"type":"object","default":{"Timeout":20,"Enabled":true}},
                "required":{"type":"boolean"},
                "unused":{"type":"boolean"}
              },
              "components":{
                "api":{"parameterDefaults":{"name":"api-default"},"documents":{"settings":{
                  "format":"json","fileName":"api.json","template":{},"parameterProjections":[{"parameterRef":"name","path":"/Name"}]}}},
                "worker":{"documents":{"settings":{"format":"json","fileName":"worker.json","template":{},
                  "parameterProjections":[{"parameterRef":"options","path":"/Options"},{"parameterRef":"required","path":"/Required"}]}}},
                "scheduler":{"documents":{"settings":{"format":"json","fileName":"scheduler.json","template":{},
                  "parameterProjections":[{"parameterRef":"name","path":"/Name"}]}}},
                "inactive":{}
              }
            }}}
            """u8.ToArray(), new ManifestContractCatalog([], [], [], []))).Candidate.Declaration;
        var environment = EnvironmentId.Create("pilot");
        var missing = ParameterPlanningSnapshot.Resolve(manifest, environment, new Dictionary<ApplicationParameterKey, ConfigurationValue>());
        Assert.Null(missing.Snapshot);
        Assert.Equal(new("parameter.value.required", "worker", "settings", "/Required", "required"), Assert.Single(missing.Diagnostics));

        var api = ManifestLocalId.Create("api");
        var worker = ManifestLocalId.Create("worker");
        var scheduler = ManifestLocalId.Create("scheduler");
        var name = ManifestLocalId.Create("name");
        var options = ManifestLocalId.Create("options");
        var required = ManifestLocalId.Create("required");
        var inactive = new ApplicationParameterKey(ManifestLocalId.Create("inactive"), ManifestLocalId.Create("unused"));
        var replacement = ApplicationParameterAssignmentCodec.DecodeLiteral("""{"Amount":2.5000,"Values":[false,null]}"""u8.ToArray());
        var assignments = new Dictionary<ApplicationParameterKey, ConfigurationValue>
        {
            [new(null, options)] = replacement,
            [new(worker, required)] = new ConfigurationBoolean(true),
            [inactive] = new ConfigurationBoolean(false)
        };
        var accepted = ParameterPlanningSnapshot.Resolve(manifest, environment, assignments);
        Assert.Empty(accepted.Diagnostics);
        var frozen = Assert.IsType<ParameterPlanningSnapshot>(accepted.Snapshot);
        Assert.DoesNotContain(inactive, frozen.Dependencies.Keys);
        Assert.Equal(2, frozen.Dependencies.Count);
        Assert.Equal(new FrozenParameterValue[]
        {
            new(api, name, new ConfigurationString("api-default"), ApplicationParameterOrigin.ComponentDefault),
            new(scheduler, name, new ConfigurationString("pilot/sample"), ApplicationParameterOrigin.ApplicationDefault),
            new(worker, options, replacement, ApplicationParameterOrigin.ApplicationAssignment),
            new(worker, required, new ConfigurationBoolean(true), ApplicationParameterOrigin.ComponentAssignment)
        }, frozen.Values);
        Assert.DoesNotContain("Timeout", Assert.IsType<ConfigurationObject>(frozen.Values[2].Value).Members.Keys);

        assignments[inactive] = new ConfigurationString("invalid higher revision value");
        var invalid = ParameterPlanningSnapshot.Resolve(manifest, environment, assignments);
        Assert.Null(invalid.Snapshot);
        Assert.Equal(new("parameter.assignment.incompatible", "inactive", "", "", "unused"), Assert.Single(invalid.Diagnostics));
        assignments.Remove(inactive);
        var removedComponent = new ApplicationParameterKey(ManifestLocalId.Create("removed"), required);
        assignments[removedComponent] = new ConfigurationBoolean(true);
        var obsolete = ParameterPlanningSnapshot.Resolve(manifest, environment, assignments);
        Assert.Null(obsolete.Snapshot);
        Assert.Equal(new("parameter.assignment.incompatible", "removed", "", "", "required"), Assert.Single(obsolete.Diagnostics));
    }
}
