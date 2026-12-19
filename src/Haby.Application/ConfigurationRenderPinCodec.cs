using System.Collections.Immutable;
using System.Text.Json;
using Haby.Domain;
using Haby.Manifest;

namespace Haby.Application;

internal static class ConfigurationRenderPinCodec
{
    internal static void Write(Utf8JsonWriter w, IReadOnlyList<ConfigurationRenderPin> pins)
    {
        w.WriteStartArray();
        foreach (var p in pins)
        {
            if (!Enum.IsDefined(p.ProducerAction.Admission.Mode)) throw new InvalidDataException("Invalid producer acquisition mode.");
            w.WriteStartObject(); w.WriteString("component"u8, p.Component.Value); w.WriteNumber("request"u8, p.Request);
            w.WriteString("renderer"u8, p.Renderer.Value); w.WriteString("rendererImplementation"u8, p.RendererImplementation.Value);
            if ((p.Formatter is null) != (p.FormatterImplementation is null)) throw new InvalidDataException("Invalid formatter pair.");
            w.WriteString("formatter"u8, p.Formatter?.Value); w.WriteString("formatterImplementation"u8, p.FormatterImplementation?.Value);
            if (!ValidSharedSlots(p.SharedApplicationDeliverySlots, p.Formatter)) throw new InvalidDataException("Invalid shared slots.");
            if (p.SharedApplicationDeliverySlots.Length != 0)
            {
                w.WriteStartArray("sharedApplicationDeliverySlots"u8);
                foreach (var slot in p.SharedApplicationDeliverySlots) w.WriteStringValue(slot);
                w.WriteEndArray();
            }
            if (p.SharedDeliveryFacts is { } facts)
            {
                if (!ConfigurationRenderingCatalog.IsOrdinary(facts)) throw new InvalidDataException();
                Value("sharedDeliveryFacts", facts);
            }
            if (p.ProtectedReferenceCredential) w.WriteBoolean("protectedReferenceCredential"u8, true);
            w.WriteString("resource"u8, p.Resource.Value); w.WriteString("resourceLocalId"u8, p.ResourceLocalId.Value); w.WriteString("outputContract"u8, p.OutputContract); w.WriteString("outputKey"u8, p.OutputKey);
            w.WriteString("producer"u8, p.Producer.Value);
            w.WritePropertyName("producerAction"u8);
            WriteAction(w, p.ProducerAction);
            Value("defaults", p.Defaults); Value("options", p.Options);
            w.WriteStartObject("origins"u8);
            foreach (var x in p.OptionOrigins.OrderBy(x => x.Key, StringComparer.Ordinal)) w.WriteString(x.Key, x.Value.ToString());
            w.WriteEndObject(); w.WriteEndObject();
        }
        w.WriteEndArray();
        void Value(string name, ConfigurationObject value)
        { w.WritePropertyName(name); w.WriteRawValue(ConfigurationJson.SerializeCanonical(value).Json ?? throw new InvalidDataException()); }
    }
    internal static IReadOnlyList<ConfigurationRenderPin> Read(JsonElement root) => root.EnumerateArray().Select(p =>
    {
        var formatter = p.GetProperty("formatter"u8).GetString();
        var implementation = p.GetProperty("formatterImplementation"u8).GetString();
        if ((formatter is null) != (implementation is null)) throw new InvalidDataException("Invalid formatter pair.");
        var slots = p.TryGetProperty("sharedApplicationDeliverySlots"u8, out var selected)
            ? selected.EnumerateArray().Select(value => value.GetString() ?? throw new InvalidDataException("Invalid shared slot.")).ToImmutableArray() : [];
        return new ConfigurationRenderPin(ManifestLocalId.Create(p.GetProperty("component"u8).GetString()!), p.GetProperty("request"u8).GetInt32(),
            ConfigurationRendererId.Create(p.GetProperty("renderer"u8).GetString()!), ManifestLocalId.Create(p.GetProperty("rendererImplementation"u8).GetString()!),
            formatter is null ? null : ConfigurationFormatterId.Create(formatter),
            implementation is null ? null : ManifestLocalId.Create(implementation),
            ResourceTypeId.Create(p.GetProperty("resource"u8).GetString()!), ManifestLocalId.Create(p.GetProperty("resourceLocalId"u8).GetString()!), p.GetProperty("outputContract"u8).GetString()!, p.GetProperty("outputKey"u8).GetString()!,
            OperationId.Create(p.GetProperty("producer"u8).GetString()!), Action(p.GetProperty("producerAction"u8)), Object(p, "defaults"), Object(p, "options"),
            p.GetProperty("origins"u8).EnumerateObject().ToImmutableDictionary(x => x.Name,
                x => x.Value.GetString() switch
                {
                    "RendererDefault" => ProfileOptionScope.RendererDefault,
                    "Profile" => ProfileOptionScope.Profile,
                    "Binding" => ProfileOptionScope.Binding,
                    _ => throw new InvalidDataException()
                }, StringComparer.Ordinal))
        { SharedApplicationDeliverySlots = slots, SharedDeliveryFacts = p.TryGetProperty("sharedDeliveryFacts"u8, out _) ? Object(p, "sharedDeliveryFacts") : null, ProtectedReferenceCredential = p.TryGetProperty("protectedReferenceCredential"u8, out var own) && own.GetBoolean() };
    }).ToImmutableArray();
    internal static void WriteAction(Utf8JsonWriter w, DurableActionExecutionKey action)
    {
        w.WriteStartObject();
        w.WriteString("resource"u8, action.Admission.ResourceContract.Value);
        w.WriteString("provider"u8, action.Admission.ProviderKind.Value);
        w.WriteString("configuration"u8, action.Admission.ConfigurationContract.Value);
        w.WriteString("implementation"u8, action.Admission.ImplementationId.Value);
        w.WriteNumber("mode"u8, (int)action.Admission.Mode);
        w.WriteString("action"u8, action.ActionContract.Value);
        w.WriteEndObject();
    }

