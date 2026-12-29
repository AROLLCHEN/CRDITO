namespace Lcsc2Ad.Core.Models;

/// <summary>
/// Produces the designator shown for the currently selected unit of a multi-part
/// schematic symbol. Altium keeps the base designator on the component and
/// displays the unit suffix (A, B, ...) per current Part ID.
/// </summary>
public static class SchematicUnitDesignator
{
    public static string ForCurrentUnit(string? designator, int unitIndex, int partCount)
    {
        if (unitIndex < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(unitIndex));
        }

        if (partCount < 1)
        {
            throw new ArgumentOutOfRangeException(nameof(partCount));
        }

        var value = string.IsNullOrWhiteSpace(designator) ? "U?" : designator.Trim();
        if (partCount == 1)
        {
            return value;
        }

        // Capture can supply just the prefix (IC); a preview can already carry
        // a resolved page (U1A or U?A). Always replace, never stack, page suffixes.
        var end = value.Length;
        while (end > 0 && char.IsAsciiLetter(value[end - 1])) end--;
        if (end == 0) value += "?";
        else if (value[end - 1] == '?' || char.IsAsciiDigit(value[end - 1])) value = value[..end];
        return value + UnitSuffix(unitIndex);
    }

    private static string UnitSuffix(int unitIndex)
    {
        var suffix = string.Empty;
        do
        {
            unitIndex--;
            suffix = (char)('A' + unitIndex % 26) + suffix;
            unitIndex /= 26;
        }
        while (unitIndex > 0);

        return suffix;
    }
}
