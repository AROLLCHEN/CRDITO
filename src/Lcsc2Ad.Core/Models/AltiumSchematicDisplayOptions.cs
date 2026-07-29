namespace Lcsc2Ad.Core.Models;

/// <summary>
/// Controls which text fields are visible by default in generated Altium SchLib symbols.
/// </summary>
public sealed record AltiumSchematicDisplayOptions
{
    public bool ShowDesignator { get; init; } = true;
    public bool ShowComment { get; init; }
    public bool ShowPinNames { get; init; } = true;
    public bool ShowPinNumbers { get; init; } = true;

    public string ToProfileKey() => string.Concat(
        "designator=", ShowDesignator ? "1" : "0",
        ";comment=", ShowComment ? "1" : "0",
        ";pinNames=", ShowPinNames ? "1" : "0",
        ";pinNumbers=", ShowPinNumbers ? "1" : "0");
}
