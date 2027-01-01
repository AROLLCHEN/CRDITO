using System.Text.Json;
using Lcsc2Ad.Core.Models;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Eda.Primitives;

namespace Lcsc2Ad.Providers.Models;

/// <summary>Keep native widths, arcs and mask apertures. Coordinates in the
/// EasyEDA Pro footprint are mils, relative to one board-side origin.</summary>
internal static class AltiumBoardGraphics
{
    private static Coord Mil(double value) => Coord.FromMils(value);

    internal static void Apply(PcbComponent board, FootprintModel footprint, string source)
    {
        var index = 0;
        var circles = new Dictionary<(double X, double Y, double Radius),double>();
        CoordPoint Point(double x, double y) => new(Mil(x) - Coord.FromMm(footprint.Origin.X / 1000d),
            Mil(y) - Coord.FromMm(footprint.Origin.Y / 1000d));

        foreach (var line in source.AsSpan().EnumerateLines())
        {
            var row = line.Trim();
            if (row.IsEmpty) continue;
            using var doc = JsonDocument.Parse(row.ToString());
            var a = doc.RootElement;
            if (a.ValueKind != JsonValueKind.Array || a.GetArrayLength() == 0) continue;
            var count = a.GetArrayLength();
            var type = a[0].GetString();
            if (type == "PAD" && count > 14)
            {
                if (index >= board.Pads.Count || board.Pads[index] is not PcbPad pad ||
                    !string.Equals(pad.Designator, ComponentRecordTextNormalizer.Decode(a[5].ToString()).Trim(), StringComparison.Ordinal))
                    throw new InvalidDataException("封装源中的焊盘顺序或编号已变化，请刷新器件。");
                index++;
                if (count > 20 && pad.Layer is 1 or 32)
                {
                    var side = pad.Layer == 32 ? 1 : 0;
                    if (a[17+side].ValueKind == JsonValueKind.Number)
                    {
                        pad.SolderMaskExpansionMode = 2;
                        pad.SolderMaskExpansion = Mil(a[17+side].GetDouble());
                    }
                    if (a[19+side].ValueKind == JsonValueKind.Number)
                    {
                        var expansion = a[19+side].GetDouble();
                        // A large negative offset suppresses a default aperture.
                        // Explicit paste polygons below then define that stencil.
                        pad.PasteMaskExpansionMode = 2;
                        pad.PasteMaskExpansion = Mil(Math.Max(expansion, -Math.Min(
                            pad.SizeTop.X.ToMils(), pad.SizeTop.Y.ToMils()) / 2));
                    }
                }
                continue;
            }
            if (type == "VIA" && count > 8)
            {
                board.AddVia(new PcbVia
                {
                    Location = Point(a[5].GetDouble(), a[6].GetDouble()),
                    HoleSize = Mil(a[7].GetDouble()), Diameter = Mil(a[8].GetDouble()),
                    StartLayer = 1, EndLayer = 32, IsPlated = true
                });
                continue;
            }
            if (type is not ("POLY" or "FILL") || count < (type == "FILL" ? 8 : 7)) continue;
            var layer = a[4].GetInt32() switch
            {
                1 => 1, 2 => 32, 3 => 33, 4 => 34, 5 => 37, 6 => 38, 7 => 35, 8 => 36,
                9 or 48 => 57, 10 => 58, _ => 0
            };
            if (layer == 0) continue;
            var width = a[5].GetDouble();
            var filled = type == "FILL";
            Draw(a[filled ? 7 : 6], layer, width, filled);
        }
        if (footprint.Pads.Skip(index).Any(p => !p.IsMechanical))
            throw new InvalidDataException("封装源缺少电气焊盘，请重新获取。");
        foreach (var p in EasyEdaProParser.SelectTopSilkCircleMarkers(circles.Keys, footprint.Pads))
            Circle(33, p.X, p.Y, p.Radius, circles[p], false);

        void Circle(int layer, double x, double y, double radius, double width, bool fill)
        {
            if (radius <= 0) throw new InvalidDataException("PCB 圆形图元半径无效。");
            board.AddArc(new PcbArc
            {
                Layer = layer, Center = Point(x,y), Radius = Mil(fill ? radius/2 : radius),
                StartAngle = 0, EndAngle = 360, Width = Mil(fill ? radius : width)
            });
        }

        void Draw(JsonElement path, int layer, double width, bool fill)
        {
            if (path.ValueKind != JsonValueKind.Array || path.GetArrayLength() == 0) return;
            if (path[0].ValueKind == JsonValueKind.Array)
            {
                foreach (var part in path.EnumerateArray()) Draw(part, layer, width, fill);
                return;
            }
            if (path[0].ValueKind == JsonValueKind.String && path[0].GetString() == "CIRCLE" && path.GetArrayLength() >= 4)
            {
                var cx = path[1].GetDouble(); var cy = path[2].GetDouble(); var radius = path[3].GetDouble();
                if (layer == 33 && !fill) circles[(cx,cy,radius)] = width;
                else Circle(layer,cx,cy,radius,width,fill);
                return;
            }
            if (path.GetArrayLength() < 2 || path[0].ValueKind != JsonValueKind.Number)
                throw new InvalidDataException("无法识别 PCB 图形轮廓。");
            double x = path[0].GetDouble(), y = path[1].GetDouble();
            List<CoordPoint>? outline = fill ? [Point(x,y)] : null;
            for (int i = 2; i < path.GetArrayLength();)
            {
                var sweep = 0d;
                if (path[i].ValueKind == JsonValueKind.String)
                {
                    var command = path[i++].GetString();
                    if (command == "L") continue;
                    if (command != "ARC" || i == path.GetArrayLength()) throw new InvalidDataException($"未知 PCB 图元 {command}。");
                    sweep = path[i++].GetDouble();
                }
                if (i+1 >= path.GetArrayLength()) throw new InvalidDataException("不完整的 PCB 坐标。");
                var u = path[i++].GetDouble();
                var v = path[i++].GetDouble();
                if (x == u && y == v) continue;
                if (Math.Abs(sweep) < 1e-6)
                {
                    if (outline == null) board.AddTrack(new PcbTrack
                        { Layer = layer, Start = Point(x,y), End = Point(u,v), Width = Mil(width) });
                }
                else
                {
                    if (Math.Abs(sweep) >= 360) throw new InvalidDataException("PCB 圆弧角度无效。");
                    var k = .5 / Math.Tan(sweep * Math.PI / 360);
                    var cx = (x+u)/2 - (v-y)*k;
                    var cy = (y+v)/2 + (u-x)*k;
                    var theta = Math.Atan2(y-cy,x-cx);
                    var radius = Math.Sqrt((x-cx)*(x-cx)+(y-cy)*(y-cy));
                    if (outline == null)
                    {
                        var start = (theta * 180 / Math.PI + Math.Min(0, sweep) + 720) % 360;
                        board.AddArc(new PcbArc { Layer = layer, Center = Point(cx,cy), Radius = Mil(radius),
                            StartAngle = start, EndAngle = (start + Math.Abs(sweep)) % 360, Width = Mil(width) });
                    }
                    else
                    {
                        // Regions carry vertices. Limit chord error to 0.01 mil.
                        var steps = Math.Clamp((int)Math.Ceiling(Math.Abs(sweep) * Math.PI / 180 /
                            (2*Math.Acos(Math.Max(-1,1-.01/radius)))), 1, 4096);
                        for (int n = 1; n < steps; n++)
                        {
                            var (s,c) = Math.SinCos(theta + sweep * Math.PI / 180 * n / steps);
                            outline.Add(Point(cx + radius * c,cy + radius * s));
                        }
                    }
                }
                outline?.Add(Point(u,v));
                x = u; y = v;
            }
            if (outline is { Count: >= 3 })
            {
                if (outline[0] == outline[^1]) outline.RemoveAt(outline.Count-1);
                if (outline.Count < 3) return;
                var region = new PcbRegion { Layer = layer, TotalVertexCount = outline.Count };
                region.SetOutline(outline);
                board.AddRegion(region);
            }
        }
    }
}
