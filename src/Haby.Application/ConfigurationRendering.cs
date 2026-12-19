using System.Collections.Immutable;
using Haby.Domain;

namespace Haby.Application;

/// <summary>Adapter-owned pure semantics, separate from executable registrations.</summary>
public abstract record ConfigurationRendererContract(ConfigurationRendererId Id, ResourceTypeId Resource,
    string OutputContract, string OutputKey, DurableActionExecutionKey ProducerAction,
    ConfigurationFormatterId? Formatter)
{
    /// <summary>Explicit equivalent producers share the ordinary consumer shape. Default remains exact.</summary>
    public virtual bool SupportsProducer(DurableActionExecutionKey producer) => producer == ProducerAction;
    /// <summary>Exact producer capability for deferred shared ApplicationDelivery on confirmed Import or Provision.</summary>
    public virtual IReadOnlyList<string> SharedApplicationDeliverySlots(DurableActionExecutionKey producer, ConfigurationObject options) => [];
    /// <summary>Required non-secret facts from the exact selected Provider revision, if any.</summary>
    public virtual IReadOnlyList<string> SharedApplicationDeliveryFactNames(DurableActionExecutionKey producer, ConfigurationObject options) => [];
    public virtual IReadOnlyList<string>? SharedApplicationDeliverySlots(DurableActionExecutionKey producer, ConfigurationObject options,
        ConfigurationObject facts) => null;
    /// <summary>Exact producer capability for a protected Resource-owned Reference credential.</summary>
    public virtual bool SupportsProtectedReferenceCredential(DurableActionExecutionKey producer) => false;

    public abstract ConfigurationObject Defaults { get; }
    public abstract bool ValidateOptions(ConfigurationObject options, bool complete);
    public abstract ConfigurationObject NormalizeOptions(ConfigurationObject options);
}

public interface IConfigurationRenderer
{
    ConfigurationRendererId Contract { get; }
    ManifestLocalId Identity { get; }
    ConfigurationFragment? Render(ExternalOperationOutput confirmedOutput, ConfigurationObject settings);
    ConfigurationFragment? Render(ExternalOperationOutput confirmedOutput, ConfigurationObject settings,
        IReadOnlyList<string> selectedSlots) => Render(confirmedOutput, settings);
}

/// <summary>Pure formatting only. Supplied material is transient and cannot discover further references.</summary>
public interface IConfigurationFormatter
{
    ConfigurationFormatterId Contract { get; }
    ManifestLocalId Identity { get; }
    ConfidentialConfigurationValue? Format(ConfigurationObject arguments, ReadOnlySpan<char> material);
}

/// <summary>Deliberately has no value equality, hash or material-bearing ToString.</summary>
public sealed class ConfidentialConfigurationValue(ConfigurationValue value)
{
    private readonly ConfigurationValue value = value ?? throw new ArgumentNullException(nameof(value));
    public ConfidentialConfigurationValue(string text) : this(new ConfigurationString(text)) { }
    public ConfigurationValue Reveal() => value;
    public override string ToString() => "[Confidential configuration]";
}

public sealed record ConfigurationRenderPin(ManifestLocalId Component, int Request,
    ConfigurationRendererId Renderer, ManifestLocalId RendererImplementation,
    ConfigurationFormatterId? Formatter, ManifestLocalId? FormatterImplementation,
    ResourceTypeId Resource, ManifestLocalId ResourceLocalId, string OutputContract, string OutputKey, OperationId Producer, DurableActionExecutionKey ProducerAction,
    ConfigurationObject Defaults, ConfigurationObject Options,
    ImmutableDictionary<string, ProfileOptionScope> OptionOrigins)
{
    public ImmutableArray<string> SharedApplicationDeliverySlots { get; init; } = [];
    public ConfigurationObject? SharedDeliveryFacts { get; init; }
    public bool ProtectedReferenceCredential { get; init; }
}

/// <summary>Explicit trusted build composition. No discovery, output access or material resolution.</summary>
public sealed class ConfigurationRenderingCatalog
{
    public static ConfigurationRenderingCatalog Empty { get; } = new([], [], new([], []), []);
    private readonly ImmutableDictionary<ConfigurationRendererId, ConfigurationRendererContract> _definitions;
    private readonly ImmutableDictionary<ConfigurationRendererId, IConfigurationRenderer> _renderers;
    private readonly ImmutableDictionary<ConfigurationFormatterId, IConfigurationFormatter> _formatters;
    private readonly ConfigurationFormatterCatalog _contracts;
    private readonly IProviderConfigurationCodec[] _providerCodecs;

