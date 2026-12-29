namespace Lcsc2Ad.Core.Models;

/// <summary>
/// Controls which text fields are visible by default in generated Altium SchLib symbols.
/// </summary>
public sealed record AltiumSchematicDisplayOptions
{
    public const string ProfileParameter = "LCSC2AD Schematic Display";
    public bool ShowDesignator { get; init; } = true;
    public bool ShowComment { get; init; }
    public bool ShowPinNames { get; init; } = true;
    public bool ShowPinNumbers { get; init; } = true;
    // A value belongs to a single part, not the persisted global preferences.
    [System.Text.Json.Serialization.JsonIgnore]
    public string? NominalValue { get; init; }

    public string ToProfileKey() => string.Concat(
        "designator=", ShowDesignator ? "1" : "0",
        ";comment=", ShowComment ? "1" : "0",
        ";pinNames=", ShowPinNames ? "1" : "0",
        ";pinNumbers=", ShowPinNumbers ? "1" : "0",
        NominalValue == null ? "" : ";value=" + NominalValue);

    public static AltiumSchematicDisplayOptions? FromComponent(ComponentRecord component)
    {
        if (!component.Parameters.TryGetValue(ProfileParameter, out var profile) || string.IsNullOrEmpty(profile)) return null;
        var valueStart = profile.IndexOf(";value=", StringComparison.Ordinal);
        var display = new AltiumSchematicDisplayOptions
        {
            ShowDesignator = profile.Contains("designator=1", StringComparison.Ordinal),
            ShowComment = profile.Contains("comment=1", StringComparison.Ordinal),
            ShowPinNames = profile.Contains("pinNames=1", StringComparison.Ordinal),
            ShowPinNumbers = profile.Contains("pinNumbers=1", StringComparison.Ordinal),
            NominalValue = valueStart < 0 ? null : profile[(valueStart + 7)..]
        };
        return display.ToProfileKey() == profile ? display : null;
    }
}
