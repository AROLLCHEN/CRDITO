namespace Lcsc2Ad.Persistence;

using Lcsc2Ad.Core.Models;

public sealed record PreviewLink(string SymbolFile, string SymbolName, string FootprintFile, string FootprintName)
{
    public bool FromCadenceFolder { get; init; }
}
public sealed record CadenceFolder(string Path, string[] SymbolLibraries);

public sealed record AppSettings
{
    public int SchemaVersion { get; init; } = 6;
    public string SelectedSource { get; init; } = "嘉立创EDA在线模型";
    public int SupplyCacheSeconds { get; init; } = 60;
    public int MetadataCacheHours { get; init; } = 24;
    public string LibraryRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LCSC2AD",
        "libraries");
    public bool InStockOnly { get; init; }
    public bool EdaModelOnly { get; init; }
    public bool ShowDebugInformation { get; init; }
    public bool DeletePlacedComponentOnEscape { get; init; } = true;
    public bool ContinuousPlacement { get; init; }
    public string ExportMode { get; init; } = "UnifiedLibrary";
    public string FavoriteIds { get; init; } = "";
    public string LocalLibraryPath { get; init; } = "";
    public string? DownloadCache { get; init; }
    public PrivateLibrarySettings? PrivateLibrary { get; init; }
    public ProjectLibraries[] Projects { get; init; } = [];
    public string[]? LinkedLibraries { get; init; }
    public string[]? ManualLibraryPaths { get; init; }
    public string? PlacementLibraryFile { get; init; }
    public bool PinPlacementLibrary { get; init; }
    public PreviewLink[]? PreviewLinks { get; init; }
    public CadenceFolder[]? CadenceFolders { get; init; }
    public string FavoriteFoldersJson { get; init; } = "{}";
    public bool PreferExport { get; init; }
    public bool CadenceMode { get; init; }
    public string? AllegroExecutable { get; init; }
    public string? CapturePatternFolder { get; init; }
    public CaptureLibrarySettings CaptureLibraries { get; init; } = new();
    public AltiumSchematicDisplayOptions SchematicDisplay { get; init; } = new();
    public bool AutoSchematicDisplay { get; init; } = true;
    public UserInterfacePreferences UserInterface { get; init; } = new();
}

// Fraction of the available travel on the saved monitor, not global WPF DIPs.
public sealed record WindowAnchor(string Device, double X, double Y);

public sealed record UserInterfacePreferences
{
    public string ThemeName { get; init; } = "Light";
    public double? WindowWidth { get; init; }
    public double? WindowHeight { get; init; }
    public double? WindowLeft { get; init; }
    public double? WindowTop { get; init; }
    public WindowAnchor? StandardAnchor { get; init; }
    public bool IsWindowMaximized { get; init; }
    public bool AlwaysOnTop { get; init; }
    public bool AutoCompactWhenAlwaysOnTop { get; init; } = true;
    public double? CompactWindowWidth { get; init; }
    public double? CompactWindowHeight { get; init; }
    public double? CompactWindowLeft { get; init; }
    public double? CompactWindowTop { get; init; }
    public WindowAnchor? CompactAnchor { get; init; }
    public bool CompactBoundsAreStandalone { get; init; }
    public double? CompactResultsPaneHeight { get; init; }
    public double? SplitResultsRatio { get; init; }
    public double? FloatingResultsRatio { get; init; }
    public int CompactPreviewTabIndex { get; init; } = 2;
    public double? ResultsPaneWidth { get; init; }
    public bool IsQuadView { get; init; } = true;
    public int SelectedPreviewTabIndex { get; init; }
    public bool ShowFootprintDimensions { get; init; }
    public bool ShowSourcePartIdColumn { get; init; } = true;
    public bool ShowManufacturerPartNumberColumn { get; init; } = true;
    public bool ShowPackageNameColumn { get; init; } = true;
    public bool ShowStockColumn { get; init; } = true;
    public bool ShowPriceColumn { get; init; } = true;
    public string MeasurementToolShortcut { get; init; } = "M";
    public string QuadViewShortcut { get; init; } = "F4";
    public string SymbolViewShortcut { get; init; } = "1";
    public string FootprintViewShortcut { get; init; } = "2";
    public string ThreeDViewShortcut { get; init; } = "3";
    public string ParametersViewShortcut { get; init; } = "4";
    public string FootprintDimensionsShortcut { get; init; } = "D";
    public string PlaceInAltiumShortcut { get; init; } = "P";
    public string ImportEasyEdaShortcut { get; init; } = "无";
    public string ExportAdLibraryShortcut { get; init; } = "无";
    public string AlwaysOnTopShortcut { get; init; } = "无";
}
