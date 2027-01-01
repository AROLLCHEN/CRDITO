using System.IO;
using System.Text.Json;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    public string LocalLibraryPath => _paths.PersonalLibrary;
    public string? LibraryWarning { get; private set; }
    private bool _preferExport, _bridgeReady, _captureReady;
    public bool Connected => CadenceMode ? _captureReady : _bridgeReady;
    public string CompactConnectionLabel => CadenceMode
        ? Connected ? "Cadence 已连接" : "Cadence 未连接"
        : ConnectionLabel;
    public string ConnectionLabel => CadenceMode
        ? Connected ? "Capture 已连接" : "Capture 未连接"
        : PreferExport ? "AD 导出模式" : Connected ? "AD 已连接" : "AD 未连接";
    public Func<Task>? ExportRequested { get; set; }
    private bool _cadenceMode;
    public bool CadenceMode
    {
        get => _cadenceMode;
        set
        {
            if (!SetProperty(ref _cadenceMode, value)) return;
            _preparingPlacement?.Cancel();
            _loadedPatternFile = default;
            PlacementPatterns = [];
            OnPropertyChanged(nameof(PlacementPatterns));
            OnPropertyChanged(nameof(PatternSource));
            ResetPlacementPattern();
            RefreshBridge();
            NotifyMode();
            _ = SaveSettingsSafelyAsync();
        }
    }
    public bool AdMode => !CadenceMode;
    public string ModeTitle => CadenceMode ? "Cadence" : "AD";
    public bool ExportFirst => !Connected || (AdMode && PreferExport);
    public bool SelectedQueued => SelectedComponent is { } part && PendingParts.ContainsKey(part.SourcePartId);
    public string QueueLabel => SelectedQueued ? "移出待导出清单" : "加入待导出清单";
    public int QueueCount => PendingParts.Count;
    public Dictionary<string,string> PendingParts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string ExportSummary => PendingParts.Count == 0 ? "批量导出" : $"待导出 ({PendingParts.Count})";
    public string ExportTitle => PendingParts.Count == 0 ? "批量导出器件…" : $"待导出清单 ({PendingParts.Count})…";
    public void RefreshQueue()
    {
        OnPropertyChanged(nameof(ExportTitle));
        OnPropertyChanged(nameof(QueueCount));
        OnPropertyChanged(nameof(SelectedQueued));
        OnPropertyChanged(nameof(QueueLabel));
        OnPropertyChanged(nameof(ExportSummary));
        OnPropertyChanged(nameof(PlacementButtonText));
    }
    public bool ShowSeparateExport => AdMode && !ExportFirst;
    public bool ShowCaptureExport => CadenceMode && !ExportFirst;
    public string RowActionLabel => ExportFirst ? "双击导出" : "双击放置";
    public string PlacementHint => CadenceMode
        ? Connected ? "Capture 已连接"
                    : "未连接 Capture 原理图。"
        : PreferExport ? "当前为 AD 导出模式。"
        : !_bridgeReady ? "未连接 AD 原理图。"
        : "AD 已连接";
    public bool PreferExport
    {
        get => _preferExport;
        set
        {
            if (!SetProperty(ref _preferExport, value)) return;
            RefreshBridge();
            NotifyMode();
            _ = SaveSettingsSafelyAsync();
        }
    }

    public void RefreshBridge()
    {
        if (CadenceMode) { RefreshCaptureFolder(); return; }
        var ready = AltiumPlacementExtensionHeartbeat.IsReadyForRunningAltium(_paths, out var project);
        if (!_buildingJob && !IsPlacementInProgress)
            UpdateProjectLibrary(project);
        if (ready == _bridgeReady) return;
        _bridgeReady = ready;
        NotifyMode();
    }

    private void NotifyMode()
    {
        OnPropertyChanged(nameof(Connected));
        OnPropertyChanged(nameof(ConnectionLabel));
        OnPropertyChanged(nameof(CompactConnectionLabel));
        OnPropertyChanged(nameof(AdMode));
        OnPropertyChanged(nameof(ModeTitle));
        OnPropertyChanged(nameof(ExportFirst));
        OnPropertyChanged(nameof(ShowSeparateExport));
        OnPropertyChanged(nameof(ShowCaptureExport));
        OnPropertyChanged(nameof(RowActionLabel));
        OnPropertyChanged(nameof(PlacementHint));
        OnPropertyChanged(nameof(PlacementButtonText));
        PlaceInAltiumCommand.NotifyCanExecuteChanged();
    }

    private void CheckLibraryIdle()
    {
        if (IsSearching || IsLoadingSelectedModel || DownloadingStep || IsLoadingMore || _waitingForSymbol ||
            _buildingJob || _placedDownloads.Count > 0 || _backgroundTasks.Count > 0 || IsPlacementInProgress || Exporting)
            throw new InvalidOperationException("请等待当前任务结束后再操作本地库。");
    }

    private bool _exporting;
    public bool Exporting
    {
        get => _exporting;
        private set { if (SetProperty(ref _exporting, value)) RefreshCurrentActions(); }
    }
    private static bool IsDesignFolder(string path) =>
        Directory.Exists(path) && Directory.EnumerateFiles(path).Any(file =>
            Path.GetExtension(file).ToLowerInvariant() is ".prjpcb" or ".schdoc" or ".pcbdoc" or ".pcblib" or ".schlib");


    public const string AllFolders = "全部收藏", Unfiled = "未分类";
    public List<string> Folders { get; } = [];
    private string _folderFilter = AllFolders;
    public string FolderFilter { get => _folderFilter; private set => SetProperty(ref _folderFilter, value); }
    private readonly Dictionary<string,string> _categories = new(StringComparer.OrdinalIgnoreCase);
    private record FolderState(string[]? Folders, Dictionary<string,string>? Categories);

    public string LibraryDatabase => _library.DatabaseFile;
    internal CaptureLibrarySettings CaptureLibraries => CaptureProfile.Capture!;
    private string? _lastCaptureLibrary;
    internal string? ActiveCaptureLibrary
    {
        get
        {
            var design = CapturePlacement.CurrentDesign();
            if (design == null && CaptureLibraries.Folder == null) return null;
            var dir = CaptureLibraries.DirectoryFor(design);
            var selected = CaptureLibraries.Separate ? _lastCaptureLibrary : CaptureLibraries.Target(design, "");
            return selected != null && string.Equals(Path.GetDirectoryName(selected), dir, StringComparison.OrdinalIgnoreCase)
                && LinkedLibraries.Contains(selected,StringComparer.OrdinalIgnoreCase) && File.Exists(selected) ? selected : null;
        }
    }

    internal async Task SetCaptureLibrariesAsync(CaptureLibrarySettings libraries)
    {
        CheckLibraryIdle();
        if (CaptureDesign != null)
        {
            await SaveProjectAsync(CurrentProfile with { Capture = libraries });
            return;
        }
        throw new InvalidOperationException("未连接工程时使用个人总库。请先打开需要单独配置的工程。");
    }

    private async Task LinkPlacedLibraryAsync(string file, string footprints)
    {
        _lastCaptureLibrary = file;
        var comparer = StringComparer.OrdinalIgnoreCase;
        if (!LinkedLibraries.Contains(file, comparer))
            _settings = _settings with { LinkedLibraries = [.. LinkedLibraries, file] };
        var existing = CadenceFolders.Where(f => f.SymbolLibraries.Contains(file, comparer)).Select(f => f.Path).ToArray();
        if (!existing.Contains(footprints, comparer))
            await SetCadenceFoldersAsync(file, existing.Append(footprints), automatic: true);
        else await SaveSettingsSafelyAsync();
    }

    public IReadOnlyList<string> LinkedLibraries => _settings.LinkedLibraries ?? [];
    internal LibrarySources SourceScope => new(_settings, LocalLibraryPath, CurrentProject);
    internal IEnumerable<string> VisibleLibraries => LinkedLibraries.Where(SourceScope.Includes);
    internal string MasterFootprints => Path.Combine(LocalLibraryPath, "Cadence", "FOOTPRINT");
    internal IEnumerable<CadenceFolder> VisibleFolders
    {
        get
        {
            var scope = SourceScope;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var folder in CadenceFolders)
                if (scope.Includes(folder.Path) && seen.Add(folder.Path)) yield return folder;
            foreach (var path in scope.Master.Concat(scope.Project))
                if (seen.Add(path) && Directory.Exists(path)) yield return new CadenceFolder(path, []);
        }
    }

    private string[] ManualPaths(IEnumerable<string> add) =>
        (_settings.ManualLibraryPaths ?? []).Concat(add).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    internal Task AddLinkedLibrariesAsync(IEnumerable<string> paths)
    {
        var files = paths.ToArray();
        _settings = _settings with { ManualLibraryPaths = ManualPaths(files) };
        return SetLinkedLibrariesAsync(LinkedLibraries.Concat(files));
    }

    public async Task SetLinkedLibrariesAsync(IEnumerable<string> files)
    {
        var linked=files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var removed=LinkedLibraries.Except(linked,StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _settings = _settings with { LinkedLibraries = linked,
            ManualLibraryPaths = (_settings.ManualLibraryPaths ?? []).Except(removed, StringComparer.OrdinalIgnoreCase).ToArray(),
            CadenceFolders = _settings.CadenceFolders?.Select(f => f with
                { SymbolLibraries = f.SymbolLibraries.Where(s => !removed.Contains(s)).ToArray() }).ToArray(),
            PreviewLinks=_settings.PreviewLinks?
            .Where(l=>!removed.Contains(l.SymbolFile) && !removed.Contains(l.FootprintFile)).ToArray() };
        await SaveSettingsSafelyAsync();
    }

    public IReadOnlyList<CadenceFolder> CadenceFolders => _settings.CadenceFolders ?? [];

    public string[] FoldersForOlb(string olb) => VisibleFolders
        .Where(f => f.SymbolLibraries.Contains(olb, StringComparer.OrdinalIgnoreCase)).Select(f => f.Path).ToArray();

    // A folder can be shared by several OLBs. Only replace the links for the edited OLB.
    public async Task SetCadenceFoldersAsync(string? olb, IEnumerable<string> selected, bool automatic = false)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var paths = selected.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).ToHashSet(comparer);
        var scope = SourceScope;
        if (!automatic)
            _settings = _settings with { ManualLibraryPaths = ManualPaths(paths.Where(path =>
                olb == null || !scope.Master.Contains(path) && !scope.Project.Contains(path))) };
        var folders = CadenceFolders.Select(f =>
        {
            var included = paths.Remove(f.Path);
            if (!automatic && !included && !scope.Includes(f.Path)) return f;
            if (olb == null || f.SymbolLibraries.Contains(olb, comparer) == included) return f;
            return f with { SymbolLibraries = included ? [.. f.SymbolLibraries, olb]
                : f.SymbolLibraries.Where(x => !comparer.Equals(x, olb)).ToArray() };
        }).ToList();
        folders.AddRange(paths.Select(p => new CadenceFolder(p, olb == null ? [] : [olb])));
        await SaveCadenceFoldersAsync(folders.ToArray());
    }

    public Task RemoveCadenceFolderAsync(string folder)
    {
        _settings = _settings with { ManualLibraryPaths = (_settings.ManualLibraryPaths ?? [])
            .Except([folder], StringComparer.OrdinalIgnoreCase).ToArray() };
        return SaveCadenceFoldersAsync(CadenceFolders
            .Where(f => !StringComparer.OrdinalIgnoreCase.Equals(f.Path, folder)).ToArray());
    }

    private async Task SaveCadenceFoldersAsync(CadenceFolder[] folders)
    {
        // Drop only overrides made through a detached folder. Legacy file picks
        // and overrides still covered by another linked folder remain intact.
        _settings = _settings with
        {
            CadenceFolders = folders,
            PreviewLinks = _settings.PreviewLinks?.Where(link => !link.FromCadenceFolder ||
                folders.Any(f => f.SymbolLibraries.Contains(link.SymbolFile, StringComparer.OrdinalIgnoreCase)
                    && link.FootprintFile.StartsWith(Path.EndsInDirectorySeparator(f.Path) ? f.Path : f.Path + Path.DirectorySeparatorChar,
                        StringComparison.OrdinalIgnoreCase))).ToArray()
        };
        await SaveSettingsSafelyAsync();
    }

    public PreviewLink? PreviewLinkFor(LibraryItem part) => _settings.PreviewLinks?.FirstOrDefault(link =>
        string.Equals(link.SymbolFile,part.File,StringComparison.OrdinalIgnoreCase) && link.SymbolName==part.Name);

    public async Task BindPreviewAsync(LibraryItem part, LibraryItem? footprint, bool fromCadenceFolder = false)
    {
        var previous=PreviewLinkFor(part);
        var links=(_settings.PreviewLinks ?? []).Where(x=>x!=previous).ToList();
        if(footprint!=null) links.Add(new(part.File,part.Name,footprint.File,footprint.Name)
        {
            FromCadenceFolder = fromCadenceFolder
        });
        _settings=_settings with {PreviewLinks=links.ToArray()};
        await SaveSettingsSafelyAsync();
    }

    public async Task<LibraryItem> ReadDetailsAsync(ComponentRecord card, CancellationToken token)
    {
        var component = card.Symbol != null ? card :
            (await LocalPreviewAsync(card).WaitAsync(token))?.Component ?? card;
        var item = LibraryItem.Cached(component);
        if (!CadenceMode || component.Symbol is not { Rectangles.Count: > 0 } || component.Footprint == null)
            return item;
        var display = DisplayFor(item);
        var capture = await Task.Run(() => CadenceExporter.PreviewSymbol(component,display),token);
        return item with { Schematic = capture.Schematic };
    }
    public async Task OpenLibraryPartAsync(string id)
    {
        ClearFilters();
        FolderFilter = AllFolders;
        _selectedDataSource = LocalSource;
        OnPropertyChanged(nameof(SelectedDataSource));
        OnPropertyChanged(nameof(IsLocal));
        _inStockOnly = false;
        OnPropertyChanged(nameof(InStockOnly));
        Query = id;
        await SearchAsync();
        var exact = Results.FirstOrDefault(p => p.SourcePartId.Equals(id,StringComparison.OrdinalIgnoreCase));
        if (exact != null)
        {
            SelectedComponent = exact;
            await LoadSelectedModelsAsync();
        }
    }
    public string? FolderOf(string id) => !_favorites.Contains(id) ? null : _categories.GetValueOrDefault(id, Unfiled);
    private void ApplyCatalog(LibraryCatalog catalog)
    {
        _libraryIds = catalog.PartIds;
        OnPropertyChanged(nameof(CanFavorite));
        Folders.Clear();
        Folders.AddRange(catalog.Folders);
        _favorites.Clear();
        _categories.Clear();
        foreach (var (id, folder) in catalog.Favorites)
        {
            _favorites.Add(id);
            if (folder != null) _categories[id] = folder;
        }
        OnPropertyChanged(nameof(FavoriteLabel));
        OnPropertyChanged(nameof(FavoriteAction));
    }

    private async Task ReloadCatalogAsync() =>
        ApplyCatalog(await _library.ReadCatalogAsync(JlcEdaOnlineProvider.SourceName));

    public async Task AssignFavoritesAsync(string[] ids, string? folder)
    {
        if (ids.Length == 0) return;
        var db = _library;
        await db.SetFavoritesAsync(JlcEdaOnlineProvider.SourceName, ids, folder != null, folder == Unfiled ? null : folder);
        await ReloadCatalogAsync();
        if (SelectedDataSource == FavoritesSource) await SearchAsync();
    }

    public sealed record CatalogRow(ComponentRecord Part, string? Folder, bool Available, string SearchText)
    {
        public PartProfile Profile { get; init; } = new();
        public string Review => Profile.Status(Part);
        public string ModelStatus => !Available ? "文件缺失" : Part.ThreeDModel==null ? "2D" : "3D";
    }

    internal static bool MatchesWords(string[] words, string text, string? folder)
    {
        foreach (var word in words)
            if (!text.Contains(word, StringComparison.OrdinalIgnoreCase) &&
                folder?.Contains(word, StringComparison.OrdinalIgnoreCase) != true) return false;
        return true;
    }

    // Share the file check and prepared search strings across the library and main window.
    // Classification is deliberately separate: moving a favorite never invalidates geometry.
    private Task<LocalCard[]>? _indexBuild;
    private int _buildingRevision;
    private readonly CancellationTokenSource _previewLifetime = new();
    private readonly Dictionary<ComponentRecord, Task<CachedComponent?>> _recentReads = new(ReferenceEqualityComparer.Instance);
    private int _readRevision;

    // Called on the UI thread. A cancelled selection stops waiting, not a
    // shared read that a newer selection may already need.
    private Task<CachedComponent?> LocalPreviewAsync(ComponentRecord card)
    {
        if (_readRevision != _indexRevision)
        {
            _recentReads.Clear();
            _readRevision = _indexRevision;
        }
        if (_recentReads.TryGetValue(card, out var hit) && !hit.IsFaulted && !hit.IsCanceled &&
            (!hit.IsCompletedSuccessfully || hit.Result != null)) return hit;
        var db = _library;
        var token = _previewLifetime.Token;
        var task = Task.Run(async () =>
        {
            var cached = await db.GetAsync(card.Source, card.SourcePartId, token).ConfigureAwait(false);
            if (cached != null) PreviewValidation(cached.Component);
            return cached;
        }, token);
        if (_recentReads.Count >= 4) _recentReads.Remove(_recentReads.Keys.First());
        return _recentReads[card] = task;
    }

    private async Task WarmPreviewAsync(ComponentRecord card)
    {
        try { await LocalPreviewAsync(card); }
        catch (Exception) { /* A foreground read retries and reports the error. */ }
    }

    private async Task WarmIndexAsync()
    {
        try
        {
            var cards = await GetLocalIndexAsync(false, _previewLifetime.Token);
            if (cards == _localIndex && cards.FirstOrDefault(c => c.Available)?.Part is { } first &&
                !HasReusableModels(first) && !_previewLifetime.IsCancellationRequested)
                await WarmPreviewAsync(first);
        }
        catch (Exception) { /* Speculative only. Retry from search on failure. */ }
    }

    private async Task<LocalCard[]> GetLocalIndexAsync(bool refresh, CancellationToken token)
    {
        if (!refresh && _localIndex != null) return _localIndex;
        if (refresh) { _indexRevision++; _localIndex = null; }
        var revision = _indexRevision;
        if (_buildingRevision != revision || _indexBuild == null || _indexBuild.IsFaulted || _indexBuild.IsCanceled)
        {
            _buildingRevision = revision;
            _indexBuild = BuildLocalIndexAsync(_library, _jlcEdaProvider, _previewLifetime.Token);
        }
        var index = await _indexBuild.WaitAsync(token);
        if (revision == _indexRevision) _localIndex = index;
        return index;
    }

    private static Task<LocalCard[]> BuildLocalIndexAsync(SqliteComponentCache db, JlcEdaOnlineProvider provider,
        CancellationToken token)
    {
        return Task.Run(async () =>
        {
            var parts = await db.ReadLibraryCardsAsync(JlcEdaOnlineProvider.SourceName, JlcEdaOnlineProvider.FullModelVersion, token);
            var profiles = await db.ProfilesAsync(JlcEdaOnlineProvider.SourceName,token);
            var cards = new LocalCard[parts.Count];
            for (var i = 0; i < parts.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var p = JlcSearchAttributes.EnrichCached(parts[i]);
                var info = profiles.GetValueOrDefault(p.SourcePartId);
                cards[i] = new(p, string.Join(" ", p.SourcePartId, p.ManufacturerPartNumber, p.Manufacturer,
                    p.Name, p.Description, p.Category, p.PackageName,info?.Category,info?.Notes,info?.Tags,info?.Alternatives), provider.HasLocalFiles(p));
            }
            return cards;
        }, token);
    }

    public async Task<CatalogRow[]> BrowseCatalogAsync(bool refresh = false)
    {
        var db = _library;
        var index = await GetLocalIndexAsync(refresh, default);
        var catalog = await db.ReadCatalogAsync(JlcEdaOnlineProvider.SourceName);
        ApplyCatalog(catalog);
        var profiles = await db.ProfilesAsync(JlcEdaOnlineProvider.SourceName);
        return index.Select(c =>
        {
            var profile = profiles.GetValueOrDefault(c.Part.SourcePartId) ?? new PartProfile();
            return new CatalogRow(c.Part,FolderOf(c.Part.SourcePartId),c.Available,
                string.Join(" ",c.Text,profile.Category,profile.Tags,profile.Notes,profile.Alternatives,profile.Status(c.Part)))
                { Profile = profile };
        }).ToArray();
    }

    private void RestoreFolders(string? json)
    {
        try
        {
            var state = JsonSerializer.Deserialize<FolderState>(json ?? "{}");
            foreach (var name in state?.Folders ?? [])
                if (!string.IsNullOrWhiteSpace(name) && name is not (AllFolders or Unfiled) &&
                    !Folders.Contains(name, StringComparer.OrdinalIgnoreCase)) Folders.Add(name);
            foreach (var (id, name) in state?.Categories ?? [])
                if (Folders.Contains(name)) _categories[id] = name;
        }
        catch (JsonException) { LibraryWarning = "收藏分类数据无法读取。"; }
    }

    public void ShowLibrary(string source, string folder = AllFolders)
    {
        FolderFilter = folder;
        Query = "";
        if (SelectedDataSource == source) _ = SearchAsync();
        else SelectedDataSource = source;
    }

    public async Task EditFolderAsync(string? previous, string? name)
    {
        name = name?.Trim();
        if (name != null && (name.Length is 0 or > 60 || name is AllFolders or Unfiled or "全部器件" ||
            Folders.Any(x => x != previous && x.Equals(name, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("请输入不重复的分类名称，长度为 1 到 60 个字符。");
        await _library.EditFolderAsync(previous,name);
        await ReloadCatalogAsync();
        if (FolderFilter == previous) FolderFilter = name ?? Unfiled;
        if (SelectedDataSource == FavoritesSource) await SearchAsync();
    }

    public async Task FileFavoriteAsync(string name)
    {
        CheckLibraryIdle();
        if (name != Unfiled && !Folders.Contains(name)) return;
        if (SelectedComponent is not { } part || !CanFavorite) return;
        await AssignFavoritesAsync([part.SourcePartId],name);
    }

    public Task RemoveLocalAsync(string id) => RemoveLocalAsync([id], false);

    public async Task RemoveLocalAsync(IReadOnlyCollection<string> ids, bool clearCache)
    {
        CheckLibraryIdle();
        var keys = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parts = Results.Where(x => x.Source == JlcEdaOnlineProvider.SourceName && keys.Contains(x.SourcePartId)).ToArray();
        if (!IsLocal || keys.Count == 0 || parts.Length != keys.Count)
            throw new InvalidOperationException("请重新选择本地器件。");
        await DeleteCatalogRowsAsync(parts, clearCache, LibraryDatabase);
    }

    public async Task DeleteCatalogRowsAsync(ComponentRecord[] parts, bool clearCache, string database)
    {
        CheckLibraryIdle();
        if (database != LibraryDatabase || parts.Any(p => p.Source != JlcEdaOnlineProvider.SourceName))
            throw new InvalidOperationException("本地库已变化，请刷新后重试。");
        var provider = _jlcEdaProvider;
        await _library.DeleteManyAsync(JlcEdaOnlineProvider.SourceName, parts.Select(x => x.SourcePartId).ToArray());
        var failures = new List<string>();
        foreach (var part in parts)
        {
            provider.Forget(part.SourcePartId);
            _widthEdits.Remove(part.SourcePartId);
            if (Recent(part.SourcePartId) is { } cached) RecentParts.Remove(cached);
            PendingParts.Remove(part.SourcePartId);
            _disabled.Remove(part.SourcePartId);
            _libraryIds.Remove(part.SourcePartId);
            _favorites.Remove(part.SourcePartId);
            _categories.Remove(part.SourcePartId);
            if (!clearCache) continue;
            try { provider.ClearCachedFiles(part); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            { failures.Add($"{part.SourcePartId}  {ex.Message}"); }
        }
        _indexRevision++;
        _localIndex = null;
        RefreshQueue();
        if (IsLocal)
        {
            ResetSearch();
            await SearchAsync();
        }
        OnPropertyChanged(nameof(FavoriteLabel));
        OnPropertyChanged(nameof(FavoriteAction));
        OnPropertyChanged(nameof(CanFavorite));
        if (failures.Count > 0)
            throw new IOException("器件已从本地库移除，部分缓存未清理。\n" + string.Join("\n", failures.Take(5)));
    }
}
