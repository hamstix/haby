using System.Security.Cryptography;
using System.Text;

namespace Haby;

internal static class ReplacementConsent
{
    // The graph fingerprint authenticates the whole proposal. Also bind the exact
    // ordered, redacted disclosure bytes so no presenter can approve a truncated set.
    internal static string Bind(string plan, string fingerprint, IEnumerable<(string Format, string Json)> disclosures)
    {
        var scope = new StringBuilder($"haby-replacement-downtime-and-handoffs/v1\n{plan}\n{fingerprint}");
        foreach (var (format, json) in disclosures)
            scope.Append('\n').Append(Hash(format)).Append(':').Append(Hash(json));
        return Hash(scope.ToString());

        static string Hash(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    }
}
