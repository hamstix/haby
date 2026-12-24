using System.Numerics;

namespace Haby.Manifest;

internal static class JsonNumberParts
{
    // Call only with a JSON number lexeme already checked by the JSON reader.
    internal static (string Coefficient, BigInteger Exponent) Normalize(string rawText)
    {
        var unsigned = rawText.AsSpan();
        var negative = false;
        if (unsigned[0] == '-')
        {
            negative = true;
            unsigned = unsigned[1..];
        }

        var e = unsigned.IndexOfAny('e', 'E');
        var significand = e < 0 ? unsigned : unsigned[..e];
        var exponent = e < 0 ? BigInteger.Zero : BigInteger.Parse(unsigned[(e + 1)..], System.Globalization.CultureInfo.InvariantCulture);
        var dot = significand.IndexOf('.');
        if (dot >= 0)
            exponent -= significand.Length - dot - 1;

        var digits = significand.ToString().Replace(".", "", StringComparison.Ordinal).TrimStart('0');
        if (digits.Length == 0) return ("0", BigInteger.Zero);

        var significantLength = digits.TrimEnd('0').Length;
        exponent += digits.Length - significantLength;
        return ((negative ? "-" : "") + digits[..significantLength], exponent);
    }
}
