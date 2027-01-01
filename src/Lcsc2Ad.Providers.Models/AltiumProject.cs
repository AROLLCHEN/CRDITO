using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using OpenMcdf;
using static Lcsc2Ad.Altium.NativeAltiumStorage;

namespace Lcsc2Ad.Providers.Models;

// Edit only document references. Binary schematic primitives, unrelated
// components, drawings, PCB files and other project settings stay intact.
public static class AltiumProject
{
    private static readonly StringComparer Names = StringComparer.OrdinalIgnoreCase;
    private static string[] Lines(string project, out Encoding enc)
    {
        var raw=File.ReadAllBytes(project);
        enc=raw.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8 :
            raw.AsSpan().StartsWith(Encoding.Unicode.Preamble) ? Encoding.Unicode : Ansi;
        var text=enc.GetString(raw,enc.Preamble.Length,raw.Length-enc.Preamble.Length);
        return Regex.Split(text,@"(?<=\n)");
    }

    public static string[] Sheets(string project,string? original=null) => Lines(project,out _)
        .Select(l=>Regex.Match(l,@"(?i)^\s*DocumentPath\s*=\s*(.+?)\s*$"))
        .Where(m=>m.Success).Select(m=>m.Groups[1].Value.Trim('"'))
        .Where(p=>p.EndsWith(".SchDoc",StringComparison.OrdinalIgnoreCase))
        .Select(p=>Path.GetFullPath(p,Path.GetDirectoryName(original ?? project)!)).Distinct(Names).ToArray();

    public static void LinkProject(string project, string target, string sch, string pcb,string? original=null)
    {
        var lines=Lines(project,out var encoding);
        var next=lines.Select(l=>Regex.Match(l,@"(?i)^\[Document(\d+)\]"))
            .Where(m=>m.Success).Select(m=>int.Parse(m.Groups[1].Value)).DefaultIfEmpty().Max()+1;
        var folder=Path.GetDirectoryName(original ?? project)!;
        var text=new StringBuilder();
        foreach(var path in new[]{sch,pcb})
        {
            string? section=null;
            int old=-1;
            for(int i=0;i<lines.Length;i++)
            {
                if (lines[i].StartsWith('[')) section=lines[i].Trim();
                if (section==null || !Regex.IsMatch(section,@"(?i)^\[Document\d+\]$")) continue;
                var match=Regex.Match(lines[i],@"(?i)^\s*DocumentPath\s*=\s*(.+?)\s*$");
                if (!match.Success || !Names.Equals(Path.GetFileName(match.Groups[1].Value.Trim('"')),Path.GetFileName(path))) continue;
                if(old>=0) throw new InvalidDataException("AD 工程有重名库引用，无法唯一确定。");
                old=i;
            }
            var entry="DocumentPath="+Path.GetRelativePath(folder,path)+"\r\n";
            if (old>=0) lines[old]=entry;
            else text.Append($"\r\n[Document{next++}]\r\n{entry}");
        }
        File.WriteAllText(target,string.Concat(lines)+text.ToString(),encoding);
    }

    private static List<byte[]> Blocks(byte[] data)
    {
        var result=new List<byte[]>();
        for(int pos=0;pos<data.Length;)
        {
            var size=BlockEnd(data.AsSpan(pos));
            result.Add(data[pos..(pos+size)]);
            pos+=size;
        }
        return result;
    }

    public static ProjectPart[] Scan(string sheet, ISet<string> skipped, string? output=null, string? sch=null, string? pcb=null,
        ISet<string>? included=null)
    {
        byte[] header;
        using(var doc=OpenSource(sheet)) header=Read(doc,"FileHeader");
        var blocks=Blocks(header);
        if (blocks.Count==0 || Get(Fields(blocks[0]),"HEADER")==null)
            throw new InvalidDataException($"无法识别 AD 图页：{Path.GetFileName(sheet)}");
        var records=blocks.Skip(1).Select(b=>b[3]==0?Fields(b):Array.Empty<string>()).ToArray();
        var children=Enumerable.Range(0,records.Length)
            .Where(i=>int.TryParse(Get(records[i],"OWNERINDEX"),out _))
            .ToLookup(i=>int.Parse(Get(records[i],"OWNERINDEX")!));
        var rows=new List<ProjectPart>();
        for(int i=0;i<records.Length;i++)
        {
            var c=records[i];
            if (Get(c,"RECORD")!="1") continue;
            var name=WebUtility.HtmlDecode(Get(c,"LIBREFERENCE")) ?? "";
            var ids=children[i].Select(j=>records[j]).Where(x=>Get(x,"RECORD")=="41" &&
                    Get(x,"NAME")?.ToUpperInvariant() is "LCSC PART NUMBER" or "LCSC PART" or "LCSC PART #" or "SUPPLIER PART" or "立创编号")
                .Select(x=>Get(x,"TEXT")?.Trim().ToUpperInvariant() ?? "").Where(s=>Regex.IsMatch(s,@"^C[0-9]{1,18}$")).Distinct().ToArray();
            if(ids.Length==0) {skipped.Add(name);continue;}
            if(ids.Length!=1 || string.IsNullOrEmpty(name)) throw new InvalidDataException($"图页上的 {name} 有多个编号或缺少库名。");
            var models=children[i].Where(j=>Get(records[j],"RECORD")=="44").SelectMany(j=>children[j])
                .Concat(children[i]).Where(j=>Get(records[j],"RECORD")=="45" &&
                    Names.Equals(Get(records[j],"MODELTYPE"),"PCBLIB") &&
                    Get(records[j],"ISCURRENT")?.ToUpperInvariant() is "T" or "TRUE" or "1").ToArray();
            if(models.Length!=1 || Get(records[models[0]],"MODELNAME") is not {Length:>0} pattern)
                throw new InvalidDataException($"{name} 缺少唯一的当前封装。");
            var id=ids.Single();
            rows.Add(new(id,name,WebUtility.HtmlDecode(pattern),Get(c,"SOURCELIBRARYNAME") ?? ""));
            if(output==null || included?.Contains(id)!=true) continue;
            c=Set(c,"SOURCELIBRARYNAME",Path.GetFileName(sch!));
            c=Set(c,"LIBRARYPATH",sch!);
            blocks[i+1]=Block(c);
            var model=records[models[0]];
            model=Set(model,"MODELDATAFILEENTITY1",Path.GetFileName(pcb!));
            model=Set(model,"MODELDATAFILEKIND1","PCBLIB");
            model=Set(model,"DATAFILECOUNT","1");
            blocks[models[0]+1]=Block(model);
        }
        if (output!=null && rows.Any(row=>included!.Contains(row.Id)))
        {
            File.Copy(sheet,output);
            var bytes=blocks.SelectMany(b=>b).ToArray();
            using(var stream=File.Open(output,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
            using(var doc=RootStorage.Open(stream,StorageModeFlags.None)) Write(doc,"FileHeader",bytes);
            using var verify=OpenSource(output);
            if(!Read(verify,"FileHeader").SequenceEqual(bytes)) throw new IOException("AD 图页关联回读不一致。");
        }
        return rows.ToArray();
    }
}
