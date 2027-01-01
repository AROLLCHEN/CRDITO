using System.Text.Json;
using Lcsc2Ad.Core.Models;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Eda.Primitives;

namespace Lcsc2Ad.Providers.Models;

/// <summary>Project the same native primitives into the preview and SchLib.
/// Some display fields in EasyEDA Pro are not part of the neutral symbol.</summary>
internal static class AltiumSourceProjection
{
    private const int Ink = 0x82381A;
    private static Coord Raw(double units) => Coord.FromRaw(checked((int)Math.Round(units * 100_000)));
    private static CoordPoint At(JsonElement row) => new(Raw(row[2].GetDouble()), Raw(row[3].GetDouble()));

    internal static SchComponent BuildSymbol(SymbolModel symbol, string? source, string name, string description,
        AltiumSchematicDisplayOptions? display = null, string? reference = null)
    {
        var sch = AltiumLibraryExporter.BuildSymbol(symbol, name, description, display);
        int unit = 0, pinIndex = 0;
        var pins = new Dictionary<string,SchPin>(StringComparer.Ordinal);
        foreach (var line in (source ?? "").AsSpan().EnumerateLines())
        {
            var text = line.Trim();
            if (text.IsEmpty) continue;
            using var doc = JsonDocument.Parse(text.ToString());
            var row = doc.RootElement;
            if (row.ValueKind != JsonValueKind.Array || row.GetArrayLength() == 0) continue;
            var length = row.GetArrayLength();
            switch (row[0].GetString())
            {
                case "PART":
                    unit++;
                    pins.Clear();
                    break;
                case "PIN" when length >= 8 && pinIndex < sch.Pins.Count:
                    pins[row[1].ToString()] = (SchPin)sch.Pins[pinIndex++];
                    break;
                case "ATTR" when length >= 5:
                    var key = row[3].ToString();
                    if (key == "Designator" && row[4].ToString().Trim() is { Length: > 0 } designator)
                        reference = designator;
                    if (display == null && length > 6 && pins.TryGetValue(row[2].ToString(), out var pin))
                    {
                        if (key == "NAME") pin.ShowName = row[6].ValueKind != JsonValueKind.False;
                        if (key == "NUMBER") pin.ShowDesignator = row[6].ValueKind != JsonValueKind.False;
                    }
                    break;
                case "TEXT" when length >= 6:
                    sch.AddLabel(new SchLabel
                    {
                        OwnerPartId = Math.Max(1,unit), Location = At(row), FontId = 1, Color = Ink,
                        Rotation = row[4].GetDouble(), Text = row[5].ToString()
                    });
                    break;
                case "CIRCLE" when length >= 5:
                    var radius = Raw(row[4].GetDouble());
                    sch.AddEllipse(new SchEllipse
                    {
                        OwnerPartId = Math.Max(1,unit), Center = At(row), RadiusX = radius, RadiusY = radius,
                        LineWidth = 1, Color = Ink
                    });
                    break;
            }
        }
        sch.DesignatorPrefix = string.IsNullOrWhiteSpace(reference) ? "U?" : reference.Trim().TrimEnd('?') + "?";
        return sch;
    }

    private static CoordPoint Field(SymbolModel model, bool above)
    {
        var box = model.BoundingBox;
        return new(Coord.FromMm(box.MinimumX / 1000d),
            Coord.FromMm((above ? box.MaximumY + 1270 : box.MinimumY - 3810) / 1000d));
    }

    internal static AltiumPreviewScene Preview(string name, string symbolSource, string footprintSource)
    {
        var symbol = EasyEdaProParser.ParseSymbol(symbolSource);
        var footprint = EasyEdaProParser.ParseFootprint(footprintSource);
        var sch = BuildSymbol(symbol, symbolSource, name, "");
        var board = AltiumLibraryExporter.BuildFootprint(footprint, name, "", footprintSource);
        var scene = LibrarySymbolReader.Altium(sch);
        AltiumPreviewText Text(string text, bool above)
        {
            var location = Field(symbol, above);
            return new() { Text = text, Location = new(location.X.ToRaw(), location.Y.ToRaw()), ColorBgr = Ink };
        }
        return new()
        {
            SchemaVersion = 1, CoordinateSystem = "altium-raw-y-up",
            Schematic = scene with
            {
                Designator = Text(sch.DesignatorPrefix!, true), Comment = Text(name, false),
                Labels = scene.Labels.Zip(sch.Labels.Cast<SchLabel>(), (label, native) => label with
                {
                    Orientation = (byte)((int)Math.Round(native.Rotation / 90) & 3)
                }).ToArray()
            },
            Footprint = NativeLibrary.ReadBoard(board)
        };
    }

    internal static SchComponent LinkedSymbol(ComponentRecord source, string? rows, string name, string? pattern,
        string file, AltiumSchematicDisplayOptions display)
    {
        var symbol = source.Symbol!;
        var sch = BuildSymbol(symbol, rows, name, source.Description ?? source.Name, display,
            source.PreviewScene?.Schematic?.Designator?.Text ?? source.Parameters.GetValueOrDefault("Designator"));
        sch.DesignItemId = name;
        var attributes = AltiumComponentMetadata.BuildParameters(source, display: display);
        sch.Comment = attributes["Comment"];
        void AddField(string key, string value, bool visible, bool above = false)
        {
            sch.AddParameter(new SchParameter
            {
                Name = key, Value = value, IsVisible = visible, HideName = true, OwnerPartId = -1, FontId = 1,
                Color = Ink, Location = Field(symbol, above)
            });
        }
        AddField("Designator", sch.DesignatorPrefix!, display.ShowDesignator, true);
        foreach (var (key,value) in attributes)
        {
            if (key.Equals("Designator", StringComparison.OrdinalIgnoreCase) || string.IsNullOrWhiteSpace(value)) continue;
            AddField(key, value, key == "Comment" && display.ShowComment);
        }
        if (pattern == null) return sch;
        // In OriginalCircuit 2.0 the public collection is a read-only view of a
        // List<SchImplementation>. Verify the backing contract before use.
        if (sch.Implementations is not ICollection<SchImplementation> { IsReadOnly: false } implementations)
            throw new InvalidOperationException("当前 AD 写库组件不支持添加封装关联。");
        implementations.Add(new SchImplementation
        {
            ModelName = pattern, ModelType = "PCBLIB", IsCurrent = true, OwnerPartId = -1,
            DataFileKinds = ["PCBLib"], DataFileEntities = [file]
        });
        return sch;
    }
}
