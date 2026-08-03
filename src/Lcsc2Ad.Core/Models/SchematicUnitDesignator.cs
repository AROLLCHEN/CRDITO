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

        var suffix = UnitSuffix(unitIndex);
        // A preview scene can already contain AD's resolved U1A form. Do not
        // append its suffix a second time when refreshing the current page.
        return value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
            ? value
            : value + suffix;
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
