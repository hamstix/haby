namespace Haby.Operator.Contracts;

public sealed partial class CreatePlanRequest : Google.Protobuf.ICustomDiagnosticMessage
{
    public string ToDiagnosticString() => """{"request":"CreatePlanRequest","acquisitions":"[redacted]"}""";
}

public sealed partial class DirectPlanAcquisitions : Google.Protobuf.ICustomDiagnosticMessage
{
    public string ToDiagnosticString() => """{"acquisitions":"[redacted]"}""";
}

public sealed partial class PlanProtectedInput : Google.Protobuf.ICustomDiagnosticMessage
{
    public string ToDiagnosticString() => """{"protectedInput":"[redacted]"}""";
}
