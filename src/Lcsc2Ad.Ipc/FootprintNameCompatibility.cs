using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Lcsc2Ad.Ipc;

internal static class FootprintNameCompatibility
{
    private const string EmbeddedConfigName = "Lcsc2Ad.Ipc.Config.footprint-name-compatibility.json";
    private const string OfficialConfigName = "Lcsc2Ad.Ipc.Config.official-footprint-name-mappings.json";
    private static readonly Lazy<CompatibilityMappings> Mappings = new(LoadMappings);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    internal static string ToAssociationKey(string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(value);
        var source = NormalizeCharacters(value.Trim());
        var mappings = Mappings.Value;
        if (mappings.Exact.TryGetValue(source, out var exact))
        {
            return NormalizeAsciiIdentifier(exact);
        }

        foreach (var (chinese, english) in mappings.Terms)
        {
            source = source.Replace(chinese, english, StringComparison.OrdinalIgnoreCase);
        }

        return NormalizeAsciiIdentifier(source);
    }

    internal static int ExactMappingCount => Mappings.Value.Exact.Count;

    internal static bool RequiresDisambiguation(string value)
    {
        var source = NormalizeCharacters(value.Trim());
        var associationKey = ToAssociationKey(source);
        return Mappings.Value.Conflicts.Contains(source) ||
               associationKey.Contains("SPECIAL-", StringComparison.Ordinal) ||
               associationKey is "THT" or "SMD" or "CONNECTOR" or "SOCKET" or "MODULE";
    }

    private static string NormalizeCharacters(string value) => value
        .Replace('（', '(')
        .Replace('）', ')')
        .Replace('【', '[')
        .Replace('】', ']')
        .Replace('，', ',')
        .Replace('、', ',')
        .Replace('×', 'x')
        .Replace('Φ', 'D')
        .Replace('φ', 'D')
        .Replace("毫米", "mm", StringComparison.Ordinal);

    private static string NormalizeAsciiIdentifier(string value)
    {
        var result = new StringBuilder(value.Length);
        var unknown = new StringBuilder();

        void FlushUnknown()
        {
            if (unknown.Length == 0)
            {
                return;
            }

            AppendSeparator(result);
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(unknown.ToString())))[..8];
            result.Append("SPECIAL-").Append(hash);
            unknown.Clear();
        }

        foreach (var character in value)
        {
            if (character <= 0x7f)
            {
                var hadUnknownText = unknown.Length > 0;
                FlushUnknown();
                if (char.IsAsciiLetterOrDigit(character) || character is '.' or '_')
                {
                    if (hadUnknownText)
                    {
                        AppendSeparator(result);
                    }
                    result.Append(character);
                }
                else if (character == '(')
                {
                    AppendSeparator(result);
                }
                else if (character != ')')
                {
                    AppendSeparator(result);
                }
            }
            else if (!char.IsWhiteSpace(character))
            {
                unknown.Append(character);
            }
            else
            {
                FlushUnknown();
                AppendSeparator(result);
            }
        }

        FlushUnknown();
        var normalized = result.ToString().Trim('-', '_', '.', ' ');
        return normalized.Length == 0 ? "LCSC2AD_Footprint" : normalized;
    }

    private static void AppendSeparator(StringBuilder builder)
    {
        if (builder.Length > 0 && builder[^1] is not '-' and not '_')
        {
            builder.Append('-');
        }
    }

    private static CompatibilityMappings LoadMappings()
    {
        var exact = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var terms = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var conflicts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        LoadEmbedded(exact, terms);
        LoadOfficialMappings(exact, conflicts);

        var overridePaths = new List<string>
        {
            Path.Combine(AppContext.BaseDirectory, "Config", "footprint-name-compatibility.json")
        };
        var configuredPath = Environment.GetEnvironmentVariable("CRDITO_FOOTPRINT_COMPATIBILITY_CONFIG");
        overridePaths.Add(
            string.IsNullOrWhiteSpace(configuredPath)
                ? Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CRDITO",
                "footprint-name-compatibility.json")
                : configuredPath);

        foreach (var overridePath in overridePaths.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            TryMergeOverride(overridePath, exact, terms);
        }

        return new CompatibilityMappings(
            exact,
            terms.OrderByDescending(pair => pair.Key.Length).ToArray(),
            conflicts);
    }

    private static void TryMergeOverride(
        string overridePath,
        IDictionary<string, string> exact,
        IDictionary<string, string> terms)
    {
        if (!File.Exists(overridePath))
        {
            return;
        }

        try
        {
            using var stream = File.OpenRead(overridePath);
            MergeConfig(JsonSerializer.Deserialize<CompatibilityConfig>(stream, JsonOptions), exact, terms);
        }
        catch (IOException)
        {
            // A temporarily unavailable optional override must not block export.
        }
        catch (UnauthorizedAccessException)
        {
            // Keep the verified built-in compatibility table.
        }
        catch (JsonException)
        {
            // Ignore malformed optional overrides and keep built-in mappings.
        }
    }

    private static void LoadEmbedded(
        IDictionary<string, string> exact,
        IDictionary<string, string> terms)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(EmbeddedConfigName)
            ?? throw new InvalidOperationException("缺少封装名称兼容配置资源。");
        MergeConfig(JsonSerializer.Deserialize<CompatibilityConfig>(stream, JsonOptions), exact, terms);
    }

    private static void LoadOfficialMappings(
        IDictionary<string, string> exact,
        ISet<string> conflicts)
    {
        using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream(OfficialConfigName)
            ?? throw new InvalidOperationException("缺少嘉立创官方封装名称映射资源。");
        var config = JsonSerializer.Deserialize<OfficialMappingConfig>(stream, JsonOptions);
        foreach (var pair in config?.Mappings ?? [])
        {
            if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                exact[NormalizeCharacters(pair.Key.Trim())] = pair.Value.Trim();
            }
        }

        foreach (var conflict in config?.Conflicts ?? [])
        {
            if (!string.IsNullOrWhiteSpace(conflict.Chinese))
            {
                conflicts.Add(NormalizeCharacters(conflict.Chinese.Trim()));
            }
        }
    }

    private static void MergeConfig(
        CompatibilityConfig? config,
        IDictionary<string, string> exact,
        IDictionary<string, string> terms)
    {
        if (config is null)
        {
            return;
        }

        foreach (var pair in config.ExactMappings ?? [])
        {
            if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                exact[NormalizeCharacters(pair.Key.Trim())] = pair.Value.Trim();
            }
        }

        foreach (var pair in config.TermMappings ?? [])
        {
            if (!string.IsNullOrWhiteSpace(pair.Key) && !string.IsNullOrWhiteSpace(pair.Value))
            {
                terms[NormalizeCharacters(pair.Key.Trim())] = pair.Value.Trim();
            }
        }
    }

    private sealed record CompatibilityMappings(
        IReadOnlyDictionary<string, string> Exact,
        IReadOnlyList<KeyValuePair<string, string>> Terms,
        IReadOnlySet<string> Conflicts);

    private sealed class CompatibilityConfig
    {
        public int SchemaVersion { get; init; }
        public Dictionary<string, string>? ExactMappings { get; init; }
        public Dictionary<string, string>? TermMappings { get; init; }
    }

    private sealed class OfficialMappingConfig
    {
        public Dictionary<string, string>? Mappings { get; init; }
        public List<OfficialMappingConflict>? Conflicts { get; init; }
    }

    private sealed class OfficialMappingConflict
    {
        public string? Chinese { get; init; }
    }
}
