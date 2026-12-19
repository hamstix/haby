using System.Text.Json;
using Google.Protobuf;
using Haby.Operator.Contracts;
using Xunit;

namespace Haby.Cli.Tests;

public sealed class CliRecoveryTests
{
    internal const string CanonicalAttempt = "01a1838d-981a-7913-9e18-b42480d65e11";
    [Theory]
    [InlineData(ProvisionRecoveryOutcome.Rejected, 1)]
    [InlineData(ProvisionRecoveryOutcome.OperationNotFound, 1)]
    [InlineData(ProvisionRecoveryOutcome.InvalidRequest, 1)]
    [InlineData(ProvisionRecoveryOutcome.Unsupported, 1)]
    [InlineData(ProvisionRecoveryOutcome.Found, 0)]
    [InlineData(ProvisionRecoveryOutcome.Recorded, 0)]
    [InlineData(ProvisionRecoveryOutcome.AlreadyRecorded, 0)]
    public void Recovery_results_are_explicit_safe_text_and_source_generated_json(ProvisionRecoveryOutcome status, int exit)
    {
        var reply = Reply(status);
        using var bytes = new MemoryStream();
        using (var wire = new CodedOutputStream(bytes, leaveOpen: true))
        { reply.WriteTo(wire); wire.WriteTag(100, WireFormat.WireType.LengthDelimited); wire.WriteString("protected-note-sentinel"); }
        reply = ProvisionRecoveryReply.Parser.ParseFrom(bytes.ToArray());
        using var text = new StringWriter(); using var json = new StringWriter();
        Assert.Equal(exit, new CliTextPresenter(text).PrintProvisionRecovery(reply));
        Assert.Equal(exit, new CliJsonPresenter(json).PrintProvisionRecovery("operation inspect", reply));
        using var document = JsonDocument.Parse(json.ToString());
        Assert.Equal(ProvisionRecoveryPresentation.Outcome(status), document.RootElement.GetProperty("outcome"u8).GetString());
        Assert.DoesNotContain("protected-note-sentinel", text.ToString() + json);
    }

    [Theory]
    [InlineData(2, "secretUnavailable")]
    [InlineData(5, "connectivity")]
    [InlineData(6, "conflict")]
    [InlineData(7, "serverRejected")]
    [InlineData(8, "uncertainAfterDispatch")]
    [InlineData(9, "inputInvalid")]
    [InlineData(10, "inputUnavailable")]
    [InlineData(11, "handlerUnavailable")]
    public void Current_reasons_have_explicit_text_and_json_mapping(int number, string spelling)
    {
        var reply = Reply(ProvisionRecoveryOutcome.Found);
        reply.Inspection.Operation.State = OperationState.Failed;
        reply.Inspection.Operation.Reason = (OperationReason)number;
        using var json = new StringWriter(); using var text = new StringWriter();
        Assert.Equal(0, new CliJsonPresenter(json).PrintProvisionRecovery("operation inspect", reply));
        Assert.Equal(0, new CliTextPresenter(text).PrintProvisionRecovery(reply));
        using var document = JsonDocument.Parse(json.ToString());
        Assert.Equal(spelling, document.RootElement.GetProperty("data")
            .GetProperty("inspection").GetProperty("operation").GetProperty("reason").GetString());
        Assert.Contains("reason: " + spelling, text.ToString());
    }

    [Theory]
    [InlineData("status")]
    [InlineData("preview")]
    [InlineData("state")]
    [InlineData("receipt")]
    [InlineData("reason")]
    public void Unknown_or_incomplete_recovery_wire_results_fail_before_output(string field)
    {
        var reply = Reply(ProvisionRecoveryOutcome.Found);
        switch (field)
        {
            case "status": reply.Status = (ProvisionRecoveryOutcome)999; break;
            case "preview": reply.Inspection = null; break;
            case "state": reply.Inspection.Operation.State = (OperationState)999; break;
            case "receipt": reply.Status = ProvisionRecoveryOutcome.Recorded; reply.Receipt = null; break;
            case "reason": reply = Reply(ProvisionRecoveryOutcome.Recorded); reply.Receipt.Basis = (ProvisionDecisionBasis)999; break;
        }
        using var text = new StringWriter(); using var json = new StringWriter();
        Assert.Throws<InvalidDataException>(() => new CliTextPresenter(text).PrintProvisionRecovery(reply));
        Assert.Throws<InvalidDataException>(() => new CliJsonPresenter(json).PrintProvisionRecovery("operation inspect", reply));
        Assert.Equal("", text.ToString()); Assert.Equal("", json.ToString());
    }

    internal static string ObservationId { get; } = new string('a', 64);

    internal static ProvisionRecoveryReply Reply(ProvisionRecoveryOutcome status)
    {
        var operation = CliOperationTests.Snapshot(OperationStatus.Found, OperationState.NeedsAttention).Operation;
        operation.AttemptId = CanonicalAttempt;
        return new ProvisionRecoveryReply
        {
            Status = status,
            Inspection = status == ProvisionRecoveryOutcome.Found ? new ProvisionRecoveryInspection
            {
                Operation = operation,
                State = ProvisionInspectionState.Exists,
                TargetIdentity = "example_db/123/456",
                AttemptId = CanonicalAttempt,
                ObservationId = ObservationId,
                PermittedDecision = ProvisionDecisionBasis.OperatorAccepted
            } : null,
            Receipt = status is ProvisionRecoveryOutcome.Recorded or ProvisionRecoveryOutcome.AlreadyRecorded ? new ProvisionRecoveryDecisionReceipt
            {
                Key = operation.Key.Clone(),
                DecisionId = "decision-id",
                AttemptId = CanonicalAttempt,
                Basis = ProvisionDecisionBasis.OperatorAccepted,
                TechnicalActor = "host",
                DecidedAtUtc = "2026-10-28T12:00:00Z"
            } : null
        };
    }
}
