using System.Text;
using System.Text.Json.Nodes;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Haby.PostgreSql;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed class PostgreSqlPairPlanningTests
{
    [Fact]
    public void Prepared_import_with_unknown_resource_is_refused_without_provider_lookup_exception()
    {
        var inputs = Inputs();
        var spec = Spec(Example());
        var provider = inputs.Providers.Resource(ManifestLocalId.Create("db"));
        var schema = PostgreSqlApplicationLoginContract.Parse(spec.Resources[ManifestLocalId.Create("app-login")].Properties)!.Schema;
        var pair = new PostgreSqlExistingPairInput("db", "app-login", "existing_database", 123, "existing_login", 124, schema, 125, 126);
        var prepared = new PostgreSqlPreparedImportInput(pair, inputs.Environment.ToString(), provider.Instance.ToString(),
            provider.Configuration.Value, provider.Implementation.Value);
        var payload = new DurableActionPayload(PostgreSqlImportPreparer.PreparedFormat, System.Text.Json.JsonSerializer.Serialize(prepared,
            PostgreSqlImportPreparationJsonContext.Default.PostgreSqlPreparedImportInput));
        var group = Guid.NewGuid();
        var intent = new ResourceAcquisitionIntent([
            new(ManifestLocalId.Create("db"), ResourceAcquisitionMode.ImportUseAndRetain, payload) { ImportGroupId = group },
            new(ManifestLocalId.Create("app-login"), ResourceAcquisitionMode.ImportUseAndRetain, payload,
                new(Guid.NewGuid(), new(SecretId.New(), SecretVersionId.New()))) { ImportGroupId = group }]);
        var malformed = prepared with { Pair = pair with { LoginResource = "missing" } };
        var malformedPayload = new DurableActionPayload(PostgreSqlImportPreparer.PreparedFormat,
            System.Text.Json.JsonSerializer.Serialize(malformed, PostgreSqlImportPreparationJsonContext.Default.PostgreSqlPreparedImportInput));
        intent = new(intent.Resources.Select(member => member with { Input = malformedPayload }));
        Assert.Null(PostgreSqlImportAdmission.Prepare(Projection.Select(inputs with { Acquisitions = intent }, ManifestLocalId.Create("db"))));
    }

    [Fact]
    public void Initial_pair_plus_independent_database_keeps_separate_scoped_actions()
    {
        var envelope = Example();
        envelope["manifest"]!["spec"]!["resources"]!["extra"] = new JsonObject
        {
            ["type"] = "postgresql.database/v1alpha1",
            ["providerRef"] = "postgresql.primary",
            ["properties"] = new JsonObject { ["name"] = "sample_extra" }
        };
        var spec = Spec(envelope); var inputs = Inputs(envelope); var configuration = Configuration();
        IDurableActionAdmissionHandler[] handlers =
            [new PostgreSqlDatabaseCreateAdmission(), new PostgreSqlPairResourceAdmission(PostgreSqlApplicationLoginContract.Id)];
        var admission = new DurableActionAdmission(new DurableActionRegistry(handlers, [], projection: Projection));
        Assert.Equal(DurablePlanStatus.Planned, admission.Admit(spec, Provider, inputs, configuration));
        var graph = admission.Plan(spec, Provider, inputs, configuration);
        Assert.Equal(6, graph.Nodes.Count);
        var standalone = Assert.Single(graph.Nodes, node => node.ResourceId.Value == "extra");
        Assert.Empty(standalone.Dependencies);
        Assert.True(admission.ValidateGraph(spec, Provider, inputs, configuration, graph));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Mixed_admission_composes_only_new_database_even_when_original_operation_identity_is_reused(bool sameOperationId)
    {
        var envelope = Example();
        if (sameOperationId)
        {
            var resources = envelope["manifest"]!["spec"]!["resources"]!.AsObject();
            resources["core"] = resources["db"]!.DeepClone(); resources.Remove("db");
            resources["app-login"]!["properties"]!["databaseRef"] = "core";
        }
        var accepted = Declaration(envelope);
        var added = sameOperationId ? "db" : "extra";
        envelope["manifest"]!["spec"]!["resources"]![added] = new JsonObject
        {
            ["type"] = "postgresql.database/v1alpha1",
            ["providerRef"] = "postgresql.primary",
            ["properties"] = new JsonObject { ["name"] = "sample_extra" }
        };
        var target = Spec(envelope); var inputs = Inputs(envelope); var configuration = Configuration();
        var admission = new DurableActionAdmission(new DurableActionRegistry([
            new PostgreSqlDatabaseCreateAdmission(), new PostgreSqlPairResourceAdmission(PostgreSqlApplicationLoginContract.Id)], [], projection: Projection));
        var original = InputsFor(accepted, inputs);
        Assert.All(accepted.Spec.Resources.Keys, resource =>
            Assert.True(admission.CanReuseResource(accepted.Spec, target, resource, Provider, inputs, configuration, original)));
        Assert.True(admission.CanAddResource(accepted.Spec, target, ManifestLocalId.Create(added), Provider, inputs, configuration));
        var reuse = accepted.Spec.Resources.Keys.Select(r => new ResourceReuse(r, Guid.NewGuid(), 1, new string('B', 64))).ToArray();
        var graph = admission.PlanUpdate(target, Provider, inputs, configuration, reuse,
            new(ApplicationDeploymentId.New(), 1, "v2:" + new string('A', 64)));
        var node = Assert.Single(graph.Nodes);
        Assert.Equal(added, node.ResourceId.Value); Assert.Equal(added + "-create", node.Id.Value);
        Assert.Empty(node.Dependencies); Assert.Empty(node.OutputReferences); Assert.Equal(2, graph.ReusedResources.Count);
        Assert.True(admission.ValidateCreationGraph(target, Provider, inputs, configuration, graph));
    }

    [Fact]
    public void Foreign_export_binding_does_not_change_stock_pair_operations_or_reuse()
    {
        var baseline = Inputs();
        var original = baseline.Providers.Declaration.Spec;
        var envelope = Example();
        var worker = envelope["manifest"]!["spec"]!["components"]!["worker"]!;
        worker["bindings"]!["analytics"] = JsonNode.Parse("""
            {"target":{"kind":"application-export","applicationId":"analytics-api","exportRef":"event-log","contract":"test.analytics-output/v1"}}
            """u8);
        var contracts = new ManifestContractCatalog(
            [PostgreSqlDatabaseContract.Definition, PostgreSqlApplicationLoginContract.Definition], [],
            [new(OutputContractId.Create("test.analytics-output/v1"), "{}")], []);
        var withExport = For(envelope);
        var target = withExport.Providers.Declaration.Spec;
        var configuration = Configuration();
        var admission = Admission();
        Assert.Equal(DurablePlanStatus.Planned, admission.Admit(original, Provider, baseline, configuration));
        Assert.Equal(DurablePlanStatus.Planned, admission.Admit(target, Provider, withExport, configuration));
        Assert.Equal(admission.Plan(original, Provider, baseline, configuration),
            admission.Plan(target, Provider, withExport, configuration));
        Assert.All(original.Resources.Keys, resource =>
        {
            Assert.True(admission.CanReuseResource(original, original, resource, Provider, baseline, configuration, baseline));
            Assert.True(admission.CanReuseResource(original, target, resource, Provider, withExport, configuration, baseline));
        });

        DurablePlanningInputs For(JsonObject proposal)
        {
            var declaration = Assert.IsType<ManifestCandidateResult.Valid>(
                ManifestCandidatePipeline.Prepare(Bytes(proposal), contracts)).Candidate.Declaration;
            return baseline with
            {
                Providers = new(declaration, baseline.Environment, baseline.Providers.Entries.Values)
            };
        }
    }

    [Fact]
    public void Mixed_application_preserves_exact_stock_pair_admission_actions_and_reuse()
    {
        var baseline = Inputs();
        var original = baseline.Providers.Declaration.Spec;
        var envelope = Example();
        var spec = envelope["manifest"]!["spec"]!;
        var resources = spec["resources"]!;
        resources["report-db"] = resources["db"]!.DeepClone();
        resources["report-db"]!["properties"]!["name"] = "reporting";
        resources["report-login"] = resources["app-login"]!.DeepClone();
        resources["report-login"]!["properties"]!["databaseRef"] = "report-db";
        resources["analytics"] = JsonNode.Parse("""
            {"type":"test.analytics/v1","providerRef":"analytics.primary","properties":{}}
            """u8);
        var bindings = spec["components"]!["worker"]!["bindings"]!;
        bindings["local-analytics"] = JsonNode.Parse("""
            {"target":{"kind":"local-resource","resourceRef":"analytics"}}
            """u8);
        bindings["exported-analytics"] = JsonNode.Parse("""
            {"target":{"kind":"application-export","applicationId":"analytics-api","exportRef":"event-log","contract":"test.analytics-output/v1"}}
            """u8);
        var contracts = new ManifestContractCatalog(
            [PostgreSqlDatabaseContract.Definition, PostgreSqlApplicationLoginContract.Definition,
                new(ResourceTypeId.Create("test.analytics/v1"), "{}")],
            [], [new(OutputContractId.Create("test.analytics-output/v1"), "{}")], []);
        var mixed = Assert.IsType<ManifestCandidateResult.Valid>(
            ManifestCandidatePipeline.Prepare(Bytes(envelope), contracts)).Candidate.Declaration;
        var local = baseline.Providers.Resource(ManifestLocalId.Create("db"));
        var analytics = local with
        {
            Input = new ProviderInput.Resource(ManifestLocalId.Create("analytics")),
            Alias = ProviderAlias.Create("analytics.primary"),
            Instance = ProviderInstanceId.New(),
            Implementation = ProviderImplementationId.Create("test.analytics/v1")
        };
        var inputs = new DurablePlanningInputs(baseline.Environment, baseline.EnvironmentKey, baseline.Revision,
            new(mixed, baseline.Environment, baseline.Providers.Entries.Values.Concat([
                local with { Input = new ProviderInput.Resource(ManifestLocalId.Create("report-db")) },
                local with { Input = new ProviderInput.Resource(ManifestLocalId.Create("report-login")) },
                analytics
            ])));
        var configuration = Configuration();
        var analyticsAdmission = new AnalyticsAdmission();
        var exact = mixed.Spec.Resources.Keys.ToDictionary(id => id, id => id.Value == "analytics"
            ? new DurableResourceProviderContext(AnalyticsAdmission.Provider,
                new("analytics/v1", new(1, "analytics"), analytics.Implementation.Value, "test.analytics-config/v1", 1, "{}", []))
            : new DurableResourceProviderContext(Provider, configuration));
        var admission = new DurableActionAdmission(new([
            new PostgreSqlDatabaseCreateAdmission(), new PostgreSqlPairResourceAdmission(PostgreSqlApplicationLoginContract.Id),
            analyticsAdmission], [], projection: Projection));
        Assert.Equal(DurablePlanStatus.Planned, admission.Admit(original, Provider, baseline, configuration));
        Assert.Equal(DurablePlanStatus.Planned, admission.Admit(mixed.Spec, Provider, inputs, configuration, exact: exact));
        var baselineGraph = admission.Plan(original, Provider, baseline, configuration);
        var mixedGraph = admission.Plan(mixed.Spec, Provider, inputs, configuration, exact);
        Assert.Equal(11, mixedGraph.Nodes.Count);
        Assert.Equal(baselineGraph, new DurableOperationGraph(mixedGraph.Nodes.Where(node => original.Resources.ContainsKey(node.ResourceId))));
        foreach (var resource in original.Resources)
        {
            var adapter = new PostgreSqlPairResourceAdmission(resource.Value.Type);
            var originalScope = Projection.Select(baseline, resource.Key);
            var mixedScope = Projection.Select(inputs, resource.Key);
            Assert.Equal(original.Resources.Keys.OrderBy(id => id.Value), mixedScope.Members.Keys.OrderBy(id => id.Value));
            Assert.True(adapter.CanReuse(originalScope, originalScope, configuration));
            Assert.True(adapter.CanReuse(originalScope, mixedScope, configuration));
        }

        // A coincident textual name on a different pinned ownership namespace
        // does not change the local pair or stand in for external verification.
        resources["report-db"]!["properties"]!["name"] = resources["db"]!["properties"]!["name"]!.DeepClone();
        resources["report-db"]!["providerRef"] = "postgresql.reporting";
        resources["report-login"]!["providerRef"] = "postgresql.reporting";
        var separated = Assert.IsType<ManifestCandidateResult.Valid>(
            ManifestCandidatePipeline.Prepare(Bytes(envelope), contracts)).Candidate.Declaration;
        var reporting = ProviderInstanceId.New();
        var reportAlias = ProviderAlias.Create("postgresql.reporting");
        var separateNames = inputs with
        {
            Providers = new(separated, inputs.Environment,
            inputs.Providers.Entries.Values.Select(entry => entry.Input is ProviderInput.Resource id && id.Id.Value.StartsWith("report-", StringComparison.Ordinal)
                ? entry with { Alias = reportAlias, Instance = reporting } : entry))
        };
        Assert.Equal(DurablePlanStatus.Planned, admission.Admit(separated.Spec, Provider, separateNames, configuration, exact: exact));
        resources["report-db"]!["properties"]!["name"] = "reporting";
        resources["report-db"]!["providerRef"] = "postgresql.primary";
        resources["report-login"]!["providerRef"] = "postgresql.primary";

        var login = ManifestLocalId.Create("app-login");
        var otherAlias = ProviderAlias.Create("postgresql.other");
        resources["app-login"]!["providerRef"] = otherAlias.Value;
        var mismatched = Assert.IsType<ManifestCandidateResult.Valid>(
            ManifestCandidatePipeline.Prepare(Bytes(envelope), contracts)).Candidate.Declaration;
        var wrongDependency = inputs with
        {
            Providers = new(mismatched, inputs.Environment,
            inputs.Providers.Entries.Values.Select(entry => entry.Input == new ProviderInput.Resource(login)
                ? entry with { Alias = otherAlias, Instance = ProviderInstanceId.New() } : entry))
        };
        Assert.Equal(DurablePlanStatus.UnsupportedShape, admission.Admit(mismatched.Spec, Provider, wrongDependency, configuration, exact: exact));
    }

    private sealed class AnalyticsAdmission : IDurableActionAdmissionHandler, IDurableResourcePlanComposer
    {
        internal static ProviderAdapterKey Provider { get; } = new("analytics/v1", "test.analytics-config/v1", "test.analytics/v1");
        public DurableActionExecutionKey Key { get; } = new(
            new(ResourceTypeId.Create("test.analytics/v1"), Provider),
            OperationContractId.Create("test.analytics-create/v1"));

        public bool Validate(ResourceOperationInputs inputs) =>
            inputs.Resource.Value == "analytics" && inputs.Members.Count == 1 && inputs.Owned.Declaration.Type == Key.Admission.ResourceContract;

        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs)
        {
            var pin = inputs.Owned.Provider;
            return [new(OperationId.Create("analytics-create"), inputs.Resource, Key,
                new(pin.Environment, pin.Instance, pin.Configuration, pin.Implementation.Value), new("test.analytics-input/v1", "{}"), [])];
        }

        public bool Validate(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) =>
            Validate(inputs) && configuration.ImplementationId == Provider.ImplementationId;

        public IReadOnlyList<DurableOperationNode> Plan(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration) =>
            Plan(inputs);

        public bool ValidateGraph(ResourceOperationInputs inputs, PreparedProviderConfiguration configuration, IReadOnlyList<DurableOperationNode> nodes) =>
            Validate(inputs, configuration) && new DurableOperationGraph(Plan(inputs)).Equals(new DurableOperationGraph(nodes));
    }

    private sealed class RevisionQuery(ManifestRevision revision) : IManifestRevisionQuery
    {
        public ValueTask<ManifestRevision?> FindAsync(ManifestRevisionRef reference, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult<ManifestRevision?>(reference == revision.Reference ? revision : null);
    }

    internal static readonly ResourceOperationProjection Projection =
        new([PostgreSqlDatabaseContract.Definition, PostgreSqlApplicationLoginContract.Definition]);

    internal static DurablePlanningInputs InputsFor(NormalizedApplicationManifest declaration, DurablePlanningInputs target) =>
        target with
        {
            Providers = new(declaration, target.Environment,
                target.Providers.Entries.Values.Where(entry => entry.Input is ProviderInput.Resource resource && declaration.Spec.Resources.ContainsKey(resource.Id))),
            Acquisitions = new(target.Acquisitions.Resources.Where(entry => declaration.Spec.Resources.ContainsKey(entry.Resource)))
        };

    internal static readonly ManifestContractCatalog Catalog = new(
        [PostgreSqlDatabaseContract.Definition, PostgreSqlApplicationLoginContract.Definition], [], [], []);
    internal static readonly ProviderAdapterKey Provider = new("postgresql/v1", "haby.postgresql.connection/v1", PostgreSqlDatabaseCheckpointCapability.ImplementationId);
    internal static DurableActionAdmission Admission() => new(new([
        new PostgreSqlPairResourceAdmission(PostgreSqlDatabaseContract.Id),
        new PostgreSqlPairResourceAdmission(PostgreSqlApplicationLoginContract.Id)], [], projection: Projection));
    internal static JsonObject Example()
    {
        using var stream = typeof(PostgreSqlPairPlanningTests).Assembly.GetManifestResourceStream("Haby.PostgreSql.IntegrationTests.pair.json")!;
        using var reader = new StreamReader(stream);
        return new JsonObject { ["applicationVersion"] = "v1", ["manifest"] = JsonNode.Parse(reader.ReadToEnd()) };
    }
    internal static byte[] Bytes(JsonObject envelope) => Encoding.UTF8.GetBytes(envelope.ToJsonString());
    internal static NormalizedManifestSpec Spec(JsonObject envelope) => Declaration(envelope).Spec;
    internal static NormalizedApplicationManifest Declaration(JsonObject envelope) => Assert.IsType<ManifestCandidateResult.Valid>(
        ManifestCandidatePipeline.Prepare(Bytes(envelope), Catalog)).Candidate.Declaration;
    internal static PreparedProviderConfiguration Configuration() => new PostgreSqlProviderConfigurationCodec(new PostgreSqlDatabaseCheckpointCapability())
        .Encode(new PostgreSqlProviderConfiguration(PostgreSqlProviderConfiguration.CurrentShapeVersion, "localhost", 5432, "postgres", "postgres",
            new(SecretId.New(), SecretVersionId.New()), Provider.ImplementationId, PostgreSqlTransportMode.Disable));
    internal static DurablePlanningInputs Inputs(JsonObject? envelope = null)
    {
        var manifest = ((ManifestCandidateResult.Valid)ManifestCandidatePipeline.Prepare(Bytes(envelope ?? Example()), Catalog)).Candidate.Declaration;
        return Haby.Tests.DurableInputSamples.ForManifest(manifest, EnvironmentRecordId.New(), EnvironmentId.Create("pilot"),
            ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1)), ProviderInstanceId.New(),
            ProviderConfigurationRevisionNumber.Create(1), Provider.ImplementationId);
    }

    [Fact]
    public async Task Pair_description_uses_operation_graph_instead_of_unsupported_single_action()
    {
        var candidate = Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare(Bytes(Example()), Catalog)).Candidate;
        var inputs = Inputs();
        var store = new InMemoryManifestImportStore();
        var imported = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(store, Catalog, TimeProvider.System).ExecuteAsync(Bytes(Example()), "actor"));
        var revision = store.Find(imported.ManifestRevisionRef)!;
        inputs = inputs with { Revision = revision.Reference };
        var graph = Admission().Plan(candidate.Declaration.Spec, Provider, inputs, Configuration());
        Assert.True(Admission().ValidateCreationGraph(revision.Declaration.Spec, Provider, inputs, Configuration(), graph));
        var description = await new DescribeDurablePlan(new RevisionQuery(revision), [new PostgreSqlPlanActionDescriber()])
            .ExecuteAsync(new(DeploymentPlanId.New(), inputs, "", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(2), "actor") { Graph = graph }, default);
        Assert.Equal("OperationGraph", description.Status.ToString());
        Assert.Null(description.Action);
    }

    [Theory]
    [InlineData("payload", "InputCorrupt")]
    [InlineData("name", "PinnedInputMismatch")]
    [InlineData("references", "PinnedInputMismatch")]
    [InlineData("unsupported", "UnsupportedShape")]
    public async Task Pair_graph_validation_rejects_corrupt_inconsistent_and_unsupported_inputs(string fault, string expected)
    {
        var store = new InMemoryManifestImportStore();
        var imported = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(store, Catalog, TimeProvider.System).ExecuteAsync(Bytes(Example()), "actor"));
        var revision = store.Find(imported.ManifestRevisionRef)!;
        var inputs = Inputs() with { Revision = revision.Reference };
        var graph = Admission().Plan(revision.Declaration.Spec, Provider, inputs, Configuration());
        graph = new DurableOperationGraph(graph.Nodes.Select(n => n.Id.Value != "db-restrict" && fault != "references" ? n : fault switch
        {
            "payload" => n with { Input = n.Input with { Json = "private-invalid-json" } },
            "name" => n with { Input = n.Input with { Json = n.Input.Json.Replace("sample_app", "other_db", StringComparison.Ordinal) } },
            "references" => n with { References = n.References with { ConfigurationRevision = ProviderConfigurationRevisionNumber.Create(2) } },
            _ => n with { Input = n.Input with { Format = "unknown/v1" } }
        }));
        Assert.False(Admission().ValidateCreationGraph(revision.Declaration.Spec, Provider, inputs, Configuration(), graph),
            $"The former preview-only {expected} control must remain ineligible for execution.");
    }

    [Fact]
    public async Task Equivalent_import_and_read_preserve_preexisting_historical_dependency_warning()
    {
        var store = new InMemoryManifestImportStore();
        var oldCatalog = new ManifestContractCatalog([PostgreSqlDatabaseContract.Definition,
            PostgreSqlApplicationLoginContract.Definition with { Dependency = null }], [], [], []);
        var original = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(store, oldCatalog, TimeProvider.System).ExecuteAsync(Bytes(Example()), "original"));
        var saved = store.Find(original.ManifestRevisionRef)!;
        Assert.Equal("/spec/resources/db", Assert.Single(saved.HistoricalWarnings.Diagnostics).Path);
        var repeat = Assert.IsType<ImportApplicationManifestResult.Succeeded>(await new ImportApplicationManifest(store, Catalog, TimeProvider.System).ExecuteAsync(Bytes(Example()), "repeat"));
        Assert.Equal(original.ManifestRevisionRef, repeat.ManifestRevisionRef);
        Assert.Equal(saved, store.Find(original.ManifestRevisionRef));
        Assert.Equal("/spec/resources/db", Assert.Single(store.Find(repeat.ManifestRevisionRef)!.HistoricalWarnings.Diagnostics).Path);
    }

    [Fact]
    public void Recognized_login_dependency_is_used_but_a_true_orphan_is_warned()
    {
        var envelope = Example();
        envelope["manifest"]!["spec"]!["resources"]!["orphan"] = envelope["manifest"]!["spec"]!["resources"]!["db"]!.DeepClone();
        var candidate = Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare(Bytes(envelope), Catalog)).Candidate;
        Assert.Equal(new[] { "/spec/resources/orphan" }, candidate.Warnings.Diagnostics.Where(d => d.Code == "manifest.resource.unused").Select(d => d.Path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Competing_owner_policies_are_rejected_independently_of_declaration_order_and_bindings(bool reverse)
    {
        var envelope = Example(); var resources = envelope["manifest"]!["spec"]!["resources"]!.AsObject();
        var duplicate = resources["app-login"]!.DeepClone();
        if (reverse)
        {
            resources.Remove("app-login"); resources["other-login"] = duplicate; resources["app-login"] = duplicate.DeepClone();
        }
        else resources["other-login"] = duplicate;
        var spec = Spec(envelope); var inputs = Inputs(envelope); var configuration = Configuration(); var admission = Admission();
        Assert.Equal(DurablePlanStatus.UnsupportedShape, admission.Admit(spec, Provider, inputs, configuration));
        var originalInputs = Inputs();
        var original = admission.Plan(Spec(Example()), Provider, originalInputs, configuration);
        Assert.False(admission.ValidateGraph(spec, Provider, inputs, configuration, original));
    }

    [Fact]
    public void Example_has_exact_five_mandatory_nodes_owners_dependencies_and_future_selectors_without_executors()
    {
        var spec = Spec(Example()); var inputs = Inputs(); var admission = Admission(); var config = Configuration();
        Assert.Equal(2, spec.Components.Count);
        Assert.All(spec.Components.Values, c => Assert.Equal("app-login", Assert.IsType<NormalizedLocalResourceTarget>(Assert.Single(c.Bindings).Value.Target).ResourceRef.Value));
        var graph = admission.Plan(spec, Provider, inputs, config);
        var incompletePair = new DurableOperationGraph(graph.Nodes.Where(node => node.Id.Value != "app-login-access"))
        { Acquisitions = inputs.Acquisitions };
        incompletePair.ValidateReferences(inputs);
        Assert.False(admission.ValidateGraph(spec, Provider, inputs, config, incompletePair));

        var standaloneEnvelope = Example();
        var standaloneSpec = standaloneEnvelope["manifest"]!["spec"]!;
        standaloneSpec["resources"]!.AsObject().Remove("app-login");
        standaloneSpec["components"]!.AsObject().Clear();
        var standalone = InputsFor(Declaration(standaloneEnvelope), inputs);
        var unsupportedRestriction = new DurableOperationGraph(graph.Nodes.Where(node => node.ResourceId.Value == "db"))
        { Acquisitions = standalone.Acquisitions };
        unsupportedRestriction.ValidateReferences(standalone);
        var stock = new DurableActionAdmission(new([new PostgreSqlDatabaseCreateAdmission()], [], projection: Projection));
        Assert.False(stock.ValidateGraph(standalone.Providers.Declaration.Spec, Provider, standalone, config, unsupportedRestriction));
        Assert.False(admission.Supports(graph));
        AssertGraph(graph);
        Assert.Equal(graph, DurableOperationGraphCodec.Decode(DurableOperationGraphCodec.Encode(graph)));
        var material = GeneratedCredentialInputCodec.Decode(graph.Nodes.Single(n => n.Id.Value == "app-login-material").Input)!;
        Assert.Equal(new ManagedResourceKey(inputs.Environment, inputs.Revision.ApplicationRecordId, ManifestLocalId.Create("app-login")), material.Owner);
        Assert.Equal(GeneratedCredentialSlot.ApplicationPassword, material.SlotId);
        Assert.DoesNotContain("SecretVersion", DurableOperationGraphCodec.Encode(graph));
    }

    internal static void AssertGraph(DurableOperationGraph graph)
    {
        var expected = new Dictionary<string, (string Owner, string Action, string Format, string[] Dependencies, string[] Outputs)>
        {
            ["db-create"] = ("db", "postgresql.database.create/v1alpha1", "haby.postgresql.database-create/v1", [], []),
            ["db-restrict"] = ("db", "postgresql.database.restrict/v1alpha1", "haby.postgresql.database-restrict/v1", ["db-create"], ["db-create/database"]),
            ["app-login-material"] = ("app-login", GeneratedCredentialContracts.Action, GeneratedCredentialContracts.InputFormat, ["db-restrict"], []),
            ["app-login-create"] = ("app-login", "postgresql.application-login.create/v1alpha1", "haby.postgresql.application-login-create/v1", ["app-login-material", "db-create", "db-restrict"], ["app-login-material/password", "db-create/database"]),
            ["app-login-access"] = ("app-login", "postgresql.application-login.configure-access/v1alpha1", "haby.postgresql.application-login-configure-access/v1", ["app-login-create", "app-login-material", "db-create", "db-restrict"], ["app-login-create/role", "app-login-material/password", "db-create/database"])
        };
        Assert.Equal(5, graph.Nodes.Count);
        foreach (var node in graph.Nodes)
        {
            var e = expected[node.Id.Value];
            Assert.Equal(e.Owner, node.ResourceId.Value); Assert.Equal(e.Action, node.Action.ActionContract.Value); Assert.Equal(e.Format, node.Input.Format);
            Assert.Equal(e.Dependencies, node.Dependencies.Select(d => d.Value));
            Assert.Equal(e.Outputs, node.OutputReferences.Select(o => o.ProducerOperationId.Value + "/" + o.OutputKey));
            foreach (var selector in node.OutputReferences)
                Assert.Equal(selector.OutputKey switch
                {
                    "database" => PostgreSqlApplicationLoginContract.DatabaseOutput,
                    "role" => PostgreSqlApplicationLoginContract.RoleOutput,
                    _ => GeneratedCredentialContracts.OutputContract
                }, selector.OutputContract);
        }
    }

    [Theory]
    [InlineData("databaseRef", "missing")]
    [InlineData("databaseRef", "app-login")]
    [InlineData("databaseRef", "other-app/db")]
    [InlineData("schema", "public")]
    [InlineData("schema", "information_schema")]
    [InlineData("schema", "pg_private")]
    [InlineData("schema", "Bad")]
    [InlineData("privilegePolicy", "other/v1")]
    [InlineData("userName", "forbidden")]
    [InlineData("password", "forbidden")]
    [InlineData("unknown", "forbidden")]
    [InlineData("databaseRef", null)]
    public void Properties_are_validated_by_metadata_and_adapter(string property, string? value)
    {
        var envelope = Example(); var props = envelope["manifest"]!["spec"]!["resources"]!["app-login"]!["properties"]!.AsObject();
        if (value is null) props.Remove(property); else props[property] = value;
        if (property == "schema" && value == "public")
        {
            Assert.NotNull(PostgreSqlApplicationLoginContract.ParseJson(props.ToJsonString()));
            Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare(Bytes(envelope), Catalog));
            return;
        }
        if (property != "databaseRef" || value is null || value.Contains('/', StringComparison.Ordinal))
            Assert.Null(PostgreSqlApplicationLoginContract.ParseJson(props.ToJsonString()));
        var result = ManifestCandidatePipeline.Prepare(Bytes(envelope), Catalog);
        Assert.IsType<ManifestCandidateResult.InvalidManifest>(result);
    }

    [Theory]
    [InlineData("alias")]
    [InlineData("extra-resource")]
    [InlineData("binding-target")]
    [InlineData("binding-options")]
    [InlineData("implementation")]
    [InlineData("configuration")]
    public void Unsupported_pair_relationships_and_exact_configuration_fail_closed(string mode)
    {
        var e = Example(); var spec = e["manifest"]!["spec"]!; var config = Configuration();
        if (mode == "alias") spec["resources"]!["app-login"]!["providerRef"] = "postgresql.other";
        if (mode == "extra-resource") spec["resources"]!["extra"] = spec["resources"]!["db"]!.DeepClone();
        if (mode == "binding-target") spec["components"]!["api"]!["bindings"]!["storage"]!["target"]!["resourceRef"] = "db";
        if (mode == "binding-options") spec["components"]!["api"]!["bindings"]!["storage"]!["options"]!["widen"] = true;
        if (mode == "implementation") config = config with { ImplementationId = "other.impl/v1" };
        if (mode == "configuration") config = config with { ShapeId = "other.configuration/v1" };
        var result = ManifestCandidatePipeline.Prepare(Bytes(e), Catalog);
        if (mode == "binding-options") Assert.IsType<ManifestCandidateResult.InvalidManifest>(result);
        else
        {
            var valid = Assert.IsType<ManifestCandidateResult.Valid>(result);
            var admission = Admission();
            if (mode == "binding-target")
            {
                // Local Resource planning is independent from Component rendering validity.
                var local = Inputs(e);
                Assert.Equal(DurablePlanStatus.Planned, admission.Admit(valid.Candidate.Declaration.Spec, Provider, local, config));
                Assert.Equal(admission.Plan(Spec(Example()), Provider, InputsFor(Declaration(Example()), local), config),
                    admission.Plan(valid.Candidate.Declaration.Spec, Provider, local, config));
            }
            else Assert.Equal(mode == "alias" ? DurablePlanStatus.ProviderRevisionUnavailable : DurablePlanStatus.UnsupportedShape,
                admission.Admit(valid.Candidate.Declaration.Spec, Provider, mode == "extra-resource" ? Inputs(e) : Inputs(), config));
        }
    }

    internal static DurableOperationGraph Tamper(DurableOperationGraph graph, string mode)
    {
        var node = graph.Nodes.Single(n => n.Id.Value == (mode == "owner" ? "app-login-create" : "app-login-access"));
        var selector = node.OutputReferences.Single(o => o.OutputKey == "database");
        var altered = mode switch
        {
            "producer" => node with { OutputReferences = node.OutputReferences.Select(o => o == selector ? o with { ProducerOperationId = OperationId.Create("db-restrict") } : o).ToArray() },
            "key" => node with { OutputReferences = node.OutputReferences.Select(o => o == selector ? o with { OutputKey = "other" } : o).ToArray() },
            "contract" => node with { OutputReferences = node.OutputReferences.Select(o => o == selector ? o with { OutputContract = "other.output/v1" } : o).ToArray() },
            "resource" => node with { ResourceId = ManifestLocalId.Create("db") },
            "action" => node with { Action = node.Action with { ActionContract = OperationContractId.Create("other.action/v1") } },
            "input" => node with { Input = node.Input with { Format = "other.input/v1" } },
            "owner" => node with { Input = node.Input with { Json = node.Input.Json.Replace("\"resource\":\"app-login\"", "\"resource\":\"db\"", StringComparison.Ordinal) } },
            "dependency" => node with { Dependencies = node.Dependencies.Where(d => d.Value != "db-restrict").ToArray() },
            "provider" => node with { References = node.References with { ProviderInstance = ProviderInstanceId.New() } },
            _ => throw new ArgumentException("Unknown test mode.")
        };
        return new(graph.Nodes.Select(n => n.Id == altered.Id ? altered : n));
    }

    [Theory]
    [InlineData("producer")]
    [InlineData("key")]
    [InlineData("contract")]
    [InlineData("resource")]
    [InlineData("action")]
    [InlineData("input")]
    [InlineData("owner")]
    [InlineData("dependency")]
    [InlineData("provider")]
    public void Frozen_graph_tampering_is_rejected_even_with_recomputed_fingerprint(string mode)
    {
        var spec = Spec(Example()); var inputs = Inputs(); var config = Configuration(); var admission = Admission();
        var graph = admission.Plan(spec, Provider, inputs, config);
        try
        {
            var tampered = Tamper(graph, mode);
            Assert.NotEqual(DurableOperationGraphCodec.Fingerprint(inputs, graph), DurableOperationGraphCodec.Fingerprint(inputs, tampered));
            Assert.False(admission.ValidateGraph(spec, Provider, inputs, config, tampered));
        }
        catch (InvalidDataException) { } // Structural/owner/reference guards can reject earlier.
    }

    [Fact]
    public void Canonical_owner_hash_and_semantic_graph_ignore_component_binding_and_resource_order()
    {
        var inputs = Inputs(); var e = Example(); var config = Configuration(); var admission = Admission();
        var a = admission.Plan(Spec(e), Provider, inputs, config);
        foreach (var obj in new[] { e["manifest"]!["spec"]!["resources"]!.AsObject(), e["manifest"]!["spec"]!["components"]!.AsObject() })
        {
            var pairs = obj.Reverse().Select(p => (p.Key, Value: p.Value!.DeepClone())).ToArray(); obj.Clear();
            foreach (var pair in pairs) obj.Add(pair.Key, pair.Value);
        }
        var b = admission.Plan(Spec(e), Provider, inputs, config);
        Assert.Equal(DurableOperationGraphCodec.Fingerprint(inputs, a), DurableOperationGraphCodec.Fingerprint(inputs, b));
        var owner = new ManagedResourceKey(EnvironmentRecordId.Parse("019b0000-0000-7000-8000-000000000001"),
            ApplicationRecordId.Parse("019b0000-0000-7000-8000-000000000002"), ManifestLocalId.Create("app-login"));
        Assert.Equal("haby_a_c2fdfb9f16cc051cf390b7f395e1f290b5020faf5bee3082", PostgreSqlPairResourceAdmission.RoleName(owner));
        Assert.NotEqual(PostgreSqlPairResourceAdmission.RoleName(owner), PostgreSqlPairResourceAdmission.RoleName(owner with { ResourceLocalId = ManifestLocalId.Create("other") }));
    }
}
