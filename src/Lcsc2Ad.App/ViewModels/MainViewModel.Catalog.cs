using System.IO;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    internal string DownloadCache => _settings.DownloadCache ?? Path.Combine(_paths.Root,"cache","downloads");
    internal string ManagedRoot => _jlcEdaProvider.ManagedRoot;
    internal IReadOnlyList<ProjectLibraries> ProjectHistory => _settings.Projects;
    internal ProjectLibraries CurrentProfile => CadenceMode ? CaptureProfile : AdProfile;

    internal (string Schematic,string Board) OutputPaths
    {
        get
        {
            if (CadenceMode)
            {
                var capture = CaptureLibraries;
                var symbol = CaptureDesign == null && capture.Folder == null
                    ? @"当前工程\LIB\" + (capture.Separate ? "器件名.olb" : capture.Name)
                    : capture.Target(CaptureDesign,"器件名");
                return (symbol,CaptureDestination);
            }
            var target = AdTarget;
            return (target.SchematicLibraryPath,target.PcbLibraryPath);
        }
    }

    private void SetProject(ProjectLibraries profile) =>
        _settings = _settings with { Projects = (profile with { UseProjectPaths = true }).ReplaceIn(_settings.Projects) };

    internal async Task SaveProjectAsync(ProjectLibraries profile)
    {
        CheckLibraryIdle();
        RefreshBridge();
        if (string.IsNullOrEmpty(CurrentProject) ||
            !string.Equals(CurrentProject,profile.Project,StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("当前工程已变化，请重新打开工程配置。");
        var next = BuildCurrentSettings() with { Projects = (profile with { UseProjectPaths = true }).ReplaceIn(_settings.Projects) };
        await _settingsStore.SaveAsync(next);
        _settings = _settings with { Projects = next.Projects };
        _lastCaptureLibrary = null;
        if (AdMode) UpdateProjectLibrary(ActiveAdProject,true);
        else ClearCaptureChoice();
        OnPropertyChanged(nameof(OutputPaths));
    }

    internal async Task<string> ExportToProjectAsync(string project,string folder,string? bin,CancellationToken token)
    {
        CheckLibraryIdle();
        Exporting=true;
        try
        {
            using var export=new ProjectLibraryExport(project,folder,LocalLibraryPath,bin);
            void CheckClosed()
            {
                if (export.Profile.Capture!=null && string.Equals(CapturePlacement.CurrentDesign(),project,StringComparison.OrdinalIgnoreCase) ||
                    export.Profile.Capture==null && AltiumPlacementExtensionHeartbeat.IsReadyForRunningAltium(_paths,out var ad)
                        && string.Equals(ad,project,StringComparison.OrdinalIgnoreCase))
                    throw new IOException("工程仍在编辑器中打开。请保存并关闭这个工程后再导出。");
            }
            CheckClosed();
            await Task.Run(()=>export.BuildAsync(_library,_jlcEdaProvider,LocalLibraryPath,token),token);
            token.ThrowIfCancellationRequested();
            var profile=export.Profile;
            var capture=profile.Capture!=null;
            var symbol=profile.Capture?.Target(project,"") ?? profile.Schematic!;
            var files=LinkedLibraries.Append(symbol);
            if (!capture) files=files.Append(profile.Pcb!);
            var folders=CadenceFolders.ToList();
            if (capture) folders.Add(new(profile.CaptureOutput!,[symbol]));
            var settings=BuildCurrentSettings() with
            {
                Projects=profile.ReplaceIn(_settings.Projects),
                LinkedLibraries=files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
                CadenceFolders=folders.ToArray()
            };
            CheckClosed();
            await export.CommitAsync(async ()=>
            {
                await _settingsStore.SaveAsync(settings);
                try
                {
                    if (capture) CadenceSearchPaths.Ensure(bin!,profile.CaptureOutput!);
                }
                catch { await _settingsStore.SaveAsync(BuildCurrentSettings()); throw; }
                _settings=settings;
            });
            _lastCaptureLibrary=null;
            if (AdMode) UpdateProjectLibrary(ActiveAdProject,true);
            else ClearCaptureChoice();
            OnPropertyChanged(nameof(OutputPaths));
            return $"已关联 {export.Count} 个符号，导出 {export.Models} 个 STEP 模型。"+
                (export.Skipped==0?"":$"\n{export.Skipped} 个外部符号保留原关联。")+"\n"+folder;
        }
        finally { Exporting=false; }
    }

    internal async Task SetDownloadCacheAsync(string? folder)
    {
        CheckLibraryIdle();
        if (folder != null)
        {
            folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
            if (IsDesignFolder(folder) || File.Exists(Path.Combine(folder,".crdito-library.db")) ||
                new[] { LocalLibraryPath, _paths.LibraryDownloads, _paths.Libraries }.Any(p =>
                    Path.GetRelativePath(p,folder) is "." ||
                    IsBelow(p,folder) || IsBelow(folder,p)))
                throw new InvalidOperationException("下载缓存需要独立目录，请勿选择器件库或工程目录。");
            Directory.CreateDirectory(folder);
        }
        await _settingsStore.SaveAsync(BuildCurrentSettings() with { DownloadCache = folder });
        _settings = _settings with { DownloadCache = folder };
        _jlcEdaProvider.ResponseCache = DownloadCache;
        OnPropertyChanged(nameof(DownloadCache));

        static bool IsBelow(string root,string path) => path.StartsWith(
            Path.TrimEndingDirectorySeparator(root) + Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    }

    internal async Task SaveProfilesAsync(Dictionary<string,PartProfile> edits)
    {
        CheckLibraryIdle();
        await _library.SetProfilesAsync(JlcEdaOnlineProvider.SourceName,edits);
        await RefreshReviewAsync();
        _indexRevision++;
        _localIndex = null;
    }

    private HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);
    private async Task RefreshReviewAsync()
    {
        var profiles = await _library.ProfilesAsync(JlcEdaOnlineProvider.SourceName);
        _disabled = profiles.Where(x=>x.Value.Review=="已停用").Select(x=>x.Key)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        RefreshCurrentActions();
    }

    private bool IsRetired => SelectedComponent is { Source:JlcEdaOnlineProvider.SourceName } p &&
        _disabled.Contains(p.SourcePartId);

    private async Task TrackSubmissionAsync(ComponentRecord part,string? project,string target)
    {
        if (string.IsNullOrEmpty(project)) return;
        try { await _library.RecordSubmissionAsync(part.Source,part.SourcePartId,project,target); }
        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException)
        { System.Diagnostics.Debug.WriteLine(ex); }
    }

    internal async Task<string[]> UsageAsync(string id)
    {
        var uses=await _library.UsageAsync(JlcEdaOnlineProvider.SourceName,id);
        var exports=await ExportHistoryAsync(id,0);
        return uses.Select(x=>$"{x.Time.LocalDateTime:yyyy-MM-dd HH:mm}   {x.Target} 提交   {x.Project}")
            .Concat(exports.Where(x=>x.PartId==id).Select(x=>$"{x.LocalTime}   {x.Target} 导出{x.Status}   {x.Folder}")).ToArray();
    }

    internal Task<List<PartVersion>> VersionsAsync(string id) =>
        _library.VersionsAsync(JlcEdaOnlineProvider.SourceName,id);

    internal async Task SaveVersionAsync(ComponentRecord card, bool online = false)
    {
        CheckLibraryIdle();
        var db = _library;
        var provider = _jlcEdaProvider;
        var token = _previewLifetime.Token;
        var part = card;
        if (online)
        {
            using var fresh = new JlcEdaOnlineProvider(_paths.LibraryDownloads, managedRoot: ManagedRoot, responses: DownloadCache);
            part = (await fresh.GetBundleAsync(card.SourcePartId,token)).Component;
        }
        else if (card.Symbol == null)
            part = (await db.GetAsync(card.Source,card.SourcePartId,token))?.Component
                ?? throw new InvalidDataException("器件已移除。");
        if (part.SourcePartId != card.SourcePartId || !HasReusableModels(part))
            throw new InvalidDataException("未取得完整的同一器件，请重新检查。");
        var snapshot = await Task.Run(()=>provider.SnapshotAsync(part,token),token);
        await db.CommitVersionAsync(snapshot,token);
        InvalidateVersion(provider,part.SourcePartId);
        if (IsLocal) await SearchAsync();
    }
    internal Task<int> ArchiveAsync(string file)
    {
        CheckLibraryIdle();
        var db=_library;
        var refs=new LibraryReferences(LinkedLibraries.ToArray(),CadenceFolders.ToArray(),_settings.PreviewLinks ?? [],_settings.Projects)
            { ManualLibraryPaths = _settings.ManualLibraryPaths };
        var root=_paths.LibraryDownloads;
        var models=ManagedRoot;
        return Task.Run(()=>db.ArchiveAsync(file,JlcEdaOnlineProvider.SourceName,root,models,refs));
    }

    internal async Task RestoreAsync(string zip,string parent,bool links)
    {
        CheckLibraryIdle();
        var result=await Task.Run(()=>SqliteComponentCache.RestoreArchive(zip,parent,JlcEdaOnlineProvider.SourceName));
        await MergeFolderAsync(result.Folder);
        if (!links) return;
        var refs=result.References;
        var comparer=StringComparer.OrdinalIgnoreCase;
        var folders=CadenceFolders.Concat(refs.Folders).GroupBy(f=>f.Path,comparer)
            .Select(g=>new CadenceFolder(g.Key,g.SelectMany(f=>f.SymbolLibraries).Distinct(comparer).ToArray())).ToArray();
        var next=BuildCurrentSettings() with
        {
            LinkedLibraries=LinkedLibraries.Concat(refs.Files).Distinct(comparer).ToArray(),
            ManualLibraryPaths=ManualPaths(refs.ManualLibraryPaths ?? new LibrarySources(new AppSettings
            {
                Projects=refs.Projects, LinkedLibraries=refs.Files, CadenceFolders=refs.Folders
            },LocalLibraryPath,null).Manual.ToArray()),
            CadenceFolders=folders,
            PreviewLinks=(_settings.PreviewLinks ?? []).Concat(refs.Previews)
                .DistinctBy(x=>(x.SymbolFile.ToUpperInvariant(),x.SymbolName)).ToArray()
        };
        await _settingsStore.SaveAsync(next);
        _settings=next;
    }
}
