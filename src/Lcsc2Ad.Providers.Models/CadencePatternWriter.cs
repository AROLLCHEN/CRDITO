using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

// Geometry is projected once into millimetres. The digest excludes scratch paths and
// supplier IDs so identical parts share a padstack and a compiled package.
internal sealed record CadencePatternWriter(string Key, string Script)
{
    private static string Mm(double um) => (um / 1000d).ToString("0.0###", CultureInfo.InvariantCulture);
    private static string Point(long x, long y) => $"{Mm(x)}:{Mm(y)}";
    private static string KeyFor(string body) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes("crdito-spb-1\n" + body)))[..20];

    internal static CadencePatternWriter Create(FootprintModel footprint, bool sourceGeometry,
        string? modelDigest = null, ThreeDModelPlacement? placement = null, bool worldPolygons = false,
        string? originalDigest = null)
    {
        if (footprint.Pads.Count == 0) throw new InvalidDataException("封装没有焊盘。");
        var o = footprint.Origin;
        string Relative(PointUm p) => Point(checked(p.X - o.X), checked(p.Y - o.Y));
        var shapes = new SortedDictionary<string,string>(StringComparer.Ordinal);
        var stacks = new SortedDictionary<string,string>(StringComparer.Ordinal);
        var pins = new StringBuilder();
        var bounds = footprint.BoundingBox;
        foreach (var original in footprint.Pads)
        {
            var pad = original;
            if (worldPolygons && original.CustomOutline is { Count: >= 3 } path)
            {
                // EasyEDA Pro exports the finished copper path for POLY pads.
                // Convert to a shape-symbol local frame exactly once.
                pad = original with
                {
                    CustomOutline = path.Select(p => new PointUm(checked(p.X - original.Center.X),
                        checked(p.Y - original.Center.Y))).ToArray(),
                    RotationDegrees = 0,
                    HoleRotationDegrees = (original.HoleRotationDegrees ?? 0) + original.RotationDegrees
                };
                bounds = new(Math.Min(bounds.MinimumX, path.Min(p => p.X)), Math.Min(bounds.MinimumY, path.Min(p => p.Y)),
                    Math.Max(bounds.MaximumX, path.Max(p => p.X)), Math.Max(bounds.MaximumY, path.Max(p => p.Y)));
            }
            var number = pad.IsMechanical ? "" : pad.Number.Trim();
            if (!pad.IsMechanical && !Regex.IsMatch(number, @"\A[A-Za-z0-9_+.-]+\z"))
                throw new InvalidDataException($"Allegro 不支持焊盘编号 “{number}”。");
            var recipe = Stack(pad, shapes);
            var key = "pd_" + KeyFor(recipe);
            stacks.TryAdd(key, recipe);
            var label = number.Length == 0 ? "nil" : "\"" + number + "\"";
            pins.AppendLine($"crditoPin(\"{key}\" {label} {Relative(pad.Center)} {pad.RotationDegrees.ToString(CultureInfo.InvariantCulture)})");
        }
        var builder = new StringBuilder();
        foreach (var (key, loop) in shapes)
            builder.AppendLine($"crditoShape(\"{key}\" {loop})");
        builder.AppendLine("crditoBegin(\"@PATTERN@\" \"package\")");
        foreach (var (key, recipe) in stacks)
            builder.AppendLine($"crditoStack(\"{key}\" {recipe})");
        builder.Append(pins);
        var x1 = checked(bounds.MinimumX - o.X);
        var y1 = checked(bounds.MinimumY - o.Y);
        var x2 = checked(bounds.MaximumX - o.X);
        var y2 = checked(bounds.MaximumY - o.Y);
        string Frame(int margin) => $"list({Point(x1-margin,y1-margin)} {Point(x2+margin,y1-margin)} " +
            $"{Point(x2+margin,y2+margin)} {Point(x1-margin,y2+margin)} {Point(x1-margin,y1-margin)})";
        if (sourceGeometry)
        {
            foreach (var line in footprint.SilkScreen.Where(l => l.Start != l.End))
                builder.AppendLine($"crditoLine(list({Relative(line.Start)} {Relative(line.End)}) {Mm(line.WidthUm)} \"SILKSCREEN_TOP\")");
        }
        else builder.AppendLine($"crditoLine({Frame(250)} 0.12 \"SILKSCREEN_TOP\")");
        builder.AppendLine($"crditoLine({Frame(0)} 0.1 \"ASSEMBLY_TOP\")");
        builder.AppendLine($"crditoOutline({Frame(250)} {Point((x1+x2)/2,y2+900)})");
        string body = builder.ToString();
        var flat = "fp_" + KeyFor(body);
        var keyName = flat;
        if (modelDigest != null)
        {
            var p = placement ?? new(0,0,0);
            if (!double.IsFinite(p.RotationXDegrees) || !double.IsFinite(p.RotationYDegrees) || !double.IsFinite(p.RotationZDegrees))
                throw new InvalidDataException("3D 旋转角无效。");
            var rotation = FormattableString.Invariant($"rotation_x {p.RotationXDegrees:R} rotation_y {p.RotationYDegrees:R} rotation_z {p.RotationZDegrees:R}");
            var mapping = $"{rotation} offset_x {Mm(p.OffsetXUm)} offset_y {Mm(p.OffsetYUm)} offset_z {Mm(-p.OffsetZUm)}";
            keyName = "fp_" + KeyFor(body + modelDigest + mapping);
            // The STEP file retains its local coordinate system. Pattern renames
            // during placement leave this content-addressed model name intact.
            builder.AppendLine($"crditoMap(\"{keyName}.step\" '({mapping}))");
            builder.AppendLine(";; CRDITO-2D " + flat);
            if(originalDigest!=null && originalDigest!=modelDigest)
                builder.AppendLine(";; CRDITO-ORIGINAL fp_"+KeyFor(body+originalDigest+mapping));
        }
        builder.AppendLine("crditoSave(\"@PATTERN@\")");
        return new(keyName, builder.Replace("@PATTERN@", keyName).ToString());
    }

    private static string Stack(PadModel pad, IDictionary<string,string> shapes)
    {
        long w = pad.Size.Width, h = pad.Size.Height;
        if (w <= 0 || h <= 0) throw new InvalidDataException("焊盘尺寸无效。");
        var figure = pad.Shape switch
        {
            PadShape.Circle or PadShape.Oval => w == h ? "'CIRCLE" : w > h ? "'OBLONG_X" : "'OBLONG_Y",
            PadShape.RoundedRectangle => $"'ROUNDED_RECTANGLE ?radius {Mm(Math.Min(w,h) / 8d)} ?corners \"UR-UL-LR-LL\"",
            // Allegro 17.4 rejects equal sides on FIG_RECTANGLE (SPMHA1-102).
            PadShape.Rectangle when w == h => "'SQUARE",
            _ => "'RECTANGLE"
        };
        if (pad.HasCustomGeometry || pad.Shape == PadShape.Custom)
        {
            if (pad.CustomOutline is not { Count: >= 3 } points)
                throw new InvalidDataException($"异形焊盘 {pad.Number} 缺少完整轮廓。");
            var outline = points.Select(p => Point(p.X, p.Y)).ToList();
            if (outline[0] != outline[^1]) outline.Add(outline[0]);
            var loop = "list(" + string.Join(" ", outline) + ")";
            var key = "ss_" + KeyFor(loop);
            shapes[key] = loop;
            figure = "\"" + key + "\"";
        }

        var drill = "nil";
        if (pad.Kind != PadKind.SurfaceMount)
        {
            if (pad.HoleSize is not { Width: > 0, Height: > 0 } hole)
                throw new InvalidDataException($"通孔焊盘 {pad.Number} 未指定钻孔。");
            var plating = pad.Kind == PadKind.NonPlatedThroughHole ? "'NON_PLATED" : "'PLATED";
            if (hole.Width == hole.Height)
                drill = $"make_axlPadStackDrill(?holeType 'CIRCLE_DRILL ?drillDiameter {Mm(hole.Width)} ?plating {plating})";
            else
            {
                var angle = (pad.HoleRotationDegrees ?? (hole.Width > hole.Height ? 0 : 90)) % 180;
                var length = Math.Max(hole.Width, hole.Height);
                var diameter = Math.Min(hole.Width, hole.Height);
                if (angle % 90 != 0) throw new InvalidDataException($"焊盘 {pad.Number} 的斜槽方向无法无损导出。");
                var slot = angle == 0 ? Point(length, diameter) : Point(diameter, length);
                drill = $"make_axlPadStackDrill(?holeType 'OVAL_SLOT ?slotSize {slot} ?plating {plating})";
            }
        }

        var layers = new List<string>();
        void Layer(string name, long expansion = 0) =>
            layers.Add($"make_axlPadStackPad(?layer \"{name}\" ?figure {figure} ?figureSize {Point(w+expansion,h+expansion)})");
        var through = pad.Kind != PadKind.SurfaceMount;
        if (!through && pad.CopperLayer == PadCopperLayer.MultiLayer)
            throw new InvalidDataException($"多层焊盘 {pad.Number} 缺少钻孔。");
        if (pad.Kind != PadKind.NonPlatedThroughHole)
        {
            if (through || pad.CopperLayer != PadCopperLayer.Bottom) Layer("TOP");
            if (through) Layer("DEFAULT_INTERNAL");
            if (through || pad.CopperLayer == PadCopperLayer.Bottom) Layer("BOTTOM");
        }
        if (through || pad.CopperLayer != PadCopperLayer.Bottom) Layer("SOLDERMASK_TOP", 100);
        if (through || pad.CopperLayer == PadCopperLayer.Bottom) Layer("SOLDERMASK_BOTTOM", 100);
        if (!through) Layer(pad.CopperLayer == PadCopperLayer.Bottom ? "PASTEMASK_BOTTOM" : "PASTEMASK_TOP");
        return drill + " list(" + string.Join(" ", layers) + ")";
    }

    internal static string Loader(string directory, IEnumerable<string> keys)
    {
        var folder = directory.Replace('\\', '/');
        if (folder.Any(c => c == '"' || char.IsControl(c))) throw new InvalidDataException("封装输出路径无效。");
        return Commands + "\n" + $$"""
            crditoFolder = if(boundp('crditoExportRoot) then strcat(crditoExportRoot "/CRDITO_allegro") else "{{folder}}")
            unless(changeWorkingDir(crditoFolder) error("Cannot open output directory"))
            axlSetVariable("padpath" ".")
            axlSetVariable("steppath" "../CRDITO_step")
            crditoList = list({{string.Join("\n", keys.Select(k => "\"" + k + "\""))}})
            crditoDone = 0
            foreach(crditoKey crditoList
                load(strcat(crditoKey ".il"))
                crditoDone = crditoDone + 1
            )
            printf("built %d of %d footprints\n" crditoDone length(crditoList))
            """;
    }

    // Use only freshly generated data in an isolated session. No arbitrary
    // supplier strings are interpreted by SKILL. Do not overwrite an existing DRA.
    private const string Commands = """
        procedure(crditoBegin(base kind)
          let((file)
            file = strcat(base ".dra")
            when(isFile(file) error("Drawing already exists: %s" file))
            unless(axlOpenDesign(?design file ?mode "w" ?noMru t) error("Cannot open %s" file))
            unless(axlSetSymbolType(kind) error("Cannot select %s" kind))
            unless(axlDBChangeDesignUnits("millimeters" 4) error("Cannot set drawing units"))
            unless(axlDBChangeDesignExtents(list(-500:-500 500:500)) error("Cannot set design extents"))
          )
        )
        procedure(crditoSave(base)
          foreach(drc axlDBGetDesign()->drcs
            printf("WARNING(CRDITO-DRC) %s %L %s required %L actual %L\n" base drc->xy drc->name drc->expected drc->actual)
          )
          unless(axlSaveDesign(?design strcat(base ".dra") ?noMru t ?noConfirm t) error("Save failed: %s" base))
          unless(axlCompileSymbol(?symbol base ?silent t ?silentOnOverwrite t) error("Compile failed: %s" base))
        )
        procedure(crditoShape(base points)
          unless(isFile(strcat(base ".ssm"))
            crditoBegin(base "shape")
            unless(axlDBCreateShape(axlPathStart(points) t "ETCH/TOP") error("Shape creation failed: %s" base))
            crditoSave(base)
          )
        )
        procedure(crditoStack(base drill layers)
          unless(axlDBCreatePadStack(base drill layers t) error("Padstack creation failed: %s" base))
          unless(isFile(strcat(base ".pad"))
            unless(axlPadstackToDisk(base) error("Padstack file failed: %s" base))
          )
        )
        procedure(crditoPin(stack label pt angle)
          let((pin)
            when(label
              pin = make_axlPinText(?number label ?offset 0:0 ?text make_axlTextOrientation(?textBlock 1 ?justify "center"))
            )
            unless(axlDBCreatePin(stack pt pin angle) error("Pin creation failed: %L" label))
          )
        )
        procedure(crditoLine(points width layer)
          unless(axlDBCreateLine(points width strcat("PACKAGE GEOMETRY/" layer)) error("Line creation failed: %s" layer))
        )
        procedure(crditoOutline(points anchor)
          unless(axlDBCreateShape(axlPathStart(points) t "PACKAGE GEOMETRY/PLACE_BOUND_TOP") error("Place bound failed"))
          foreach(layer list("REF DES/ASSEMBLY_TOP" "REF DES/SILKSCREEN_TOP")
            unless(axlDBCreateText("REF" anchor make_axlTextOrientation(?textBlock 1 ?justify "center") layer) error("Reference failed"))
          )
        )
        procedure(crditoMap(file mapping)
          unless(axlStepSet('primary nil file mapping) error("could not map STEP %s" file))
        )
        """;
}
