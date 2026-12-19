using Microsoft.Extensions.Configuration;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Haby.Domain;
using Haby.Manifest;
using Xunit;

namespace Haby.Application.Tests;

public sealed partial class ConfigurationDeliveryTests
{
    private static readonly ConfigurationRendererId Renderer = ConfigurationRendererId.Create("sample.delivery/v1");
    private static readonly ConfigurationFormatterId Formatter = ConfigurationFormatterId.Create("sample.delivery-string/v1");
    private static readonly ManifestLocalId Implementation = ManifestLocalId.Create("sample-delivery-v1");
    private static readonly ResourceTypeId Resource = ResourceTypeId.Create("sample.resource/v1");
    private static readonly DurableActionExecutionKey Action = new(new(Resource, ProviderKindId.Create("sample/v1"),
        ProviderConfigurationContractId.Create("sample.configuration/v1"), ProviderImplementationId.Create("sample/v1")), OperationContractId.Create("sample.create/v1"));
    private sealed record Definition(DurableActionExecutionKey? Producer = null, string? SharedSlot = null, IReadOnlyList<string>? SharedSlots = null) : ConfigurationRendererContract(Renderer, ConfigurationDeliveryTests.Resource, "sample.output/v1", "value", Producer ?? Action, ConfigurationDeliveryTests.Formatter)
    {
        public override IReadOnlyList<string> SharedApplicationDeliverySlots(DurableActionExecutionKey producer, ConfigurationObject options) =>
            producer == Producer ? SharedSlots ?? (SharedSlot is not null ? [SharedSlot] : []) : [];

        public override ConfigurationObject Defaults => new([]);
        public override bool ValidateOptions(ConfigurationObject options, bool complete) => options.Members.Count == 0;
        public override ConfigurationObject NormalizeOptions(ConfigurationObject options) => options;
    }
    private sealed record OrdinaryDefinition() : ConfigurationRendererContract(Renderer, ConfigurationDeliveryTests.Resource,
        "sample.output/v1", "value", Action, null)
    {
        public override ConfigurationObject Defaults => new([]);
        public override bool ValidateOptions(ConfigurationObject options, bool complete) => options.Members.Count == 0;
        public override ConfigurationObject NormalizeOptions(ConfigurationObject options) => options;
    }

    private sealed class OrdinaryRenderer(ConfigurationValue? value = null) : IConfigurationRenderer
    {
        public ConfigurationRendererId Contract => Renderer;
        public ManifestLocalId Identity => Implementation;
        public ConfigurationFragment Render(ExternalOperationOutput output, ConfigurationObject settings) =>
            new(value ?? new ConfigurationString("confirmed ordinary output"));
    }