    public ConfigurationRenderingCatalog(IEnumerable<ConfigurationRendererContract> definitions,
        IEnumerable<IConfigurationRenderer> renderers, ConfigurationFormatterCatalog contracts,
        IEnumerable<IConfigurationFormatter> formatters, IEnumerable<IProviderConfigurationCodec>? providerCodecs = null)
    {
        var definitionsArray = definitions.ToArray();
        if (definitionsArray.GroupBy(x => x.Id).Any(g => g.Distinct().Count() != 1))
            throw new ArgumentException("Conflicting renderer definitions.");
        _definitions = definitionsArray.Distinct().ToImmutableDictionary(x => x.Id);
        var rendererArray = renderers.ToArray(); var formatterArray = formatters.ToArray();
        if (rendererArray.GroupBy(x => x.Contract).Any(g => g.Count() != 1) ||
            formatterArray.GroupBy(x => x.Contract).Any(g => g.Count() != 1))
            throw new ArgumentException("Ambiguous active configuration implementations.");
        _contracts = contracts;
        _providerCodecs = (providerCodecs ?? []).ToArray();
        if (rendererArray.Any(x => !_definitions.ContainsKey(x.Contract)) ||
            formatterArray.Any(x => !contracts.Supports(x.Contract, x.Identity)))
            throw new ArgumentException("Configuration implementation has no matching definition.");
        _renderers = rendererArray.ToImmutableDictionary(x => x.Contract);
        _formatters = formatterArray.ToImmutableDictionary(x => x.Contract);
    }

    public (ConfigurationRenderPin? Pin, string? Error) Prepare(ManifestLocalId component, int index,
        ProfileBindingRenderRequest request, NormalizedManifestSpec spec, IReadOnlyList<DurableOperationNode> producers)
    {
        return Prepare(component, index, request, spec, producers, null);
    }

    internal (ConfigurationRenderPin? Pin, string? Error) Prepare(ManifestLocalId component, int index,
        ProfileBindingRenderRequest request, NormalizedManifestSpec spec, IReadOnlyList<DurableOperationNode> producers,
        ApplicationExportSource? export, PreparedOptions? options = null,
        Func<ManifestLocalId, ApplicationExportSource?, PreparedProviderConfiguration?>? provider = null)
    {
        try { return PrepareCore(component, index, request, spec, producers, export, options, provider); }
        catch (Exception) { return (null, "render.options.invalid"); }
    }
    private (ConfigurationRenderPin? Pin, string? Error) PrepareCore(ManifestLocalId component, int index,
        ProfileBindingRenderRequest request, NormalizedManifestSpec spec, IReadOnlyList<DurableOperationNode> producers,
        ApplicationExportSource? export, PreparedOptions? options,
        Func<ManifestLocalId, ApplicationExportSource?, PreparedProviderConfiguration?>? provider)
    {
        if (!_definitions.TryGetValue(request.Renderer, out var definition)) return (null, "render.renderer.unknown");
        if (!_renderers.TryGetValue(request.Renderer, out var renderer)) return (null, "render.renderer.unavailable");
        IConfigurationFormatter? formatter = null;
        if (definition.Formatter is { } contract && !_formatters.TryGetValue(contract, out formatter))
            return (null, "render.formatter.unavailable");
        ManifestLocalId resource;
        if (export is not null)
        {
            if (request.Binding.Target is not NormalizedApplicationExportTarget target || !export.Matches(target) ||
                export.Contract.Value != definition.OutputContract || export.OutputKey != definition.OutputKey ||
                export.Action.Admission.ResourceContract != definition.Resource || !definition.SupportsProducer(export.Action))
                return (null, "render.output.incompatible");
            resource = export.Resource;
        }
        else
        {
            if (request.Binding.Target is not NormalizedLocalResourceTarget local ||
                !spec.Resources.TryGetValue(local.ResourceRef, out var declared) || declared.Type != definition.Resource)
                return (null, "render.output.incompatible");
            resource = local.ResourceRef;
        }
        var resolved = options ?? ResolveOptions(definition, request);
        if (resolved is null) return (null, "render.options.invalid");
        DurableOperationNode? localProducer = null;
        if (export is null)
        {
            var matches = producers.Where(n => n.ResourceId == resource && definition.SupportsProducer(n.Action)).ToArray();
            if (matches is not [var producer]) return (null, "render.producer.unavailable");
            localProducer = producer;
        }
        var action = export?.Action ?? localProducer!.Action;
        var operation = export?.Producer.OperationId ?? localProducer!.Id;
        var normalized = options ?? NormalizeOptions(definition, resolved);
        var names = FactNames(definition, action, normalized.Options);
        var configuration = names.Length == 0 ? null : provider?.Invoke(resource, export);
        var facts = names.Length == 0 ? null : ProjectFacts(action, configuration, names);
        if (names.Length != 0 && facts is null) return (null, "render.provider-settings.unavailable");
        var slots = SharedDeliverySlots(definition, action, normalized.Options, facts);
        if (facts is not null && (configuration is null || slots.Any(slot => configuration.SecretReferences.Count(reference =>
            reference.Slot == slot && reference.SharedUse == SharedCredentialUse.ApplicationDelivery) != 1)))
            return (null, "render.provider-settings.unavailable");
        if (export is not null && (slots.Length == 0 || !export.Delivery.Allows(slots)))
            return (null, "render.export.application-delivery.unavailable");
        if (!ConfigurationRenderPinCodec.ValidSharedSlots(slots, definition.Formatter))
            return (null, "render.formatter.unavailable");
        return (new ConfigurationRenderPin(component, index, request.Renderer, renderer.Identity, definition.Formatter, formatter?.Identity,
            definition.Resource, resource, definition.OutputContract, definition.OutputKey, operation, action,
            normalized.Defaults, normalized.Options, normalized.Origins)
        {
            SharedApplicationDeliverySlots = slots,
            SharedDeliveryFacts = facts,
            ProtectedReferenceCredential = export is null && action.Admission.Mode == ResourceAcquisitionMode.Reference &&
            definition.SupportsProtectedReferenceCredential(action)
        }, null);
    }

