using System.IO;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    private const string PersonalSource=JlcEdaOnlineProvider.SourceName;

    internal async Task<int> RelocatePersonalLibraryAsync(string folder,IProgress<int>? progress,CancellationToken token)
    {
        await InitializeAsync();
        CheckLibraryIdle();
        if (PersonalLibraryLocation.Overlap(DownloadCache,folder) ||
            PrivateSettings is { Kind:PrivateStorage.Folder } cloud && PersonalLibraryLocation.Overlap(cloud.Address,folder))
            throw new InvalidOperationException("请选择与下载缓存、私有库同步目录分开的文件夹。");
        var count=await Task.Run(()=>PersonalLibraryLocation.RelocateAsync(_paths,folder,progress,token),token);
        var next=new SqliteComponentCache(_paths.PersonalDatabase);
        await next.InitializeAsync();
        var provider=new JlcEdaOnlineProvider(_paths.LibraryDownloads,managedRoot:Path.Combine(LocalLibraryPath,"Models"),
            responses:DownloadCache);
        ResetSearch();
        _library=next;
        _jlcEdaProvider.Dispose();
        _jlcEdaProvider=provider;
        RecentParts.Clear();
        _recentReads.Clear();
        _indexBuild=null;
        OnPropertyChanged(nameof(LocalLibraryPath));
        OnPropertyChanged(nameof(LibraryDatabase));
        await RefreshPersonalIndexAsync();
        StatusMessage="个人总库已迁至 "+LocalLibraryPath;
        return count;
    }

    private Task KeepModelAsync(ComponentRecord part,CancellationToken token)
    {
        if (part.Source!=PersonalSource) return Task.CompletedTask;
        if (!HasReusableModels(part)) throw new InvalidDataException($"{part.SourcePartId} 的模型尚未完整加载。");
        var provider = _jlcEdaProvider;
        var db = _library;
        return Task.Run(async () =>
        {
            var saved = part.LibraryRevision == null ? await provider.SnapshotAsync(part,token) : part;
            await db.AddVersionAsync(saved,token);
        },token);
    }

    private void IncludeLibraryIds(IEnumerable<string> ids)
    {
        _libraryIds.UnionWith(ids);
        OnPropertyChanged(nameof(CanFavorite));
        _indexRevision++;
        _localIndex = null;
    }

    private async Task ImportPreviousLibrariesAsync(AppSettings settings,CancellationToken token)
    {
        var active=settings.LocalLibraryPath;
        var warnings=new List<string>();
        async Task Migrate(string root,string file,string versions,string key)
        {
            try
            {
                if (await _library.ImportedAsync(key,token)) return;
                if (!File.Exists(file)) throw new FileNotFoundException("目录暂不可用，重新启动时将重试。");
                await ImportFromAsync(root,file,versions,key,token);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warnings.Add($"{file}\n{ex.Message}");
            }
        }

        // Prioritize the user's last active library. Keep the two old databases and
        // all source files untouched, even after successful migration.
        if (!string.IsNullOrWhiteSpace(active) && !SameFolder(active,_paths.CacheModels) && !SameFolder(active,LocalLibraryPath))
            await Migrate(active,Path.Combine(active,".crdito-library.db"),Path.Combine(active,"Models"),"personal-active-v1");
        var previous=Path.Combine(_paths.Database,"lcsc2ad.db");
        if (File.Exists(previous))
            await Migrate(_paths.CacheModels,previous,Path.Combine(_paths.Root,"library","Models"),"personal-default-v1");
        if (warnings.Count>0)
            LibraryWarning="部分旧库未合并，已保留原件。\n"+string.Join("\n",warnings);
    }

    private static bool SameFolder(string left,string right) =>
        StringComparer.OrdinalIgnoreCase.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(left)),
            Path.TrimEndingDirectorySeparator(Path.GetFullPath(right)));

    private async Task<LibraryImport> ImportFromAsync(string root,string file,string versions,string? key,CancellationToken token)
    {
        // A missing legacy models folder still has useful searchable metadata.
        using var original=Directory.Exists(root) ? new JlcEdaOnlineProvider(root,managedRoot:versions) : null;
        async Task<ComponentRecord?> Copy(ComponentRecord part,CancellationToken ct)
        {
            if (original==null || !HasReusableModels(part)) return null;
            var folder=original.ModelFolder(part);
            var id=part.SourcePartId;
            if (!Directory.Exists(folder) || new DirectoryInfo(folder).LinkTarget!=null) return null;
            if (part.ThreeDModel is {} model)
            {
                var name=Path.GetFileName(model.LocalPath);
                if (part.LibraryRevision!=null) name=id+".step";
                if (string.IsNullOrEmpty(name) || !name.StartsWith(id,StringComparison.OrdinalIgnoreCase)
                    || !name.EndsWith(".step",StringComparison.OrdinalIgnoreCase) || name.IndexOfAny(Path.GetInvalidFileNameChars())>=0)
                    return null;
                part=part with { ThreeDModel=model with { LocalPath=Path.Combine(folder,name) } };
            }
            if (!original.HasLocalFiles(part)) return null;
            return await original.SnapshotIntoAsync(part,ManagedRoot,ct);
        }
        return await _library.MergeLibraryAsync(file,PersonalSource,Copy,key,token);
    }

    internal async Task<LibraryImport> MergeFolderAsync(string folder)
    {
        CheckLibraryIdle();
        var root=Path.GetFullPath(folder);
        var result=await Task.Run(()=>ImportFromAsync(root,Path.Combine(root,".crdito-library.db"),
            Path.Combine(root,"Models"),null,_previewLifetime.Token));
        await RefreshPersonalIndexAsync();
        return result;
    }

    internal async Task RefreshPersonalIndexAsync()
    {
        _indexRevision++;
        _localIndex=null;
        await ReloadCatalogAsync();
        await RefreshReviewAsync();
        if (IsLocal) await SearchAsync();
    }

    internal Task<LibraryOverview> LibraryOverviewAsync() => _library.OverviewAsync(PersonalSource);
}