    private sealed record FormatDefinition() : ConfigurationFormatterContract(Formatter)
    {
        public override bool ValidateArguments(ConfigurationObject a) => a.Members.Count == 1 && a.Members.GetValueOrDefault("credential") is ConfigurationSecretReference;
    }
    private sealed class Adapter : IConfigurationFormatter, IConfigurationResolutionBinding
    {
        public ConfigurationFormatterId Contract => Formatter;
        public ConfigurationFormatterId Formatter => ConfigurationDeliveryTests.Formatter;
        public ManifestLocalId Identity => Implementation;
        public ManifestLocalId Implementation => ConfigurationDeliveryTests.Implementation;
        public SecretRef Reference = new(SecretId.New(), SecretVersionId.New());
        public int Calls;
        public string? Text;
        public Func<string, ConfigurationValue>? ValueFactory;
        public bool Throw;
        public bool Cancel;
        public int? FailureOnCall;
        public SecretPurpose Purpose = SecretPurpose.ApplicationLogin;
        public SharedCredentialScope? SharedUse;
        public SharedCredentialScope? SigningUse;
        public SecretRef? SigningReference;
        public string OutputPayload => Reference.SecretId + ":" + Reference.SecretVersionId +
            (SigningReference is { } signing ? "|" + signing.SecretId + ":" + signing.SecretVersionId : "");
        public bool ValidateMaterial(ReadOnlySpan<char> material) => !material.IsEmpty;
        public SecretResolutionReference? Bind(ConfigurationRenderPin pin, ExternalOperationOutput output, ConfigurationDeferredValue value)
        {
            if (output.Payload != OutputPayload || value.Formatter != Formatter || !new FormatDefinition().ValidateArguments(value.Arguments) ||
                value.Arguments.Members["credential"] is not ConfigurationSecretReference reference) return null;
            if (reference.Reference == Reference) return new(Reference, Purpose, SharedUse);
            return SigningReference is { } signing && reference.Reference == signing ? new(signing, Purpose, SigningUse) : null;
        }
        public ConfidentialConfigurationValue? Format(ConfigurationObject arguments, ReadOnlySpan<char> material)
        {
            Calls++;
            if (Cancel) throw new OperationCanceledException();
            if (Throw || Calls == FailureOnCall) throw new InvalidOperationException("private-formatter-diagnostic");
            return ValueFactory is null ? new(Text ?? material.ToString()) : new(ValueFactory(material.ToString()));
        }
    }
    private sealed class Evidence(Adapter adapter) : IConfigurationOutputEvidence
    {
        public ValueTask<ExternalOperationOutput?> ReadAsync(DurableOperationKey producer, ManagedResourceKey owner, DurableActionExecutionKey action, string contract, string key, CancellationToken cancellationToken) =>
            ValueTask.FromResult<ExternalOperationOutput?>(new(contract, key, adapter.OutputPayload));
    }
    private sealed class SyntheticRenderer(Adapter adapter, bool structured = false) : IConfigurationRenderer
    {
        public ConfigurationRendererId Contract => Renderer;
        public ManifestLocalId Identity => Implementation;
        public ConfigurationFragment? Render(ExternalOperationOutput output, ConfigurationObject settings)
        {
            ConfigurationDeferredValue Deferred(SecretRef reference) => new(Formatter, new(new Dictionary<string, ConfigurationValue>
            { ["credential"] = new ConfigurationSecretReference(reference) }));
            var deferred = Deferred(adapter.Reference);
            if (!structured) return new(deferred);
            var fields = new Dictionary<string, ConfigurationValue>
            {
                ["namespace"] = new ConfigurationString("allocated-namespace"),
                ["endpoint"] = new ConfigurationString("https://sample.invalid/"),
                ["apiToken"] = deferred
            };
            if (adapter.SigningReference is { } signing) fields.Add("signingKey", Deferred(signing));
            return new(new ConfigurationObject(fields));
        }
    }
    private sealed class Store : IConfigurationAccessStore, IConfigurationDeliveryDocumentStore, ISecretStore
    {
        public ConfigurationDeliveryArtifact Artifact = null!;
        public ConfigurationAccessGrant Grant = null!;
        public bool Allowed = true;
        public int Reads;
        public int Resolutions;
        public byte[] Bytes = Encoding.UTF8.GetBytes("synthetic-private-material");
        public Dictionary<SecretRef, byte[]> SharedMaterials { get; } = [];
        public List<SecretRef> ResolvedReferences { get; } = [];
        public SecretRef? ConfigurationReference;
        public byte[] ConfigurationBytes = Encoding.UTF8.GetBytes("{\"enabled\":true}");
        public SecretMaterial? LastMaterial;
        public bool Missing;
        public bool Throw;
        public bool Cancel;
        public CancellationTokenSource? CancelAfterRead;
        public ValueTask<ConfigurationAccessGrant?> AuthorizeAsync(string credential, ConfigurationDocumentRevisionId revision, CancellationToken token) => ValueTask.FromResult(Allowed ? Grant : null);
        public ValueTask<ConfigurationDeliveryArtifact?> ReadAsync(ConfigurationAccessGrant grant, CancellationToken token) { Reads++; return ValueTask.FromResult<ConfigurationDeliveryArtifact?>(Artifact); }
        public ValueTask<SecretMaterial?> ResolveBoundedAsync(SecretDefinition definition, SecretRef reference, int maximumBytes, CancellationToken cancellationToken)
        {
            Resolutions++;
            ResolvedReferences.Add(reference);
            if (definition.Purpose == SecretPurpose.Configuration)
            {
                Assert.Equal(new SecretOwner.Environment(Artifact.Environment), definition.Owner);
                Assert.Equal(ConfigurationReference, reference);
            }
            else if (definition.Purpose == SecretPurpose.SharedApplicationCredential)
            {
                Assert.Equal(new SecretOwner.Environment(Artifact.Environment), definition.Owner);
            }
            else
            {
                Assert.Equal(new SecretOwner.Resource(new(Artifact.Environment, Artifact.Revision.Metadata.Revision.ApplicationRecordId, ManifestLocalId.Create("resource"))), definition.Owner);
                Assert.Equal(SecretPurpose.ApplicationLogin, definition.Purpose);
            }
            Assert.Equal(65536, maximumBytes);
            if (Cancel) throw new OperationCanceledException();
            if (Throw) throw new ConfigurationDeliveryStorageException();
            LastMaterial = Missing ? null : new(definition.Purpose == SecretPurpose.Configuration ? ConfigurationBytes :
                SharedMaterials.GetValueOrDefault(reference, Bytes));
            CancelAfterRead?.Cancel();
            return ValueTask.FromResult(LastMaterial);
        }
        public ValueTask<ConfigurationAccessCreated?> CreateAsync(ConfigurationDocumentSelection selection, string actor, DateTimeOffset? expiresAt, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<ConfigurationAccessGrant?> GetAsync(Guid id, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<ConfigurationAccessGrant?> RevokeAsync(Guid id, string actor, CancellationToken token) => throw new NotSupportedException();
        public ValueTask<EnvironmentRecordId> CreateEnvironmentAsync(EnvironmentId id, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask CreateAsync(SecretDefinition definition, SecretRef reference, byte[] material, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask AddVersionAsync(EnvironmentRecordId environment, SecretRef reference, byte[] material, CancellationToken cancellationToken) => throw new NotSupportedException();
        public ValueTask<SecretMaterial?> ResolveAsync(SecretDefinition definition, SecretRef reference, CancellationToken cancellationToken) => throw new InvalidOperationException("Unbounded resolution is forbidden.");
    }
    private sealed record Harness(Store Store, Adapter Adapter, ConfigurationRenderingCatalog Catalog)
    {
        public DeliverConfiguration Service(params IConfigurationResolutionBinding[] registrations) => new(Store, Store, Store, Catalog, registrations.Length == 0 ? [Adapter] : registrations);
        public ValueTask<ConfigurationDeliveryResult> Run() => Service().ExecuteAsync("opaque", Store.Grant.Document.Id, default);
    }
    private static async Task<Harness> Prepare(int projections = 1, bool separateRequests = false, bool configurationSecret = false,
        int ordinaryPadding = 0, bool ordinaryOutput = false, bool pinnedFormatter = false, ResourceAcquisitionMode? sharedMode = null, bool pinSharedSlot = true, bool structuredSharedOutput = false, bool multipleSharedSlots = false)
    {
        var declaration = JsonNode.Parse("""
            {"applicationVersion":"1","manifest":{"apiVersion":"haby.dev/v1alpha1","kind":"Application","metadata":{"id":"sample"},"spec":{
            "resources":{"resource":{"type":"sample.resource/v1","providerRef":"available","properties":{}}},
            "components":{"api":{"bindings":{"consume":{"target":{"kind":"local-resource","resourceRef":"resource"},"configurationSlot":"main"}}}}}}}
            """u8)!;
        if (separateRequests)
        {
            var component = declaration["manifest"]!["spec"]!["components"]!["api"]!;
            component["documents"] = JsonNode.Parse("""{"settings":{"fileName":"appsettings.json","format":"json","template":{}}}"""u8);
            var binding = component["bindings"]!["consume"]!.AsObject();
            binding.Remove("configurationSlot");
            binding["documentProjections"] = JsonNode.Parse("""[{"documentRef":"settings","path":"/value","rendererRef":"sample.delivery/v1"},{"documentRef":"settings","path":"/second","rendererRef":"sample.delivery/v1"}]"""u8);
        }
        var manifest = Assert.IsType<ManifestCandidateResult.Valid>(ManifestCandidatePipeline.Prepare(Encoding.UTF8.GetBytes(declaration.ToJsonString()),
            new([new(Resource, "{}", "{}")], [], [], [new(Renderer)]))).Candidate.Declaration;
        var profileNode = JsonNode.Parse("""
            {"apiVersion":"haby.dev/v1alpha1","kind":"ConfigurationProfile","metadata":{"id":"layout","revision":1},"spec":{
            "documents":{"settings":{"fileName":"appsettings.json","format":"json","template":{}}},
            "bindingRules":{"connection":{"slot":"main","rendererRef":"sample.delivery/v1","documentProjections":[{"documentRef":"settings","path":"/value"}]}}}}
            """u8)!;
        if (projections == 2) profileNode["spec"]!["bindingRules"]!["connection"]!["documentProjections"]!.AsArray().Add(new JsonObject { ["documentRef"] = "settings", ["path"] = "/second" });
        if (separateRequests) profileNode["spec"]!["documents"]!.AsObject().Remove("settings");
        if (configurationSecret) profileNode["spec"]!["staticContributions"] = JsonNode.Parse("""
            {"logging":{"documentRef":"settings","path":"/Logging","value":{"WriteTo":[{"Args":{}}]},
            "secretProjections":[{"path":"/WriteTo/0/Args/password","format":"json","secretRef":{"name":"logging-password","version":1}}]}}
            """u8);
        if (ordinaryPadding > 0) profileNode["spec"]!["staticContributions"]!["logging"]!["value"]!["Filler"] =
            new string('x', ordinaryPadding);
        var profile = Haby.Tests.ProfilePersistenceSamples.Parse(profileNode);
        var reference = ManifestRevisionRef.Create(ApplicationRecordId.New(), ManifestRevisionNumber.Create(1));
        var scopes = ConfigurationPlanningSnapshot.Targets(manifest).Select((t, i) => new ConfigurationPlanningScope(t, i == 0 ? AssignmentToken.New() : null, new(t, i == 0 ? [new ProfileDecision.Use(profile.Reference)] : [])));
        var adapter = new Adapter();
        var environment = EnvironmentRecordId.New();
        var provider = ProviderInstanceId.New();
        var providerRevision = ProviderConfigurationRevisionNumber.Create(1);
        var action = Action;
        if (sharedMode is { } mode)
        {
            action = Action with { Admission = Action.Admission with { Mode = mode } };
            adapter.Purpose = SecretPurpose.SharedApplicationCredential;
            adapter.SharedUse = new(environment, provider, providerRevision, multipleSharedSlots ? "api-token" : "application", SharedCredentialUse.ApplicationDelivery, adapter.Reference);
            if (multipleSharedSlots)
            {
                adapter.SigningReference = new(SecretId.New(), SecretVersionId.New());
                adapter.SigningUse = new(environment, provider, providerRevision, "signing-key", SharedCredentialUse.ApplicationDelivery, adapter.SigningReference);
            }
        }
        var hasFormatter = !ordinaryOutput || pinnedFormatter;
        var formatters = hasFormatter ? new ConfigurationFormatterCatalog([new FormatDefinition()], [new(Implementation, Formatter)]) : new([], []);
        ConfigurationRendererContract definition = hasFormatter ? new Definition(action, sharedMode is not null && pinSharedSlot ? "application" : null,
            multipleSharedSlots ? ["signing-key", "api-token"] : null) : new OrdinaryDefinition();
        IConfigurationRenderer renderer = ordinaryOutput ? new OrdinaryRenderer() : new SyntheticRenderer(adapter, structuredSharedOutput);
        var catalog = new ConfigurationRenderingCatalog([definition], [renderer], formatters, hasFormatter ? [adapter] : []);
        var configurationReference = new SecretRef(SecretId.New(), SecretVersionId.New());
        var named = configurationSecret ? Assert.Single(Assert.Single(profile.Contributions).SecretProjections).SecretRef : null;
        var frozen = ConfigurationPlanningSnapshot.PrepareCore(reference, manifest, scopes, [profile], catalog, producers:
            [new(OperationId.Create("create"), ManifestLocalId.Create("resource"), action,
                new(environment, provider, providerRevision, "sample/v1"), new("sample/v1", "{}"), [])],
            frozenSecrets: configurationSecret ? new Dictionary<ProfileNamedSecretRef, SecretRef> { [named!] = configurationReference } : null).Snapshot!;
        Assert.NotNull(frozen);
        var target = new ConfigurationDocumentTarget(ApplicationDeploymentId.New(), DeploymentGeneration.Create(1), ManifestLocalId.Create("api"), ManifestLocalId.Create("settings"));
        var composed = await new ComposeConfigurationDocument(catalog, formatters, new Evidence(adapter)).ExecuteAsync(frozen, target, environment, default);
        Assert.NotNull(composed);
        var attempt = Guid.CreateVersion7();
        var associations = ConfigurationDocumentCodec.EncodeBounded(w =>
        {
            w.WriteStartArray(); foreach (var output in composed.Outputs) { w.WriteStartArray(); w.WriteStringValue(output.Pin.Producer.Value); w.WriteStringValue(attempt.ToString()); w.WriteStringValue(output.Output.Contract); w.WriteStringValue(output.Output.Key); w.WriteStringValue(output.Output.Payload); w.WriteEndArray(); }
            w.WriteEndArray();
        });
        var revision = new ConfigurationDocumentRevision(new(ConfigurationDocumentRevisionId.New(), target, EnvironmentId.Create("pilot"), manifest.ApplicationId, reference, DeploymentPlanId.New(),
            "appsettings.json", "json", ConfigurationJson.Profile, "safe-source", "frozen", "tester", DateTimeOffset.UnixEpoch), ConfigurationPlanningSnapshotCodec.Encode(frozen), associations, composed.Tree);
        var store = new Store
        {
            Artifact = new(revision, environment),
            Grant = new(Guid.CreateVersion7(), revision.Metadata, "tester", DateTimeOffset.UnixEpoch, null, null, null),
            ConfigurationReference = configurationSecret ? configurationReference : null
        };
        if (adapter.SigningReference is { } signing) store.SharedMaterials.Add(signing, Encoding.UTF8.GetBytes("synthetic-signing-material"));
        // Delivery has no renderer registration at all, proving that it cannot rerender.
        return new(store, adapter, new([definition], [], formatters, ordinaryOutput ? [] : [adapter]));
    }

    [Fact]
    public async Task Confirmed_shared_binding_delivers_selected_nonsecret_field_and_named_secret_field()
    {
        var h = await Prepare(sharedMode: ResourceAcquisitionMode.Provision, structuredSharedOutput: true);
        var authorization = new StructuredAuthorization(h);
        using var delivered = await new DeliverConfiguration(h.Store, h.Store, h.Store, h.Catalog, [h.Adapter], authorization)
            .ExecuteAsync("opaque", h.Store.Grant.Document.Id, default);
        Assert.Equal(ConfigurationDeliveryStatus.Delivered, delivered.Status);
        Assert.Equal(1, h.Store.Resolutions);
        using var json = JsonDocument.Parse(delivered.Json);
        var value = json.RootElement.GetProperty("value"u8);
        Assert.Equal("allocated-namespace", value.GetProperty("namespace"u8).GetString());
        Assert.True(value.GetProperty("apiToken"u8).GetString() == Encoding.UTF8.GetString(h.Store.Bytes));
        Assert.Equal(new[] { "/value/apiToken" }, ConfigurationJson.Preview(h.Store.Artifact.Revision.Tree).RedactedPaths);
    }

    [Fact]
    public async Task Named_shared_fields_validate_the_entire_set_before_reads_and_deliver_distinct_material()
    {
        var h = await Prepare(sharedMode: ResourceAcquisitionMode.Provision, structuredSharedOutput: true, multipleSharedSlots: true);
        var authorization = new StructuredAuthorization(h) { Allowed = false };
        var service = new DeliverConfiguration(h.Store, h.Store, h.Store, h.Catalog, [h.Adapter], authorization);
        var exactSigning = h.Adapter.SigningUse!;
        foreach (var invalid in new[]
        {
            exactSigning with { Slot = "api-token" }, exactSigning with { Slot = "system", Use = SharedCredentialUse.SystemAccess },
            exactSigning with { Reference = new(SecretId.New(), SecretVersionId.New()) }, exactSigning with { Environment = EnvironmentRecordId.New() }
        })
        {
            h.Adapter.SigningUse = invalid;
            using var refused = await service.ExecuteAsync("opaque", h.Store.Grant.Document.Id, default);
            Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, refused.Status);
            Assert.True(refused.Json.IsEmpty);
            Assert.Equal(0, h.Store.Resolutions);
            Assert.Equal(0, authorization.Calls);
        }
        h.Adapter.SigningUse = exactSigning;
        using (var denied = await service.ExecuteAsync("opaque", h.Store.Grant.Document.Id, default))
        {
            Assert.Equal(ConfigurationDeliveryStatus.Denied, denied.Status);
            Assert.True(denied.Json.IsEmpty);
        }
        Assert.Equal(0, h.Store.Resolutions);
        authorization.Allowed = true;
        using var delivered = await service.ExecuteAsync("opaque", h.Store.Grant.Document.Id, default);
        Assert.Equal(ConfigurationDeliveryStatus.Delivered, delivered.Status);
        Assert.Equal(2, h.Store.Resolutions);
        Assert.True(new[] { h.Adapter.Reference, h.Adapter.SigningReference! }.ToHashSet().SetEquals(h.Store.ResolvedReferences));
        using var json = JsonDocument.Parse(delivered.Json);
        var value = json.RootElement.GetProperty("value"u8);
        Assert.Equal("allocated-namespace", value.GetProperty("namespace"u8).GetString());
        Assert.Equal("https://sample.invalid/", value.GetProperty("endpoint"u8).GetString());
        Assert.True(value.GetProperty("apiToken"u8).GetString() == Encoding.UTF8.GetString(h.Store.Bytes));
        Assert.True(value.GetProperty("signingKey"u8).GetString() == Encoding.UTF8.GetString(h.Store.SharedMaterials[h.Adapter.SigningReference!]));
    }

    [Fact]
    public async Task Export_named_delivery_capabilities_require_exact_distinct_scopes_without_order_dependence()
    {
        var harness = await Prepare(sharedMode: ResourceAcquisitionMode.Provision);
        var api = harness.Adapter.SharedUse! with { Slot = "apiToken" };
        var signing = api with { Slot = "signingKey", Reference = new(SecretId.Parse(Guid.CreateVersion7().ToString()), SecretVersionId.Parse(Guid.CreateVersion7().ToString())) };
        var delivery = new SharedApplicationDelivery([signing, api]);
        Assert.Equal(delivery, new SharedApplicationDelivery([api, signing]));
        Assert.Equal(new[] { "apiToken", "signingKey" }, delivery.Scopes.Select(scope => scope.Slot));
        Assert.True(delivery.Allows(["apiToken"]));
        Assert.False(delivery.Allows(["missing"]));
        Assert.False(delivery.Contains(signing with { Reference = api.Reference }));
        Assert.Throws<ArgumentException>(() => new SharedApplicationDelivery([api, api]));
        Assert.Throws<ArgumentException>(() => new SharedApplicationDelivery([api, signing with { Use = SharedCredentialUse.SystemAccess }]));
        Assert.Throws<ArgumentException>(() => new SharedApplicationDelivery([api, signing with { Revision = ProviderConfigurationRevisionNumber.Create(api.Revision.Value + 1) }]));
    }

    [Fact]
    public async Task Effective_document_ignores_unselected_provider_metadata_in_confirmed_output()
    {
        var harness = await Prepare(sharedMode: ResourceAcquisitionMode.Provision, structuredSharedOutput: true);
        var artifact = harness.Store.Artifact.Revision;
        var before = ConfigurationPlanningSnapshotCodec.Decode(artifact.FrozenInputs, artifact.Metadata.Revision);
        var pin = Assert.Single(before.RenderPins);
        var original = new ExternalOperationOutput(pin.OutputContract, pin.OutputKey, harness.Adapter.OutputPayload);
        var projected = original with { Payload = original.Payload + "|unselected-provider-metadata" };
        var after = before.WithConnections([new(pin.ResourceLocalId, ApplicationExportSource.Fingerprint(original), projected)]);
        var renderer = new SyntheticRenderer(harness.Adapter, structured: true);
        Assert.Equal(renderer.Render(original, pin.Options)!.Value, renderer.Render(projected, pin.Options)!.Value);
        var definition = new Definition(pin.ProducerAction, "application");
        var formatters = new ConfigurationFormatterCatalog([new FormatDefinition()], [new(Implementation, Formatter)]);
        var rendering = new ConfigurationRenderingCatalog([definition], [renderer], formatters, [harness.Adapter]);
        Assert.True(before.SameDocuments(after, pin.Component, [ManifestLocalId.Create("settings")], rendering, (_, _) => original));
        Assert.False(before.SameDocuments(after, pin.Component, [ManifestLocalId.Create("settings")], rendering, (_, _) => projected));
    }

    private sealed class StructuredAuthorization(Harness harness) : IConfigurationApplicationAuthorization
    {
        public bool Allowed = true;
        public int Calls;
        public ValueTask<bool> AuthorizeAsync(ConfigurationDeliveryArtifact artifact, IReadOnlyList<ConfigurationSharedCredentialUse> uses, CancellationToken token)
        {
            Assert.Same(harness.Store.Artifact, artifact);
            Assert.Equal(0, harness.Store.Resolutions);
            Calls++;
            var expected = new Dictionary<string, SharedCredentialScope> { ["/value/apiToken"] = harness.Adapter.SharedUse! };
            if (harness.Adapter.SigningUse is { } signing) expected.Add("/value/signingKey", signing);
            Assert.Equal(expected.Count, uses.Count);
            Assert.All(uses, use => Assert.Equal(expected[use.Projection], use.Scope));
            return ValueTask.FromResult(Allowed);
        }
    }

    [Theory]
    [InlineData(ResourceAcquisitionMode.Reference)]
    [InlineData(ResourceAcquisitionMode.Provision)]
    public async Task Confirmed_shared_delivery_requires_exact_document_and_application_authority_before_material(ResourceAcquisitionMode mode)
    {
        var h = await Prepare(sharedMode: mode);
        var authorization = new SharedAuthorization(h, mode);
        var service = new DeliverConfiguration(h.Store, h.Store, h.Store, h.Catalog, [h.Adapter], authorization);
        h.Store.Allowed = false;
        using (var denied = await service.ExecuteAsync("opaque", h.Store.Grant.Document.Id, default))
            Assert.Equal(ConfigurationDeliveryStatus.Denied, denied.Status);
        Assert.Equal(0, authorization.Calls);
        h.Store.Allowed = true;
        using (var refused = await service.ExecuteAsync("opaque", h.Store.Grant.Document.Id, default))
            Assert.Equal(ConfigurationDeliveryStatus.Denied, refused.Status);
        Assert.Equal(0, h.Store.Resolutions);
        authorization.Allowed = true;
        using var delivered = await service.ExecuteAsync("opaque", h.Store.Grant.Document.Id, default);
        Assert.Equal(ConfigurationDeliveryStatus.Delivered, delivered.Status);
        Assert.Equal(2, authorization.Calls);
        Assert.Equal(1, h.Store.Resolutions);
        Assert.Equal(1, h.Adapter.Calls);
        Assert.Equal(new[] { "/value" }, ConfigurationJson.Preview(h.Store.Artifact.Revision.Tree).RedactedPaths);
    }

    [Theory]
    [InlineData(ResourceAcquisitionMode.Reference)]
    [InlineData(ResourceAcquisitionMode.Provision)]
    public async Task Shared_delivery_refuses_undeclared_capability_wrong_slot_and_system_use(ResourceAcquisitionMode mode)
    {
        var h = await Prepare(sharedMode: mode);
        var scope = h.Adapter.SharedUse!;
        var authorization = new SharedAuthorization(h, mode) { Allowed = true };
        var service = new DeliverConfiguration(h.Store, h.Store, h.Store, h.Catalog, [h.Adapter], authorization);
        foreach (var invalid in new[] { scope with { Slot = "wrong" }, scope with { Use = SharedCredentialUse.SystemAccess } })
        {
            h.Adapter.SharedUse = invalid;
            using var refused = await service.ExecuteAsync("opaque", h.Store.Grant.Document.Id, default);
            Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, refused.Status);
        }

        h.Adapter.SharedUse = scope;
        var action = Action with { Admission = Action.Admission with { Mode = mode } };
        var unsupported = new ConfigurationRenderingCatalog([new Definition(action)], [],
            new([new FormatDefinition()], [new(Implementation, Formatter)]), [h.Adapter]);
        using var missing = await new DeliverConfiguration(h.Store, h.Store, h.Store, unsupported, [h.Adapter], authorization)
            .ExecuteAsync("opaque", h.Store.Grant.Document.Id, default);
        Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, missing.Status);
        var changed = new ConfigurationRenderingCatalog([new Definition(action, "replacement")], [],
            new([new FormatDefinition()], [new(Implementation, Formatter)]), [h.Adapter]);
        h.Adapter.SharedUse = scope with { Slot = "replacement" };
        using var retargeted = await new DeliverConfiguration(h.Store, h.Store, h.Store, changed, [h.Adapter], authorization)
            .ExecuteAsync("opaque", h.Store.Grant.Document.Id, default);
        Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, retargeted.Status);

