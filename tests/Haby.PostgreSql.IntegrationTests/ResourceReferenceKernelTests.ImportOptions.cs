using System.Text.Json.Nodes;
using Google.Protobuf;
using Grpc.Net.Client;
using Haby.Application;
using Haby.Domain;
using Haby.Manifest;
using Haby.Operator.Contracts;
using Haby.Operator.Host;
using Haby.Persistence.PostgreSql;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Haby.PostgreSql.IntegrationTests;

public sealed partial class ResourceReferenceKernelTests
{
    private static readonly ConfigurationRendererId ImportOptionsRenderer = ConfigurationRendererId.Create("test.import-options/v1");
    private static readonly DurableActionExecutionKey ImportOptionsAction = new(
        new(Type, CredentiallessProvider) { Mode = ResourceAcquisitionMode.Reference }, OperationContractId.Create("test.verify/v1"));

    [Fact]
    public async Task Public_direct_Import_validates_every_effective_Binding_before_observation()
    {
        var catalog = await CreateDatabaseAsync("import_options_");
        var observed = new List<string>();
        var preparer = new RecordingOptionsImport(observed);
        var normalizations = 0;
        var boundary = new Boundary { CredentiallessAction = ImportOptionsAction };
        await using var host = OperatorHostApplication.Build([
            "--Haby:PostgreSql:ConnectionString=" + catalog, "--Haby:Tls:Enabled=false", "--Haby:Port=0"], services =>
        {
            services.AddSingleton(new ResourceTypeDefinition(Type, """{"type":"object","additionalProperties":false}""",
                """{"type":"object","properties":{"maximum":{"type":"integer"}},"additionalProperties":false}"""));
            var codec = new OperatorProviderAccessTests.SharedSampleCodec();
            services.AddSingleton<IProviderConfigurationCodec>(codec);
            services.AddSingleton<IProviderDeclarationAdapter>(new OperatorProviderAccessTests.SharedSampleAdapter(codec));
            services.AddSingleton<IProviderPreflightHandler>(new CredentiallessPreflight(codec, (_, _) => Task.FromResult(true)));
            services.AddSingleton<IResourceAcquisitionPreparer>(preparer);
            services.AddSingleton(new OutputContractDefinition(OutputContractId.Create(Output.Contract), """{"type":"object"}"""));
            services.AddSingleton<ConfigurationRendererContract>(new ImportOptionsContract(() => normalizations++));
            services.AddSingleton<IConfigurationRenderer, ImportOptionsRendering>();
            Handler HandlerFor(IServiceProvider p) => new(ResourceAcquisitionMode.Reference,
                p.GetRequiredService<IDurableOperationJournal>(), p.GetRequiredService<IExternalOperationOutputs>(),
                p.GetRequiredService<IResourceObservationAcceptance>(), p.GetRequiredService<IProviderConfigurationStore>(), boundary);
            services.AddSingleton<IDurableActionAdmissionHandler>(HandlerFor);
            services.AddSingleton<IDurableActionHandler>(HandlerFor);
            services.AddSingleton<IExternalOperationOutputContract>(new Evidence(ResourceAcquisitionMode.Reference, action: ImportOptionsAction));
        });
        await host.Services.GetRequiredService<ManifestCatalogMigrationInitializer>().MigrateAsync();
        await OperatorTestCredentials.StartWithIssuedOperatorAsync(host);
        using var channel = GrpcChannel.ForAddress(host.Urls.Single());
        var client = OperatorTestCredentials.Client(channel);
        Assert.Equal(EnvironmentStatus.Created, (await client.CreateEnvironmentAsync(new() { Name = "pilot" })).Status);
        Assert.Equal(SecretStatus.Created, (await client.CreateSecretAsync(new()
        {
            Environment = "pilot",
            Name = "test-access",
            Purpose = "SharedApplicationCredential",
            RequestId = Guid.NewGuid().ToString("D"),
            Material = ByteString.CopyFromUtf8("fixture-material")
        })).Status);
        Assert.Equal(ProviderStatus.Created, (await client.ApplyProviderAsync(new() { Declaration = ByteString.CopyFromUtf8("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"Provider","metadata":{"name":"sample","environment":"pilot"},"spec":{
              "revision":1,"providerKind":"credential-sample/v1","configurationContract":"credential-sample.configuration/v1",
              "implementationId":"credential-sample.impl/v1","properties":{"Target":"verified-test-service","ImplementationId":"unused"},
              "secretRefs":{"credential":{"secretName":"test-access","version":1}}}}
            """) })).Status);
        Assert.Equal(ProviderAccessStatus.Changed, (await client.SetProviderAliasAsync(new()
        { Environment = "pilot", Alias = "sample.primary", ExpectedAbsent = true, Target = new() { Name = "sample", Revision = 1 } })).Status);
        var profile = JsonNode.Parse("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfile","metadata":{"id":"import-options","revision":1},"spec":{
              "documents":{"settings":{"fileName":"settings.json","format":"json","template":{}}},"bindingRules":{
                "first":{"slot":"first","rendererRef":"test.import-options/v1","options":{"minimum":10},
                  "documentProjections":[{"documentRef":"settings","path":"/First"}]},
                "second":{"slot":"second","rendererRef":"test.import-options/v1","options":{"minimum":10},
                  "documentProjections":[{"documentRef":"settings","path":"/Second"}]}}}}
            """u8)!;
        await ImportProfileAsync();
        var assignment = JsonNode.Parse("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfileAssignment","spec":{"target":{"kind":"environment"},
              "decisions":[{"kind":"use","profileRef":{"profileId":"import-options","revision":1}}]}}
            """u8)!;
        var assigned = await client.ApplyProfileAssignmentAsync(new()
        { Environment = "pilot", ExpectedAbsence = true, Payload = Bytes(assignment) });
        Assert.Equal(ProfileAssignmentStatus.Created, assigned.Status);

        foreach (var invalid in new[] { -1, 5 })
        {
            var refused = await Propose($"invalid-maximum-{Math.Abs(invalid)}", invalid);
            Assert.Empty(observed);
            Assert.Equal(PlanningStatus.ConfigurationRefused, refused.Status);
            Assert.Equal("render.options.invalid", Assert.Single(refused.ConfigurationErrorCodes));
            Assert.Null(refused.Plan);
            await using var db = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync();
            Assert.Empty(await db.DurablePlans.AsNoTracking().ToArrayAsync());
            Assert.Empty(await db.DirectPlanImportGroups.AsNoTracking().ToArrayAsync());
        }
        normalizations = 0;
        var first = await Propose("first-only", null);
        Assert.Equal(2, normalizations);
        Assert.Equal(["first"], observed);
        var firstPlan = await Persisted(first);
        observed.Clear();
        normalizations = 0;
        var both = await Propose("both-valid", 20);
        Assert.Equal(4, normalizations);
        Assert.Equal(["first", "second"], observed);
        var bothPlan = await Persisted(both);
        Assert.Equal(Assert.Single(firstPlan.Inputs.Configuration!.RenderPins).Options,
            bothPlan.Inputs.Configuration!.RenderPins.Single(x => x.ResourceLocalId.Value == "first").Options);
        Assert.Equal(2, bothPlan.Inputs.Configuration.RenderPins.Count);
        Assert.Equal(2, bothPlan.Graph.ObservationGroups.Count);
        observed.Clear();
        profile["metadata"]!["revision"] = 2;
        profile["spec"]!["bindingRules"]!["first"]!["options"]!["minimum"] = 12;
        await ImportProfileAsync();
        assignment["spec"]!["decisions"]![0]!["profileRef"]!["revision"] = 2;
        preparer.DuringObservation = async () =>
        {
            var updated = await client.ApplyProfileAssignmentAsync(new()
            {
                Environment = "pilot",
                ExpectedConcurrencyToken = assigned.Assignment.ConcurrencyToken,
                Payload = Bytes(assignment)
            }, deadline: DateTime.UtcNow.AddSeconds(5));
            Assert.Equal(ProfileAssignmentStatus.Updated, updated.Status);
        };
        var stale = await Propose("assignment-race", null);
        Assert.Equal(["first"], observed);
        Assert.Equal(PlanningStatus.PlanStale, stale.Status);
        Assert.Null(stale.Plan);
        await using (var db = await host.Services.GetRequiredService<IDbContextFactory<ManifestCatalogDbContext>>().CreateDbContextAsync())
        {
            Assert.Equal(2, await db.DurablePlans.AsNoTracking().CountAsync());
            Assert.Equal(3, await db.DirectPlanImportGroups.AsNoTracking().CountAsync());
        }
        Assert.Equal(0, boundary.HandlerCalls);
        await host.StopAsync();

        async Task ImportProfileAsync() => Assert.Equal(ProfileStatus.Created,
            (await client.ImportProfileAsync(new() { Payload = Bytes(profile) })).Status);
        static ByteString Bytes(JsonNode value) => ByteString.CopyFromUtf8(value.ToJsonString());

        async Task<PlanningReply> Propose(string application, int? secondMaximum)
        {
            var envelope = JsonNode.Parse("""
                {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{},"spec":{
                  "resources":{"first":{"type":"test.capability/v1","providerRef":"sample.primary","properties":{}}},
                  "components":{"worker":{"bindings":{"first":{"target":{"kind":"local-resource","resourceRef":"first"},
                    "configurationSlot":"first","options":{"maximum":20}}}}}}}}
                """u8)!;
            envelope["manifest"]!["metadata"]!["id"] = application;
            var spec = envelope["manifest"]!["spec"]!;
            if (secondMaximum is { } maximum)
            {
                spec["resources"]!["second"] = spec["resources"]!["first"]!.DeepClone();
                spec["components"]!["worker"]!["bindings"]!["second"] = new JsonObject
                {
                    ["target"] = new JsonObject { ["kind"] = "local-resource", ["resourceRef"] = "second" },
                    ["configurationSlot"] = "second",
                    ["options"] = new JsonObject { ["maximum"] = maximum }
                };
            }
            var imported = await client.ImportAsync(new() { OriginalEnvelope = Bytes(envelope) });
            Assert.Equal(ImportReply.OutcomeOneofCase.Created, imported.OutcomeCase);
            var proposal = new CreatePlanRequest
            {
                EnvironmentId = "pilot",
                Reference = imported.Created.Revision.Reference,
                Precondition = PlanningPrecondition.ExpectedAbsence,
                Acquisitions = new()
            };
            foreach (var resource in secondMaximum is null ? new[] { "first" } : new[] { "first", "second" })
                proposal.Acquisitions.ReferenceGroups.Add(new PlanAcquisitionGroup
                {
                    Resources = { resource },
                    Credentialless = true,
                    Input = new() { Format = RecordingOptionsImport.Format, Json = Payload(resource).Json }
                });
            return await client.CreatePlanAsync(proposal);
        }

        async Task<DurablePlan> Persisted(PlanningReply reply)
        {
            Assert.Equal(PlanningStatus.Planned, reply.Status);
            var plan = await host.Services.GetRequiredService<IDurableDeploymentPlanner>().FindPlanAsync(DeploymentPlanId.Parse(reply.Plan.PlanId), default);
            Assert.NotNull(plan);
            Assert.Equal(reply.Plan.Fingerprint, plan.Fingerprint);
            Assert.Equal(PlanningStatus.Current, (await client.CheckPlanAsync(new() { PlanId = reply.Plan.PlanId })).Status);
            return plan;
        }
    }

    private sealed class RecordingOptionsImport(List<string> observed) : IResourceAcquisitionPreparer
    {
        internal const string Format = "test.options-import/v1";
        public string InputFormat => Format;
        public bool SupportsCredentialless => true;
        public Func<Task>? DuringObservation { get; set; }
        public async ValueTask<ResourceAcquisitionPreparationResult> PrepareAsync(ResourceAcquisitionPreparationRequest request,
            IReadOnlyDictionary<ManifestLocalId, NormalizedResource> resources, CancellationToken token)
        {
            var resource = Assert.Single(resources).Key;
            Assert.Equal(resource.Value, Decode(new DurableActionPayload("test.capability-input/v1", request.Input.Json))!.Identity);
            observed.Add(resource.Value);
            if (DuringObservation is { } during) await during();
            return new(ResourceAcquisitionPreparationStatus.Prepared,
                new(request.RequestId, request.Environment, request.Revision, null, new([new(resource, Payload(resource.Value))]))
                { Credentialless = true });
        }
    }

    private sealed record ImportOptionsContract(Action Normalized) : ConfigurationRendererContract(ImportOptionsRenderer, Type,
        Output.Contract, Output.Key, ImportOptionsAction, null)
    {
        public override ConfigurationObject Defaults => new(new Dictionary<string, ConfigurationValue>
        { ["minimum"] = ConfigurationNumber.Parse("0"), ["maximum"] = ConfigurationNumber.Parse("30") });
        private static readonly ConfigurationNumber[] Allowed = Enumerable.Range(0, 31)
            .Select(i => ConfigurationNumber.Parse(i.ToString(System.Globalization.CultureInfo.InvariantCulture))).ToArray();
        public override bool ValidateOptions(ConfigurationObject options, bool complete)
        {
            if (options.Members.Any(x => x.Key is not ("minimum" or "maximum") ||
                x.Value is not ConfigurationNumber number || !Allowed.Contains(number))) return false;
            return !complete || options.Members.Count == 2 &&
                Array.IndexOf(Allowed, (ConfigurationNumber)options.Members["minimum"]) <=
                Array.IndexOf(Allowed, (ConfigurationNumber)options.Members["maximum"]);
        }
        public override ConfigurationObject NormalizeOptions(ConfigurationObject options)
        {
            Normalized();
            return options;
        }
    }

    private sealed class ImportOptionsRendering : IConfigurationRenderer
    {
        public ConfigurationRendererId Contract => ImportOptionsRenderer;
        public ManifestLocalId Identity => ManifestLocalId.Create("test-import-options-v1");
        public ConfigurationFragment? Render(ExternalOperationOutput confirmedOutput, ConfigurationObject settings) =>
            throw new InvalidOperationException("Planning must not render an output.");
    }
}
