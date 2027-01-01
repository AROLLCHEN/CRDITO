using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public sealed record ProjectPart(string Id, string Symbol, string Pattern, string Source, XElement? Package = null);

public static class CaptureProject
{
    public static async Task<XDocument> ReadAsync(string bin, string directory, string design, CancellationToken token)
    {
        Directory.CreateDirectory(directory);
        File.Copy(design,Path.Combine(directory,"source.dsn"));
        await CaptureLibrary.ConvertAsync(bin,directory,
            "XMATIC_DSN2XML [file normalize source.dsn] [file normalize source.xml]",token);
        return XDocument.Load(Path.Combine(directory,"source.xml"));
    }

    public static ProjectPart[] Placed(XDocument doc, ISet<string> skipped)
    {
        if (doc.Root?.Name != "Design") throw new InvalidDataException("无法识别 Capture 工程。");
        var rows = new Dictionary<string,ProjectPart>(StringComparer.OrdinalIgnoreCase);
        var packages = doc.Descendants("Package").ToLookup(CaptureLibrary.Name,StringComparer.OrdinalIgnoreCase);
        foreach (var instance in doc.Descendants("Page").Descendants("PartInst"))
        {
            var def = instance.Element("Defn")!;
            var name = (string?)def.Attribute("pkgName") ?? "";
            var source = (string?)def.Attribute("libName") ?? "";
            var package = packages[name].SingleOrDefault(p=>string.Equals(
                (string?)p.Element("Defn")?.Attribute("sourceLibName"),source,StringComparison.OrdinalIgnoreCase));
            var id = (string?)package?.Descendants("SymbolUserProp").Elements("Defn")
                .FirstOrDefault(x=>(string?)x.Attribute("name")=="LCSC Part")?.Attribute("val");
            if (package == null || id == null || !Regex.IsMatch(id,@"^C[0-9]{1,18}$"))
            {
                if (name.Length > 0) skipped.Add(name);
                continue;
            }
            var footprint = (string?)package.Element("Defn")!.Attribute("pcbFootprint") ?? "";
            var actual = (string?)instance.Elements("PartInstUserProp").Elements("Defn")
                .FirstOrDefault(x=>string.Equals((string?)x.Attribute("name"),"PCB Footprint",StringComparison.OrdinalIgnoreCase))
                ?.Attribute("val");
            if (!string.IsNullOrEmpty(actual) && !string.Equals(actual,footprint,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"{name} 已在工程中手动改为 {actual}，与库封装 {footprint} 不同，未改动工程。");
            CaptureFootprints.ValidateName(footprint);
            if (rows.TryGetValue(name,out var other) && other.Package != package)
                throw new InvalidDataException($"工程中 {name} 有多份不同的缓存定义，未合并。");
            rows[name]=new(id,name,footprint,source,package);
        }
        return rows.Values.ToArray();
    }

    public static async Task<Action<string>> BuildAsync(string bin, string work, string folder, string masterPatterns,
        IReadOnlyList<ProjectPart> placed, Func<string,ComponentRecord> resolve, Func<ComponentRecord,string> source,
        CancellationToken token)
    {
        var symbols = new List<XElement>();
        var dest = Directory.CreateDirectory(Path.Combine(folder,"FOOTPRINT")).FullName;
        var index = Path.Combine(work,"recipes");
        var verified = new Dictionary<string,(string Recipe,string Hash)>(StringComparer.OrdinalIgnoreCase);
        foreach (var item in placed)
        {
            token.ThrowIfCancellationRequested();
            var part = resolve(item.Id);
            var build = Path.Combine(work, Guid.NewGuid().ToString("N"));
            var report = await CadenceExporter.ExportAsync([item.Id],build,"zh",1,false,false,null,token,
                sourceGeometry:true, sourceFootprints:new Dictionary<string,string>{{item.Id,source(part)}},
                embedModels:part.ThreeDModel != null, parts:new Dictionary<string,ComponentRecord>{{item.Id,part}});
            if (part.ThreeDModel != null && report.Models != 1)
                throw new InvalidDataException($"{item.Id} 的 STEP 未能载入。");
            var generated=XDocument.Load(Path.Combine(build,"CRDITO.xml")).Root!.Element("Package")!;
            var symbol=new XElement(item.Package!);
            symbol.Element("Defn")!.Attribute("sourceLibName")?.Remove();
            static IEnumerable<string> Pins(XElement x) => x.Descendants("PinNumber").Elements("Defn")
                .Select(d=>(string?)d.Attribute("number") ?? "");
            CaptureFootprints.CheckPins(Pins(symbol),Pins(generated));
            await CaptureFootprints.PrepareAsync(item.Id,build,report,generated,item.Pattern,dest,
                Path.Combine(bin,"allegro.exe"),token,receiptDirectory:index,reuseFrom:masterPatterns,
                verified:(name,key)=>verified[name]=(key,CapturePlacementCache.Digest(Path.Combine(dest,name))));
            symbols.Add(symbol);
        }
        var dir = Directory.CreateDirectory(Path.Combine(work,"symbols")).FullName;
        var library = await CaptureLibrary.BuildAsync(bin,dir,CapturePackageWriter.Library(symbols),token);
        var to = Directory.CreateDirectory(Path.Combine(folder,"LIB")).FullName;
        File.Copy(library,Path.Combine(to,"CRDITO.olb"));
        return output =>
        {
            var reuse=CadenceReuse.Local();
            foreach(var (name,stamp) in verified)
            {
                var target=Path.Combine(output,name);
                if (CapturePlacementCache.Digest(target)!=stamp.Hash) throw new IOException($"工程封装已变化：{name}");
                reuse.Remember(target,stamp.Recipe,target);
                if (!reuse.Matches(target,stamp.Recipe)) throw new IOException($"工程封装无法登记：{name}");
            }
        };
    }

    // Use the Capture cache path API on the snapshot, never round-trip a DSN
    // through XML. Both the part cell and package carry source information.
    public static async Task<string> RelinkAsync(string bin,string work,XDocument original,ProjectPart[] placed,
        string library,CancellationToken token)
    {
        var to = Path.Combine(work,"bound.dsn");
        File.Copy(Path.Combine(work,"source.dsn"),to);
        var links = placed.SelectMany(item=>item.Package!.Elements("LibPart").SelectMany(unit=>
            unit.Elements("Defn").Select(d=>(string?)d.Attribute("CellName") ?? item.Symbol))
            .Append(item.Symbol).Distinct(StringComparer.OrdinalIgnoreCase)
            .SelectMany(name=>new[]{name,name+".Normal",name+".Convert"})
            .Select(name=>item.Source+"\t"+name)).Distinct().ToArray();
        if (links.Any(x=>x.Count(c=>c=='\t')!=1 || x.IndexOfAny(['\r','\n'])>=0))
            throw new InvalidDataException("库路径或符号名不合法。");
        await File.WriteAllLinesAsync(Path.Combine(work,"links.txt"),links.Prepend(library),new UTF8Encoding(false),token);
        await CaptureLibrary.ConvertAsync(bin,work,"""
            set f [open links.txt r]
            fconfigure $f -encoding utf-8
            set dest [gets $f]
            set matches {}
            while {[gets $f line] >= 0} {dict set matches [string toupper $line] 1}
            close $f
            set db [DboTclHelper_sCreateSession]
            set s [DboState]
            set design [$db GetDesign [DboTclHelper_sMakeCString [file normalize bound.dsn]] $s]
            set it [$design NewCachesIter $s]
            set n [DboTclHelper_sMakeCString]
            set lib [DboTclHelper_sMakeCString]
            set new [DboTclHelper_sMakeCString $dest]
            for {set c [$it NextCachedObject $s]} {$c ne "NULL"} {set c [$it NextCachedObject $s]} {
                set part [DboBaseObjectToDboLibObject $c]
                if {$part eq "NULL"} {continue}
                $c GetName $n
                $design GetSourceLibName $n $part $lib
                set key "[DboTclHelper_sGetConstCharPtr $lib]\t[DboTclHelper_sGetConstCharPtr $n]"
                if {![dict exists $matches [string toupper $key]]} {continue}
                set result [$design ReplaceSourceLibName $n $part $lib $new]
                if {[$result Failed]} {error "ReplaceSourceLibName failed"}
                $part SetSourceLibName $new
            }
            $design MarkModified NULL
            $db MarkAllLibForSave $design
            set saved [$db SaveDesign $design]
            if {[$saved Failed]} {error "SaveDesign failed"}
            $db RemoveDesign $design
            DboTclHelper_sDeleteSession $db
            XMATIC_DSN2XML [file normalize bound.dsn] [file normalize bound.xml]
            """,token);
        var check=XDocument.Load(Path.Combine(work,"bound.xml"));
        var expected=new XDocument(original);
        foreach(var node in expected.Descendants("Package").Concat(expected.Descendants("PartInst")))
        {
            var pkg=node.Name=="Package";
            var d=node.Element("Defn")!;
            var attr=d.Attribute(pkg?"sourceLibName":"libName");
            if (attr!=null && placed.Any(p=>string.Equals(p.Symbol,(string?)d.Attribute(pkg?"name":"pkgName"),StringComparison.OrdinalIgnoreCase)
                && string.Equals(p.Source,attr.Value,StringComparison.OrdinalIgnoreCase))) attr.Value=library;
        }
        foreach(var doc in new[]{check,expected})
        {
            doc.Root!.Element("Defn")?.Attribute("name")?.Remove();
            foreach(var a in doc.Descendants().Attributes().Where(a=>a.Name.LocalName is "dbId" or "modifyDate" or "modifyTime").ToArray()) a.Remove();
            doc.Descendants("MaxDbId").Remove();
        }
        if(!XNode.DeepEquals(check.Root,expected.Root))
            throw new InvalidDataException("DSN 回读与预期不符，原工程未改动。");
        return to;
    }
}