    internal sealed record PreparedOptions(ConfigurationObject Defaults, ConfigurationObject Options,
        ImmutableDictionary<string, ProfileOptionScope> Origins);

    internal (PreparedOptions? Options, string? Error) PrepareOptions(ProfileBindingRenderRequest request)
    {
        if (!_definitions.TryGetValue(request.Renderer, out var definition)) return (null, "render.renderer.unknown");
        if (!_renderers.ContainsKey(request.Renderer)) return (null, "render.renderer.unavailable");
        if (definition.Formatter is { } contract && !_formatters.ContainsKey(contract)) return (null, "render.formatter.unavailable");
        try
        {
            var options = ResolveOptions(definition, request);
            return options is null ? (null, "render.options.invalid") : (NormalizeOptions(definition, options), null);
        }
        catch (Exception) { return (null, "render.options.invalid"); }
    }

    private static PreparedOptions? ResolveOptions(ConfigurationRendererContract definition, ProfileBindingRenderRequest request)
    {
        if (!definition.ValidateOptions(request.ProfileOptions, false) || !definition.ValidateOptions(request.Binding.Options, false) ||
            !definition.ValidateOptions(definition.Defaults, true)) return null;
        var settings = definition.Defaults.Members.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var origins = settings.Keys.ToDictionary(x => x, _ => ProfileOptionScope.RendererDefault, StringComparer.Ordinal);
        foreach (var pair in request.Options.Members) { settings[pair.Key] = pair.Value; origins[pair.Key] = request.OptionOrigins[pair.Key]; }
        var complete = new ConfigurationObject(settings);
        if (!definition.ValidateOptions(complete, true)) return null;
        return new(definition.Defaults, complete, origins.ToImmutableDictionary(StringComparer.Ordinal));
    }

    private static PreparedOptions NormalizeOptions(ConfigurationRendererContract definition, PreparedOptions options) =>
        new(definition.NormalizeOptions(options.Defaults), definition.NormalizeOptions(options.Options), options.Origins);

    public bool Supports(ConfigurationRenderPin pin)
    {
        try { return SupportsCore(pin); }
        catch (Exception) { return false; }
    }
    private bool SupportsCore(ConfigurationRenderPin pin) => _definitions.TryGetValue(pin.Renderer, out var definition) &&
        _renderers.TryGetValue(pin.Renderer, out var renderer) && renderer.Identity == pin.RendererImplementation &&
        MatchesDefinition(pin, definition) && definition.ValidateOptions(pin.Defaults, true) &&
        (pin.Formatter is null ? pin.FormatterImplementation is null : HasExactFormatter(pin));

