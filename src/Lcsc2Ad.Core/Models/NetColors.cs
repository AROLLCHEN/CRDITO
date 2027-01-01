using System.Globalization;
using System.Text.RegularExpressions;

namespace Lcsc2Ad.Core.Models;

public enum NetScope { Board, Page, Design }
public enum NetGroup { Power, Ground, Clock, Reset, Positive, Negative, Data, Other }
public readonly record struct NetInk(int Index, int Rgb)
{
    public string Hex => $"#{Rgb:X6}";
    public int R => (Rgb >> 16) & 255;
    public int G => (Rgb >> 8) & 255;
    public int B => Rgb & 255;
}

public sealed record ColorNet(int Key, string Name, int Color, int Segments)
{
    public NetGroup Group { get; } = NetColorRules.Classify(Name);
}

public sealed record BoardLayer(int Key, string Path, int Color)
{
    public string Name => Path[(Path.IndexOf('/') + 1)..];
    public string Family => Path[..Path.IndexOf('/')];
    public string Label => Family switch
    {
        "ETCH" => "走线", "PIN" => "焊盘", "VIA CLASS" => "过孔", "PLAN" => "平面", _ => Family
    };
}

// Style targets are RGB references. Resolve them against the drawing's own palette;
// never rewrite a palette entry shared by other layers or existing net colors.
public sealed record BoardColorStyle(string Name, int Top, int Bottom, int Via, int[] Inner, int? Pad = null)
{
    public static IReadOnlyList<BoardColorStyle> Styles { get; } =
    [
        new("弱化板层 · 突出网络", 0x8A7970, 0x4C7397, 0x9B9B9B, [0x57796D,0x806689,0x877F52,0x607787]),
        new("嘉立创 · 红蓝", 0xFF0000, 0x0000FF, 0xC0C0C0, [0x999966,0x008000,0x00FF00,0xBC8E00,0x70DBFA,0x00CC66]),
        new("Altium · 经典", 0xFF3030, 0x335AFF, 0xA0A0A0, [0xB59042,0x55B062,0xA445B8,0x50BBC0], 0xB49D6D),
        new("KiCad · 柔和", 0xC83434, 0x4D7FC4, 0xA9A9A9, [0x7FC87F,0xCEC54A,0xD791C9,0x71C9D1]),
        new("PADS · 对比", 0x18D570, 0xFF5252, 0xFFDD42, [0x007CC9,0xCC55FF,0xFF9533,0x40CCCC]),
        new("Allegro · 明亮", 0xF2C811, 0x00BBD4, 0xE393F5, [0xFF6666,0x5DCE75,0xA77AFF,0xF18E39])
    ];

    public IReadOnlyDictionary<int,int> Match(IReadOnlyList<BoardLayer> layers, IReadOnlyList<NetInk> palette)
    {
        var stack = layers.Where(layer => layer.Family == "ETCH").Select(layer => layer.Name).ToArray();
        var byName = new Dictionary<string,int>(StringComparer.Ordinal);
        for (var i = 0; i < stack.Length; i++)
            byName[stack[i]] = i == 0 ? Top : i == stack.Length-1 ? Bottom : Inner[(i-1) % Inner.Length];
        return layers.ToDictionary(layer => layer.Key, layer => NetColorRules.Nearest(palette, layer.Family switch
        {
            "VIA CLASS" => Via,
            "PIN" when Pad.HasValue && (layer.Name == stack[0] || layer.Name == stack[^1]) => Pad.Value,
            _ => byName[layer.Name]
        }).Index);
    }
}

public sealed record NetColorPlan(string Name, IReadOnlyList<int> Colors)
{
    public NetInk[] Match(IReadOnlyList<NetInk> palette) =>
        Colors.Select(rgb => NetColorRules.Nearest(palette, rgb)).ToArray();
}