    internal static DurableActionExecutionKey Action(JsonElement a)
    {
        var mode = a.GetProperty("mode"u8).GetInt32() switch
        {
            0 => ResourceAcquisitionMode.Provision,
            3 => ResourceAcquisitionMode.Adopt,
            2 => ResourceAcquisitionMode.Reference,
            _ => throw new InvalidDataException("Invalid producer acquisition mode.")
        };
        return new(new(ResourceTypeId.Create(a.GetProperty("resource"u8).GetString()!), ProviderKindId.Create(a.GetProperty("provider"u8).GetString()!),
            ProviderConfigurationContractId.Create(a.GetProperty("configuration"u8).GetString()!), ProviderImplementationId.Create(a.GetProperty("implementation"u8).GetString()!))
        { Mode = mode }, OperationContractId.Create(a.GetProperty("action"u8).GetString()!));
    }
    private static ConfigurationObject Object(JsonElement p, string key) =>
        ConfigurationValueMapper.FromValidatedJson(p.GetProperty(key)) as ConfigurationObject ?? throw new InvalidDataException();

    internal static bool ValidSharedSlots(ImmutableArray<string> slots, ConfigurationFormatterId? formatter) =>
        !slots.IsDefault && slots.Length <= 256 && (slots.Length == 0 || formatter is not null) &&
        slots.All(slot => slot is { Length: > 0 and <= 128 } && !string.IsNullOrWhiteSpace(slot) && !slot.Any(char.IsControl)) &&
        slots.SequenceEqual(slots.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal));

    internal static void ValidateFrozen(ConfigurationRenderPin p, ProfileBindingRenderRequest r, NormalizedManifestSpec spec,
        ApplicationExportSource? export = null)
    {
        var targetMatches = r.Binding.Target switch
        {
            NormalizedLocalResourceTarget local => export is null && local.ResourceRef == p.ResourceLocalId &&
                spec.Resources.TryGetValue(local.ResourceRef, out var resource) && resource.Type == p.Resource,
            NormalizedApplicationExportTarget binding => export is not null && export.Matches(binding) &&
                p.ResourceLocalId == export.Resource && p.Producer == export.Producer.OperationId && p.ProducerAction == export.Action &&
                p.OutputContract == export.Contract.Value && p.OutputKey == export.OutputKey &&
                p.SharedApplicationDeliverySlots.Length > 0 && export.Delivery.Allows(p.SharedApplicationDeliverySlots),
            _ => false
        };
        if (p.ProtectedReferenceCredential && (export is not null || p.Formatter is null || p.ProducerAction.Admission.Mode != ResourceAcquisitionMode.Reference) ||
            (p.Formatter is null) != (p.FormatterImplementation is null) ||
            !ValidSharedSlots(p.SharedApplicationDeliverySlots, p.Formatter) ||
            p.SharedDeliveryFacts is { } facts && !ConfigurationRenderingCatalog.IsOrdinary(facts) ||
            p.Renderer != r.Renderer || !targetMatches || p.ProducerAction.Admission.ResourceContract != p.Resource ||
            string.IsNullOrWhiteSpace(p.OutputContract) || string.IsNullOrWhiteSpace(p.OutputKey)) throw new InvalidDataException();
        var options = p.Defaults.Members.ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
        var origins = options.Keys.ToDictionary(x => x, _ => ProfileOptionScope.RendererDefault, StringComparer.Ordinal);
        foreach (var x in r.Options.Members) { options[x.Key] = x.Value; origins[x.Key] = r.OptionOrigins[x.Key]; }
        if (!new ConfigurationObject(options).Equals(p.Options) || origins.Count != p.OptionOrigins.Count ||
            origins.Any(x => !p.OptionOrigins.TryGetValue(x.Key, out var o) || o != x.Value)) throw new InvalidDataException();
    }
}
