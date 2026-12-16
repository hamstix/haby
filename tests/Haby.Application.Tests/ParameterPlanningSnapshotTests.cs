using Haby.Domain;
using Haby.Manifest;
using Xunit;

namespace Haby.Application.Tests;

public sealed class ParameterPlanningSnapshotTests
{
    [Fact]
    public async Task Freezes_only_consumed_values_and_refuses_missing_or_incompatible_inputs()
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
        var replacement = ApplicationParameterAssignmentCodec.DecodeLiteral("""{"Amount":2.5000,"Literal":"{{ environment.key }}","Values":[false,null]}"""u8.ToArray());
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

        var revision = ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1));
        var scopes = ConfigurationPlanningSnapshot.Targets(manifest).Select(target =>
            new ConfigurationPlanningScope(target, null, new(target, [])));
        ConfigurationProfileRevision Profile(string path)
        {
            var profile = """
                {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfile","metadata":{"id":"defaults","revision":1},
                 "spec":{"staticContributions":{"shared":{"documentRef":"settings","path":"PATH","value":"profile-only"}}}}
                """.Replace("PATH", path, StringComparison.Ordinal);
            return Assert.IsType<ConfigurationProfileRevision>(
                ProfilePayloadParser.ParseProfile(System.Text.Encoding.UTF8.GetBytes(profile)).Declaration);
        }
        var contribution = Profile("/Profile");
        var selectedScopes = scopes.Select(scope => scope.Target is ProfileAssignmentTarget.Component selected && selected.ComponentRef != inactive.Component
            ? new ConfigurationPlanningScope(scope.Target, AssignmentToken.New(), new(scope.Target, [new ProfileDecision.Use(contribution.Reference)]))
            : scope).ToArray();
        foreach (var conflictingPath in new[] { "/Name", "/Options/Amount" })
        {
            var conflict = ConfigurationPlanningSnapshot.PrepareCore(revision, manifest, selectedScopes, [Profile(conflictingPath)], parameters: frozen);
            Assert.Null(conflict.Snapshot);
            Assert.Contains(conflict.Expansion.Diagnostics, diagnostic => diagnostic.Path == conflictingPath);
        }
        var planning = Assert.IsType<ConfigurationPlanningSnapshot>(ConfigurationPlanningSnapshot.PrepareCore(
            revision, manifest, selectedScopes, [contribution], parameters: frozen).Snapshot);
        var restarted = ConfigurationPlanningSnapshotCodec.Decode(ConfigurationPlanningSnapshotCodec.Encode(planning), revision);
        var composer = new ComposeConfigurationDocument(ConfigurationRenderingCatalog.Empty, new([], []), new NoEvidence());
        var deployment = ApplicationDeploymentId.New();
        var generation = DeploymentGeneration.Create(1);
        var environmentRecord = EnvironmentRecordId.New();
        foreach (var (component, expected) in new[]
        {
            (api, """{"Name":"api-default","Profile":"profile-only"}"""),
            (scheduler, """{"Name":"pilot/sample","Profile":"profile-only"}"""),
            (worker, """{"Options":{"Amount":2.5,"Literal":"{{ environment.key }}","Values":[false,null]},"Required":true,"Profile":"profile-only"}""")
        })
        {
            var composed = Assert.IsType<ComposedConfigurationDocument>(await composer.ExecuteAsync(restarted,
                new(deployment, generation, component, ManifestLocalId.Create("settings")), environmentRecord, default));
            Assert.Empty(composed.Outputs);
            var expectedTree = ApplicationParameterAssignmentCodec.DecodeLiteral(System.Text.Encoding.UTF8.GetBytes(expected));
            Assert.Equal(expectedTree, composed.Tree);
        }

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

    private sealed class NoEvidence : IConfigurationOutputEvidence
    {
        public ValueTask<ExternalOperationOutput?> ReadAsync(DurableOperationKey producer, ManagedResourceKey owner,
            DurableActionExecutionKey action, string contract, string key, CancellationToken token) =>
            throw new Xunit.Sdk.XunitException("No binding output expected.");
    }
}
