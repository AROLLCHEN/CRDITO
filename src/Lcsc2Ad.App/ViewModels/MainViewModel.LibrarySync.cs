using System.IO;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    internal async Task<string> SynchronizeAsync(PrivateLibraryStore store,IProgress<string> progress,CancellationToken token)
    {
        CheckLibraryIdle();
        var catalog=await BrowseCatalogAsync(refresh:true);
        var incomplete=catalog.Where(r=>!r.Available).Select(r=>r.Part.SourcePartId).ToHashSet();
        var local=catalog.Where(r=>r.Available && r.Review!="已停用").ToArray();
        var changed=false;
        try
        {
            return await Task.Run(async ()=>
            {
                var remote=(await store.ListAsync(token)).Where(x=>!x.Native).ToArray();
                var index=await _library.PackageIndexAsync(PersonalSource,token);
                var known=new HashSet<(string Id,string Revision)>();
                var downloaded=0;
                var uploaded=0;
                var current=0;
                foreach (var item in remote)
                {
                    token.ThrowIfCancellationRequested();
                    if (!incomplete.Contains(item.Id) && index.TryGetValue((item.Id,item.Hash),out var revision) &&
                        Directory.Exists(Path.Combine(ManagedRoot,item.Id,revision)))
                    {
                        known.Add((item.Id,revision));
                        continue;
                    }
                    progress.Report($"取回 {item.Title}    ·    已取回 {downloaded} 个版本");
                    var bytes=await store.ReadAsync(item,token);
                    var part=await PortableLibrary.UnpackAsync(bytes,item.Id,ManagedRoot,token);
                    await _library.AddVersionAsync(part,token);
                    changed=true;
                    await _library.RecordPackageAsync(part,item,token);
                    known.Add((item.Id,part.LibraryRevision!));
                    downloaded++;
                }
                foreach (var row in local)
                {
                    token.ThrowIfCancellationRequested();
                    var id=row.Part.SourcePartId;
                    if (row.Part.LibraryRevision is {} rev && known.Contains((id,rev))) { current++; continue; }
                    progress.Report($"保存 {id}    ·    已存入 {uploaded} 个版本");
                    await UploadPartAsync(store,row.Part,token);
                    uploaded++;
                }
                return $"取回 {downloaded} 个版本，存入 {uploaded} 个版本，跳过 {current} 个已同步器件。";
            },token);
        }
        finally
        {
            if (changed) await RefreshPersonalIndexAsync();
        }
    }
}