        var legacy = await Prepare(sharedMode: mode, pinSharedSlot: false);
        var added = new ConfigurationRenderingCatalog([new Definition(action, "application")], [],
            new([new FormatDefinition()], [new(Implementation, Formatter)]), [legacy.Adapter]);
        using var unsolicited = await new DeliverConfiguration(legacy.Store, legacy.Store, legacy.Store, added, [legacy.Adapter], authorization)
            .ExecuteAsync("opaque", legacy.Store.Grant.Document.Id, default);
        Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, unsolicited.Status);
        Assert.Equal(0, legacy.Store.Resolutions);
        Assert.Equal(0, authorization.Calls);
        Assert.Equal(0, h.Store.Resolutions);
        Assert.Equal(0, h.Adapter.Calls);
    }

    private sealed class SharedAuthorization(Harness harness, ResourceAcquisitionMode mode) : IConfigurationApplicationAuthorization
    {
        public bool Allowed;
        public int Calls;

        public ValueTask<bool> AuthorizeAsync(ConfigurationDeliveryArtifact artifact,
            IReadOnlyList<ConfigurationSharedCredentialUse> uses, CancellationToken token)
        {
            Calls++;
            Assert.Same(harness.Store.Artifact, artifact);
            Assert.Equal(0, harness.Store.Resolutions);
            var use = Assert.Single(uses);
            Assert.Equal(mode, use.Pin.ProducerAction.Admission.Mode);
            Assert.Equal(harness.Adapter.SharedUse, use.Scope);
            Assert.Equal("/value", use.Projection);
            return ValueTask.FromResult(Allowed);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_confirmed_output_delivers_only_under_document_authority_without_a_formatter_or_secret_read(bool pinnedFormatter)
    {
        var h = await Prepare(ordinaryOutput: true, pinnedFormatter: pinnedFormatter);
        var service = new DeliverConfiguration(h.Store, h.Store, h.Store, h.Catalog, []);
        h.Store.Allowed = false;
        using (var denied = await service.ExecuteAsync("opaque", h.Store.Grant.Document.Id, default))
            Assert.Equal(ConfigurationDeliveryStatus.Denied, denied.Status);
        Assert.Equal(0, h.Store.Reads);
        h.Store.Allowed = true;
        using var delivered = await service.ExecuteAsync("opaque", h.Store.Grant.Document.Id, default);
        Assert.Equal(ConfigurationDeliveryStatus.Delivered, delivered.Status);
        using var json = JsonDocument.Parse(delivered.Json);
        Assert.Equal("confirmed ordinary output", json.RootElement.GetProperty("value"u8).GetString());

        if (pinnedFormatter)
        {
            var replacement = ManifestLocalId.Create("unrelated");
            var mismatched = new ConfigurationRenderingCatalog([new Definition()], [],
                new([new FormatDefinition()], [new(replacement, Formatter)]), []);
            using var refused = await new DeliverConfiguration(h.Store, h.Store, h.Store, mismatched, [])
                .ExecuteAsync("opaque", h.Store.Grant.Document.Id, default);
            Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, refused.Status);
            Assert.True(refused.Json.IsEmpty);
        }

        Assert.Equal(0, h.Store.Resolutions);
        Assert.Equal(0, h.Adapter.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Ordinary_render_and_delivery_refuse_nested_typed_confidential_nodes_before_material(bool pinnedFormatter)
    {
        var h = await Prepare(ordinaryOutput: true, pinnedFormatter: pinnedFormatter);
        var revision = h.Store.Artifact.Revision;
        var frozen = ConfigurationPlanningSnapshotCodec.Decode(revision.FrozenInputs, revision.Metadata.Revision);
        var pin = Assert.Single(frozen.RenderPins);
        Assert.Equal(pinnedFormatter ? Formatter : null, pin.Formatter);
        Assert.Equal(pinnedFormatter ? Implementation : null, pin.FormatterImplementation);
        ConfigurationRendererContract definition = pinnedFormatter ? new Definition() : new OrdinaryDefinition();
        var formatters = pinnedFormatter ? new ConfigurationFormatterCatalog([new FormatDefinition()], [new(Implementation, Formatter)]) : new([], []);
        var output = new ExternalOperationOutput(pin.OutputContract, pin.OutputKey, "test-output");

        var jsonData = new ConfigurationObject(new Dictionary<string, ConfigurationValue>
        {
            ["secretRef"] = new ConfigurationString("literal"),
            ["formatter"] = new ConfigurationString("literal")
        });
        var ordinaryCatalog = new ConfigurationRenderingCatalog([definition], [new OrdinaryRenderer(jsonData)], formatters, pinnedFormatter ? [h.Adapter] : []);
        Assert.Equal(jsonData, ordinaryCatalog.Render(pin, output)?.Value);
        Assert.False(ordinaryCatalog.Supports(pin with { FormatterImplementation = ManifestLocalId.Create("unrelated") }));
        Assert.False(ordinaryCatalog.Supports(pin with { Formatter = ConfigurationFormatterId.Create("unrelated/v1") }));
        Assert.False(ordinaryCatalog.Supports(pin with { RendererImplementation = ManifestLocalId.Create("unrelated") }));

        var exact = h.Adapter.Reference;
        foreach (var node in new ConfigurationValue[]
        {
            new ConfigurationSecretReference(exact),
            new ConfigurationProjectedSecret(exact, ProfileSecretFormat.String),
            new ConfigurationDeferredValue(Formatter, new([]))
        })
        {
            var nested = new ConfigurationObject(new Dictionary<string, ConfigurationValue>
            { ["nested"] = new ConfigurationArray([new ConfigurationObject(new Dictionary<string, ConfigurationValue> { ["value"] = node })]) });
            var rendering = new ConfigurationRenderingCatalog([definition], [new OrdinaryRenderer(nested)], formatters, pinnedFormatter ? [h.Adapter] : []);
            Assert.Null(rendering.Render(pin, output));

            var tainted = revision with
            {
                Tree = new ConfigurationObject(new Dictionary<string, ConfigurationValue> { ["value"] = nested })
            };
            h.Store.Artifact = h.Store.Artifact with { Revision = tainted };
            using var refused = await new DeliverConfiguration(h.Store, h.Store, h.Store, h.Catalog, [])
                .ExecuteAsync("opaque", revision.Metadata.Id, default);
            Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, refused.Status);
            Assert.True(refused.Json.IsEmpty);
        }

        h.Store.Artifact = h.Store.Artifact with { Revision = revision with { OutputAssociations = "[]" } };
        using var missing = await new DeliverConfiguration(h.Store, h.Store, h.Store, h.Catalog, [])
            .ExecuteAsync("opaque", revision.Metadata.Id, default);
        Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, missing.Status);
        Assert.Equal(0, h.Store.Resolutions);
        Assert.Equal(0, h.Adapter.Calls);
    }

    [Fact]
    public async Task Repeated_output_occurrences_from_separate_render_requests_deliver_with_one_scoped_material_read()
    {
        var h = await Prepare(separateRequests: true);
        using var associations = JsonDocument.Parse(h.Store.Artifact.Revision.OutputAssociations);
        Assert.Equal(2, associations.RootElement.GetArrayLength());
        Assert.True(associations.RootElement[0].GetRawText() == associations.RootElement[1].GetRawText());
        var before = ConfigurationDocumentCodec.Encode(h.Store.Artifact.Revision);
        using var result = await h.Run();
        Assert.Equal(ConfigurationDeliveryStatus.Delivered, result.Status);
        Assert.Equal(1, h.Store.Resolutions); Assert.Equal(2, h.Adapter.Calls);
        using var json = JsonDocument.Parse(result.Json);
        Assert.True(json.RootElement.GetProperty("value"u8).GetString() == json.RootElement.GetProperty("second"u8).GetString());
        Assert.True(before == ConfigurationDocumentCodec.Encode(h.Store.Artifact.Revision));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("extra")]
    [InlineData("attempt")]
    [InlineData("payload")]
    [InlineData("key")]
    [InlineData("producer")]
    public async Task Repeated_request_evidence_requires_exact_multiplicity_and_attempt_output_agreement_before_material(string mode)
    {
        var h = await Prepare(separateRequests: true);
        var revision = h.Store.Artifact.Revision;
        var associations = JsonNode.Parse(revision.OutputAssociations)!.AsArray();
        switch (mode)
        {
            case "missing": associations.RemoveAt(1); break;
            case "extra": associations.Add(associations[0]!.DeepClone()); break;
            case "attempt": associations[1]![1] = Guid.CreateVersion7().ToString(); break;
            case "payload": associations[1]![4] = "conflicting-output"; break;
            case "key": associations[1]![3] = "foreign-key"; break;
            case "producer": associations[1]![0] = "foreign-producer"; break;
        }
        h.Store.Artifact = h.Store.Artifact with { Revision = revision with { OutputAssociations = associations.ToJsonString() } };
        using var result = await h.Run(); Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, result.Status); Assert.True(result.Json.IsEmpty);
        Assert.Equal(0, h.Store.Resolutions); Assert.Equal(0, h.Adapter.Calls);
    }

    [Fact]
    public async Task Second_typed_family_authorizes_before_reads_and_deduplicates_only_within_each_request()
    {
        var h = await Prepare(2); h.Store.Allowed = false;
        using (var denied = await h.Run()) { Assert.Equal(ConfigurationDeliveryStatus.Denied, denied.Status); Assert.True(denied.Json.IsEmpty); }
        Assert.Equal(0, h.Store.Reads); Assert.Equal(0, h.Store.Resolutions); Assert.Equal(0, h.Adapter.Calls);
        h.Store.Allowed = true;
        for (var i = 0; i < 2; i++)
        {
            using var delivered = await h.Run(); Assert.Equal(ConfigurationDeliveryStatus.Delivered, delivered.Status);
            Assert.Equal(i + 1, h.Store.Resolutions); Assert.Equal(2 * (i + 1), h.Adapter.Calls);
            Assert.Throws<ObjectDisposedException>(() => h.Store.LastMaterial!.CopyBytes());
            Assert.False(delivered.ToString().Contains("synthetic-private-material", StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData("reference")]
    [InlineData("formatter")]
    [InlineData("extra-reference")]
    [InlineData("standalone")]
    [InlineData("projection")]
    [InlineData("output")]
    [InlineData("duplicate-output")]
    [InlineData("ambiguous-registration")]
    [InlineData("purpose")]
    [InlineData("implementation")]
    public async Task Untrusted_reference_arguments_output_projection_and_capability_refuse_before_material(string mode)
    {
        var h = await Prepare(); var r = h.Store.Artifact.Revision;
        if (mode == "purpose") h.Adapter.Purpose = SecretPurpose.ProviderAdministrator;
        var deferred = Assert.IsType<ConfigurationDeferredValue>(Assert.IsType<ConfigurationObject>(r.Tree).Members["value"]);
        ConfigurationValue replacement = mode switch
        {
            "formatter" => new ConfigurationDeferredValue(ConfigurationFormatterId.Create("other/v1"), deferred.Arguments),
            "standalone" => new ConfigurationSecretReference(h.Adapter.Reference),
            "extra-reference" => new ConfigurationDeferredValue(Formatter, new(deferred.Arguments.Members.Append(KeyValuePair.Create<string, ConfigurationValue>("another", new ConfigurationSecretReference(h.Adapter.Reference))))),
            "reference" => new ConfigurationDeferredValue(Formatter, new(new Dictionary<string, ConfigurationValue> { ["credential"] = new ConfigurationSecretReference(new(SecretId.New(), SecretVersionId.New())) })),
            _ => deferred
        };
        var tree = new ConfigurationObject(new Dictionary<string, ConfigurationValue> { [mode == "projection" ? "foreign" : "value"] = replacement });
        var associations = mode == "output" ? "[]" : mode == "duplicate-output" ? r.OutputAssociations[..^1] + "," + r.OutputAssociations[1..] : r.OutputAssociations;
        h.Store.Artifact = h.Store.Artifact with
        {
            Revision = r with
            {
                Tree = tree,
                OutputAssociations = associations,
                FrozenInputs = mode == "implementation" ? r.FrozenInputs.Replace("sample-delivery-v1", "foreign-v1", StringComparison.Ordinal) : r.FrozenInputs
            }
        };
        using var result = await (mode == "ambiguous-registration" ? h.Service(h.Adapter, h.Adapter).ExecuteAsync("opaque", r.Metadata.Id, default) : h.Run());
        Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, result.Status); Assert.True(result.Json.IsEmpty);
        Assert.Equal(0, h.Store.Resolutions); Assert.Equal(0, h.Adapter.Calls);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("unavailable")]
    [InlineData("utf8")]
    [InlineData("nul")]
    [InlineData("formatter")]
    public async Task Material_and_formatter_failures_publish_nothing_and_dispose_material(string mode)
    {
        var h = await Prepare();
        h.Store.Missing = mode == "missing"; h.Store.Throw = mode == "unavailable"; h.Adapter.Throw = mode == "formatter";
        if (mode == "utf8") h.Store.Bytes = [0xc3, 0x28];
        if (mode == "nul") h.Store.Bytes = [65, 0, 66];
        using var result = await h.Run(); Assert.Equal(mode == "unavailable" ? ConfigurationDeliveryStatus.StorageUnavailable : ConfigurationDeliveryStatus.InputUnavailable, result.Status); Assert.True(result.Json.IsEmpty);
        if (h.Store.LastMaterial is not null) Assert.Throws<ObjectDisposedException>(() => h.Store.LastMaterial.CopyBytes());
    }

    [Theory]
    [InlineData(65536, true)]
    [InlineData(65537, false)]
    public async Task Secret_source_byte_boundary_is_exact(int length, bool allowed)
    {
        var h = await Prepare(); h.Store.Bytes = Enumerable.Repeat((byte)'a', length).ToArray();
        using var result = await h.Run(); Assert.Equal(allowed ? ConfigurationDeliveryStatus.Delivered : ConfigurationDeliveryStatus.LimitExceeded, result.Status);
        if (!allowed) Assert.True(result.Json.IsEmpty);
        Assert.Throws<ObjectDisposedException>(() => h.Store.LastMaterial!.CopyBytes());
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Final_json_exact_four_MiB_limit_uses_independent_ASCII_wire_length(int over, bool allowed)
    {
        var h = await Prepare(); h.Adapter.Text = new string('x', 4 * 1024 * 1024 - "{\"value\":\"\"}"u8.Length + over);
        using var result = await h.Run(); Assert.Equal(allowed ? ConfigurationDeliveryStatus.Delivered : ConfigurationDeliveryStatus.LimitExceeded, result.Status);
        if (allowed) { Assert.Equal(4 * 1024 * 1024, result.Json.Length); Assert.Equal((byte)'{', result.Json.Span[0]); }
        else Assert.True(result.Json.IsEmpty);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task Escaped_expansion_limit_is_counted_before_encoding_with_an_independent_escape_oracle(int over, bool allowed)
    {
        var h = await Prepare();
        var budget = 4 * 1024 * 1024 - "{\"value\":\"\"}"u8.Length;
        // Each '<' is six UTF-8 bytes (\u003C); ordinary ASCII padding fills the remainder.
        h.Adapter.Text = new string('<', budget / 6) + new string('a', budget % 6 + over);
        using var result = await h.Run(); Assert.Equal(allowed ? ConfigurationDeliveryStatus.Delivered : ConfigurationDeliveryStatus.LimitExceeded, result.Status);
        if (allowed) Assert.Equal(4 * 1024 * 1024, result.Json.Length); else Assert.True(result.Json.IsEmpty);
    }

    [Fact]
    public async Task A_later_formatter_failure_refuses_the_complete_response_and_disposes_deduplicated_material()
    {
        var h = await Prepare(2); h.Adapter.FailureOnCall = 2;
        using var refused = await h.Run(); Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, refused.Status); Assert.True(refused.Json.IsEmpty);
        Assert.Equal(1, h.Store.Resolutions); Assert.Equal(2, h.Adapter.Calls);
        Assert.Throws<ObjectDisposedException>(() => h.Store.LastMaterial!.CopyBytes());
    }

    [Fact]
    public async Task Cancellation_after_scoped_read_disposes_returned_material_before_formatting()
    {
        var h = await Prepare(); using var canceled = new CancellationTokenSource(); h.Store.CancelAfterRead = canceled;
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await h.Service().ExecuteAsync("opaque", h.Store.Grant.Document.Id, canceled.Token));
        Assert.Equal(0, h.Adapter.Calls); Assert.Throws<ObjectDisposedException>(() => h.Store.LastMaterial!.CopyBytes());
    }

    [Fact]
    public async Task Unicode_quoting_exact_numbers_and_ordinary_magic_JSON_are_preserved_without_interpretation()
    {
        var h = await Prepare(); h.Adapter.Text = "Р–рџ”‘\n\"\\;=";
        var r = h.Store.Artifact.Revision;
        var tree = new ConfigurationObject(Assert.IsType<ConfigurationObject>(r.Tree).Members
            .Append(KeyValuePair.Create<string, ConfigurationValue>("number", ConfigurationNumber.Parse("123456789012345678901234567890.001e999")))
            .Append(KeyValuePair.Create<string, ConfigurationValue>("magic", new ConfigurationObject(new Dictionary<string, ConfigurationValue> { ["kind"] = new ConfigurationString("SecretReference"), ["secret"] = new ConfigurationString("ordinary") }))));
        h.Store.Artifact = h.Store.Artifact with { Revision = r with { Tree = tree } };
        using var result = await h.Run(); Assert.Equal(ConfigurationDeliveryStatus.Delivered, result.Status);
        using var json = JsonDocument.Parse(result.Json);
        Assert.True(json.RootElement.GetProperty("value"u8).GetString() == h.Adapter.Text);
        Assert.Equal("123456789012345678901234567890001e996", json.RootElement.GetProperty("number"u8).GetRawText());
        Assert.Equal("ordinary", json.RootElement.GetProperty("magic"u8).GetProperty("secret"u8).GetString());
        result.Dispose(); Assert.True(result.Json.Span.IndexOfAnyExcept((byte)0) < 0);
    }

    [Theory]
    [InlineData(64, true)]
    [InlineData(65, false)]
    public void Delivery_serializer_semantic_depth_boundary_is_independent_from_storage_wrappers(int depth, bool allowed)
    {
        ConfigurationValue tree = new ConfigurationString("x"); for (var i = 0; i < depth; i++) tree = new ConfigurationArray([tree]);
        if (allowed) { var bytes = ConfigurationJson.SerializeDelivery(tree); Assert.Equal(depth * 2 + 3, bytes.Length); }
        else Assert.Throws<ConfigurationDocumentLimitException>(() => ConfigurationJson.SerializeDelivery(tree));
    }

    [Fact]
    public async Task Cancellation_propagates_and_never_leaves_owned_material_undisposed()
    {
        var h = await Prepare(); h.Store.Cancel = true;
        await Assert.ThrowsAsync<OperationCanceledException>(async () => await h.Run());
        h.Store.Cancel = false; h.Adapter.Cancel = true;
        // Pure formatter exceptions are deliberately bounded refusals, including adapter cancellation exceptions.
        using var refused = await h.Run(); Assert.Equal(ConfigurationDeliveryStatus.InputUnavailable, refused.Status);
        Assert.Throws<ObjectDisposedException>(() => h.Store.LastMaterial!.CopyBytes());
    }

    [Fact]
    public async Task Authorized_JSON_secret_numbers_use_external_spelling_and_preview_redacts_the_whole_projection()
    {
        var h = await Prepare(configurationSecret: true);
        h.Store.ConfigurationBytes = "{\"Count\":-1,\"Limit\":2147483647,\"Expanded\":1e9}"u8.ToArray();
        var original = h.Store.Artifact.Revision;
        var members = Assert.IsType<ConfigurationObject>(original.Tree).Members.Append(
            KeyValuePair.Create<string, ConfigurationValue>("Count", ConfigurationNumber.Parse("-1")));
        h.Store.Artifact = h.Store.Artifact with { Revision = original with { Tree = new ConfigurationObject(members) } };
        var preview = ConfigurationJson.Preview(h.Store.Artifact.Revision.Tree);
        using (var json = JsonDocument.Parse(preview.Json)) Assert.Equal(-1, json.RootElement.GetProperty("document"u8).GetProperty("Count"u8).GetInt32());
        Assert.Contains("/Logging/WriteTo/0/Args/password", preview.RedactedPaths);
        Assert.DoesNotContain("2147483647", preview.Json);
        h.Store.Allowed = false;
        using (var denied = await h.Run()) Assert.Equal(ConfigurationDeliveryStatus.Denied, denied.Status);
        Assert.Equal(0, h.Store.Resolutions);
        h.Store.Allowed = true;
        using var delivered = await h.Run();
        Assert.Equal(ConfigurationDeliveryStatus.Delivered, delivered.Status);
        using var stream = new MemoryStream(delivered.Json.ToArray());
        var configuration = new Microsoft.Extensions.Configuration.ConfigurationBuilder().AddJsonStream(stream).Build();
        Assert.Equal(-1, configuration.GetValue<int>("Count"));
        Assert.Equal(-1, configuration.GetValue<int>("Logging:WriteTo:0:Args:password:Count"));
        Assert.Equal(int.MaxValue, configuration.GetValue<int>("Logging:WriteTo:0:Args:password:Limit"));
        Assert.Equal(1000000000, configuration.GetValue<int>("Logging:WriteTo:0:Args:password:Expanded"));
        Assert.Throws<ObjectDisposedException>(() => h.Store.LastMaterial!.CopyBytes());
    }
}
