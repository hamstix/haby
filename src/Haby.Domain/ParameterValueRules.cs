using System.Text;

namespace Haby.Domain;

internal static class ParameterValueRules
{
    internal static bool AcceptsString(string value, int? minimum, int? maximum, IReadOnlyList<string>? allowed)
    {
        var length = value.EnumerateRunes().Count();
        return !(length < minimum || length > maximum) &&
            (allowed is null || allowed.Contains(value, StringComparer.Ordinal));
    }

    internal static bool AcceptsNumber(ExactManifestNumber value, bool integer, ExactManifestNumber? minimum,
        ExactManifestNumber? maximum, IEnumerable<ExactManifestNumber>? allowed) =>
        (!integer || value.IsInteger) &&
        (minimum is null || value.CompareTo(minimum) >= 0) &&
        (maximum is null || value.CompareTo(maximum) <= 0) &&
        (allowed is null || allowed.Contains(value));

    internal static bool IsExpression(string source) => Expand(source, null, null, null);

    internal static string? Evaluate(string source, EnvironmentId environment, ApplicationId application)
    {
        var output = new StringBuilder();
        return Expand(source, output, environment.Value, application.Value) ? output.ToString() : null;
    }

    private static bool Expand(string source, StringBuilder? output, string? environment, string? application)
    {
        var remaining = source.AsSpan();
        while (true)
        {
            var open = remaining.IndexOf("{{", StringComparison.Ordinal);
            var close = remaining.IndexOf("}}", StringComparison.Ordinal);
            if (close >= 0 && (open < 0 || close < open)) return false;
            if (open < 0)
            {
                output?.Append(remaining);
                return true;
            }
            if (close < 0) return false;
            var token = remaining[(open + 2)..close].Trim();
            output?.Append(remaining[..open]);
            if (token.SequenceEqual("environment.key")) output?.Append(environment);
            else if (token.SequenceEqual("application.id")) output?.Append(application);
            else return false;
            remaining = remaining[(close + 2)..];
        }
    }
}
