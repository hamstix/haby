using Grpc.Core;

namespace Haby.Cli;

internal sealed partial class CliApplication
{
    // The server's finite gRPC message limit includes protobuf framing.
    public const int MaxEnvelopeBytes = 1024 * 1024 - 1024;
    internal static Task<byte[]> ReadEnvelopeAsync(string path, CancellationToken cancellationToken = default) =>
        ReadInputFileAsync(path, "Manifest exceeds the client size limit.", cancellationToken);

    internal static async Task<byte[]> ReadInputFileAsync(string path, string error, CancellationToken cancellationToken)
    {
        await using var stream = File.OpenRead(path);
        if (stream.Length > MaxEnvelopeBytes) throw new InvalidDataException(error);
        var bytes = new byte[MaxEnvelopeBytes + 1];
        var count = 0;
        while (count < bytes.Length)
        {
            var read = await stream.ReadAsync(bytes.AsMemory(count), cancellationToken);
            if (read == 0) break;
            count += read;
        }
        if (count > MaxEnvelopeBytes) throw new InvalidDataException(error);
        return bytes.AsSpan(0, count).ToArray();
    }

    internal static Uri? ParseEndpoint(string? value, bool allowInsecureHttp = false) =>
        Uri.TryCreate(value, UriKind.Absolute, out var address) &&
        (address.Scheme == Uri.UriSchemeHttps || address.Scheme == Uri.UriSchemeHttp) &&
        address.UserInfo.Length == 0 && address.Query.Length == 0 && address.Fragment.Length == 0 &&
        address.AbsolutePath == "/" &&
        (address.Scheme == Uri.UriSchemeHttps || IPAddressIsLoopback(address.Host) || allowInsecureHttp) ? address : null;

    internal static bool SkipTlsCertificateValidation(string? setting) =>
        string.Equals(setting, "true", StringComparison.OrdinalIgnoreCase);

    internal static HttpClientHandler CreateHttpHandler(bool skipTlsValidation) => new()
    {
        ServerCertificateCustomValidationCallback = skipTlsValidation
            ? HttpClientHandler.DangerousAcceptAnyServerCertificateValidator
            : null
    };

    internal static string SafeError(Exception error) => error is RpcException rpc
        ? $"RPC failed: {rpc.StatusCode}"
        : "Operation failed; check local file, TLS trust and server availability.";

    private static bool IPAddressIsLoopback(string host) => host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
        System.Net.IPAddress.TryParse(host, out var address) && System.Net.IPAddress.IsLoopback(address);

}
