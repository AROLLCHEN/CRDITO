using System.Globalization;
using System.Text;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public static class CadenceLandPattern
{
    private const string Views = """
        PAD_DEF
        END
        COMPOSITE_PAD
        PIN_NUMBER
        PIN_X
        PIN_Y
        PAD_STACK_NAME
        PIN_ROTATION
        END
        GEOMETRY
        CLASS
        SUBCLASS
        GRAPHIC_DATA_NAME
        GRAPHIC_DATA_1
        GRAPHIC_DATA_2
        GRAPHIC_DATA_3
        GRAPHIC_DATA_4
        GRAPHIC_DATA_5
        GRAPHIC_DATA_6
        GRAPHIC_DATA_7
        GRAPHIC_DATA_8
        GRAPHIC_DATA_9
        END
        """;

    // The file and script names are fixed. No name from the library is evaluated as SKILL.
    private const string Place = """
        skill axlOpenDesign(?design "preview.brd" ?mode "w" ?noMru t)
        skill axlDBChangeDesignUnits("mils" 3)
        skill axlSetVariable("psmpath" ".")
        skill let((f path) f=infile("padpath.txt") gets(path f) close(f) axlSetVariable("padpath" strcat(path " " axlGetVariable("padpath"))))
        skill when(axlDBCreateSymbol(list("sample" "package") 5000:5000) axlSaveDesign(?design "preview.brd" ?noMru t ?noConfirm t))
        exit
        """;

    public static async Task<LandPattern> ReadAsync(string file, string allegro, CancellationToken token)
    {
        var extractor = Path.Combine(Path.GetDirectoryName(allegro)!, "extracta.exe");
        if (!File.Exists(extractor)) throw new FileNotFoundException("未找到 Cadence extracta.exe。");
        var compiled = Path.GetExtension(file).Equals(".psm", StringComparison.OrdinalIgnoreCase);
        if (!compiled && !Path.GetExtension(file).Equals(".dra", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("请选择 DRA 或 PSM 文件。");
        var temp = Directory.CreateTempSubdirectory("crdito-preview-");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(60));
        var dir = temp.FullName;
        try
        {
            token.ThrowIfCancellationRequested();
            File.Copy(file,Path.Combine(dir,compiled ? "sample.psm" : "sample.dra"));
            if (compiled)
            {
                // A standalone PSM needs its PAD and SSM dependencies. Prefer
                // adjacent files for this process only. Pass the directory as
                // data rather than interpolating it into executable SKILL.
                var folder = Path.GetDirectoryName(Path.GetFullPath(file))!.Replace('\\','/');
                Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
                var ansi = Encoding.GetEncoding(0);
                var bytes = ansi.GetBytes('"' + folder + '"');
                if (ansi.GetString(bytes) != '"' + folder + '"')
                    throw new IOException($"Allegro 无法使用当前系统代码页读取该封装目录：{folder}");
                await File.WriteAllBytesAsync(Path.Combine(dir,"padpath.txt"), bytes, token);
                await File.WriteAllTextAsync(Path.Combine(dir,"load.scr"),Place.ReplaceLineEndings("\r\n")+"\r\n",Encoding.ASCII,token);
                await DirectLibraryExporter.RunBackendAsync(allegro,dir,["-nograph","-s","load.scr"],timeout.Token);
                if (!File.Exists(Path.Combine(dir,"preview.brd"))) throw new InvalidDataException("PSM 未能加载，请检查同目录 PAD、SSM 或 Allegro 搜索路径与许可。");
            }
            await File.WriteAllTextAsync(Path.Combine(dir,"shape.txt"),Views.ReplaceLineEndings("\r\n")+"\r\n",Encoding.ASCII,token);
            await DirectLibraryExporter.RunBackendAsync(extractor,dir,
                [compiled ? "preview.brd" : "sample.dra","shape.txt","pads.txt","pins.txt","geometry.txt"],timeout.Token);
            token.ThrowIfCancellationRequested();
            return Parse(File.ReadLines(Path.Combine(dir,"pads.txt")), File.ReadLines(Path.Combine(dir,"pins.txt")),
                File.ReadLines(Path.Combine(dir,"geometry.txt")),compiled);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new TimeoutException("封装读取超时，请检查 Cadence 安装和许可。"); }
        finally { NativeLibrary.Cleanup(temp); }
    }

    public static LandPattern Parse(IEnumerable<string> definitions, IEnumerable<string> pins, IEnumerable<string> graphics, bool fromBoard)
    {
        static double N(string s) => double.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var n)
            && double.IsFinite(n) ? n : throw new InvalidDataException("无法识别的 Allegro 几何数值。");
        var pinData = pins.ToArray();
        var unit = pinData.FirstOrDefault(l=>l.StartsWith("J!"))?.Split('!').ElementAtOrDefault(8)?.ToLowerInvariant();
        var mm = unit switch
        {
            "mils" or "mil" => 0.0254, "millimeters" or "mm" => 1d, "microns" => 0.001,
            "inches" => 25.4, _ => throw new InvalidDataException($"未知 Allegro 单位：{unit}")
        };
        double Pos(string field) => (N(field) - (fromBoard ? 5000 : 0))*mm;
        static IEnumerable<string[]> Records(IEnumerable<string> data,int size) =>
            data.Where(l=>l.StartsWith("S!")).Select(l=>l.Split('!')).Where(r=>r.Length>=size);
        var copper = new Dictionary<string,string[]>(StringComparer.OrdinalIgnoreCase);
        var holes = new Dictionary<string,double>(StringComparer.OrdinalIgnoreCase);
        foreach(var r in Records(definitions,11))
        {
            if (r[3] == "~DRILL" && double.TryParse(r[6],NumberStyles.Float,CultureInfo.InvariantCulture,out var hole)) holes[r[1]]=hole*mm;
            if (r[3] is not ("TOP" or "BOTTOM") || N(r[7]) <= 0 || N(r[8]) <= 0) continue;
            if (r[3] == "TOP" || !copper.ContainsKey(r[1])) copper[r[1]]=r;
        }
        var pads = new List<Land>();
        var partial = false;
        foreach(var pin in Records(pinData,6))
        {
            if (!copper.TryGetValue(pin[4],out var pad)) { partial=true; continue; }
            var angle=N(pin[5]);
            var rad=angle*Math.PI/180;
            var dx=N(pad[9])*mm;
            var dy=N(pad[10])*mm;
            var drill=holes.GetValueOrDefault(pin[4]);
            // extracta already reports the X/Y dimensions in local pad axes.
            // The direction suffix is not an additional rotation.
            var shape = pad[6] switch
            {
                "OBLONG_X" or "OBLONG_Y" => "OBLONG",
                "ROUNDED_RECT" => "ROUNDED_RECTANGLE",
                _ => pad[6]
            };
            if (shape is not ("RECTANGLE" or "CIRCLE" or "SQUARE" or "OBLONG" or "OVAL" or "ROUNDED_RECTANGLE")) partial=true;
            pads.Add(new(pin[1],Pos(pin[2])+dx*Math.Cos(rad)-dy*Math.Sin(rad),Pos(pin[3])+dx*Math.Sin(rad)+dy*Math.Cos(rad),
                N(pad[7])*mm,N(pad[8])*mm,angle,shape,drill,drill>0 ? "MULTI" : pad[3],pin[4]));
        }
        var silk = new List<(Trace Line, byte Layer)>();
        var arcs = new List<AltiumPreviewArc>();
        var assembly = new List<Trace>();
        foreach(var r in Records(graphics,9))
        {
            if (r[1]!="PACKAGE GEOMETRY" || r[2] is not ("SILKSCREEN_TOP" or "SILKSCREEN_BOTTOM" or "ASSEMBLY_TOP")) continue;
            byte layer = r[2] == "SILKSCREEN_BOTTOM" ? (byte)34 : (byte)33;
            if (r[3] == "LINE")
            {
                var segment = new Trace(Pos(r[4]),Pos(r[5]),Pos(r[6]),Pos(r[7]),N(r[8])*mm);
                if (r[2]=="ASSEMBLY_TOP") assembly.Add(segment);
                else silk.Add((segment,layer));
            }
            else if (r[3] == "ARC" && r[2]!="ASSEMBLY_TOP" && r.Length >= 13)
            {
                double cx=Pos(r[8]), cy=Pos(r[9]);
                double Angle(int i) => (Math.Atan2(Pos(r[i+1])-cy, Pos(r[i])-cx)*180/Math.PI+360)%360;
                var start=Angle(4);
                var end=Angle(6);
                if (r[12]=="CLOCKWISE") (start,end)=(end,start);
                if (N(r[4])==N(r[6]) && N(r[5])==N(r[7])) (start,end)=(0,360);
                arcs.Add(new AltiumPreviewArc { Layer=layer, Center=Point(cx,cy), Radius=Raw(N(r[10])*mm),
                    Width=Raw(N(r[11])*mm), StartAngle=start, EndAngle=end });
            }
            else if (r[3]!="TEXT") partial=true;
        }
        if(pads.Count==0 && silk.Count+assembly.Count+arcs.Count==0) throw new InvalidDataException("封装内没有可读取的焊盘或轮廓。");
        var useAssembly = silk.Count+arcs.Count==0 && assembly.Count>0;
        if (useAssembly) silk.AddRange(assembly.Select(line=>(line,(byte)33)));
        var tracks = silk.Select(s => new AltiumPreviewTrack
        {
            Start=Point(s.Line.X1,s.Line.Y1), End=Point(s.Line.X2,s.Line.Y2),
            Layer=s.Layer, Width=Raw(s.Line.Width)
        }).ToList();
        var regions = new List<AltiumPreviewRegion>();
        // extracta flattens filled silk shapes to contiguous zero-width edges.
        for (int i=0; !useAssembly && i<tracks.Count;)
        {
            var first=tracks[i];
            if (first.Width!=0) { i++; continue; }
            var j=i+1;
            while (j<tracks.Count && tracks[j-1].End!=first.Start && tracks[j].Width==0 &&
                   tracks[j].Layer==first.Layer && tracks[j].Start==tracks[j-1].End) j++;
            if (j-i<3 || tracks[j-1].End!=first.Start) { i=j; continue; }
            regions.Add(new AltiumPreviewRegion { Layer=first.Layer, Outline=tracks.GetRange(i,j-i).Select(t=>t.Start).ToArray() });
            tracks.RemoveRange(i,j-i);
        }
        return new(pads.ToArray(),silk.Select(s=>s.Line).ToArray(),
            partial ? "部分特殊图元未显示或按外接尺寸显示" : useAssembly ? "显示装配层轮廓" : null)
        {
            Scene = new AltiumFootprintPreviewScene
            {
                Pads = pads.Select(p => new AltiumPreviewPad
                {
                    Designator=p.Number, Location=Point(p.X,p.Y), SizeTop=Point(p.Width,p.Height),
                    Rotation=p.Rotation, HoleSize=Raw(p.Hole), Plated=p.Hole>0,
                    Layer=p.Layer switch { "BOTTOM"=>32, "MULTI"=>74, _=>1 },
                    ShapeTop=p.Shape switch { "CIRCLE"=>1, "OBLONG" or "OVAL" or "ROUNDED_RECTANGLE"=>9, _=>2 },
                    CornerRadiusPercentage=p.Shape switch { "OBLONG" or "OVAL" => 100, "ROUNDED_RECTANGLE" => 25, _=>0 }
                }).ToArray(),
                Tracks = tracks, Arcs = arcs, Regions = regions
            }
        };

        static long Raw(double mmValue) => checked((long)Math.Round(mmValue * AltiumPreviewUnits.RawUnitsPerMillimeter));
        static AltiumPreviewPoint Point(double x,double y) => new(Raw(x),Raw(y));
    }
}
