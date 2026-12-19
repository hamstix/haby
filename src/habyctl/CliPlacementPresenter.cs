using System.Globalization;
using Haby.Placement;
using Haby.Operator.Contracts;

namespace Haby.Cli;

internal sealed record CliPlacementReference(string Environment, string ProviderAlias, string Name, int Revision);
internal sealed record CliPlacementData(CliPlacementReference? Reference, string? RecordId, string? EnvironmentRecordId,
    string? TechnicalActorId, string? ImportedAtUtc, string? Kind, string? ApiVersion, string? Contract, int? FormatVersion);

internal sealed partial class CliCommandContext
{
    internal int PrintPlacement(string command, PlacementReply reply, string environment, string alias, ReadOnlyMemory<byte> submitted = default) => jsonOutput()
        ? jsonPresenter.PrintPlacement(command, reply, environment, alias, submitted) : presenter.PrintPlacement(command, reply, environment, alias, submitted);
}

internal static class PlacementPresentation
{
    internal static (string Outcome, int Exit, CliPlacementData Data) Check(string command, PlacementReply reply, string environment, string alias, ReadOnlyMemory<byte> submitted = default)
    {
        var audited = reply.Status is PlacementStatus.Created or PlacementStatus.ExistingEquivalent or PlacementStatus.Found;
        var referenced = audited || reply.Status is PlacementStatus.Valid or PlacementStatus.RevisionContentConflict;
        var allowed = command switch
        {
            "placement validate" => reply.Status is PlacementStatus.Valid or PlacementStatus.InvalidDeclaration,
            "placement import" => reply.Status is PlacementStatus.Created or PlacementStatus.ExistingEquivalent or PlacementStatus.RevisionContentConflict or
                PlacementStatus.InvalidContext or PlacementStatus.EnvironmentNotFound or PlacementStatus.InvalidDeclaration,
            "placement revision get" => reply.Status is PlacementStatus.Found or PlacementStatus.NotFound or PlacementStatus.InvalidContext or PlacementStatus.EnvironmentNotFound,
            _ => false
        };
        if (!allowed || referenced != (reply.Reference is not null) || referenced != (reply.Contract is not null) || audited != (reply.Metadata is not null)) throw Invalid();
        if (reply.Reference is { } r && (r.Environment != environment || r.ProviderAlias != alias || r.Revision <= 0 ||
            !ProfilePresentation.ValidProfileId(r.Name) || r.Name.Length > 63 || r.Name.Contains('.'))) throw Invalid();
        if (reply.Metadata is { } m && (!Guid.TryParse(m.RecordId, out var id) || id == Guid.Empty ||
            !Guid.TryParse(m.EnvironmentRecordId, out var env) || env == Guid.Empty || m.TechnicalActorId.Length is 0 or > 256 ||
            m.TechnicalActorId.Any(char.IsControl) || !DateTimeOffset.TryParseExact(m.ImportedAtUtc, "O", CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var time) || time.Offset != TimeSpan.Zero)) throw Invalid();
        if (reply.Status == PlacementStatus.InvalidDeclaration ? reply.DiagnosticCode.Length is 0 or > 128 ||
            reply.DiagnosticCode.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-')) : reply.DiagnosticCode != "") throw Invalid();
        if (reply.Status != PlacementStatus.Found && !reply.DeclarationJson.IsEmpty) throw Invalid();
        if (referenced)
        {
            if (reply.Contract is not { } contract || reply.Reference is not { } selected) throw Invalid();
            if (!PlacementEnvelope.Label(contract.Kind, 63) || !PlacementEnvelope.Label(contract.ApiVersion, 128) ||
                !PlacementEnvelope.Label(contract.Contract, 128) || contract.FormatVersion <= 0) throw Invalid();
            var identity = PlacementEnvelope.Read(reply.Status == PlacementStatus.Found ? reply.DeclarationJson.Memory : submitted);
            if (identity.Name != selected.Name || identity.Revision != selected.Revision ||
                identity.Kind != contract.Kind || identity.ApiVersion != contract.ApiVersion) throw Invalid();
        }
        var status = reply.Status.ToString();
        var data = new CliPlacementData(reply.Reference is { } reference ? new(reference.Environment, reference.ProviderAlias, reference.Name, reference.Revision) : null,
            reply.Metadata?.RecordId, reply.Metadata?.EnvironmentRecordId, reply.Metadata?.TechnicalActorId, reply.Metadata?.ImportedAtUtc, reply.Contract?.Kind, reply.Contract?.ApiVersion,
            reply.Contract?.Contract, reply.Contract?.FormatVersion);
        return (char.ToLowerInvariant(status[0]) + status[1..], audited || reply.Status == PlacementStatus.Valid ? 0 : 1, data);
    }
    private static InvalidDataException Invalid() => new("Invalid Placement response.");
}

internal sealed partial class CliJsonPresenter
{
    internal int PrintPlacement(string command, PlacementReply reply, string environment, string alias, ReadOnlyMemory<byte> submitted = default)
    {
        var (outcome, exit, data) = PlacementPresentation.Check(command, reply, environment, alias, submitted);
        Write(command, outcome, data, reply.DiagnosticCode == "" ? [] : [new(reply.DiagnosticCode, "", "", "Error", [], null)],
            CliOutputJsonContext.Default.CliEnvelopeCliPlacementData);
        return exit;
    }
}
internal sealed partial class CliTextPresenter
{
    internal int PrintPlacement(string command, PlacementReply reply, string environment, string alias, ReadOnlyMemory<byte> submitted = default)
    {
        var (outcome, exit, _) = PlacementPresentation.Check(command, reply, environment, alias, submitted);
        _output.WriteLine(outcome);
        if (reply.Reference is { } r) _output.WriteLine($"{r.Name} revision {r.Revision} environment: {r.Environment} providerAlias: {r.ProviderAlias}");
        if (reply.Contract is { } contract) _output.WriteLine($"kind: {contract.Kind} apiVersion: {contract.ApiVersion} contract: {contract.Contract} formatVersion: {contract.FormatVersion}");
        if (reply.Metadata is { } m) _output.WriteLine($"recordId: {m.RecordId} technicalActorId: {m.TechnicalActorId} importedAtUtc: {m.ImportedAtUtc}");
        if (reply.DiagnosticCode != "") _output.WriteLine(reply.DiagnosticCode);
        return exit;
    }
}
