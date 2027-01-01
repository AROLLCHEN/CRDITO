using Microsoft.Data.Sqlite;

namespace Lcsc2Ad.Persistence;

public sealed record LibraryCatalog(string[] Folders, Dictionary<string,string?> Favorites)
{
    public HashSet<string> PartIds { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed partial class SqliteComponentCache
{
    public string DatabaseFile => new SqliteConnectionStringBuilder(_connectionString).DataSource;

    public async Task BackupCatalogAsync(string destination)
    {
        var target = Path.GetFullPath(destination);
        if (File.Exists(target)) throw new IOException("请选择新的数据库文件名，不会覆盖已有数据库。");
        var temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using var db = await OpenConnectionAsync(default).ConfigureAwait(false);
            var settings = new SqliteConnectionStringBuilder { DataSource = temp, Pooling = false };
            using (var copy = new SqliteConnection(settings.ToString()))
            {
                copy.Open();
                db.BackupDatabase(copy);
                using var verify = copy.CreateCommand();
                verify.CommandText = "PRAGMA quick_check";
                if (verify.ExecuteScalar() as string != "ok") throw new InvalidDataException("数据库备份校验失败。");
            }
            File.Move(temp,target);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    public async Task<LibraryCatalog> ReadCatalogAsync(string source)
    {
        await using var db = await OpenConnectionAsync(default).ConfigureAwait(false);
        using var transaction = db.BeginTransaction(deferred: true);
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT name FROM library_folders ORDER BY name COLLATE NOCASE;
            SELECT f.part_id, d.name FROM library_favorites f
            LEFT JOIN library_folders d ON f.folder_id=d.id WHERE f.source=$source;
            SELECT source_part_id FROM components WHERE source=$source;
            """;
        cmd.Parameters.AddWithValue("$source", source);
        var folders = new List<string>();
        var favorites = new Dictionary<string,string?>(StringComparer.OrdinalIgnoreCase);
        using var reader = cmd.ExecuteReader();
        while (reader.Read()) folders.Add(reader.GetString(0));
        reader.NextResult();
        while (reader.Read()) favorites.Add(reader.GetString(0),reader.IsDBNull(1) ? null : reader.GetString(1));
        var catalog = new LibraryCatalog(folders.ToArray(), favorites);
        reader.NextResult();
        while (reader.Read()) catalog.PartIds.Add(reader.GetString(0));
        return catalog;
    }

    public async Task ImportFavoritesOnceAsync(string source, LibraryCatalog legacy)
    {
        await using var db = await OpenConnectionAsync(default).ConfigureAwait(false);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "INSERT OR IGNORE INTO library_migrations(name) VALUES ('favorites-v1')";
        if (cmd.ExecuteNonQuery() == 0) return;
        cmd.CommandText = "INSERT OR IGNORE INTO library_folders(name) VALUES ($name)";
        var name = cmd.Parameters.Add("$name", SqliteType.Text);
        foreach (var folder in legacy.Folders)
        {
            name.Value = folder;
            cmd.ExecuteNonQuery();
        }
        cmd.CommandText = """
            INSERT OR IGNORE INTO library_favorites(source,part_id,folder_id)
            SELECT source,source_part_id,(SELECT id FROM library_folders WHERE name=$name)
            FROM components WHERE source=$source AND source_part_id=$id;
            """;
        cmd.Parameters.AddWithValue("$source", source);
        var key = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var (id,folder) in legacy.Favorites)
        {
            key.Value = id;
            name.Value = (object?)folder ?? DBNull.Value;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }

    public async Task EditFolderAsync(string? previous, string? name)
    {
        await using var db = await OpenConnectionAsync(default).ConfigureAwait(false);
        using var cmd = db.CreateCommand();
        cmd.CommandText = previous == null ? "INSERT INTO library_folders(name) VALUES ($name)" :
            name == null ? "DELETE FROM library_folders WHERE name=$previous" :
            "UPDATE library_folders SET name=$name WHERE name=$previous";
        if (name != null) cmd.Parameters.AddWithValue("$name",name);
        if (previous != null) cmd.Parameters.AddWithValue("$previous",previous);
        if (cmd.ExecuteNonQuery() != 1) throw new InvalidOperationException("分类已变化，请刷新。");
    }

    public async Task SetFavoritesAsync(string source, IReadOnlyCollection<string> ids, bool favorite, string? folder)
    {
        await using var db = await OpenConnectionAsync(default).ConfigureAwait(false);
        using var tx = db.BeginTransaction();
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        object folderId = DBNull.Value;
        if (favorite && folder != null)
        {
            cmd.CommandText = "SELECT id FROM library_folders WHERE name=$name";
            cmd.Parameters.AddWithValue("$name",folder);
            folderId = cmd.ExecuteScalar() ?? throw new InvalidOperationException("分类不存在。");
            cmd.Parameters.Clear();
        }
        cmd.CommandText = favorite ? """
            INSERT INTO library_favorites(source,part_id,folder_id) VALUES ($source,$id,$folder)
            ON CONFLICT(source,part_id) DO UPDATE SET folder_id=excluded.folder_id
            """ : "DELETE FROM library_favorites WHERE source=$source AND part_id=$id";
        if (favorite) cmd.Parameters.AddWithValue("$folder",folderId);
        cmd.Parameters.AddWithValue("$source", source);
        var id = cmd.Parameters.Add("$id", SqliteType.Text);
        foreach (var key in ids.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            id.Value = key;
            cmd.ExecuteNonQuery();
        }
        tx.Commit();
    }
}
