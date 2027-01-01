using System.Security.Cryptography;
using System.Text;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public sealed partial class JlcEdaOnlineProvider
{
    public string ManagedRoot { get; }
    public string ResponseCache { get; set; }

    public string ModelFolder(ComponentRecord part)
    {
        var id = SanitizeFileName(part.SourcePartId.Trim().ToUpperInvariant());
        if (part.LibraryRevision is not { } revision) return Path.Combine(_cacheRoot,id);
        if (revision.Length != 64 || !revision.All(char.IsAsciiHexDigit) ||
            !System.Text.RegularExpressions.Regex.IsMatch(id,@"\AC[0-9]{1,18}\z"))
            throw new InvalidDataException("库版本标识无效。");
        return Path.Combine(ManagedRoot,id,revision);
    }

    // A snapshot is published by a single directory rename. A failed copy never
    // changes the catalog, and concurrent saves of identical content converge.
    public Task<ComponentRecord> SnapshotAsync(ComponentRecord part, CancellationToken token = default) =>
        SnapshotIntoAsync(part,ManagedRoot,token);

    public async Task<ComponentRecord> SnapshotIntoAsync(ComponentRecord part, string destination, CancellationToken token = default,
        string? importedRevision=null)
    {
        var id = part.SourcePartId;
        if (part.Source != SourceName || !System.Text.RegularExpressions.Regex.IsMatch(id,@"\AC[0-9]{1,18}\z") ||
            part.Symbol == null || part.Footprint == null || !HasLocalFiles(part))
            throw new InvalidDataException($"{id} 的模型不完整，请先重新下载。");
        // Old two-terminal parts acquire their passive pin defaults on database read.
        // Hash the same normalized geometry that is persisted and read back.
        part=ComponentRecordTextNormalizer.Normalize(part);
        var src = ModelFolder(part);
        var parent = Directory.CreateDirectory(Path.Combine(destination,id));
        if (parent.LinkTarget!=null || new DirectoryInfo(src).LinkTarget!=null)
            throw new IOException("器件模型目录不能是链接。");
        var stage = parent.CreateSubdirectory("." + Guid.NewGuid().ToString("N"));
        var copied = new List<string>();
        try
        {
            var names = new[] { id+".symbol.easyeda-pro.jsonl",id+".footprint.easyeda-pro.jsonl" }.ToList();
            if (part.ThreeDModel != null) names.Add(id+".step");
            foreach (var name in names)
            {
                token.ThrowIfCancellationRequested();
                var from = name.EndsWith(".step",StringComparison.Ordinal) ? part.ThreeDModel!.LocalPath! : Path.Combine(src,name);
                if (new FileInfo(from).LinkTarget!=null ||
                    !string.Equals(Path.GetDirectoryName(Path.GetFullPath(from)),Path.GetFullPath(src),StringComparison.OrdinalIgnoreCase))
                    throw new IOException("模型文件必须位于器件目录内。");
                var to = Path.Combine(stage.FullName,name);
                await using var input = File.OpenRead(from);
                await using var output = new FileStream(to,FileMode.CreateNew,FileAccess.Write,FileShare.None,81920,true);
                copied.Add(to);
                await input.CopyToAsync(output,token).ConfigureAwait(false);
            }
            // Stock, URLs, timestamps and regenerated previews do not create CAD revisions.
            var identity=System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(new
            {
                Format=2, part.ManufacturerPartNumber, part.PackageName, part.Symbol, part.Footprint,
                Placement=part.ThreeDModel?.Placement, Transform=part.ThreeDModel?.SourceTransform
            });
            async Task<string> Digest(string dir,bool legacy=false)
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                hash.AppendData(legacy ? Encoding.UTF8.GetBytes(part.ContentHash) : identity);
                foreach (var name in names)
                {
                    await using var file = File.OpenRead(Path.Combine(dir,name));
                    if (file.Length == 0) throw new InvalidDataException($"空文件 {name}");
                    hash.AppendData(await SHA256.HashDataAsync(file,token).ConfigureAwait(false));
                }
                return Convert.ToHexString(hash.GetHashAndReset());
            }
            var revision = await Digest(stage.FullName).ConfigureAwait(false);
            var expected=importedRevision ?? part.LibraryRevision;
            if (expected!=null && revision!=expected && expected!=await Digest(stage.FullName,true).ConfigureAwait(false))
                throw new InvalidDataException($"{id} 的版本内容被修改，请检查备份。");
            var saved = part with { LibraryRevision = revision };
            var folder = Path.Combine(parent.FullName,revision);
            try { Directory.Move(stage.FullName, folder); }
            catch (IOException) when (Directory.Exists(folder))
            {
                if (new DirectoryInfo(folder).LinkTarget!=null) throw new IOException("不能写入链接目录。");
                // A verified copy can fill holes left by an interrupted transfer.
                // Never replace an existing file, even if its contents have changed.
                foreach (var name in names)
                {
                    var existing=Path.Combine(folder,name);
                    if (new FileInfo(existing).LinkTarget!=null) throw new IOException("模型文件不能是链接。");
                    if (File.Exists(existing)) continue;
                    try { File.Move(Path.Combine(stage.FullName,name),existing); }
                    catch (IOException) when (File.Exists(existing)) { }
                }
                if (revision != await Digest(folder).ConfigureAwait(false))
                    throw new InvalidDataException($"{id} 的已存版本与源文件不符。");
            }
            return saved with { ThreeDModel = part.ThreeDModel is { } model
                ? model with { LocalPath = Path.Combine(folder,id+".step") } : null };
        }
        finally
        {
            if (Directory.Exists(stage.FullName))
            {
                foreach (var path in copied) File.Delete(path);
                Directory.Delete(stage.FullName);
            }
        }
    }
}
