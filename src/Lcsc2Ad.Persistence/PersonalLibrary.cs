using System.Text.Json;
using System.Text.RegularExpressions;
using Lcsc2Ad.Core.Models;
using Microsoft.Data.Sqlite;

namespace Lcsc2Ad.Persistence;

public sealed record LibraryImport(int Added, int Versions, int Existing, int Unavailable, bool AlreadyImported=false);
public sealed record LibraryOverview(int Devices, int Versions, int Favorites, int Incomplete);

public sealed partial class SqliteComponentCache
{
    public async Task<Dictionary<(string Id,string Digest),string>> PackageIndexAsync(string source,CancellationToken token)
    {
        await using var db=await OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT p.id,p.digest,p.revision FROM library_packages p
            JOIN components c ON c.source=p.source AND c.source_part_id=p.id
            WHERE p.source=$s AND json_extract(c.payload_json,'$.libraryRevision') IS NOT NULL
            """;
        cmd.Parameters.AddWithValue("$s",source);
        var index=new Dictionary<(string,string),string>();
        using var reader=await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (reader.Read()) index.Add((reader.GetString(0),reader.GetString(1)),reader.GetString(2));
        return index;
    }

    public async Task RecordPackageAsync(ComponentRecord part,PrivateItem item,CancellationToken token)
    {
        if (item.Id!=part.SourcePartId || part.LibraryRevision==null)
            throw new InvalidDataException("私有库版本与本地记录不匹配。");
        await using var db=await OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd=db.CreateCommand();
        cmd.CommandText="INSERT OR IGNORE INTO library_packages(source,id,revision,digest) VALUES($s,$i,$r,$d)";
        cmd.Parameters.AddWithValue("$s",part.Source);
        cmd.Parameters.AddWithValue("$i",item.Id);
        cmd.Parameters.AddWithValue("$r",part.LibraryRevision);
        cmd.Parameters.AddWithValue("$d",item.Hash);
        await cmd.ExecuteNonQueryAsync(token).ConfigureAwait(false);
    }

    public async Task<LibraryOverview> OverviewAsync(string source,CancellationToken token=default)
    {
        await using var db=await OpenConnectionAsync(token).ConfigureAwait(false);
        using var cmd=db.CreateCommand();
        cmd.CommandText="""
            SELECT count(*) FILTER (WHERE json_extract(payload_json,'$.libraryRevision') IS NOT NULL),
                (SELECT count(*) FROM library_versions v JOIN components c ON c.source=v.source AND c.source_part_id=v.id WHERE v.source=$s),
                (SELECT count(*) FROM library_favorites WHERE source=$s),
                count(*) FILTER (WHERE json_extract(payload_json,'$.libraryRevision') IS NULL)
            FROM components WHERE source=$s
            """;
        cmd.Parameters.AddWithValue("$s",source);
        using var r=await cmd.ExecuteReaderAsync(token).ConfigureAwait(false);
        await r.ReadAsync(token).ConfigureAwait(false);
        return new(r.GetInt32(0),r.GetInt32(1),r.GetInt32(2),r.GetInt32(3));
    }

    // Automatic additions may fill an incomplete record but never replace a chosen revision.
    // A different revision is still recoverable through the ordinary version history.
    public async Task AddVersionAsync(ComponentRecord part,CancellationToken token=default)
    {
        ValidateRevision(part);
        await using var db=await OpenConnectionAsync(token).ConfigureAwait(false);
        using var tx=db.BeginTransaction();
        await StoreRowAsync(tx,part,DateTimeOffset.MaxValue,true,token,preserveCurrent:true).ConfigureAwait(false);
        tx.Commit();
    }

    public async Task<bool> ImportedAsync(string migration,CancellationToken token=default)
    {
        await using var db=await OpenConnectionAsync(token).ConfigureAwait(false);
        using var check=db.CreateCommand();
        check.CommandText="SELECT 1 FROM library_migrations WHERE name=$name";
        check.Parameters.AddWithValue("$name",migration);
        return await check.ExecuteScalarAsync(token).ConfigureAwait(false)!=null;
    }

    // The source is read-only. Publish all catalog changes, relationships and the
    // one-time migration marker in the same transaction. Immutable model directories
    // are verified before linking them and can be reused on a retry.
    public async Task<LibraryImport> MergeLibraryAsync(string file,string source,
        Func<ComponentRecord,CancellationToken,Task<ComponentRecord?>> snapshot,
        string? migration=null,CancellationToken token=default)
    {
        if (migration!=null && await ImportedAsync(migration,token).ConfigureAwait(false))
            return new(0,0,0,0,true);
        file=Path.GetFullPath(file);
        if (string.Equals(file,Path.GetFullPath(DatabaseFile),StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("此目录已是个人总库。");
        if (!File.Exists(file)) throw new FileNotFoundException("找不到原器件库。",file);
        // Open the main database in SQLite URI mode so mode=ro also applies to ATTACH.
        var connection=new SqliteConnectionStringBuilder(_connectionString)
        {
            DataSource=new Uri(Path.GetFullPath(DatabaseFile)).AbsoluteUri,
            Pooling=false,Cache=SqliteCacheMode.Private
        };
        using var db=new SqliteConnection(connection.ToString());
        await db.OpenAsync(token).ConfigureAwait(false);
        using var cmd=db.CreateCommand();
        cmd.CommandText="PRAGMA trusted_schema=OFF; PRAGMA foreign_keys=ON; PRAGMA busy_timeout=5000;";
        cmd.ExecuteNonQuery();
        cmd.CommandText="ATTACH DATABASE $uri AS legacy";
        cmd.Parameters.AddWithValue("$uri",new Uri(file).AbsoluteUri+"?mode=ro");
        cmd.ExecuteNonQuery();
        cmd.Parameters.Clear();
        using var tx=db.BeginTransaction(deferred:true);
        cmd.Transaction=tx;
        int Execute(string sql) { cmd.CommandText=sql; return cmd.ExecuteNonQuery(); }
        var tables=new HashSet<string>(StringComparer.Ordinal);
        cmd.CommandText="SELECT name FROM legacy.sqlite_master WHERE type='table'";
        using (var reader=cmd.ExecuteReader()) while(reader.Read()) tables.Add(reader.GetString(0));
        if (!tables.Contains("components")) throw new InvalidDataException("未找到 CRDITO 器件表。");
        cmd.CommandText="PRAGMA legacy.quick_check";
        if (cmd.ExecuteScalar() as string!="ok") throw new InvalidDataException("原数据库完整性检查失败。");
        if (migration!=null)
        {
            cmd.Parameters.AddWithValue("$migration",migration);
            if (Execute("INSERT OR IGNORE INTO main.library_migrations(name) VALUES ($migration)")==0)
                return new(0,0,0,0,true);
        }
        cmd.Parameters.AddWithValue("$source",source);
        var known=new Dictionary<string,string?>(StringComparer.OrdinalIgnoreCase);
        cmd.CommandText="SELECT source_part_id,json_extract(payload_json,'$.libraryRevision') FROM main.components WHERE source=$source";
        using (var reader=cmd.ExecuteReader())
            while(reader.Read()) known[reader.GetString(0)]=reader.IsDBNull(1) ? null : reader.GetString(1);
        int added=0,versions=0,existing=0,unavailable=0;
        var history=tables.Contains("library_versions");
        cmd.CommandText="""
            SELECT source_part_id,payload_json,NULL FROM legacy.components WHERE source=$source
            """ + (history ? """
             UNION ALL SELECT v.id,v.payload,v.created FROM legacy.library_versions v
                 JOIN legacy.components c ON c.source=v.source AND c.source_part_id=v.id
                 WHERE v.source=$source AND v.revision IS NOT json_extract(c.payload_json,'$.libraryRevision')
            """ : "");
        using(var rows=cmd.ExecuteReader())
        {
            while (rows.Read())
            {
                token.ThrowIfCancellationRequested();
                var id=rows.GetString(0);
                var part=JsonSerializer.Deserialize<ComponentRecord>(rows.GetString(1),JsonOptions);
                if (part==null || part.Source!=source || part.SourcePartId!=id ||
                    !Regex.IsMatch(id,@"\AC[0-9]{1,18}\z"))
                    throw new InvalidDataException("原库中的器件编号与记录不符。");
                var saved=await snapshot(part,token).ConfigureAwait(false);
                if (saved==null)
                {
                    unavailable++;
                    if (!known.TryAdd(id,null)) continue;
                    // Keep identity and metadata for later recovery. A missing file must
                    // not masquerade as a usable model, or refer back to an old machine.
                    var metadata=part with { Symbol=null,Footprint=null,PreviewScene=null,ThreeDModel=null,LibraryRevision=null };
                    await StoreRowAsync(tx,metadata,DateTimeOffset.UnixEpoch,false,token,true).ConfigureAwait(false);
                    continue;
                }
                if(saved.Source!=source || saved.SourcePartId!=id) throw new InvalidDataException("快照与原器件编号不符。");
                ValidateRevision(saved);
                var current=known.GetValueOrDefault(id);
                if (current==null) { added++; known[id]=saved.LibraryRevision; } else existing++;
                if (current==saved.LibraryRevision) continue;
                versions+=await StoreRowAsync(tx,saved,DateTimeOffset.MaxValue,true,token,true,
                    rows.IsDBNull(2) ? null : rows.GetInt64(2)).ConfigureAwait(false);
            }
        }
        if (tables.Contains("library_folders"))
        {
            Execute("INSERT OR IGNORE INTO main.library_folders(name) SELECT name FROM legacy.library_folders");
            if (tables.Contains("library_favorites")) Execute("""
                INSERT OR IGNORE INTO main.library_favorites(source,part_id,folder_id)
                SELECT f.source,f.part_id,d.id FROM legacy.library_favorites f
                JOIN main.components c ON c.source=f.source AND c.source_part_id=f.part_id
                LEFT JOIN legacy.library_folders old ON old.id=f.folder_id
                LEFT JOIN main.library_folders d ON d.name=old.name WHERE f.source=$source;
                """);
        }
        if (tables.Contains("library_profiles")) Execute("""
            INSERT OR IGNORE INTO main.library_profiles(source,id,profile)
            SELECT p.source,p.id,p.profile FROM legacy.library_profiles p
            JOIN main.components c ON c.source=p.source AND c.source_part_id=p.id WHERE p.source=$source;
            """);
        if (tables.Contains("library_usage")) Execute("""
            INSERT INTO main.library_usage(source,id,project,target,submitted)
            SELECT source,id,project,target,submitted FROM legacy.library_usage WHERE source=$source
            ON CONFLICT(source,id,project) DO UPDATE SET target=excluded.target,submitted=excluded.submitted
                WHERE excluded.submitted>library_usage.submitted;
            """);
        if (tables.Contains("export_history")) Execute(EnsureExports+"""
            INSERT INTO main.export_history(timestamp,part,target,folder,outputs,error)
            SELECT e.timestamp,e.part,e.target,e.folder,e.outputs,e.error FROM legacy.export_history e
            WHERE NOT EXISTS(SELECT 1 FROM main.export_history h WHERE h.timestamp=e.timestamp AND h.part=e.part
                AND h.target=e.target AND h.folder=e.folder AND h.outputs=e.outputs AND h.error IS e.error);
            """);
        token.ThrowIfCancellationRequested();
        tx.Commit();
        return new(added,versions,existing,unavailable);
    }
}
