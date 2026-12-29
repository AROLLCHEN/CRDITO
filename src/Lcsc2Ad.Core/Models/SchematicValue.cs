using System.Globalization;
using System.Text.RegularExpressions;

namespace Lcsc2Ad.Core.Models;

/// <summary>Use a part's nominal electrical value, never its package code or an unrelated rating.</summary>
public static partial class SchematicValue
{
    public static string? For(ComponentRecord part) => Find(
        part.PreviewScene?.Schematic?.Designator?.Text ?? part.Parameters.GetValueOrDefault("Designator"),
        part.Parameters, part.SearchAttributes, part.Description);

    public static string? Find(string? reference, IReadOnlyDictionary<string, string> properties,
        IReadOnlyDictionary<string, string>? attributes = null, string? description = null)
    {
        var prefix = SchematicDisplayPolicy.Prefix(reference);
        var (unit, keys) = prefix switch
        {
            "R" or "RN" or "RP" or "VR" or "RT" => ("Ω", new[] { "阻值", "电阻值", "Resistance", "Resistance (Ohms)" }),
            "C" or "CP" or "EC" or "CA" => ("F", new[] { "容值", "电容值", "Capacitance" }),
            "L" or "FB" => ("H", new[] { "电感值", "感值", "Inductance" }),
            "Y" or "X" or "XTAL" => ("Hz", new[] { "标称频率", "频率", "Frequency" }),
            "F" or "FU" => ("A", new[] { "保持电流", "保持电流(Ih)", "Current - Hold (Ih) (Max)", "额定电流", "Current Rating" }),
            "D" or "ZD" => ("V", new[] { "稳压值(标称值)", "稳压值", "Voltage - Zener (Nom) (Vz)" }),
            _ => ("", Array.Empty<string>())
        };
        if (unit.Length == 0) return null;
        string? Get(string key) => properties.GetValueOrDefault(key) ?? attributes?.GetValueOrDefault(key);
        if (prefix is "FB" or "L")
        {
            foreach (var key in new[] { "阻抗@频率", "Impedance @ Frequency", "阻抗值@频率", "Part Value", "Comment", "Value" })
            {
                var pair = Get(key)?.Split('@', '＠');
                if (pair is { Length: 2 } && Format(pair[0], "Ω") is { } z && Format(pair[1], "Hz") is { } f)
                    return $"{z} @ {f}";
            }
            // A freshly generated Capture symbol may only contain the short catalogue description.
            var detail = description ?? Get("Description") ?? Get("描述");
            if (detail is { Length: <= 128 } && BeadDescription().Match(detail) is { Success: true } match &&
                Format(match.Groups[1].Value, "Ω") is { } impedance && Format(match.Groups[2].Value, "Hz") is { } frequency)
                return $"{impedance} @ {frequency}";
            if (prefix == "FB") unit = "Ω";
        }
        foreach (var key in keys)
            if (Format(Get(key), unit) is { } text) return text;
        // A diode's voltage rating is not necessarily its Zener voltage.
        if (prefix == "D") return null;
        foreach (var key in new[] { "Value", "标称值", "Nominal Value", "Part Value", "Comment" })
            if (Format(Get(key), unit) is { } text) return text;
        if (prefix is not ("R" or "C" or "L")) return null;
        // Capture XML can have only a description. Accept one unambiguous
        // value of the expected dimension, e.g. "10KΩ (1002) ±1%".
        var source = description ?? Get("Description") ?? Get("描述");
        if (string.IsNullOrWhiteSpace(source) || source.Length > 512) return null;
        var matches = ScalarToken().Matches(source).Select(m => Format(m.Value, unit))
            .OfType<string>().Distinct().Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static string? Format(string? raw, string expected)
    {
        if (string.IsNullOrWhiteSpace(raw) || raw.Length > 42) return null;
        var value = raw.Trim().Replace("ohms", "Ω", StringComparison.OrdinalIgnoreCase)
            .Replace("ohm", "Ω", StringComparison.OrdinalIgnoreCase).Replace('Ω','Ω');
        if (!char.IsAsciiDigit(value[0]) || !SpecificationRange.TryScalar(value, out var unit, out var number) ||
            !SpecificationRange.Options(expected).Contains(unit)) return null;
        var magnitude = number / SpecificationRange.Factor(unit);
        return magnitude.ToString("0.############################", CultureInfo.InvariantCulture) + " " + unit;
    }

    [GeneratedRegex(@"(?<![\w.±])\d+(?:\.\d+)?\s*[pnuµμmkKMG]?(?:Ω|Ω|F|H)(?![a-zA-Z])")]
    private static partial Regex ScalarToken();

    [GeneratedRegex(@"^\s*(\d+(?:\.\d+)?\s*[kK]?[ΩΩ])\s*(?:±\d+(?:\.\d+)?%|[@＠])\s*(\d+(?:\.\d+)?\s*[kMG]?Hz)\s*$")]
    private static partial Regex BeadDescription();
}
