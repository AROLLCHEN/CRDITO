using System.Text.Json.Nodes;

namespace Lcsc2Ad.Providers.Models;

/// <summary>Expand only confirmed IC outlines. Source and other gates stay untouched.</summary>
public static class SymbolBodyWidth
{
    public static string Apply(string source, IReadOnlyDictionary<int,int> steps)
    {
        if (steps.Count == 0) return source;
        var lines = source.Split('\n');
        var part = 0;
        var rows = new List<JsonArray>();
        foreach (var line in lines)
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var row = JsonNode.Parse(line)?.AsArray() ?? throw new InvalidDataException("符号图元无法读取。");
            if (Type(row) == "PART") part++;
            rows.Add(row);
        }
        if (steps.Any(s => s.Key < 1 || s.Key > part || s.Value is < 0 or > 40))
            throw new InvalidDataException("图页或宽度超出范围。");
        foreach (var (unit, count) in steps)
        {
            if (count == 0) continue;
            var page = rows.Where(r => Type(r) == "PART").ElementAt(unit - 1);
            var body = rows.Skip(rows.IndexOf(page)+1).TakeWhile(r=>Type(r)!="PART").ToArray();
            Expand(page, body, count * 10);
        }
        return string.Join("\n", rows.Select(row=>row.ToJsonString()));
    }

    private static string Type(JsonArray row) => row[0]?.ToString().ToUpperInvariant() ?? "";
    private static double Number(JsonArray row, int i) => row.Count > i && row[i] is JsonValue n &&
        n.TryGetValue<double>(out var v) && double.IsFinite(v) ? v :
            throw new InvalidDataException("当前图页包含不支持的坐标。");

    private static void Expand(JsonArray page, JsonArray[] body, int offset)
    {
        var boxes = body.Where(row => Type(row) == "RECT").ToArray();
        var pins = body.Where(row => Type(row) == "PIN").ToArray();
        if (boxes.Length != 1 || pins.Length < 3 || body.Any(r => Type(r) is not
            ("RECT" or "PIN" or "ATTR" or "TEXT" or "FONTSTYLE" or "LINESTYLE")))
            throw new InvalidDataException("仅支持单一矩形主体的多引脚符号，其他图形保留原样。");
        var box = boxes[0];
        var x1 = Number(box,2);
        var x2 = Number(box,4);
        var left = Math.Min(x1,x2);
        var right = Math.Max(x1,x2);
        var top = Math.Max(Number(box,3), Number(box,5));
        var bottom = Math.Min(Number(box,3), Number(box,5));
        if (right <= left || top <= bottom) throw new InvalidDataException("未识别到有效外框。");
        var moved = new Dictionary<string,double>();
        foreach (var pin in pins)
        {
            var x = Number(pin,4);
            var y = Number(pin,5);
            var length = Number(pin,6);
            var rotation = (Number(pin,7) % 360 + 360) % 360;
            // Keep the pin length, number, and electrical end on the same source grid.
            if (rotation is 90 or 270 && x >= left && x <= right &&
                Math.Abs(rotation == 90 ? y + length - bottom : y - length - top) < 0.01) continue;
            var shift = rotation switch
            {
                0 when Math.Abs(x+length-left)<0.01 => -offset,
                180 when Math.Abs(x-length-right)<0.01 => offset,
                _ => throw new InvalidDataException("引脚与矩形边界不一致，为避免错位已保留原始尺寸。")
            };
            if (y < bottom || y > top || pin[1] is not { } id || !moved.TryAdd(id.ToString(),shift))
                throw new InvalidDataException("引脚位置或标识异常。");
            pin[4] = x + shift;
        }
        if (moved.Count == 0) throw new InvalidDataException("当前图页没有可横向调整的引脚。");
        foreach (var attr in body.Where(row=>Type(row)=="ATTR" && row.Count>7 && row[7]!=null))
            if (moved.TryGetValue(attr[2]?.ToString() ?? "", out var shift)) attr[7]=Number(attr,7)+shift;
        box[2] = x1 == left ? left-offset : right+offset;
        box[4] = x2 == left ? left-offset : right+offset;
        if (page.Count > 2 && page[2]?["BBOX"] is JsonArray { Count: >= 4 } bounds)
        {
            bounds[0] = Number(bounds,0) - offset;
            bounds[2] = Number(bounds,2) + offset;
        }
    }
}