    public ConfigurationFragment? Render(ConfigurationRenderPin pin, ExternalOperationOutput confirmedOutput)
    {
        if (!Supports(pin) || confirmedOutput.Contract != pin.OutputContract || confirmedOutput.Key != pin.OutputKey) return null;
        ConfigurationFragment? fragment;
        try { fragment = _renderers[pin.Renderer].Render(confirmedOutput, pin.Options, pin.SharedApplicationDeliverySlots); }
        catch (Exception) { return null; }
        if (fragment is null) return null;
        ConfigurationDocumentCodec.ValidateTree(fragment.Value);
        return ValidFragment(fragment.Value, nested: false) ? fragment : null;

        bool ValidFragment(ConfigurationValue value, bool nested) => value switch
        {
            ConfigurationDeferredValue deferred => (!nested || pin.SharedApplicationDeliverySlots.Length > 0) &&
                deferred.Formatter == pin.Formatter && _contracts.Validate(deferred) is null,
            ConfigurationObject obj => obj.Members.Values.All(child => ValidFragment(child, nested: true)),
            ConfigurationArray array => array.Items.All(child => ValidFragment(child, nested: true)),
            _ => IsOrdinary(value)
        };
    }

    // Callers validate the tree's limits before traversing ordinary data.
    internal static bool IsOrdinary(ConfigurationValue value) => value switch
    {
        ConfigurationNull or ConfigurationBoolean or ConfigurationNumber or ConfigurationString => true,
        ConfigurationArray array => array.Items.All(IsOrdinary),
        ConfigurationObject obj => obj.Members.Values.All(IsOrdinary),
        _ => false
    };

    public ConfidentialConfigurationValue? Format(ConfigurationRenderPin pin, ConfigurationDeferredValue value, ReadOnlySpan<char> material)
    {
        if (!Supports(pin) || value.Formatter != pin.Formatter || _contracts.Validate(value) is not null || material.IsEmpty) return null;
        try { return _formatters[value.Formatter].Format(value.Arguments, material); }
        catch (Exception) { return null; }
    }

    private static bool MatchesDefinition(ConfigurationRenderPin pin, ConfigurationRendererContract definition) =>
        definition.Formatter == pin.Formatter && definition.Resource == pin.Resource &&
        definition.OutputContract == pin.OutputContract && definition.OutputKey == pin.OutputKey &&
        definition.SupportsProducer(pin.ProducerAction) && definition.ValidateOptions(pin.Options, true) &&
        ValidFacts(pin.SharedDeliveryFacts, FactNames(definition, pin.ProducerAction, pin.Options)) &&
        pin.SharedApplicationDeliverySlots.SequenceEqual(SharedDeliverySlots(definition, pin.ProducerAction, pin.Options, pin.SharedDeliveryFacts)) &&
        (!pin.ProtectedReferenceCredential || definition.SupportsProtectedReferenceCredential(pin.ProducerAction));

    private bool HasExactFormatter(ConfigurationRenderPin pin) => pin.Formatter is { } formatter &&
        _formatters.TryGetValue(formatter, out var implementation) && implementation.Identity == pin.FormatterImplementation;

    // Saved-artifact delivery uses registered contract metadata without a renderer instance.
    internal bool SupportsOrdinaryDelivery(ConfigurationRenderPin pin)
    {
        try
        {
            return _definitions.TryGetValue(pin.Renderer, out var definition) && MatchesDefinition(pin, definition) &&
                (pin.Formatter is { } formatter
                    ? pin.FormatterImplementation is { } implementation && _contracts.Supports(formatter, implementation)
                    : pin.FormatterImplementation is null);
        }
        catch (Exception) { return false; }
    }

    internal bool SupportsSharedApplicationDelivery(ConfigurationRenderPin pin, string slot) =>
        pin.SharedApplicationDeliverySlots.Contains(slot, StringComparer.Ordinal);

    private static string[] FactNames(ConfigurationRendererContract definition, DurableActionExecutionKey producer, ConfigurationObject options)
    {
        var names = definition.SharedApplicationDeliveryFactNames(producer, options).ToArray();
        if (names.Length > 256 || names.Any(name => name is not { Length: > 0 and <= 128 } ||
            string.IsNullOrWhiteSpace(name) || name.Any(char.IsControl)) || names.Distinct(StringComparer.Ordinal).Count() != names.Length) throw new InvalidDataException();
        return names;
    }

