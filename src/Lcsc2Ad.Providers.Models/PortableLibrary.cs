using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

// Only explicitly selected library files, or one device with its original source geometry.
// Do not copy the machine's database, project paths or placement history.
public static class PortableLibrary
{
    private const int MaxExpanded = 192*1024*1024;
    private const int MaxEntries = 512;
    private const string Manifest="component.json";
    private static readonly DateTimeOffset Epoch = new(2000,1,1,0,0,0,TimeSpan.Zero);
    private static readonly string[] Native = [".olb",".schlib",".pcblib",".dra",".psm",".pad",".step",".stp"];
    private static string[] Models(string id,bool step) =>
        [id+".symbol.easyeda-pro.jsonl",id+".footprint.easyeda-pro.jsonl",.. step ? new[] { id+".step" } : Array.Empty<string>()];

    public static async Task<byte[]> PackAsync(JlcEdaOnlineProvider provider, ComponentRecord part, CancellationToken token)
    {
        Validate(part,part.SourcePartId);
        var folder=provider.ModelFolder(part);
        var step=part.ThreeDModel;
        if (step!=null && (string.IsNullOrWhiteSpace(step.LocalPath) ||
            !string.Equals(Path.GetDirectoryName(Path.GetFullPath(step.LocalPath)),Path.GetFullPath(folder),StringComparison.OrdinalIgnoreCase) ||
            !step.LocalPath.EndsWith(".step",StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("3D 模型不在器件目录中，请先入库。");
        var copy=part with { ThreeDModel=step==null ? null : step with { LocalPath=null,FileName=part.SourcePartId+".step" } };
        var meta=JsonSerializer.SerializeToUtf8Bytes(copy);
        if (meta.Length>24*1024*1024) throw new InvalidDataException("器件信息超出大小上限。");
        var names=Models(part.SourcePartId,step!=null);
        return await Pack(names.Select(n=>(n,n.EndsWith(".step",StringComparison.Ordinal) ? step!.LocalPath! : Path.Combine(folder,n))),meta,token);
    }

    private static void Validate(ComponentRecord part,string id)
    {
        if (part.Source!=JlcEdaOnlineProvider.SourceName || part.SourcePartId!=id || !Regex.IsMatch(id,@"\AC[0-9]{1,18}\z") ||
            part.Symbol?.Pins==null || part.Footprint?.Pads==null || part.PreviewScene==null ||
            part.ModelVersion!=JlcEdaOnlineProvider.FullModelVersion || string.IsNullOrWhiteSpace(part.ContentHash) ||
            string.IsNullOrWhiteSpace(part.ManufacturerPartNumber) || part.Parameters==null || part.SearchAttributes==null ||
            part.LibraryRevision is {} rev && (rev.Length!=64 || !rev.All(char.IsAsciiHexDigit)))
            throw new InvalidDataException("器件编号或模型不完整。");
    }

    private static bool ValidLibraryName(string name) =>
        name.Length is > 0 and <= 160 && name.IndexOfAny(Path.GetInvalidFileNameChars())<0 &&
        name.IndexOfAny(['\\','/',':'])<0 && !Regex.IsMatch(name,@"\A(?:CON|PRN|AUX|NUL|COM\d|LPT\d)\.",RegexOptions.IgnoreCase) &&
        Native.Contains(Path.GetExtension(name),StringComparer.OrdinalIgnoreCase);

    public static Task<byte[]> PackFilesAsync(string[] files,CancellationToken token)
    {
        var names=files.Select(x=>Path.GetFileName(x)).ToArray();
        ValidateFiles(names);
        if (files.Select(x=>Path.GetDirectoryName(Path.GetFullPath(x))).Distinct(StringComparer.OrdinalIgnoreCase).Count()!=1)
            throw new InvalidDataException("请选择同一目录中的一组库文件。");
        return Pack(files.OrderBy(f=>f,StringComparer.OrdinalIgnoreCase).Select(f=>(Path.GetFileName(f),f)),null,token);
    }
    private static void ValidateFiles(string[] names)
    {
        if (names.Length is 0 or > MaxEntries || names.Any(n=>!ValidLibraryName(n)) ||
            names.Distinct(StringComparer.OrdinalIgnoreCase).Count()!=names.Length ||
            !names.Any(n=>Path.GetExtension(n).ToLowerInvariant() is ".olb" or ".schlib" or ".pcblib" or ".dra" or ".psm"))
            throw new InvalidDataException("请选择库文件，可同时选择对应的封装及 STEP 文件。");
    }

    private static async Task<byte[]> Pack(IEnumerable<(string Name,string Path)> files,byte[]? manifest,CancellationToken token)
    {
        using var data=new MemoryStream();
        using (var zip=new ZipArchive(data,ZipArchiveMode.Create,true))
        {
            Stream Add(string name)
            {
                var entry=zip.CreateEntry(name,CompressionLevel.Fastest);
                entry.LastWriteTime=Epoch;
                return entry.Open();
            }
            long total=manifest?.Length ?? 0;
            if (manifest!=null)
            {
                using var stream=Add(Manifest);
                await stream.WriteAsync(manifest,token);
            }
            foreach (var (name,path) in files)
            {
                token.ThrowIfCancellationRequested();
                var file=new FileInfo(path);
                if (file.LinkTarget!=null || file.Directory?.LinkTarget!=null || !file.Exists || file.Length==0 ||
                    File.Exists(path+"lck")) throw new IOException($"文件缺失、为链接或正在使用，请检查 {name}。");
                await using var input=file.OpenRead();
                if ((total+=input.Length)>MaxExpanded) throw new InvalidDataException("库文件过大，请分批存入。");
                using var output=Add(name);
                await input.CopyToAsync(output,token);
            }
        }
        return data.ToArray();
    }

    public static async Task<ComponentRecord> UnpackAsync(byte[] data,string id,string managedRoot,CancellationToken token)
    {
        using var zip=new ZipArchive(new MemoryStream(data,false));
        if (zip.Entries.Count is <3 or >4 || zip.GetEntry(Manifest) is not {} meta || meta.Length>24*1024*1024)
            throw new InvalidDataException("器件包格式不正确。");
        ComponentRecord part;
        using (var stream=meta.Open())
            part=await JsonSerializer.DeserializeAsync<ComponentRecord>(stream,cancellationToken:token)
                ?? throw new InvalidDataException("缺失器件信息。");
        Validate(part,id);
        var names=Models(id,part.ThreeDModel!=null);
        if (zip.Entries.Count!=names.Length+1 || names.Any(name=>zip.GetEntry(name)==null)) throw new InvalidDataException("器件文件不完整。");
        var root=Directory.CreateTempSubdirectory("crdito-part-");
        var stage=root.CreateSubdirectory(id);
        try
        {
            await Extract(zip,names,stage.FullName,token);
            using var provider=new JlcEdaOnlineProvider(root.FullName,managedRoot:managedRoot);
            var local=part with { LibraryRevision=null,ThreeDModel=part.ThreeDModel is {} model ?
                model with { FileName=id+".step",LocalPath=Path.Combine(stage.FullName,id+".step") } : null };
            return await provider.SnapshotIntoAsync(local,managedRoot,token,part.LibraryRevision);
        }
        finally
        {
            foreach(var name in names) File.Delete(Path.Combine(stage.FullName,name));
            stage.Delete();
            root.Delete();
        }
    }

    public static async Task<string[]> UnpackFilesAsync(byte[] data,string libraryRoot,CancellationToken token)
    {
        using var zip=new ZipArchive(new MemoryStream(data,false));
        if (zip.Entries.Count>MaxEntries) throw new InvalidDataException("文件数量过多。");
        var names=zip.Entries.Select(e=>e.FullName).ToArray();
        ValidateFiles(names);
        var root=Directory.CreateDirectory(libraryRoot);
        var final=Path.Combine(root.FullName,Convert.ToHexString(SHA256.HashData(data)));
        var stage=root.CreateSubdirectory("."+Guid.NewGuid().ToString("N"));
        try
        {
            await Extract(zip,names,stage.FullName,token);
            try { Directory.Move(stage.FullName,final); }
            catch(IOException) when(Directory.Exists(final))
            {
                foreach(var name in names)
                {
                    var existing=new FileInfo(Path.Combine(final,name));
                    if (!existing.Exists || existing.LinkTarget!=null || existing.Directory?.LinkTarget!=null)
                        throw new IOException("本机副本已变化，请先检查库文件。");
                    using var previous=existing.OpenRead();
                    using var unpacked=File.OpenRead(Path.Combine(stage.FullName,name));
                    var originalHash=await SHA256.HashDataAsync(previous,token);
                    var actualHash=await SHA256.HashDataAsync(unpacked,token);
                    if (!originalHash.SequenceEqual(actualHash))
                        throw new IOException("本机副本已修改，已保留本地修改。");
                }
            }
            return names.Select(n=>Path.Combine(final,n)).ToArray();
        }
        finally
        {
            if (Directory.Exists(stage.FullName))
            {
                foreach(var name in names) File.Delete(Path.Combine(stage.FullName,name));
                stage.Delete();
            }
        }
    }

    private static async Task Extract(ZipArchive zip,string[] names,string dir,CancellationToken token)
    {
        long total=0;
        foreach (var name in names)
        {
            var entry=zip.GetEntry(name)!;
            if (entry.Length<=0 || (total+=entry.Length)>MaxExpanded) throw new InvalidDataException("库文件大小异常。");
            using var input=entry.Open();
            await using var output=new FileStream(Path.Combine(dir,name),FileMode.CreateNew,FileAccess.Write,FileShare.None);
            await input.CopyToAsync(output,token);
            if (entry.Length!=output.Length) throw new InvalidDataException("库文件未下载完整。");
        }
    }
}
