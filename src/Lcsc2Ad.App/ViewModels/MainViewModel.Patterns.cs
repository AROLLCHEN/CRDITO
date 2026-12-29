using System.IO;
using System.Text.Json;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed record PlacementPatternOption(string Name, string? File, bool Custom = false)
{
    public bool Automatic => File == null && !Custom;
    public string Hint => Custom ? "优先使用工程库同名封装，不存在时用原封装新建" :
        File == null ? "自动匹配工程中的等效封装，否则使用原封装" : Name + "\n" + File;
}

public sealed partial class MainViewModel
{
    private string? _projectCaptureFolder;
    public string CaptureFolder => _settings.CapturePatternFolder ?? _projectCaptureFolder ?? CaptureFootprints.DefaultFolder;
    internal bool FollowCaptureProject => _settings.CapturePatternFolder == null;
    internal void RefreshCaptureFolder()
    {
        if (!CadenceMode || _buildingJob) return;
        var next = CapturePlacement.ProjectFolder(out var connected);
        if (_captureReady != connected)
        {
            _captureReady = connected;
            NotifyMode();
        }
        if (!FollowCaptureProject || string.Equals(next,_projectCaptureFolder,StringComparison.OrdinalIgnoreCase)) return;
        _projectCaptureFolder = next;
        ClearCaptureChoice();
    }
    public string? PatternSource => CadenceMode ? CaptureFolder : PlacementLibraryFile;

    internal async Task SetCaptureFolderAsync(string? folder)
    {
        _settings = _settings with { CapturePatternFolder = folder };
        _projectCaptureFolder = folder == null ? CapturePlacement.ProjectFolder(out _) : null;
        ClearCaptureChoice();
        await SaveSettingsSafelyAsync();
    }

    private void ClearCaptureChoice()
    {
        OnPropertyChanged(nameof(PatternSource));
        PlacementPatterns = [];
        OnPropertyChanged(nameof(PlacementPatterns));
        ResetPlacementPattern();
    }

    private PlacementPatternOption? _placementPattern;
    private int _patternRevision;
    private (string? File, long Stamp, long Length) _loadedPatternFile;
    public string? PlacementLibraryFile { get; private set; }
    internal IEnumerable<string> LinkedPcbLibraries => LinkedLibraries
        .Where(file => string.Equals(Path.GetExtension(file), ".PcbLib", StringComparison.OrdinalIgnoreCase));

    internal bool FollowProjectLibrary => !_settings.PinPlacementLibrary;
    internal string? ActiveAdProject { get; private set; }
    private DateTime _nextLibraryCheck;

    internal void UpdateProjectLibrary(string? project, bool force = false)
    {
        if (!force && project == ActiveAdProject && DateTime.UtcNow < _nextLibraryCheck) return;
        _nextLibraryCheck = DateTime.UtcNow.AddSeconds(3);
        var projectChanged = ActiveAdProject != project;
        ActiveAdProject = project;
        if (projectChanged && PlacementPattern?.Custom == true) OnPropertyChanged(nameof(PlacementPattern));
        var preferred = FollowProjectLibrary
            ? AltiumPlacementExtensionHeartbeat.ProjectFootprintLibrary(project) : _settings.PlacementLibraryFile;
        if (string.Equals(preferred, PlacementLibraryFile, StringComparison.OrdinalIgnoreCase)) return;
        PlacementLibraryFile = preferred;
        _patternRevision++;
        _loadedPatternFile = default;
        PlacementPatterns = [];
        OnPropertyChanged(nameof(PlacementLibraryFile));
        OnPropertyChanged(nameof(PatternSource));
        OnPropertyChanged(nameof(PlacementPatterns));
        if (PlacementPattern?.File != null) ResetPlacementPattern();
    }

    internal async Task FollowProjectLibraryAsync()
    {
        _settings = _settings with { PinPlacementLibrary = false };
        AltiumPlacementExtensionHeartbeat.IsReadyForRunningAltium(_paths, out var project);
        UpdateProjectLibrary(project, true);
        await SaveSettingsSafelyAsync();
    }

    public string PlacementSymbol => SelectedComponent is { } part
        ? CadenceMode ? _captureSymbol ?? $"{part.ManufacturerPartNumber}_{part.SourcePartId}" :
            AltiumBridgeSerializer.GetDesignItemId(part) : "—";
    private string? _captureSymbol;
    public PlacementPatternOption[] PlacementPatterns { get; private set; } = [];
    public PlacementPatternOption? PlacementPattern
    {
        get => _placementPattern;
        private set
        {
            if (SetProperty(ref _placementPattern, value)) OnPropertyChanged(nameof(LibraryPattern));
        }
    }

    // Automatic and typed names are display state, never rows of the PcbLib.
    public PlacementPatternOption? LibraryPattern
    {
        get => PlacementPattern?.File != null && PlacementPatterns.Contains(PlacementPattern) ? PlacementPattern : null;
        set
        {
            if (value != null && PlacementPatterns.Contains(value)) PlacementPattern = value;
        }
    }

