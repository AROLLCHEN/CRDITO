using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

// All converters work on snapshots. Only the final, explicitly requested
// association may replace a saved project file, with a byte-for-byte backup.
internal sealed class ProjectLibraryExport : IDisposable
{
    private sealed record Document(string Original,string Before,string Hash,string Updated);
    private readonly List<Document> _changes=[];
    private readonly DirectoryInfo _work;
    private readonly string _staging;
    private readonly bool _capture;
    private readonly string _project;
    private readonly string _destination;
    private readonly string? _bin;
    private bool _published;
    private Action<string>? _register;
    private readonly HashSet<string> _skipped=new(StringComparer.OrdinalIgnoreCase);
    public ProjectLibraries Profile { get; }
    public int Count { get; private set; }
    public int Models { get; private set; }
    public int Skipped => _skipped.Count;
    public string Folder => _destination;
    public string? Bin => _bin;
    private static readonly StringComparer Names=StringComparer.OrdinalIgnoreCase;

    public ProjectLibraryExport(string project,string destination,string master,string? bin)
    {
        _project=Path.GetFullPath(project);
        _destination=Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        _capture=Names.Equals(Path.GetExtension(project),".dsn");
        _bin=bin;
        if (!File.Exists(_project) || !_capture && !Names.Equals(Path.GetExtension(project),".PrjPcb"))
            throw new IOException("请选择已保存的 DSN 或 PrjPcb。");
        if (_capture && !File.Exists(Path.Combine(bin ?? "","tclsh.exe")))
            throw new IOException("未找到 Capture 转换组件，请先指定 Cadence 安装目录。");
        if (PersonalLibraryLocation.Overlap(master,_destination) || File.Exists(_destination) || Directory.Exists(_destination))
            throw new IOException("请选择总库之外的新目录，已有库不会被覆盖。");
        var parent=Directory.GetParent(_destination);
        if (parent?.Exists!=true) throw new DirectoryNotFoundException("目标父目录不存在。");
        for (var cursor=parent;cursor!=null;cursor=cursor.Parent)
            if (cursor.LinkTarget!=null) throw new IOException("请使用实际目录，不能导出到链接目录。");
        Profile=ProjectLibraries.At(_project,_destination,_capture);
        _staging=Path.Combine(parent.FullName,".crdito-"+Guid.NewGuid().ToString("N"));
        _work=Directory.CreateTempSubdirectory("crdito-project-");
    }

    private string Snapshot(string original)
    {
        if (new FileInfo(original).LinkTarget!=null) throw new IOException($"工程文件为链接：{original}");
        var copy=Path.Combine(_work.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName,Path.GetFileName(original));
        using(var input=File.Open(original,FileMode.Open,FileAccess.Read,FileShare.ReadWrite))
        using(var output=File.Create(copy)) input.CopyTo(output);
        return copy;
    }

