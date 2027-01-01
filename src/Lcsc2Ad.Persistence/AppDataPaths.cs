namespace Lcsc2Ad.Persistence;

public sealed class AppDataPaths
{
    public AppDataPaths(string? root = null)
    {
        UsesUserProfile = root == null;
        Root = Path.GetFullPath(root ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LCSC2AD"));
    }

    public string Root { get; }
    public string Config => Path.Combine(Root, "config");
    public string CacheMetadata => Path.Combine(Root, "cache", "metadata");
    public string CacheModels => Path.Combine(Root, "cache", "models");
    public string CachePreviews => Path.Combine(Root, "cache", "previews");
    public string Database => Path.Combine(Root, "database");
    internal bool UsesUserProfile { get; }
    private string? _personalLibrary;
    public string PersonalLibrary => _personalLibrary ??= PersonalLibraryLocation.Resolve(this);
    internal void SetPersonalLibrary(string folder) => _personalLibrary = folder;
    public string PersonalDatabase => Path.Combine(PersonalLibrary, ".crdito-library.db");
    public string LibraryDownloads => Path.Combine(Root, "cache", "incoming");
    public string Jobs => Path.Combine(Root, "jobs");
    public string JobsPending => Path.Combine(Jobs, "pending");
    public string JobsProcessing => Path.Combine(Jobs, "processing");
    public string JobsCompleted => Path.Combine(Jobs, "completed");
    public string JobsFailed => Path.Combine(Jobs, "failed");
    public string PlacementStates => Path.Combine(Root, "placement-state");
    public string PlacementCancellations => Path.Combine(Root, "placement-cancel");
    public string PlacementLibraryCache => Path.Combine(Root, "placement-library-cache");
    public string Logs => Path.Combine(Root, "logs");
    public string Libraries => Path.Combine(Root, "libraries");
    public string UnifiedSchematicLibrary => Path.Combine(Libraries, "LCSC2AD.SchLib");
    public string UnifiedPcbLibrary => Path.Combine(Libraries, "LCSC2AD.PcbLib");
    public string Exports => Path.Combine(Root, "exports");
    public string Temp => Path.Combine(Root, "temp");

    public void EnsureCreated()
    {
        foreach (var path in new[]
        {
            Config, CacheMetadata, CacheModels, CachePreviews, Database, JobsPending,
            JobsProcessing, JobsCompleted, JobsFailed, PlacementStates, PlacementCancellations, PlacementLibraryCache, Logs, Libraries, Exports, Temp
        })
        {
            Directory.CreateDirectory(path);
        }
    }
}