public static partial class NetColorRules
{
    // Capture 17.4 ColorT: COLOR1..COLOR47. 48 is the object's default, not RGB white.
    public static IReadOnlyList<NetInk> CapturePalette { get; } = Array.AsReadOnly(new int[]
    {
        0xFFFF80,0x80FF80,0x00FF80,0x80FFFF,0x0080FF,0xFF80C0,0xFF80FF,0xFF0000,
        0xFFFF00,0x80FF00,0x00FF40,0x00FFFF,0x0080C0,0x8080C0,0xFF00FF,0x804040,
        0xFF8040,0x00FF00,0x008080,0x004080,0x8080FF,0x800040,0xFF0080,0x800000,
        0xFF8000,0x008000,0x008040,0x0000FF,0x0000A0,0x800080,0x8000FF,0x400000,
        0x804000,0x004000,0x004040,0x000080,0x000040,0x400040,0x400080,0x000000,
        0x808000,0x808040,0x808080,0x408080,0xC0C0C0,0x400040,0xFFFFFF
    }.Select((rgb,i) => new NetInk(i+1,rgb)).ToArray());

    public static IReadOnlyList<NetColorPlan> Plans { get; } =
    [
        new("常规信号", [0xFF0000,0x008000,0x8000FF,0xFF8000,0x0080FF,0xFF0080,0x008080]),
        new("深色板图", [0xFF8040,0x80FF80,0xFF80FF,0xFFFF00,0x00FFFF,0xFF80C0,0x8080FF]),
        new("浅色图纸", [0x800000,0x004000,0x800080,0x804000,0x0000A0,0x800040,0x008080])
    ];

    [GeneratedRegex(@"^(?:[ADPS]?GND\d*|[AD]?VSS\w*|GROUND|0V)$")]
    private static partial Regex Ground();
    [GeneratedRegex(@"^(?:[ADP]?V(?:DD|CC)\w*|V(?:IN|OUT|BAT[T]?|BUS|REF|CCIO)\d*|[+-]?[PM]?\d+(?:[.]\d+)?V\d*)$")]
    private static partial Regex Rail();
    [GeneratedRegex(@"^(?:[A-Z]*CLK\d*|[A-Z]*CLOCK\d*|XTAL\d*|OSC\d*)$")]
    private static partial Regex Clock();
    [GeneratedRegex(@"^(?:[A-Z]*(?:RST|RESET)\d*|POR)$")]
    private static partial Regex Reset();
    [GeneratedRegex(@"^(?:SDA|SCL|MOSI|MISO|RXD?|TXD?|DATA|D|SCK|CAN[HL]|UART|I2C|SPI)\d*(?:\[\d+\])?$")]
    private static partial Regex Data();

    public static NetGroup Classify(string name)
    {
        var leaf = name.Trim().ToUpperInvariant();
        leaf = leaf[(leaf.LastIndexOf('/')+1)..].TrimEnd('#','~');
        var words = leaf.Split('_',StringSplitOptions.RemoveEmptyEntries);
        if (leaf == "0" || words.Any(Ground().IsMatch)) return NetGroup.Ground;
        if (words.Any(Reset().IsMatch)) return NetGroup.Reset;
        if (words.Any(Rail().IsMatch) || leaf is "V+" or "V-") return NetGroup.Power;
        if (leaf.EndsWith('+') || leaf.EndsWith("_P",StringComparison.Ordinal) ||
            leaf is "USB_DP" or "USB_DP0") return NetGroup.Positive;
        if (leaf.EndsWith('-') || leaf is "USB_DM" or "USB_DM0" ||
            leaf.EndsWith("_N",StringComparison.Ordinal) && !words.Any(w => w is "CS" or "EN" or "INT" or "OE"))
            return NetGroup.Negative;
        if (words.Any(Clock().IsMatch)) return NetGroup.Clock;
        if (words.Any(Data().IsMatch)) return NetGroup.Data;
        return NetGroup.Other;
    }

    public static bool TryRgb(string text, out int rgb)
    {
        var code = text.Trim();
        if (code.StartsWith('#')) code = code[1..];
        rgb = 0;
        return code.Length == 6 && int.TryParse(code, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out rgb);
    }

