using System.Text;
using Haby.Placement;

namespace Haby.Application;

/// <summary>Exact registered portable and persisted Placement contracts.</summary>
public sealed class PlacementCodecs
{
    private readonly IReadOnlyDictionary<(string Kind, string ApiVersion), IPlacementCodec> portable;
    private readonly IReadOnlyDictionary<(string Contract, int FormatVersion), IPlacementCodec> persisted;

    public PlacementCodecs(IEnumerable<IPlacementCodec> codecs)
    {
        var registered = codecs.ToArray();
        if (registered.Any(codec => !PlacementEnvelope.Label(codec.Metadata.Kind, 63) ||
            !PlacementEnvelope.Label(codec.Metadata.ApiVersion, 128) || !PlacementEnvelope.Label(codec.Metadata.Contract, 128) ||
            codec.Metadata.FormatVersion <= 0)) throw new ArgumentException("Invalid Placement contract registration.");
        portable = registered.ToDictionary(codec => (codec.Metadata.Kind, codec.Metadata.ApiVersion));
        persisted = registered.ToDictionary(codec => (codec.Metadata.Contract, codec.Metadata.FormatVersion));
    }

    public PlacementDeclaration Decode(ReadOnlyMemory<byte> payload)
    {
        PlacementEnvelope envelope;
        try { envelope = PlacementEnvelope.Read(payload); }
        catch (InvalidDataException) { throw new PlacementDeclarationException("contract.json"); }
        if (!portable.TryGetValue((envelope.Kind, envelope.ApiVersion), out var codec))
            throw new PlacementDeclarationException("contract.kind");
        var declaration = codec.Decode(payload);
        if (!Matches(declaration, codec.Metadata, envelope) || ReadEnvelope(declaration.Payload) != envelope)
            throw new PlacementDeclarationException("contract.identity");
        return declaration;
    }

    public PlacementDeclaration Read(string contract, int formatVersion, string payload)
    {
        if (!persisted.TryGetValue((contract, formatVersion), out var codec)) throw Invalid();
        var original = ReadEnvelope(payload);
        var declaration = codec.Read(contract, formatVersion, payload);
        if (!Matches(declaration, codec.Metadata, original) || ReadEnvelope(declaration.Payload) != original) throw Invalid();
        return declaration;
    }

    public PlacementContract Metadata(PlacementDeclaration declaration) =>
        persisted.TryGetValue((declaration.Contract, declaration.FormatVersion), out var codec) &&
        Matches(declaration, codec.Metadata, ReadEnvelope(declaration.Payload)) ? codec.Metadata : throw Invalid();

    private static PlacementEnvelope ReadEnvelope(string payload)
    {
        var encoding = new UTF8Encoding(false, true);
        if (payload.Length is 0 or > 1048576 || encoding.GetByteCount(payload) > 1048576) throw Invalid();
        return PlacementEnvelope.Read(encoding.GetBytes(payload));
    }

    private static bool Matches(PlacementDeclaration declaration, PlacementContract metadata, PlacementEnvelope identity) =>
        declaration.Name.Value == identity.Name && declaration.Revision == identity.Revision &&
        metadata.Kind == identity.Kind && metadata.ApiVersion == identity.ApiVersion &&
        metadata.Contract == declaration.Contract && metadata.FormatVersion == declaration.FormatVersion;

    private static InvalidDataException Invalid() => new("Stored Placement revision is unavailable.");
}
