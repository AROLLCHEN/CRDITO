namespace Lcsc2Ad.Core.Models;

/// <summary>Resolve one display profile for the whole symbol, including all its pages.</summary>
public static class SchematicDisplayPolicy
{
    public static AltiumSchematicDisplayOptions For(ComponentRecord component, AltiumSchematicDisplayOptions? manual = null)
    {
        var value = SchematicValue.For(component);
        if (manual != null) return manual with { NominalValue = value };
        var scene = component.PreviewScene?.Schematic;
        var pins = scene is { Pins.Count: > 0 }
            ? scene.Pins.Select(p => (p.Designator, p.Name))
            : component.Symbol?.Pins.Select(p => (p.Number, p.Name)) ?? [];
        var reference = scene?.Designator?.Text ?? component.Parameters.GetValueOrDefault("Designator");
        var comment = scene?.Comment?.Text;
        return Decide(reference, value ?? (HasText(comment) ? comment : component.ManufacturerPartNumber),
            scene?.PartCount ?? component.Symbol?.UnitCount ?? 1, pins, scene) with { NominalValue = value };
    }

    public static AltiumSchematicDisplayOptions Decide(string? reference, string? comment, int units,
        IEnumerable<(string Number, string Name)> pins, AltiumSchematicPreviewScene? scene = null)
    {
        var count = 0;
        var numbers = false;
        var names = false;
        foreach (var (number, name) in pins)
        {
            count++;
            var id = number.Trim();
            var label = name.Trim();
            numbers |= HasText(id);
            // Do not treat NC, A/K, +/− or other functional names as decoration.
            if (names) continue;
            names = HasText(label) && !label.Equals(id, StringComparison.OrdinalIgnoreCase)
                && !label.Equals("PIN" + id, StringComparison.OrdinalIgnoreCase)
                && !label.Equals("PIN " + id, StringComparison.OrdinalIgnoreCase);
        }
        var prefix = Prefix(reference);
        // Only suppress numbers for positively identified, unlabelled two-terminal
        // passives. A two-pin header, diode or multi-unit part still needs mapping.
        var simplePassive = units == 1 && count == 2 && !names && prefix is "R" or "C" or "L" or "FB";
        // Small graphical symbols often have no space inside the body for text.
        // Honour the source's hidden names there, not for functional IC pins.
        var graphical = units == 1 && count is 2 or 3 && prefix is "D" or "LED" or "ZD" or "Q" or "TVS"
            && scene is { Pins.Count: > 0, Rectangles.Count: 0 } && scene.Pins.All(p => !p.ShowName);
        return new()
        {
            ShowDesignator = true,
            ShowComment = HasText(comment) && !string.Equals(comment?.Trim(), reference?.Trim(), StringComparison.OrdinalIgnoreCase),
            ShowPinNames = names && !graphical,
            ShowPinNumbers = numbers && !simplePassive
        };
    }

    internal static string Prefix(string? reference) =>
        (reference ?? "").Trim().TrimEnd('?', '0','1','2','3','4','5','6','7','8','9').ToUpperInvariant();

    private static bool HasText(string? value) => value?.Trim() is not (null or "" or "*" or "?" or "~");
}
