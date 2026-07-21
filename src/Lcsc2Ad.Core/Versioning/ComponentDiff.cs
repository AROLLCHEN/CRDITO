using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Versioning;

public enum ComponentChangeKind
{
    None,
    SupplyOnly,
    MetadataOnly,
    GraphicsChanged,
    FootprintChanged,
    PinMappingChanged,
    BreakingChange
}

public sealed record ComponentChange(ComponentChangeKind Kind, string Field, string Description);

public sealed record ComponentDiffResult(IReadOnlyList<ComponentChange> Changes)
{
    public bool IsIdentical => Changes.Count == 0;
    public bool HasBreakingChange => Changes.Any(change => change.Kind is ComponentChangeKind.BreakingChange or ComponentChangeKind.PinMappingChanged);
    public ComponentChangeKind HighestImpact => Changes.Count == 0
        ? ComponentChangeKind.None
        : Changes.Max(change => change.Kind);
}

public static class ComponentDiffService
{
    public static ComponentDiffResult Compare(ComponentRecord previous, ComponentRecord current)
    {
        ArgumentNullException.ThrowIfNull(previous);
        ArgumentNullException.ThrowIfNull(current);
        var changes = new List<ComponentChange>();

        if (!string.Equals(previous.Source, current.Source, StringComparison.Ordinal) ||
            !string.Equals(previous.SourcePartId, current.SourcePartId, StringComparison.Ordinal))
        {
            changes.Add(new(
                ComponentChangeKind.BreakingChange,
                "Identity",
                $"器件唯一标识从 {previous.Source}/{previous.SourcePartId} 变为 {current.Source}/{current.SourcePartId}。"));
        }

        ComparePinMappings(previous.Symbol, current.Symbol, changes);
        CompareSymbolGraphics(previous.Symbol, current.Symbol, changes);
        CompareFootprint(previous.Footprint, current.Footprint, changes);

        if (!Equals(previous.ThreeDModel, current.ThreeDModel))
        {
            changes.Add(new(ComponentChangeKind.FootprintChanged, "ThreeDModel", "3D 模型引用或内容哈希发生变化。"));
        }

        if (MetadataChanged(previous, current))
        {
            changes.Add(new(ComponentChangeKind.MetadataOnly, "Metadata", "器件描述、参数、链接或分类发生变化。"));
        }

        if (SupplyChanged(previous, current))
        {
            changes.Add(new(ComponentChangeKind.SupplyOnly, "Supply", "库存、价格或供应数据时间发生变化。"));
        }

        return new ComponentDiffResult(changes);
    }

    private static void ComparePinMappings(SymbolModel? previous, SymbolModel? current, ICollection<ComponentChange> changes)
    {
        if (previous is null || current is null)
        {
            if ((previous is null) != (current is null))
            {
                changes.Add(new(ComponentChangeKind.BreakingChange, "Symbol", "原理图符号被添加或移除。"));
            }

            return;
        }

        var previousNumbers = previous.Pins.Select(pin => pin.Number).Order(StringComparer.Ordinal).ToArray();
        var currentNumbers = current.Pins.Select(pin => pin.Number).Order(StringComparer.Ordinal).ToArray();
        if (!previousNumbers.SequenceEqual(currentNumbers, StringComparer.Ordinal))
        {
            changes.Add(new(ComponentChangeKind.BreakingChange, "Symbol.Pins", "原理图引脚编号集合发生变化。"));
            return;
        }

        var previousMappings = previous.Pins
            .OrderBy(pin => pin.Number, StringComparer.Ordinal)
            .Select(pin => (pin.Number, pin.Name, pin.ElectricalType, pin.UnitIndex))
            .ToArray();
        var currentMappings = current.Pins
            .OrderBy(pin => pin.Number, StringComparer.Ordinal)
            .Select(pin => (pin.Number, pin.Name, pin.ElectricalType, pin.UnitIndex))
            .ToArray();
        if (!previousMappings.SequenceEqual(currentMappings))
        {
            changes.Add(new(ComponentChangeKind.PinMappingChanged, "Symbol.PinMapping", "引脚名称、电气类型或多单元归属发生变化。"));
        }
    }

