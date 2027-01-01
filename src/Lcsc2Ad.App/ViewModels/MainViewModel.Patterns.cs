using System.IO;
using System.Text.Json;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed record PlacementPatternOption(string Name, string? File, bool Custom = false)
{
    public bool Automatic => File == null && !Custom;
}

public sealed partial class MainViewModel
{
    private string? _projectCaptureFolder;
    internal string? CaptureDesign { get; private set; }
    private ProjectLibraries CaptureProfile => ProjectLibraries.Resolve(_settings.Projects, CaptureDesign,LocalLibraryPath,true);
    private ProjectLibraries AdProfile => ProjectLibraries.Resolve(_settings.Projects, ActiveAdProject,LocalLibraryPath,false);
    internal string? CurrentProject => CadenceMode ? CaptureDesign : ActiveAdProject;
    internal UnifiedAltiumLibraryPaths AdTarget => new(AdProfile.Schematic!,AdProfile.Pcb!);
    private string? _manualCaptureSource;
    private string? CaptureSource => CaptureDesign == null ? _manualCaptureSource : CaptureProfile.PatternSource;
    public string CaptureFolder => CaptureSource ?? CaptureDestination;
    internal string CaptureDestination => CaptureProfile.CaptureOutput!;
    internal bool FollowCaptureProject => CaptureSource == null;
    internal void RefreshCaptureFolder(bool preparingPlacement = false)
    {
        if (!CadenceMode || (_buildingJob && !preparingPlacement)) return;
        var next = CapturePlacement.ProjectFolder(out var connected, out var design);
        if (_captureReady != connected)
        {
            _captureReady = connected;
            NotifyMode();
        }
        if (string.Equals(design,CaptureDesign,StringComparison.OrdinalIgnoreCase) && next == _projectCaptureFolder) return;
        CaptureDesign = design;
        _lastCaptureLibrary = null;
        OnPropertyChanged(nameof(CurrentProject));
        _projectCaptureFolder = next;
        ClearCaptureChoice();
        if (design!=null && !Exporting && Directory.Exists(CaptureDestination))
        {
            try { CadenceSearchPaths.Ensure(CapturePlacement.Connect().Bin,CaptureDestination); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException)
            { StatusMessage="封装路径尚未切换，"+e.Message; }
        }
    }
    public string? PatternSource => CadenceMode ? CaptureFolder : PlacementLibraryFile;

    internal async Task SetCaptureFolderAsync(string? folder)
    {
        if (CaptureDesign != null)
            SetProject(CurrentProfile with { PatternSource = folder });
        else _manualCaptureSource = folder;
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
    internal IEnumerable<string> LinkedPcbLibraries => VisibleLibraries
        .Where(file => string.Equals(Path.GetExtension(file), ".PcbLib", StringComparison.OrdinalIgnoreCase));

    internal bool FollowProjectLibrary => AdProfile.PatternSource == null;
    internal string? ActiveAdProject { get; private set; }
    private DateTime _nextLibraryCheck;

    internal void UpdateProjectLibrary(string? project, bool force = false)
    {
        if (!force && project == ActiveAdProject && DateTime.UtcNow < _nextLibraryCheck) return;
        _nextLibraryCheck = DateTime.UtcNow.AddSeconds(3);
        var projectChanged = ActiveAdProject != project;
        ActiveAdProject = project;
        if (projectChanged) OnPropertyChanged(nameof(CurrentProject));
        var preferred = AdProfile.PatternSource ?? AdProfile.Pcb;
        if (!force && !projectChanged && string.Equals(preferred, PlacementLibraryFile, StringComparison.OrdinalIgnoreCase)) return;
        PlacementLibraryFile = preferred;
        _patternRevision++;
        _loadedPatternFile = default;
        PlacementPatterns = [];
        OnPropertyChanged(nameof(PlacementLibraryFile));
        OnPropertyChanged(nameof(PatternSource));
        OnPropertyChanged(nameof(PlacementPatterns));
        if (projectChanged || force || PlacementPattern?.File != null) ResetPlacementPattern();
    }

    internal async Task FollowProjectLibraryAsync()
    {
        if (ActiveAdProject != null) SetProject(CurrentProfile with { PatternSource = null });
        else _settings = _settings with { PinPlacementLibrary = false };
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
            var published = await _jobQueue.FindPublishedLibrariesAsync(profiled, targetLibraries: AdTarget);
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
                return choice with {File=Path.Combine(CaptureDestination,choice.Name+".psm")};
            }
            return choice with {File=AdTarget.PcbLibraryPath};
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
            if (ActiveAdProject != null) SetProject(CurrentProfile with { PatternSource = file });
            else _settings = _settings with { PlacementLibraryFile = file, PinPlacementLibrary = true };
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
