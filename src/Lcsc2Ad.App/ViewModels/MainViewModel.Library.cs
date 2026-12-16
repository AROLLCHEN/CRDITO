using System.IO;
using System.Text.Json;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using Lcsc2Ad.Ipc;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    public string LocalLibraryPath { get; private set; }
    private string? _unavailableLibraryPath;
    public string? LibraryWarning { get; private set; }
    private bool _preferExport, _bridgeReady;
    public Func<Task>? ExportRequested { get; set; }
    private bool _cadenceMode;
    public bool CadenceMode
    {
        get => _cadenceMode;
        set
        {
            if (!SetProperty(ref _cadenceMode, value)) return;
            NotifyMode();
            _ = SaveSettingsSafelyAsync();
        }
    }
    public bool AdMode => !CadenceMode;
    public string ModeTitle => CadenceMode ? "Cadence" : "AD";
    public bool ExportFirst => CadenceMode || PreferExport || !_bridgeReady;
    public Dictionary<string,string> PendingParts { get; } = new(StringComparer.OrdinalIgnoreCase);
    public string ExportTitle => PendingParts.Count == 0 ? "批量导出器件…" : $"待导出器件（{PendingParts.Count}）…";
    public void RefreshQueue()
    {
        OnPropertyChanged(nameof(ExportTitle));
        OnPropertyChanged(nameof(PlacementButtonText));
    }
    public bool ShowSeparateExport => !ExportFirst;
    public bool PreferExport
    {
        get => _preferExport;
        set
        {
            if (!SetProperty(ref _preferExport, value)) return;
            RefreshBridge();
            _ = SaveSettingsSafelyAsync();
        }
    }

    public void RefreshBridge()
    {
        try { EnsureAltiumPlacementExtensionReady(); _bridgeReady = true; }
        catch (ImportJobPolicyException) { _bridgeReady = false; }
        NotifyMode();
    }

    private void NotifyMode()
    {
        OnPropertyChanged(nameof(AdMode));
        OnPropertyChanged(nameof(ModeTitle));
        OnPropertyChanged(nameof(ExportFirst));
        OnPropertyChanged(nameof(ShowSeparateExport));
        OnPropertyChanged(nameof(PlacementButtonText));
        PlaceInAltiumCommand.NotifyCanExecuteChanged();
    }

    private void CheckLibraryIdle()
    {
        if (IsSearching || IsLoadingSelectedModel || IsLoadingMore || IsPlacementInProgress || Exporting)
            throw new InvalidOperationException("请等待当前任务结束后再操作本地库。");
    }

    public bool Exporting { get; set; }
    public async Task SwitchLibraryAsync(string? path, bool refresh = true)
    {
        CheckLibraryIdle();
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path ?? _paths.CacheModels));
        var defaultRoot = root.Equals(Path.TrimEndingDirectorySeparator(_paths.CacheModels), StringComparison.OrdinalIgnoreCase);
        var next = defaultRoot ? _cache : new SqliteComponentCache(Path.Combine(root, ".crdito-library.db"));
        await next.InitializeAsync();
        CheckLibraryIdle();
        var provider = new JlcEdaOnlineProvider(root);
        ResetSearch();
        _jlcEdaProvider.Dispose();
        _jlcEdaProvider = provider;
        _library = next;
        _indexRevision++;
        _localIndex = null;
        LocalLibraryPath = root;
        _unavailableLibraryPath = null;
        LibraryWarning = null;
        OnPropertyChanged(nameof(LocalLibraryPath));
        if (!refresh) return;
        await SaveSettingsSafelyAsync();
        ShowLibrary(LocalSource);
    }

    public const string AllFolders = "全部收藏", Unfiled = "未分类";
    public List<string> Folders { get; } = [];
    private string _folderFilter = AllFolders;
    public string FolderFilter { get => _folderFilter; private set => SetProperty(ref _folderFilter, value); }
    private readonly Dictionary<string,string> _categories = new(StringComparer.OrdinalIgnoreCase);
    private record FolderState(string[]? Folders, Dictionary<string,string>? Categories);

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
        if (name != null && (name.Length is 0 or > 60 || name is AllFolders or Unfiled ||
            Folders.Any(x => x != previous && x.Equals(name, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("请输入不重复的分类名称，长度为 1 到 60 个字符。");
        if (previous != null)
        {
            if (!Folders.Remove(previous)) throw new InvalidOperationException("分类不存在。");
            foreach (var id in _categories.Where(x => x.Value == previous).Select(x => x.Key).ToArray())
                if (name == null) _categories.Remove(id); else _categories[id] = name;
            if (FolderFilter == previous) FolderFilter = name ?? Unfiled;
        }
        if (name != null) Folders.Add(name);
        await SaveSettingsSafelyAsync();
        if (SelectedDataSource == FavoritesSource) await SearchAsync();
    }

    public async Task FileFavoriteAsync(string name)
    {
        CheckLibraryIdle();
        if (name != Unfiled && !Folders.Contains(name)) return;
        if (SelectedComponent is not { } part || !CanDownloadSelected || !HasReusableModels(part))
            throw new InvalidOperationException("请先加载完整器件。");
        await _library.UpsertAsync(part, DateTimeOffset.MaxValue);
        _favorites.Add(part.SourcePartId);
        if (name == Unfiled) _categories.Remove(part.SourcePartId);
        else _categories[part.SourcePartId] = name;
        OnPropertyChanged(nameof(FavoriteLabel));
        await SaveSettingsSafelyAsync();
        if (SelectedDataSource == FavoritesSource) await SearchAsync();
    }

    public Task RemoveLocalAsync(string id) => RemoveLocalAsync([id], false);

    public async Task RemoveLocalAsync(IReadOnlyCollection<string> ids, bool clearCache)
    {
        CheckLibraryIdle();
        var keys = ids.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var parts = Results.Where(x => x.Source == JlcEdaOnlineProvider.SourceName && keys.Contains(x.SourcePartId)).ToArray();
        if (!IsLocal || keys.Count == 0 || parts.Length != keys.Count)
            throw new InvalidOperationException("请重新选择本地器件。");
        var provider = _jlcEdaProvider;
        await _library.DeleteManyAsync(JlcEdaOnlineProvider.SourceName, parts.Select(x => x.SourcePartId).ToArray());
        var failures = new List<string>();
        foreach (var part in parts)
        {
            provider.Forget(part.SourcePartId);
            _favorites.Remove(part.SourcePartId);
            _categories.Remove(part.SourcePartId);
            if (!clearCache) continue;
            try { provider.ClearCachedFiles(part); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidDataException)
            { failures.Add($"{part.SourcePartId}  {ex.Message}"); }
        }
        _indexRevision++;
        _localIndex = null;
        ResetSearch();
        await SaveSettingsSafelyAsync();
        await SearchAsync();
        if (failures.Count > 0)
            throw new IOException("器件已从本地库移除，部分缓存未清理。\n" + string.Join("\n", failures.Take(5)));
    }
}
