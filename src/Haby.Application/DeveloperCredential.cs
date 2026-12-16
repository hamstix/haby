using System.Security.Cryptography;

namespace Haby.Application;

internal static class DeveloperCredential
{
    private const string Prefix = "haby_developer_v1.";
    internal static string Create(Guid id)
    {
        var bytes = RandomNumberGenerator.GetBytes(32);
        try { return Prefix + id.ToString("N") + "." + Convert.ToHexStringLower(bytes); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal static bool TryIdentify(string value, out Guid id)
    {
        id = default;
        return value.Length == Prefix.Length + 97 && value.StartsWith(Prefix, StringComparison.Ordinal) &&
            value[Prefix.Length + 32] == '.' && value.AsSpan(Prefix.Length + 33).IndexOfAnyExcept("0123456789abcdef") < 0 &&
            Guid.TryParseExact(value.AsSpan(Prefix.Length, 32), "N", out id) && id != Guid.Empty;
    }
}
