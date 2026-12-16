namespace Haby.Configuration.Contracts;

public sealed partial class PullDeveloperConfigurationReply : Google.Protobuf.ICustomDiagnosticMessage
{
    public string ToDiagnosticString() => "{\"developerPull\":\"[redacted]\"}";
}

public sealed partial class DeveloperConfigurationDocument : Google.Protobuf.ICustomDiagnosticMessage
{
    public string ToDiagnosticString() => "{\"developerDocument\":\"[redacted]\"}";
}
