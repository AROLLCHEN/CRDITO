using System.IO;
using System.Text.Json;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    public string LocalLibraryPath { get; private set; }
    private string? _unavailableLibraryPath;
    public string? LibraryWarning { get; private set; }
    private bool _preferExport, _bridgeReady, _captureReady;
    public bool Connected => CadenceMode ? _captureReady : _bridgeReady;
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
    public string CurrentActionHint => ExportFirst ? "只导出当前器件，保留批量清单。" : PlacementHint;
    public string PlacementHint => CadenceMode
        ? Connected ? "双击器件或按 Enter，在 Capture 原理图上单击落件，Esc 结束。"
                    : "打开 Capture 原理图。若仍未连接，请在「器件」菜单注册 Capture 放置脚本并重启 Capture。"
        : PreferExport ? "在设置中关闭“优先导出 AD 库”后可直接放置。"
        : !_bridgeReady ? "请打开 AD 原理图。若仍不可用，可在工具菜单修复 AD 脚本注册。"
        : "选择校验通过的器件，在 AD 原理图画布上双击放置。";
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
        OnPropertyChanged(nameof(AdMode));
        OnPropertyChanged(nameof(ModeTitle));
        OnPropertyChanged(nameof(ExportFirst));
        OnPropertyChanged(nameof(ShowSeparateExport));
        OnPropertyChanged(nameof(ShowCaptureExport));
        OnPropertyChanged(nameof(RowActionLabel));
        OnPropertyChanged(nameof(PlacementHint));
        OnPropertyChanged(nameof(CurrentActionHint));
        OnPropertyChanged(nameof(PlacementButtonText));
        PlaceInAltiumCommand.NotifyCanExecuteChanged();
    }

    private void CheckLibraryIdle()
    {
        if (IsSearching || IsLoadingSelectedModel || DownloadingStep || IsLoadingMore || _waitingForSymbol ||
            _buildingJob || IsPlacementInProgress || Exporting)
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

    public async Task SwitchLibraryAsync(string? path, bool refresh = true)
    {
        CheckLibraryIdle();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path ?? _paths.CacheModels));
        var defaultRoot = root.Equals(Path.TrimEndingDirectorySeparator(_paths.CacheModels), StringComparison.OrdinalIgnoreCase);
        if (!defaultRoot && IsDesignFolder(root))
            throw new InvalidOperationException("工程或 AD 库目录不能用作下载缓存。请在库管理的“封装库”中选择 PcbLib，或选择独立的缓存目录。");
        var next = defaultRoot ? _cache : new SqliteComponentCache(Path.Combine(root, ".crdito-library.db"));
        await next.InitializeAsync();
        if (refresh) await next.ImportFavoritesOnceAsync(JlcEdaOnlineProvider.SourceName, new([], new()));
        var catalog = await next.ReadCatalogAsync(JlcEdaOnlineProvider.SourceName);
        CheckLibraryIdle();
        var provider = new JlcEdaOnlineProvider(root);
        ResetSearch();
        _jlcEdaProvider.Dispose();
        _jlcEdaProvider = provider;
        RecentParts.Clear();
        _widthEdits.Clear();
        _library = next;
        _indexRevision++;
        _localIndex = null;
        LocalLibraryPath = root;
        FolderFilter = AllFolders;
        ApplyCatalog(catalog);
        _unavailableLibraryPath = null;
        LibraryWarning = null;
        OnPropertyChanged(nameof(LocalLibraryPath));
        OnPropertyChanged(nameof(LibraryDatabase));
        if (!refresh) return;
        Query = "";
        if (SelectedDataSource != LocalSource)
        {
            _selectedDataSource = LocalSource;
            ClearFilters();
            OnPropertyChanged(nameof(SelectedDataSource));
            OnPropertyChanged(nameof(IsLocal));
        }
        await SearchAsync();
        await SaveSettingsSafelyAsync();
    }

    public const string AllFolders = "全部收藏", Unfiled = "未分类";
    public List<string> Folders { get; } = [];
    private string _folderFilter = AllFolders;
    public string FolderFilter { get => _folderFilter; private set => SetProperty(ref _folderFilter, value); }
    private readonly Dictionary<string,string> _categories = new(StringComparer.OrdinalIgnoreCase);
    private record FolderState(string[]? Folders, Dictionary<string,string>? Categories);

    public string LibraryDatabase => _library.DatabaseFile;
    public IReadOnlyList<string> LinkedLibraries => _settings.LinkedLibraries ?? [];
    public async Task SetLinkedLibrariesAsync(IEnumerable<string> files)
    {
        var linked=files.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var removed=LinkedLibraries.Except(linked,StringComparer.OrdinalIgnoreCase).ToHashSet(StringComparer.OrdinalIgnoreCase);
        _settings = _settings with { LinkedLibraries = linked,
            CadenceFolders = _settings.CadenceFolders?.Select(f => f with
                { SymbolLibraries = f.SymbolLibraries.Where(s => !removed.Contains(s)).ToArray() }).ToArray(),
            PreviewLinks=_settings.PreviewLinks?
            .Where(l=>!removed.Contains(l.SymbolFile) && !removed.Contains(l.FootprintFile)).ToArray() };
        await SaveSettingsSafelyAsync();
    }

    public IReadOnlyList<CadenceFolder> CadenceFolders => _settings.CadenceFolders ?? [];

    public string[] FoldersForOlb(string olb) => CadenceFolders
        .Where(f => f.SymbolLibraries.Contains(olb, StringComparer.OrdinalIgnoreCase)).Select(f => f.Path).ToArray();

    // A folder can be shared by several OLBs. Only replace the links for the edited OLB.
    public async Task SetCadenceFoldersAsync(string? olb, IEnumerable<string> selected)
    {
        var comparer = StringComparer.OrdinalIgnoreCase;
        var paths = selected.Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p))).ToHashSet(comparer);
        var folders = CadenceFolders.Select(f =>
        {
            var included = paths.Remove(f.Path);
            if (olb == null || f.SymbolLibraries.Contains(olb, comparer) == included) return f;
            return f with { SymbolLibraries = included ? [.. f.SymbolLibraries, olb]
                : f.SymbolLibraries.Where(x => !comparer.Equals(x, olb)).ToArray() };
        }).ToList();
        folders.AddRange(paths.Select(p => new CadenceFolder(p, olb == null ? [] : [olb])));
        await SaveCadenceFoldersAsync(folders.ToArray());
    }

    public Task RemoveCadenceFolderAsync(string folder) => SaveCadenceFoldersAsync(CadenceFolders
        .Where(f => !StringComparer.OrdinalIgnoreCase.Equals(f.Path, folder)).ToArray());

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
        return LibraryItem.Cached(component);
    }
    public Task BackupLibraryDatabaseAsync(string destination)
    {
        var db = _library;
        return Task.Run(() => db.BackupCatalogAsync(destination));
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
        if (db != _library) return;
        await ReloadCatalogAsync();
        if (SelectedDataSource == FavoritesSource) await SearchAsync();
    }

    public sealed record CatalogRow(ComponentRecord Part, string? Folder, bool Available, string SearchText)
    {
        public string ModelStatus => !Available ? "文件缺失" : Part.ThreeDModel == null ? "仅 2D" : "2D + 3D";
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
            var cards = new LocalCard[parts.Count];
            for (var i = 0; i < parts.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                var p = JlcSearchAttributes.EnrichCached(parts[i]);
                cards[i] = new(p, string.Join(" ", p.SourcePartId, p.ManufacturerPartNumber, p.Manufacturer,
                    p.Name, p.Description, p.Category, p.PackageName), provider.HasLocalFiles(p));
            }
            return cards;
        }, token);
    }

    public async Task<CatalogRow[]> BrowseCatalogAsync(bool refresh = false)
    {
        var db = _library;
        var index = await GetLocalIndexAsync(refresh, default);
        var catalog = await db.ReadCatalogAsync(JlcEdaOnlineProvider.SourceName);
        if (_library != db) throw new InvalidOperationException("当前库已切换，请刷新。");
        ApplyCatalog(catalog);
        return index.Select(c => new CatalogRow(c.Part, FolderOf(c.Part.SourcePartId), c.Available, c.Text)).ToArray();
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
        if (SelectedComponent is not { } part || !CanDownloadSelected || !HasReusableModels(part))
            throw new InvalidOperationException("请先加载完整器件。");
        await _library.UpsertAsync(part, DateTimeOffset.MaxValue);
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
        if (failures.Count > 0)
            throw new IOException("器件已从本地库移除，部分缓存未清理。\n" + string.Join("\n", failures.Take(5)));
    }
}
