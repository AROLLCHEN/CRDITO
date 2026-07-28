namespace Lcsc2Ad.Persistence;

public sealed record AppSettings
{
    public int SchemaVersion { get; init; } = 2;
    public string SelectedSource { get; init; } = "Mock";
    public int SupplyCacheSeconds { get; init; } = 60;
    public int MetadataCacheHours { get; init; } = 24;
    public string LibraryRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LCSC2AD",
        "libraries");
    public bool InStockOnly { get; init; }
    public bool EdaModelOnly { get; init; }
    public bool ShowDebugInformation { get; init; }
    public UserInterfacePreferences UserInterface { get; init; } = new();
}

public sealed record UserInterfacePreferences
{
    public double? WindowWidth { get; init; }
    public double? WindowHeight { get; init; }
    public double? WindowLeft { get; init; }
    public double? WindowTop { get; init; }
    public bool IsWindowMaximized { get; init; }
    public bool AlwaysOnTop { get; init; }
    public double? ResultsPaneWidth { get; init; }
    public bool IsQuadView { get; init; } = true;
    public int SelectedPreviewTabIndex { get; init; }
    public bool ShowFootprintDimensions { get; init; }
    public bool ShowSourcePartIdColumn { get; init; } = true;
    public bool ShowManufacturerPartNumberColumn { get; init; } = true;
    public bool ShowPackageNameColumn { get; init; } = true;
    public bool ShowStockColumn { get; init; } = true;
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