    // Rank once per editor palette. Each prefix is also usable for a smaller selection.
    public static NetInk[] DistinctColors(IReadOnlyList<NetInk> palette, bool darkCanvas,
        IEnumerable<NetInk>? avoidLayers = null, int? background = null)
    {
        var backgroundLuma = background is int rgb ? new Candidate(new NetInk(0, rgb), 0).Luminance
            : darkCanvas ? 0.0 : 1.0;
        var excluded = (avoidLayers ?? []).DistinctBy(c => c.Rgb)
            .Select(c => new Candidate(c, backgroundLuma)).ToArray();
        var options = palette.Where(c => c.Index > 0).OrderBy(c => c.Index).DistinctBy(c => c.Rgb)
            .Select(c => new Candidate(c, backgroundLuma)).Where(c => c.Contrast >= 1.5 && c.Avoid(excluded)).ToList();
        var result = new NetInk[options.Count];
        for (var i = 0; i < result.Length; i++)
        {
            var pick = options.MaxBy(c => c.Score)!;
            result[i] = pick.Ink;
            options.Remove(pick);
            foreach (var next in options)
                next.SeparateFrom(pick);
        }
        return result;
    }

    private sealed class Candidate
    {
        public NetInk Ink { get; }
        public double Contrast { get; }
        public double Luminance { get; }
        private readonly double _lightness, _a, _b, _hueA, _hueB, _weight;
        private double _nearest = 1;
        private double _nearestHue = 1;
        // Also penalize similar hues even when the brightness difference is large.
        public double Score => _nearest * _weight * (0.2 + 0.8 * Math.Min(1, _nearestHue / 0.20));

        public Candidate(NetInk ink, double backgroundLuma)
        {
            Ink = ink;
            static double Linear(int channel)
            {
                var c = channel / 255.0;
                return c <= 0.04045 ? c / 12.92 : Math.Pow((c + 0.055) / 1.055, 2.4);
            }
            var r = Linear(ink.R);
            var g = Linear(ink.G);
            var b = Linear(ink.B);
            var y = 0.2126*r + 0.7152*g + 0.0722*b;
            Luminance = y;
            Contrast = (Math.Max(y, backgroundLuma) + 0.05)/(Math.Min(y, backgroundLuma) + 0.05);

            // Linear sRGB -> OKLab. Prefer saturated, legible colors over neutral or faint ones.
            var l = Math.Cbrt(0.4122214708*r + 0.5363325363*g + 0.0514459929*b);
            var m = Math.Cbrt(0.2119034982*r + 0.6806995451*g + 0.1073969566*b);
            var s = Math.Cbrt(0.0883024619*r + 0.2817188376*g + 0.6299787005*b);
            _lightness = 0.2104542553*l + 0.7936177850*m - 0.0040720468*s;
            _a = 1.9779984951*l - 2.4285922050*m + 0.4505937099*s;
            _b = 0.0259040371*l + 0.7827717662*m - 0.8086757660*s;
            var chroma = Math.Sqrt(_a*_a + _b*_b);
            // Spread hues before using lighter and darker variants of the same color.
            _hueA = _a / Math.Max(chroma, 0.10);
            _hueB = _b / Math.Max(chroma, 0.10);
            var intensity = Math.Max(ink.R, Math.Max(ink.G, ink.B));
            _weight = (0.36 + 0.64 * Math.Min(1, chroma/0.20)) * Math.Min(1, Math.Pow(Contrast/4.5, 2))
                * Math.Min(1, intensity / 128.0);
        }

        public bool Avoid(Candidate[] layers)
        {
            foreach (var layer in layers)
            {
                var dl = _lightness - layer._lightness;
                var da = _a - layer._a;
                var db = _b - layer._b;
                if (dl*dl + da*da + db*db < 0.12*0.12) return false;
                SeparateFrom(layer);
            }
            return true;
        }

        public void SeparateFrom(Candidate other)
        {
            var dl = _lightness - other._lightness;
            var da = _a - other._a;
            var db = _b - other._b;
            var ha = _hueA - other._hueA;
            var hb = _hueB - other._hueB;
            var hue = ha*ha + hb*hb;
            _nearestHue = Math.Min(_nearestHue, hue);
            _nearest = Math.Min(_nearest, 0.55*dl*dl + da*da + db*db + 0.016*hue);
        }
    }

    public static NetInk Nearest(IReadOnlyList<NetInk> palette, int rgb)
    {
        var target = new NetInk(0, rgb);
        return palette.MinBy(c => 2 * Square(c.R-target.R) + 4 * Square(c.G-target.G) + Square(c.B-target.B));
        static int Square(int n) => n*n;
    }
}
