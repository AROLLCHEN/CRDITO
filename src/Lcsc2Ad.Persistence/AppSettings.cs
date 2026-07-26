namespace Lcsc2Ad.Persistence;

public sealed record AppSettings
{
    public int SchemaVersion { get; init; } = 1;
    public string SelectedSource { get; init; } = "Mock";
    public int SupplyCacheSeconds { get; init; } = 60;
    public int MetadataCacheHours { get; init; } = 24;
    public string LibraryRoot { get; init; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LCSC2AD",
        "libraries");
    public bool InStockOnly { get; init; }
    public bool EdaModelOnly { get; init; }
}
