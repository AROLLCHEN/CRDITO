using System.Text.RegularExpressions;

namespace Lcsc2Ad.Core.Diagnostics;

public static partial class SensitiveDataRedactor
{
    private static readonly HashSet<string> SensitiveNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "apikey", "api_key", "api key", "secret", "signature", "token", "cookie", "authorization",
        "authorizationheader", "authorization header", "password", "credentials"
    };

    public static string Redact(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        var redacted = QuerySecretRegex().Replace(value, match => $"{match.Groups[1].Value}=***");
        redacted = JsonSecretRegex().Replace(redacted, match => $"{match.Groups[1].Value}\"***\"");
        return BearerRegex().Replace(redacted, "Bearer ***");
    }

    public static IReadOnlyDictionary<string, object?> RedactProperties(IReadOnlyDictionary<string, object?> properties) =>
        properties.ToDictionary(
            property => property.Key,
            property => IsSensitiveName(property.Key) ? (object?)"***" : RedactValue(property.Value),
            StringComparer.Ordinal);

    private static object? RedactValue(object? value) => value switch
    {
        string text => Redact(text),
        IReadOnlyDictionary<string, object?> dictionary => RedactProperties(dictionary),
        IDictionary<string, object?> dictionary => RedactProperties(
            new Dictionary<string, object?>(dictionary, StringComparer.Ordinal)),
        IEnumerable<object?> values => values.Select(RedactValue).ToArray(),
        _ => value
    };

    private static bool IsSensitiveName(string value)
    {
        var normalized = value.Replace("-", string.Empty, StringComparison.Ordinal).Replace("_", string.Empty, StringComparison.Ordinal);
        return SensitiveNames.Contains(value) || SensitiveNames.Contains(normalized);
    }

    [GeneratedRegex(@"(?i)\b(key|api[_ -]?key|secret|signature|token|cookie|authorization)\s*=\s*([^&\s]+)", RegexOptions.CultureInvariant)]
    private static partial Regex QuerySecretRegex();

    [GeneratedRegex("(?i)(\\\"(?:key|api[_ -]?key|secret|signature|token|cookie|authorization)\\\"\\s*:)\\s*\\\"[^\\\"]*\\\"", RegexOptions.CultureInvariant)]
    private static partial Regex JsonSecretRegex();

    [GeneratedRegex(@"(?i)\bBearer\s+[^\s,;]+", RegexOptions.CultureInvariant)]
    private static partial Regex BearerRegex();
}
