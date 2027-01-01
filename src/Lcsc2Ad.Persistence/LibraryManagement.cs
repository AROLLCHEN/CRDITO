using System.Text.Json;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Persistence;

// A project owns its placement preferences, never the list of browsable libraries.
public sealed record ProjectLibraries(string Project, string? PatternSource = null,
    string? Schematic = null, string? Pcb = null, CaptureLibrarySettings? Capture = null, string? CaptureOutput = null,
    bool UseProjectPaths = false)
{
    public static ProjectLibraries At(string project, string root, bool capture)
    {
        var path = Path.GetFullPath(root);
        if (capture)
        {
            var footprints = Path.Combine(path, "FOOTPRINT");
            return new(project, footprints, Capture: new(Folder:Path.Combine(path,"LIB")),
                CaptureOutput:footprints, UseProjectPaths:true);
        }
        var pcb = Path.Combine(path, "LCSC2AD.PcbLib");
        return new(project, pcb, Path.Combine(path,"LCSC2AD.SchLib"), pcb, UseProjectPaths:true);
    }

    public static ProjectLibraries Resolve(IEnumerable<ProjectLibraries> profiles, string? project, string master, bool capture)
    {
        // Older profiles often inherited the last project's global directory.
        // Keep those records available as migration sources, never as defaults.
        var defaults = At(project ?? "", Path.Combine(master,capture ? "Cadence" : "Altium"),capture)
            with { PatternSource = null, UseProjectPaths = false };
        if (For(profiles,project) is not { UseProjectPaths:true } saved) return defaults;
        return saved with
        {
            Capture = saved.Capture ?? defaults.Capture,
            CaptureOutput = saved.CaptureOutput ?? defaults.CaptureOutput,
            Schematic = saved.Schematic ?? defaults.Schematic,
            Pcb = saved.Pcb ?? defaults.Pcb
        };
    }

    public static ProjectLibraries? For(IEnumerable<ProjectLibraries> profiles, string? project) =>
        string.IsNullOrEmpty(project) ? null : profiles.FirstOrDefault(x =>
            string.Equals(x.Project, project, StringComparison.OrdinalIgnoreCase));

    public ProjectLibraries[] ReplaceIn(IEnumerable<ProjectLibraries> profiles)
    {
        if (!Path.IsPathFullyQualified(Project)) throw new ArgumentException("请先保存当前工程。");
        if ((Schematic != null || Pcb != null) &&
            (Schematic == null || Pcb == null ||
            !Path.IsPathFullyQualified(Schematic) || !Path.IsPathFullyQualified(Pcb) ||
            !Schematic.EndsWith(".SchLib", StringComparison.OrdinalIgnoreCase) ||
            !Pcb.EndsWith(".PcbLib", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetDirectoryName(Schematic), Path.GetDirectoryName(Pcb), StringComparison.OrdinalIgnoreCase)))
            throw new ArgumentException("请选择同一目录下的一对 SchLib 和 PcbLib。");
        return [this, .. profiles.Where(x => !string.Equals(x.Project, Project, StringComparison.OrdinalIgnoreCase))];
    }
}

public sealed record PartProfile(string Category = "", string Tags = "", string Notes = "",
    string Review = "未检查", string Alternatives = "", string? ReviewedHash = null)
{
    public string Status(ComponentRecord part) => Review is "已检查" or "已验证" && ReviewedHash != part.ContentHash
        ? "待复核" : Review;
}

public sealed record PartVersion(string Revision, DateTimeOffset Saved, ComponentRecord Part);

public sealed partial class SqliteComponentCache
{
    public async Task RecordSubmissionAsync(string source,string id,string project,string target)
    {
        await using var db=await OpenConnectionAsync(default).ConfigureAwait(false);
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            INSERT INTO library_usage(source,id,project,target,submitted) VALUES($s,$id,$p,$t,$now)
            ON CONFLICT(source,id,project) DO UPDATE SET target=excluded.target,submitted=excluded.submitted;
            """;
        cmd.Parameters.AddWithValue("$s",source);
        cmd.Parameters.AddWithValue("$id",id);
        cmd.Parameters.AddWithValue("$p",project);
        cmd.Parameters.AddWithValue("$t",target);
        cmd.Parameters.AddWithValue("$now",DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    public async Task<List<(string Project,string Target,DateTimeOffset Time)>> UsageAsync(string source,string id)
    {
        await using var db=await OpenConnectionAsync(default).ConfigureAwait(false);
        using var cmd=db.CreateCommand();
        cmd.CommandText="SELECT project,target,submitted FROM library_usage WHERE source=$s AND id=$id ORDER BY submitted DESC";
        cmd.Parameters.AddWithValue("$s",source);
        cmd.Parameters.AddWithValue("$id",id);
        var rows=new List<(string,string,DateTimeOffset)>();
        using var reader=await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while(reader.Read()) rows.Add((reader.GetString(0),reader.GetString(1),DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(2))));
        return rows;
    }

    public Task CommitVersionAsync(ComponentRecord part, CancellationToken token = default)
    {
        ValidateRevision(part);
        return StoreAsync(part, DateTimeOffset.MaxValue, true, token);
    }

    private static void ValidateRevision(ComponentRecord part)
    {
        if (part.LibraryRevision is not { Length: 64 } digest || !digest.All(char.IsAsciiHexDigit) ||
            part.Footprint == null || part.Symbol == null || part.PreviewScene == null)
            throw new InvalidDataException("请先保存完整的模型文件。");
    }

    public async Task<List<PartVersion>> VersionsAsync(string source, string id, CancellationToken token = default)
    {
        await using var db = await OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT revision,created,payload FROM library_versions WHERE source=$s AND id=$id ORDER BY created DESC";
        cmd.Parameters.AddWithValue("$s",source);
        cmd.Parameters.AddWithValue("$id",id);
        var result = new List<PartVersion>();
        using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (reader.Read())
            result.Add(new(reader.GetString(0), DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(1)),
                JsonSerializer.Deserialize<ComponentRecord>(reader.GetString(2),JsonOptions)!));
        return result;
    }

    public async Task<Dictionary<string,PartProfile>> ProfilesAsync(string source, CancellationToken token = default)
    {
        await using var db = await OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT id,profile FROM library_profiles WHERE source=$s";
        cmd.Parameters.AddWithValue("$s",source);
        var result = new Dictionary<string,PartProfile>(StringComparer.OrdinalIgnoreCase);
        using var reader = await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (reader.Read())
            result.Add(reader.GetString(0),JsonSerializer.Deserialize<PartProfile>(reader.GetString(1),JsonOptions)!);
        return result;
    }

    public async Task SetProfilesAsync(string source, IReadOnlyDictionary<string,PartProfile> edits, CancellationToken token = default)
    {
        await using var db = await OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO library_profiles(source,id,profile) VALUES ($s,$id,$data)
            ON CONFLICT(source,id) DO UPDATE SET profile=excluded.profile;
            """;
        cmd.Parameters.AddWithValue("$s",source);
        var id = cmd.Parameters.Add("$id",Microsoft.Data.Sqlite.SqliteType.Text);
        var payload = cmd.Parameters.Add("$data",Microsoft.Data.Sqlite.SqliteType.Text);
        foreach (var (key,entry) in edits)
        {
            token.ThrowIfCancellationRequested();
            id.Value = key;
            payload.Value = JsonSerializer.Serialize(entry,JsonOptions);
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