    public async Task BuildAsync(SqliteComponentCache db,JlcEdaOnlineProvider provider,string master,
        CancellationToken token)
    {
        var input=Snapshot(_project);
        var parts=new List<ProjectPart>();
        var sheets=new List<(string Original,string Snapshot)>();
        var work=_work.CreateSubdirectory("native").FullName;
        System.Xml.Linq.XDocument? xml=null;
        if (_capture)
        {
            xml=await CaptureProject.ReadAsync(_bin!,work,input,token);
            parts.AddRange(CaptureProject.Placed(xml,_skipped));
        }
        else
        {
            // Resolve only sheets listed in this saved project, never adjacent backups.
            foreach(var original in AltiumProject.Sheets(input,_project))
            {
                if (!PersonalLibraryLocation.Overlap(Path.GetDirectoryName(_project)!,original))
                    throw new IOException($"图页位于工程目录外，未改动共享图页：{original}");
                var sheet=Snapshot(original);
                sheets.Add((original,sheet));
                parts.AddRange(AltiumProject.Scan(sheet,_skipped));
            }
        }

        var selected=new Dictionary<string,ComponentRecord>(Names);
        foreach(var id in parts.Select(p=>p.Id).Distinct(Names))
        {
            var part=(await db.GetAsync(JlcEdaOnlineProvider.SourceName,id,token))?.Component;
            if (part is not { Symbol:not null,Footprint:not null,LibraryRevision:not null })
                throw new InvalidDataException($"个人总库缺少 {id} 的完整模型，已停止导出，原工程未改动。");
            if (part.ThreeDModel!=null && !File.Exists(part.ThreeDModel.LocalPath))
                throw new FileNotFoundException($"{id} 的 3D 文件缺失，未切换工程。");
            selected.Add(id,part);
        }
        if(selected.Count==0) throw new InvalidDataException("已保存的图页中没有可从个人总库导出的器件。");
        var unique=parts.DistinctBy(p=>(p.Symbol,p.Id,p.Pattern)).ToArray();
        if (unique.GroupBy(x=>x.Symbol,Names).Any(g=>g.Count()>1))
            throw new IOException("同一符号绑定了不同器件或封装，未更改工程。");
        Count=unique.Length;
        var steps=Directory.CreateDirectory(Path.Combine(_staging,"STEP")).FullName;
        foreach(var part in selected.Values)
        {
            if (part.ThreeDModel is not { LocalPath:{} step } model) continue;
            var path=Path.Combine(steps,part.SourcePartId+".step");
            if (!Names.Equals(CapturePlacementCache.Digest(step),model.ContentHash))
                throw new IOException($"{part.SourcePartId} 的 STEP 与总库校验值不一致。");
            await DirectLibraryExporter.PrepareStepAsync(step,path,token);
            Models++;
        }
        string Source(ComponentRecord p,string type) => Path.Combine(provider.ModelFolder(p),
            $"{p.SourcePartId}.{type}.easyeda-pro.jsonl");
        if (_capture)
        {
            _register=await CaptureProject.BuildAsync(_bin!,work,_staging,Path.Combine(master,"Cadence","FOOTPRINT"),
                unique,id=>selected[id],p=>Source(p,"footprint"),token);
            var olb=Profile.Capture!.Target(_project,"");
            var updated=await CaptureProject.RelinkAsync(_bin!,work,xml!,unique,olb,token);
            _changes.Add(new(_project,input,CapturePlacementCache.Digest(input),updated));
        }
        else
        {
            var merger=new UnifiedAltiumLibraryMerger();
            foreach(var row in unique)
            {
                var part=selected[row.Id];
                var folder=_work.CreateSubdirectory(Guid.NewGuid().ToString("N")).FullName;
                var libs=await DirectLibraryExporter.ExportAsync(part,folder,token,Source(part,"symbol"),
                    Source(part,"footprint"),part.ThreeDModel==null ? null : Path.Combine(steps,row.Id+".step"),row.Symbol,row.Pattern,
                    SchematicDisplayPolicy.For(part,null),linkedPcbLibraryFileName:Path.GetFileName(Profile.Pcb!));
                var result=await merger.MergeAsync(_staging,libs.SchematicLibraryPath,libs.PcbLibraryPath,false,token,
                    new LibrarySelection(row.Symbol,row.Pattern));
                if(!merger.ContainsPlacement(result.SchematicLibraryPath,result.PcbLibraryPath,row.Symbol,row.Pattern,null))
                    throw new InvalidDataException($"封装 {row.Pattern} 的名称或内容冲突，未更改工程。");
            }
            foreach(var sheet in sheets)
            {
                var updated=sheet.Snapshot+".updated";
                AltiumProject.Scan(sheet.Snapshot,_skipped,updated,Profile.Schematic,Profile.Pcb,selected.Keys.ToHashSet(Names));
                if(File.Exists(updated)) _changes.Add(new(sheet.Original,sheet.Snapshot,CapturePlacementCache.Digest(sheet.Snapshot),updated));
            }
            AltiumProject.LinkProject(input,input+".updated",Profile.Schematic!,Profile.Pcb!,_project);
            _changes.Add(new(_project,input,CapturePlacementCache.Digest(input),input+".updated"));
        }
        var manifest=new { Project=_project,Parts=unique.Select(p=>new{p.Id,p.Symbol,p.Pattern,
            Revision=selected[p.Id].LibraryRevision,Step=selected[p.Id].ThreeDModel==null?null:$"STEP/{p.Id}.step"}),
            Unmanaged=_skipped.Order() };
        await File.WriteAllTextAsync(Path.Combine(_staging,"components.json"),
            JsonSerializer.Serialize(manifest,new JsonSerializerOptions{WriteIndented=true}),token);
    }

    public async Task CommitAsync(Func<Task> saveProfile)
    {
        if (_changes.Count==0 || _published) throw new InvalidOperationException("未完成工程库准备。");
        var backup=Directory.CreateDirectory(Path.Combine(_staging,"Backup")).FullName;
        var changed=new Stack<(Document Doc,string Written)>();
        using var guard=_capture ? ReserveDesign() : null;
        foreach(var item in _changes)
        {
            using var stream=File.Open(item.Original,FileMode.Open,FileAccess.ReadWrite,FileShare.None);
            if (Convert.ToHexString(SHA256.HashData(stream))!=item.Hash)
                throw new IOException("导出期间工程已变化，请保存后重试。");
            var name=Path.GetRelativePath(Path.GetDirectoryName(_project)!,item.Original);
            var copy=Path.Combine(backup,name);
            Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
            File.Copy(item.Before,copy);
        }
        Directory.Move(_staging,_destination);
        _published=true;
        try
        {
            _register?.Invoke(Profile.CaptureOutput!);
            foreach(var item in _changes)
            {
                var written=CapturePlacementCache.Digest(item.Updated);
                Replace(item.Original,item.Hash,item.Updated);
                changed.Push((item,written));
                if (CapturePlacementCache.Digest(item.Original)!=written) throw new IOException("写入后文件校验失败。");
            }
            await saveProfile();
        }
        catch
        {
            foreach(var (item,hash) in changed) Replace(item.Original,hash,item.Before);
            throw;
        }
    }

    private FileStream ReserveDesign()
    {
        var side=Path.ChangeExtension(_project,".DSNlck");
        try
        {
            return File.Exists(side) ? File.Open(side,FileMode.Open,FileAccess.Read,FileShare.None)
                : new FileStream(side,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,4096,FileOptions.DeleteOnClose);
        }
        catch(IOException ex){throw new IOException("当前工程仍在 Capture 中打开，请保存并关闭该工程后再导出。",ex);}
    }

    private static void Replace(string path,string expected,string source)
    {
        var stage=path+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            File.Copy(source,stage);
            using(var current=File.Open(path,FileMode.Open,FileAccess.ReadWrite,FileShare.None))
                if(Convert.ToHexString(SHA256.HashData(current))!=expected)
                    throw new IOException($"文件已变化，保留现场：{path}");
            File.Replace(stage,path,null);
        }
        finally { File.Delete(stage); }
    }

    public void Dispose()
    {
        try { _work.Delete(true); } catch (IOException) { }
        if(!_published && Directory.Exists(_staging))
            try { Directory.Delete(_staging,true); } catch(IOException) { }
    }
}