    internal bool MatchesProviderFacts(ConfigurationRenderPin pin, PreparedProviderConfiguration? configuration)
    {
        try
        {
            if (!_definitions.TryGetValue(pin.Renderer, out var definition)) return false;
            var names = FactNames(definition, pin.ProducerAction, pin.Options);
            return names.Length == 0 ? pin.SharedDeliveryFacts is null : pin.SharedDeliveryFacts is { } facts &&
                facts.Equals(ProjectFacts(pin.ProducerAction, configuration, names));
        }
        catch (Exception) { return false; }
    }

    private ConfigurationObject? ProjectFacts(DurableActionExecutionKey producer, PreparedProviderConfiguration? configuration, string[] names)
    {
        if (configuration is null || configuration.ProviderKindId != producer.Admission.ProviderKind.Value ||
            configuration.ShapeId != producer.Admission.ConfigurationContract.Value || configuration.ImplementationId != producer.Admission.ImplementationId.Value)
            return null;
        var codecs = _providerCodecs.Where(codec => codec.ProviderKindId == configuration.ProviderKindId &&
            codec.ShapeId == configuration.ShapeId && codec.PayloadFormatVersion == configuration.PayloadFormatVersion).Take(2).ToArray();
        if (codecs is not [var codec]) return null;
        var facts = codec.SharedDeliveryFacts(codec.Decode(configuration.PayloadJson), names);
        return ValidFacts(facts, names) ? facts : null;
    }

    private static bool ValidFacts(ConfigurationObject? facts, string[] names)
    {
        if (names.Length == 0) return facts is null;
        if (facts is null || facts.Members.Count != names.Length || !names.All(facts.Members.ContainsKey) || !IsOrdinary(facts)) return false;
        ConfigurationDocumentCodec.ValidateTree(facts);
        return true;
    }

    private static ImmutableArray<string> SharedDeliverySlots(ConfigurationRendererContract definition, DurableActionExecutionKey producer,
        ConfigurationObject options, ConfigurationObject? facts) =>
        (facts is null ? definition.SharedApplicationDeliverySlots(producer, options) :
            definition.SharedApplicationDeliverySlots(producer, options, facts) ?? throw new InvalidDataException())
        .Order(StringComparer.Ordinal).ToImmutableArray();

    /// <summary>Delivery requires exact formatter and pure contract metadata, never a renderer instance.</summary>
    public bool SupportsDeliveryFormatter(ConfigurationRenderPin pin) =>
        _definitions.TryGetValue(pin.Renderer, out var definition) && MatchesDefinition(pin, definition) && HasExactFormatter(pin);

    public bool CanFormatDelivery(ConfigurationRenderPin pin, ConfigurationDeferredValue value) =>
        SupportsDeliveryFormatter(pin) && value.Formatter == pin.Formatter && _contracts.Validate(value) is null;

    public ConfidentialConfigurationValue? FormatDelivery(ConfigurationRenderPin pin, ConfigurationDeferredValue value, ReadOnlySpan<char> material)
    {
        if (!CanFormatDelivery(pin, value)) return null;
        try { return _formatters[value.Formatter].Format(value.Arguments, material); }
        catch (Exception) { return null; }
    }

}

/// <summary>Exact accepted evidence selection. Implementations must check successful producer attempt/output atomically.</summary>
public interface IConfigurationOutputEvidence
{
    ValueTask<ExternalOperationOutput?> ReadAsync(DurableOperationKey producer, ManagedResourceKey owner,
        DurableActionExecutionKey action, string contract, string key, CancellationToken cancellationToken);
}

public sealed class ConfigurationOutputRenderer(ConfigurationRenderingCatalog catalog, IConfigurationOutputEvidence evidence)
{
    public async ValueTask<ConfigurationFragment?> RenderAsync(ConfigurationRenderPin pin, ApplicationDeploymentId deployment,
        DeploymentGeneration generation, ManagedResourceKey owner, CancellationToken cancellationToken)
    {
        if (!catalog.Supports(pin) || owner.ResourceLocalId != pin.ResourceLocalId) return null;
        var output = await evidence.ReadAsync(new(deployment, generation, pin.Producer), owner, pin.ProducerAction,
            pin.OutputContract, pin.OutputKey, cancellationToken);
        return output is null ? null : catalog.Render(pin, output);
    }
}
