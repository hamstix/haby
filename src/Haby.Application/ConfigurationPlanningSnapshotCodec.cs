using System.Text;
using System.Text.Json;
using Haby.Domain;

namespace Haby.Application;

/// <summary>Closed current planning format, with explicit frozen capability inputs and a checked saved layout.</summary>
internal static class ConfigurationPlanningSnapshotCodec
{
    internal const int Version = 5;
    internal static string Encode(ConfigurationPlanningSnapshot snapshot)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream))
        {
            w.WriteStartObject(); w.WriteNumber("format"u8, Version);
            w.WriteString("applicationRecord"u8, snapshot.Revision.ApplicationRecordId.ToString());
            w.WriteNumber("revision"u8, snapshot.Revision.RevisionNumber.Value);
            w.WritePropertyName("manifest"u8); Canonical(w, NormalizedSnapshotCodec.Encode(snapshot.Manifest));
            w.WriteStartArray("scopes"u8);
            foreach (var scope in snapshot.Scopes)
            {
                w.WriteStartObject();
                var (kind, application, component) = Target(scope.Target);
                w.WriteString("kind"u8, kind); w.WriteString("application"u8, application); w.WriteString("component"u8, component);
                if (scope.Token is null) w.WriteNull("token"u8); else w.WriteString("token"u8, scope.Token.ToString());
                w.WritePropertyName("decisions"u8); Canonical(w, AssignmentSnapshotCodec.Encode(scope.Declaration));
                w.WriteEndObject();
            }
            w.WriteEndArray(); w.WriteStartArray("profiles"u8);
            foreach (var profile in snapshot.Profiles) Canonical(w, ProfileSnapshotCodec.Encode(profile));
            w.WriteEndArray(); w.WritePropertyName("renderPins"u8); ConfigurationRenderPinCodec.Write(w, snapshot.RenderPins);
            w.WriteStartArray("secrets"u8);
            foreach (var (named, exact) in snapshot.FrozenSecrets.OrderBy(x => x.Key.Name, StringComparer.Ordinal).ThenBy(x => x.Key.Version))
            {
                w.WriteStartArray(); w.WriteStringValue(named.Name); w.WriteNumberValue(named.Version);
                w.WriteStringValue(exact.SecretId.ToString()); w.WriteStringValue(exact.SecretVersionId.ToString()); w.WriteEndArray();
            }
            w.WriteEndArray(); w.WritePropertyName("layouts"u8); WriteLayouts(w, snapshot.Layouts);
            if (snapshot.Connections.Count != 0)
            {
                w.WriteStartArray("connections"u8);
                foreach (var connection in snapshot.Connections)
                {
                    w.WriteStartArray(); w.WriteStringValue(connection.Resource.Value); w.WriteStringValue(connection.OriginalFingerprint);
                    w.WriteStringValue(connection.Effective.Contract); w.WriteStringValue(connection.Effective.Key); w.WriteStringValue(connection.Effective.Payload);
                    if (connection.Replacement is { } replacement)
                    {
                        w.WriteStringValue(replacement.Association); w.WriteStringValue(replacement.Receipt);
                        w.WriteStringValue(replacement.Previous.SecretId.ToString()); w.WriteStringValue(replacement.Previous.SecretVersionId.ToString());
                        w.WriteStringValue(replacement.Candidate.Id); w.WriteStringValue(replacement.Candidate.Reference.SecretId.ToString());
                        w.WriteStringValue(replacement.Candidate.Reference.SecretVersionId.ToString());
                    }
                    w.WriteEndArray();
                }
                w.WriteEndArray();
            }
            if (snapshot.Parameters is { } parameters) WriteParameters(w, parameters);
            if (snapshot.Exports.Count != 0)
            {
                w.WriteStartArray("exportSources"u8);
                foreach (var export in snapshot.Exports) ApplicationExportSourceCodec.Write(w, export);
                w.WriteEndArray();
            }
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static ConfigurationPlanningSnapshot Decode(string json, ManifestRevisionRef expected)
    {
        try
        {
            using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 160 });
            var root = doc.RootElement;
            var fields = new[] { "format", "applicationRecord", "revision", "manifest", "scopes", "profiles", "layouts", "renderPins", "secrets" };
            var hasParameters = root.TryGetProperty("parameters"u8, out var savedParameters);
            var hasExports = root.TryGetProperty("exportSources"u8, out var savedExports);
            var hasConnections = root.TryGetProperty("connections"u8, out var savedConnections);
            if (hasConnections) fields = [.. fields, "connections"];
            if (hasParameters) fields = [.. fields, "parameters"];
            if (hasExports) fields = [.. fields, "exportSources"];
            Exact(root, fields);
            if (root.GetProperty("format"u8).GetInt32() != Version || root.GetProperty("applicationRecord"u8).GetString() != expected.ApplicationRecordId.ToString() ||
                root.GetProperty("revision"u8).GetInt64() != expected.RevisionNumber.Value) throw new InvalidDataException();
            var m = root.GetProperty("manifest"u8);
            var manifest = NormalizedSnapshotCodec.Decode(m.GetRawText(), m.GetProperty("api"u8).GetString()!,
                m.GetProperty("model"u8).GetInt32(), m.GetProperty("metadata"u8).GetProperty("id"u8).GetString()!, NormalizedSnapshotCodec.FormatVersion);
            var targets = ConfigurationPlanningSnapshot.Targets(manifest);
            var stored = root.GetProperty("scopes"u8).EnumerateArray().ToArray();
            if (stored.Length != targets.Count) throw new InvalidDataException();
            var scopes = stored.Select((s, i) =>
            {
                Exact(s, "kind", "application", "component", "token", "decisions");
                var (kind, application, component) = Target(targets[i]);
                if (s.GetProperty("kind"u8).GetString() != kind || s.GetProperty("application"u8).GetString() != application ||
                    s.GetProperty("component"u8).GetString() != component) throw new InvalidDataException();
                var token = s.GetProperty("token"u8);
                return new ConfigurationPlanningScope(targets[i], token.ValueKind == JsonValueKind.Null ? null : AssignmentToken.Parse(token.GetString()!),
                    AssignmentSnapshotCodec.Decode(s.GetProperty("decisions"u8).GetRawText(), targets[i]));
            });
            var profiles = root.GetProperty("profiles"u8).EnumerateArray().Select(p => ProfileSnapshotCodec.Decode(p.GetRawText(),
                p.GetProperty("id"u8).GetString()!, p.GetProperty("revision"u8).GetInt32(), ProfileSnapshotCodec.FormatVersion, ProfileSnapshotCodec.ModelVersion));
            var secrets = new Dictionary<ProfileNamedSecretRef, SecretRef>();
            foreach (var item in root.GetProperty("secrets"u8).EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Array || item.GetArrayLength() != 4) throw new InvalidDataException();
                if (!secrets.TryAdd(new(item[0].GetString()!, item[1].GetInt32()),
                    new(SecretId.Parse(item[2].GetString()!), SecretVersionId.Parse(item[3].GetString()!)))) throw new InvalidDataException();
            }
            var parameters = hasParameters ? ReadParameters(savedParameters, manifest) : null;
            var result = ConfigurationPlanningSnapshot.PrepareCore(expected, manifest, scopes, profiles,
                frozenPins: ConfigurationRenderPinCodec.Read(root.GetProperty("renderPins"u8)), frozenSecrets: secrets,
                parameters: parameters, exports: hasExports ? savedExports.EnumerateArray().Select(ApplicationExportSourceCodec.Read).ToArray() : [])
                .Snapshot ?? throw new InvalidDataException();
            if (hasConnections)
                result = result.WithConnections(savedConnections.EnumerateArray().Select(ReadConnection));
            var required = result.Layouts.SelectMany(x => x.Contributions).SelectMany(x => x.Contribution.SecretProjections)
                .Select(x => x.SecretRef).Distinct().ToArray();
            if (required.Length != secrets.Count || required.Any(x => !secrets.ContainsKey(x))) throw new InvalidDataException();
            // Admission is based exclusively on frozen content. Unknown members, duplicate keys,
            // malformed layouts and a layout that disagrees with its exact inputs all refuse.
            using var canonical = new MemoryStream();
            using (var w = new Utf8JsonWriter(canonical)) Canonical(w, json);
            if (Encoding.UTF8.GetString(canonical.ToArray()) != CanonicalText(Encode(result))) throw new InvalidDataException();
            return result;
        }
        catch (Exception e) when (e is JsonException or ArgumentException or InvalidOperationException or KeyNotFoundException or
            FormatException or OverflowException or InvalidDataException or NullReferenceException)
        { throw new InvalidDataException("Stored configuration planning inputs are invalid or unsupported."); }
    }

    private static void WriteParameters(Utf8JsonWriter writer, ParameterPlanningSnapshot snapshot)
    {
        writer.WriteStartObject("parameters"u8);
        writer.WriteString("environment"u8, snapshot.Environment.Value);
        writer.WritePropertyName("dependencies"u8);
        Canonical(writer, ApplicationParameterAssignmentCodec.Encode(snapshot.Dependencies) ?? throw new InvalidDataException());
        writer.WriteStartArray("values"u8);
        foreach (var value in snapshot.Values)
        {
            writer.WriteStartObject();
            writer.WriteString("component"u8, value.Component.Value);
            writer.WriteString("parameter"u8, value.Parameter.Value);
            writer.WriteString("origin"u8, value.Origin.ToString());
            writer.WritePropertyName("value"u8);
            Canonical(writer, ConfigurationJson.SerializeCanonical(value.Value).Json ?? throw new InvalidDataException());
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }

    private static ParameterPlanningSnapshot ReadParameters(JsonElement saved, NormalizedApplicationManifest manifest)
    {
        Exact(saved, "environment", "dependencies", "values");
        var environment = EnvironmentId.Create(saved.GetProperty("environment"u8).GetString()!);
        var dependencies = ApplicationParameterAssignmentCodec.Decode(Encoding.UTF8.GetBytes(saved.GetProperty("dependencies"u8).GetRawText()));
        // The canonical comparison below also validates the saved values and their origins.
        return ParameterPlanningSnapshot.Resolve(manifest, environment, dependencies).Snapshot ?? throw new InvalidDataException();
    }

    private static string CanonicalText(string json)
    {
        using var stream = new MemoryStream();
        using (var w = new Utf8JsonWriter(stream)) Canonical(w, json);
        return Encoding.UTF8.GetString(stream.ToArray());
    }
    private static (string Kind, string Application, string Component) Target(ProfileAssignmentTarget target) => target switch
    {
        ProfileAssignmentTarget.Environment => ("environment", "", ""),
        ProfileAssignmentTarget.Application a => ("application", a.ApplicationId.Value, ""),
        ProfileAssignmentTarget.Component c => ("component", c.ApplicationId.Value, c.ComponentRef.Value),
        _ => throw new InvalidDataException()
    };
    private static FrozenResourceConnection ReadConnection(JsonElement item)
    {
        if (item.GetArrayLength() is not (5 or 12) || item[1].GetString() is not { Length: 64 } fingerprint ||
            fingerprint.Any(value => !Uri.IsHexDigit(value)) || item[2].GetString() is not { Length: > 0 and <= 128 } contract ||
            item[3].GetString() is not { Length: > 0 and <= 128 } key || item[4].GetString() is not { Length: > 0 and <= 65536 } payload)
            throw new InvalidDataException();
        var connection = new FrozenResourceConnection(ManifestLocalId.Create(item[0].GetString()!), fingerprint, new(contract, key, payload));
        if (item.GetArrayLength() == 5) return connection;
        var association = item[5].GetGuid();
        var receipt = item[6].GetGuid();
        var stage = item[9].GetGuid();
        var previous = new SecretRef(SecretId.Parse(item[7].GetString()!), SecretVersionId.Parse(item[8].GetString()!));
        var reference = new SecretRef(SecretId.Parse(item[10].GetString()!), SecretVersionId.Parse(item[11].GetString()!));
        if (association == Guid.Empty || receipt == Guid.Empty || stage == Guid.Empty || previous == reference) throw new InvalidDataException();
        return connection with { Replacement = new(association, receipt, previous, new(stage, reference)) };
    }

    private static void Canonical(Utf8JsonWriter w, string json)
    {
        using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { MaxDepth = 160 });
        Write(doc.RootElement);
        void Write(JsonElement e)
        {
            if (e.ValueKind == JsonValueKind.Object)
            {
                var members = e.EnumerateObject().OrderBy(x => x.Name, StringComparer.Ordinal).ToArray();
                if (members.Select(x => x.Name).Distinct(StringComparer.Ordinal).Count() != members.Length) throw new InvalidDataException();
                w.WriteStartObject(); foreach (var p in members) { w.WritePropertyName(p.Name); Write(p.Value); }
                w.WriteEndObject();
            }
            else if (e.ValueKind == JsonValueKind.Array) { w.WriteStartArray(); foreach (var x in e.EnumerateArray()) Write(x); w.WriteEndArray(); }
            else if (e.ValueKind == JsonValueKind.Number) w.WriteRawValue(e.GetRawText());
            else e.WriteTo(w);
        }
    }
    private static void Exact(JsonElement e, params string[] fields)
    {
        var names = e.EnumerateObject().Select(x => x.Name).ToArray();
        if (names.Length != fields.Length || names.Distinct().Count() != fields.Length || names.Except(fields).Any()) throw new InvalidDataException();
    }
    private static void WriteLayouts(Utf8JsonWriter w, IReadOnlyList<EffectiveComponentLayout> layouts)
    {
        w.WriteStartArray();
        foreach (var layout in layouts)
        {
            w.WriteStartObject(); w.WriteString("component"u8, layout.Component.Value);
            w.WriteStartArray("decisions"u8);
            foreach (var d in layout.ScopeDecisions)
            {
                w.WriteStartObject(); w.WriteString("scope"u8, d.Scope.ToString()); w.WriteString("id"u8, d.Decision.ProfileId.Value);
                w.WriteString("kind"u8, d.Decision is ProfileDecision.Use ? "use" : "disable");
                if (d.Decision is ProfileDecision.Use use)
                {
                    w.WriteNumber("revision"u8, use.Reference.Revision);
                    if (use.Variant is { } variant) w.WriteString("variant"u8, variant.Value);
                }
                w.WriteEndObject();
            }
            w.WriteEndArray(); w.WriteStartArray("documents"u8);
            foreach (var d in layout.Documents)
            {
                w.WriteStartObject(); w.WriteString("id"u8, d.Definition.Id.Value); w.WriteString("file"u8, d.Definition.FileName);
                w.WriteString("format"u8, d.Definition.Format.ToString()); Value("template", d.Definition.Template); Origin(d.Origin); w.WriteEndObject();
            }
            w.WriteEndArray(); w.WriteStartArray("contributions"u8);
            foreach (var c in layout.Contributions)
            {
                w.WriteStartObject(); w.WriteString("id"u8, c.Contribution.Id.Value); w.WriteString("document"u8, c.Contribution.Document.Value);
                w.WriteString("path"u8, c.Contribution.Path); Value("value", c.Contribution.Value); Origin(c.Origin); w.WriteEndObject();
            }
            w.WriteEndArray(); w.WriteStartArray("requests"u8);
            foreach (var r in layout.BindingRequests)
            {
                w.WriteStartObject(); w.WriteString("binding"u8, r.BindingId.Value); w.WriteString("slot"u8, r.Slot?.Value);
                w.WriteString("renderer"u8, r.Renderer.Value); Value("options", r.Options); Origin(r.Origin);
                w.WriteStartObject("optionOrigins"u8);
                foreach (var pair in r.OptionOrigins.OrderBy(x => x.Key, StringComparer.Ordinal)) w.WriteString(pair.Key, pair.Value.ToString());
                w.WriteEndObject(); w.WriteStartArray("projections"u8);
                foreach (var p in r.Projections) { w.WriteStartObject(); w.WriteString("document"u8, p.Document.Value); w.WriteString("path"u8, p.Path); w.WriteEndObject(); }
                w.WriteEndArray(); w.WriteEndObject();
            }
            w.WriteEndArray(); w.WriteEndObject();
        }
        w.WriteEndArray();
        void Value(string name, ConfigurationValue value) { w.WritePropertyName(name); Canonical(w, ConfigurationJson.SerializeCanonical(value).Json ?? throw new InvalidDataException()); }
        void Origin(ConfigurationLayoutOrigin o)
        {
            w.WriteString("source"u8, o.Source.Value); w.WriteString("profile"u8, o.Profile?.ProfileId.Value);
            if (o.Profile is { } p) w.WriteNumber("profileRevision"u8, p.Revision);
        }
    }
}