    private static void CompareSymbolGraphics(SymbolModel? previous, SymbolModel? current, ICollection<ComponentChange> changes)
    {
        if (previous is null || current is null)
        {
            return;
        }

        var previousPinGeometry = previous.Pins
            .OrderBy(pin => pin.Number, StringComparer.Ordinal)
            .Select(pin => (pin.Number, pin.ConnectionPoint, pin.LengthUm, pin.Orientation, pin.IsVisible))
            .ToArray();
        var currentPinGeometry = current.Pins
            .OrderBy(pin => pin.Number, StringComparer.Ordinal)
            .Select(pin => (pin.Number, pin.ConnectionPoint, pin.LengthUm, pin.Orientation, pin.IsVisible))
            .ToArray();
        if (!previousPinGeometry.SequenceEqual(currentPinGeometry) ||
            !previous.Lines.SequenceEqual(current.Lines) ||
            !previous.Rectangles.SequenceEqual(current.Rectangles) ||
            previous.BoundingBox != current.BoundingBox ||
            previous.UnitCount != current.UnitCount)
        {
            changes.Add(new(ComponentChangeKind.GraphicsChanged, "Symbol.Graphics", "符号图元、引脚位置、可见性或边界发生变化。"));
        }
    }

    private static void CompareFootprint(FootprintModel? previous, FootprintModel? current, ICollection<ComponentChange> changes)
    {
        if (previous is null || current is null)
        {
            if ((previous is null) != (current is null))
            {
                changes.Add(new(ComponentChangeKind.BreakingChange, "Footprint", "PCB 封装被添加或移除。"));
            }

            return;
        }

        var previousNumbers = previous.Pads.Where(pad => !pad.IsMechanical).Select(pad => pad.Number).Order(StringComparer.Ordinal).ToArray();
        var currentNumbers = current.Pads.Where(pad => !pad.IsMechanical).Select(pad => pad.Number).Order(StringComparer.Ordinal).ToArray();
        if (!previousNumbers.SequenceEqual(currentNumbers, StringComparer.Ordinal))
        {
            changes.Add(new(ComponentChangeKind.BreakingChange, "Footprint.Pads", "电气焊盘编号集合发生变化。"));
        }

        if (!previous.Pads.OrderBy(pad => pad.Number, StringComparer.Ordinal)
                .SequenceEqual(current.Pads.OrderBy(pad => pad.Number, StringComparer.Ordinal)) ||
            !previous.SilkScreen.SequenceEqual(current.SilkScreen) ||
            previous.BoundingBox != current.BoundingBox ||
            previous.Origin != current.Origin)
        {
            changes.Add(new(ComponentChangeKind.FootprintChanged, "Footprint.Graphics", "焊盘几何、孔、丝印、边界或参考点发生变化。"));
        }
    }

    private static bool MetadataChanged(ComponentRecord previous, ComponentRecord current) =>
        !string.Equals(previous.ManufacturerPartNumber, current.ManufacturerPartNumber, StringComparison.Ordinal) ||
        !string.Equals(previous.Manufacturer, current.Manufacturer, StringComparison.Ordinal) ||
        !string.Equals(previous.Name, current.Name, StringComparison.Ordinal) ||
        !string.Equals(previous.Description, current.Description, StringComparison.Ordinal) ||
        !string.Equals(previous.Category, current.Category, StringComparison.Ordinal) ||
        !string.Equals(previous.PackageName, current.PackageName, StringComparison.Ordinal) ||
        !string.Equals(previous.DatasheetUrl, current.DatasheetUrl, StringComparison.Ordinal) ||
        !string.Equals(previous.ProductUrl, current.ProductUrl, StringComparison.Ordinal) ||
        !DictionaryEqual(previous.Parameters, current.Parameters);

    private static bool SupplyChanged(ComponentRecord previous, ComponentRecord current) =>
        previous.Stock != current.Stock ||
        previous.SupplyDataUpdatedAt != current.SupplyDataUpdatedAt ||
        !previous.PriceTiers.SequenceEqual(current.PriceTiers);

    private static bool DictionaryEqual(IReadOnlyDictionary<string, string> first, IReadOnlyDictionary<string, string> second) =>
        first.Count == second.Count && first.All(pair => second.TryGetValue(pair.Key, out var value) && string.Equals(pair.Value, value, StringComparison.Ordinal));
}