    internal void ResetPlacementPattern()
    {
        _captureSymbol = null;
        _patternRevision++;
        var part = SelectedComponent;
        var name = part == null ? "—" : CadenceMode ? CaptureFootprints.SuggestedName(part.PackageName,part.SourcePartId)
            : part.Footprint == null ? "—" : AltiumBridgeSerializer.GetFootprintName(part);
        PlacementPattern = new(name, null);
        OnPropertyChanged(nameof(PlacementSymbol));
        if (part?.Footprint != null && AdMode) _ = RefreshResolvedPatternAsync();
    }

    private async Task RefreshResolvedPatternAsync()
    {
        if (SelectedComponent is not { Footprint: not null } part || PlacementPattern?.Automatic != true) return;
        var revision = _patternRevision;
        var profiled = WithSchematicDisplayProfile(part, SchematicDisplay);
        try
        {
            var published = await _jobQueue.FindPublishedLibrariesAsync(profiled);
            if (revision != _patternRevision || PlacementPattern?.Automatic != true) return;
            var name = published?.ResolvedFootprint ?? AltiumBridgeSerializer.GetFootprintName(part);
            if (name != PlacementPattern?.Name)
                PlacementPattern = new(name, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
        }
    }

    internal void SpecifyPatternName(string name) => PlacementPattern = new(name, null, true);

    // Typed names are resolved in the *merge destination*, not the browsing
    // library. Do not change PlacementPattern: a missing name still means create.
    internal PlacementPatternOption? PreviewPattern
    {
        get
        {
            if (PlacementPattern is not {Automatic:false} choice) return null;
            if (!choice.Custom || choice.File!=null) return choice;
            if (CadenceMode)
            {
                if (choice.Name.Length==0 || choice.Name.IndexOfAny(Path.GetInvalidFileNameChars())>=0) return null;
                return choice with {File=Path.Combine(CaptureFolder,choice.Name+".psm")};
            }
            var folder = ActiveAdProject is {Length:>0} project && Path.IsPathFullyQualified(project)
                ? Path.GetDirectoryName(project) : null;
            var target = folder==null ? _paths.UnifiedPcbLibrary :
                Path.Combine(folder, NpnpUnifiedAltiumLibraryMerger.UnifiedLibraryName+".PcbLib");
            return choice with {File=target};
        }
    }

    internal async Task LoadPlacementPatternsAsync(string? chosenFile = null)
    {
        if (CadenceMode)
        {
            var source = CaptureFolder;
            var version = ++_patternRevision;
            var rows = await Task.Run(() => !Directory.Exists(source) ? [] : Directory.EnumerateFiles(source,"*.psm")
                .Select(p => new PlacementPatternOption(Path.GetFileNameWithoutExtension(p),p))
                .OrderBy(p => p.Name,StringComparer.OrdinalIgnoreCase).ToArray());
            if (version != _patternRevision) return;
            PlacementPatterns = rows;
            OnPropertyChanged(nameof(PlacementPatterns));
            OnPropertyChanged(nameof(LibraryPattern));
            return;
        }
        var file = chosenFile ?? PlacementLibraryFile;
        if (string.IsNullOrEmpty(file)) return;
        var revision = ++_patternRevision;
        var info = new FileInfo(file);
        var changed = !string.Equals(file, PlacementLibraryFile, StringComparison.OrdinalIgnoreCase);
        if (chosenFile == null && !changed && info.Exists && _loadedPatternFile == (file, info.LastWriteTimeUtc.Ticks, info.Length)) return;

        // A refresh invalidates the old rows even if the file was removed or cannot be read.
        if (!changed)
        {
            PlacementPatterns = [];
            _loadedPatternFile = default;
            OnPropertyChanged(nameof(PlacementPatterns));
        }
        if (!info.Exists) throw new FileNotFoundException("指定封装库不存在，请点击 … 重新选择。", file);
        var names = await Task.Run(() => NativeLibrary.PatternNames(file)
            .Distinct(StringComparer.OrdinalIgnoreCase).Select(n => new PlacementPatternOption(n, file)).ToArray());
        if (revision != _patternRevision) return;
        if (chosenFile != null)
        {
            PlacementLibraryFile = file;
            _settings = _settings with { PlacementLibraryFile = file, PinPlacementLibrary = true };
            OnPropertyChanged(nameof(PlacementLibraryFile));
            OnPropertyChanged(nameof(PatternSource));
            if (changed && PlacementPattern?.File != null) ResetPlacementPattern();
        }
        PlacementPatterns = names;
        _loadedPatternFile = (file, info.LastWriteTimeUtc.Ticks, info.Length);
        OnPropertyChanged(nameof(PlacementPatterns));
        OnPropertyChanged(nameof(LibraryPattern));
        if (chosenFile != null) await SaveSettingsSafelyAsync();
    }
}
