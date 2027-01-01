using System.Text.Json;
using Lcsc2Ad.Core.Models;
using Microsoft.Data.Sqlite;

namespace Lcsc2Ad.Persistence;

public sealed record CachedComponent(ComponentRecord Component, DateTimeOffset ExpiresAt)
{
    public bool IsExpired(DateTimeOffset now) => ExpiresAt <= now;
}

public sealed partial class SqliteComponentCache
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly Lazy<bool> NativeLibrary = new(InitializeNativeLibrary, true);
    private readonly string _connectionString;

    public SqliteComponentCache(AppDataPaths paths) : this(Path.Combine(paths.Database, "lcsc2ad.db"))
    {
        paths.EnsureCreated();
    }

    public SqliteComponentCache(string databaseFile)
    {
        _ = NativeLibrary.Value;
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(databaseFile))!);

        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = databaseFile,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        };
        _connectionString = builder.ToString();
    }

    public async Task InitializeAsync(CancellationToken cancellationToken = default)
    {
        if (new FileInfo(DatabaseFile) is { Exists:true, Length:>0 })
        {
            await using var existing=await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
            using var inspect=existing.CreateCommand();
            inspect.CommandText="SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('components','library_versions')";
            if (Convert.ToInt32(await inspect.ExecuteScalarAsync(cancellationToken).ConfigureAwait(false))==1)
            {
                var backup=DatabaseFile+".before-versions.db";
                if (!File.Exists(backup)) await BackupCatalogAsync(backup).ConfigureAwait(false);
            }
        }
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA busy_timeout = 5000;

            CREATE TABLE IF NOT EXISTS components (
                source TEXT NOT NULL,
                source_part_id TEXT NOT NULL,
                mpn TEXT NOT NULL,
                manufacturer TEXT NOT NULL,
                name TEXT NOT NULL,
                package_name TEXT NULL,
                stock INTEGER NULL,
                searchable TEXT NOT NULL,
                payload_json TEXT NOT NULL,
                metadata_updated_at INTEGER NOT NULL,
                supply_updated_at INTEGER NULL,
                expires_at INTEGER NOT NULL,
                content_hash TEXT NOT NULL,
                PRIMARY KEY (source, source_part_id)
            );

            CREATE INDEX IF NOT EXISTS ix_components_mpn ON components(mpn);
            CREATE INDEX IF NOT EXISTS ix_components_searchable ON components(searchable);
            CREATE INDEX IF NOT EXISTS ix_components_expires_at ON components(expires_at);

            -- The table is derived, not authoritative. Keep it valid even if an
            -- older build writes the same database without knowing this schema.
            CREATE TABLE IF NOT EXISTS component_cards (
                source TEXT NOT NULL, id TEXT NOT NULL, payload TEXT NOT NULL,
                PRIMARY KEY(source, id)
            ) WITHOUT ROWID;
            CREATE TRIGGER IF NOT EXISTS invalidate_card AFTER UPDATE ON components BEGIN
                DELETE FROM component_cards WHERE source=OLD.source AND id=OLD.source_part_id;
            END;
            CREATE TRIGGER IF NOT EXISTS delete_card AFTER DELETE ON components BEGIN
                DELETE FROM component_cards WHERE source=OLD.source AND id=OLD.source_part_id;
            END;

            CREATE TABLE IF NOT EXISTS library_folders (
                id INTEGER PRIMARY KEY, name TEXT NOT NULL COLLATE NOCASE UNIQUE
                CHECK(length(trim(name)) BETWEEN 1 AND 60)
            );
            CREATE TABLE IF NOT EXISTS library_favorites (
                source TEXT NOT NULL, part_id TEXT NOT NULL, folder_id INTEGER,
                PRIMARY KEY(source,part_id),
                FOREIGN KEY(source,part_id) REFERENCES components(source,source_part_id) ON DELETE CASCADE,
                FOREIGN KEY(folder_id) REFERENCES library_folders(id) ON DELETE SET NULL
            ) WITHOUT ROWID;
            CREATE INDEX IF NOT EXISTS ix_library_folder ON library_favorites(folder_id);
            CREATE TABLE IF NOT EXISTS library_migrations (name TEXT PRIMARY KEY);
            CREATE TABLE IF NOT EXISTS library_packages (
                source TEXT NOT NULL, id TEXT NOT NULL, revision TEXT NOT NULL, digest TEXT NOT NULL,
                PRIMARY KEY(source,id,digest),
                FOREIGN KEY(source,id,revision) REFERENCES library_versions(source,id,revision) ON DELETE CASCADE
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS library_profiles (
                source TEXT NOT NULL, id TEXT NOT NULL, profile TEXT NOT NULL,
                PRIMARY KEY(source,id),
                FOREIGN KEY(source,id) REFERENCES components(source,source_part_id) ON DELETE CASCADE
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS library_usage (
                source TEXT NOT NULL, id TEXT NOT NULL, project TEXT NOT NULL COLLATE NOCASE,
                target TEXT NOT NULL, submitted INTEGER NOT NULL,
                PRIMARY KEY(source,id,project)
            ) WITHOUT ROWID;
            CREATE TABLE IF NOT EXISTS library_versions (
                source TEXT NOT NULL, id TEXT NOT NULL, revision TEXT NOT NULL,
                created INTEGER NOT NULL, payload TEXT NOT NULL,
                PRIMARY KEY(source,id,revision)
            ) WITHOUT ROWID;
            """;
        await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task UpsertAsync(
        ComponentRecord component,
        DateTimeOffset expiresAt,
        CancellationToken cancellationToken = default)
        => await StoreAsync(component, expiresAt, false, cancellationToken).ConfigureAwait(false);

    private async Task StoreAsync(ComponentRecord component, DateTimeOffset expiresAt,
        bool commitRevision, CancellationToken cancellationToken)
    {
        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        using var transaction = connection.BeginTransaction();
        await StoreRowAsync(transaction,component,expiresAt,commitRevision,cancellationToken).ConfigureAwait(false);
        transaction.Commit();
    }

    private static async Task<int> StoreRowAsync(SqliteTransaction transaction, ComponentRecord component,
        DateTimeOffset expiresAt, bool commitRevision, CancellationToken cancellationToken,
        bool preserveCurrent=false, long? created=null)
    {
        ArgumentNullException.ThrowIfNull(component);
        component = ComponentRecordTextNormalizer.Normalize(component);
        var searchable = string.Join(' ', new[]
        {
            component.SourcePartId,
            component.ManufacturerPartNumber,
            component.Manufacturer,
            component.Name,
            component.Description,
            component.Category,
            component.PackageName
        }.Where(value => !string.IsNullOrWhiteSpace(value)));

        await using var command = transaction.Connection!.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = """
            INSERT INTO components (
                source, source_part_id, mpn, manufacturer, name, package_name, stock, searchable,
                payload_json, metadata_updated_at, supply_updated_at, expires_at, content_hash)
            VALUES (
                $source, $sourcePartId, $mpn, $manufacturer, $name, $packageName, $stock, $searchable,
                $payload, $metadataUpdatedAt, $supplyUpdatedAt, $expiresAt, $contentHash)
            ON CONFLICT(source, source_part_id) DO UPDATE SET
                mpn = excluded.mpn,
                manufacturer = excluded.manufacturer,
                name = excluded.name,
                package_name = excluded.package_name,
                stock = excluded.stock,
                searchable = excluded.searchable,
                payload_json = excluded.payload_json,
                metadata_updated_at = excluded.metadata_updated_at,
                supply_updated_at = excluded.supply_updated_at,
                expires_at = excluded.expires_at,
                content_hash = excluded.content_hash
            WHERE ($commit AND NOT $preserve)
               OR (json_extract(components.payload_json,'$.libraryRevision') IS NULL
                   AND (NOT $preserve OR $commit));
            """;
        command.Parameters.AddWithValue("$commit", commitRevision);
        command.Parameters.AddWithValue("$preserve",preserveCurrent);
        command.Parameters.AddWithValue("$source", component.Source);
        command.Parameters.AddWithValue("$sourcePartId", component.SourcePartId);
        command.Parameters.AddWithValue("$mpn", component.ManufacturerPartNumber);
        command.Parameters.AddWithValue("$manufacturer", component.Manufacturer);
        command.Parameters.AddWithValue("$name", component.Name);
        command.Parameters.AddWithValue("$packageName", (object?)component.PackageName ?? DBNull.Value);
        command.Parameters.AddWithValue("$stock", (object?)component.Stock ?? DBNull.Value);
        command.Parameters.AddWithValue("$searchable", searchable);
        command.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(component, JsonOptions));
        command.Parameters.AddWithValue("$metadataUpdatedAt", component.MetadataUpdatedAt.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$supplyUpdatedAt", component.SupplyDataUpdatedAt?.ToUnixTimeSeconds() is { } supply ? supply : DBNull.Value);
        command.Parameters.AddWithValue("$expiresAt", expiresAt.ToUnixTimeSeconds());
        command.Parameters.AddWithValue("$contentHash", component.ContentHash);
        var rows=await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        if (commitRevision)
        {
            command.CommandText = """
                INSERT OR IGNORE INTO library_versions(source,id,revision,created,payload)
                VALUES($source,$sourcePartId,$revision,$created,$payload);
                """;
            command.Parameters.AddWithValue("$revision", component.LibraryRevision!);
            command.Parameters.AddWithValue("$created", created ?? DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            rows=await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
        }
        return rows;
    }

    public Task DeleteAsync(string source, string id) => DeleteManyAsync(source, [id]);

    public async Task DeleteManyAsync(string source, IReadOnlyCollection<string> ids)
    {
        await using var connection = await OpenConnectionAsync(default);
        using var transaction = connection.BeginTransaction();
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "DELETE FROM components WHERE source = $source AND source_part_id = $id";
        command.Parameters.AddWithValue("$source", source);
        var key = command.Parameters.Add("$id", SqliteType.Text);
        foreach (var id in ids.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            key.Value = id;
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        transaction.Commit();
    }

    public async Task<CachedComponent?> GetAsync(
        string source,
        string sourcePartId,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePartId);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT payload_json, expires_at
            FROM components
            WHERE source = $source AND source_part_id = $sourcePartId;
            """;
        command.Parameters.AddWithValue("$source", source);
        command.Parameters.AddWithValue("$sourcePartId", sourcePartId);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        return await reader.ReadAsync(cancellationToken).ConfigureAwait(false)
            ? ReadCachedComponent(reader)
            : null;
    }

    // Keep searchable attributes, pricing, UUIDs and model path; only the
    // selected row needs to materialize the drawing and preview geometry.
    public async Task<IReadOnlyList<ComponentRecord>> ReadLibraryCardsAsync(
        string source, string modelVersion, CancellationToken token = default)
    {
        await using var connection = await OpenConnectionAsync(token).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            INSERT OR IGNORE INTO component_cards(source,id,payload)
            SELECT c.source,c.source_part_id,
                CASE WHEN json_type(payload_json,'$.symbol')='object'
                      AND json_type(payload_json,'$.footprint')='object'
                      AND json_type(payload_json,'$.previewScene')='object'
                    THEN json_remove(payload_json,'$.symbol','$.footprint','$.previewScene')
                    ELSE 'null' END
            FROM components c WHERE c.source=$source AND NOT EXISTS
              (SELECT 1 FROM component_cards WHERE source=c.source AND id=c.source_part_id);
            """;
        command.Parameters.AddWithValue("$source", source);
        await command.ExecuteNonQueryAsync(token).ConfigureAwait(false);
        command.CommandText = """
            SELECT card.payload FROM components c JOIN component_cards card
              ON c.source=card.source AND c.source_part_id=card.id
            WHERE c.source=$source AND card.payload <> 'null'
            ORDER BY c.stock IS NULL, c.stock DESC, c.source_part_id;
            """;
        var cards = new List<ComponentRecord>();
        await using var reader = await command.ExecuteReaderAsync(token).ConfigureAwait(false);
        while (await reader.ReadAsync(token).ConfigureAwait(false))
        {
            var part = JsonSerializer.Deserialize<ComponentRecord>(reader.GetString(0), JsonOptions);
            if (part != null && part.ModelVersion == modelVersion)
                cards.Add(ComponentRecordTextNormalizer.Normalize(part));
        }
        return cards;
    }

    public async Task<IReadOnlyList<CachedComponent>> SearchAsync(
        string query,
        int limit = 100,
        string? source = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(limit);

        await using var connection = await OpenConnectionAsync(cancellationToken).ConfigureAwait(false);
        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT payload_json, expires_at
            FROM components
            WHERE ($source IS NULL OR source = $source)
              AND ($query = '' OR instr(lower(searchable), lower($query)) > 0)
            ORDER BY stock IS NULL, stock DESC, source_part_id
            LIMIT $limit;
            """;
        command.Parameters.AddWithValue("$query", query.Trim());
        command.Parameters.AddWithValue("$limit", limit);
        command.Parameters.AddWithValue("$source", (object?)source ?? DBNull.Value);

        var results = new List<CachedComponent>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
        while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
        {
            results.Add(ReadCachedComponent(reader));
        }

        return results;
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA foreign_keys = ON;";
            await command.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    private static CachedComponent ReadCachedComponent(SqliteDataReader reader)
    {
        var component = JsonSerializer.Deserialize<ComponentRecord>(reader.GetString(0), JsonOptions)
            ?? throw new InvalidDataException("缓存中的组件 JSON 无法反序列化。");
        return new CachedComponent(ComponentRecordTextNormalizer.Normalize(component), DateTimeOffset.FromUnixTimeSeconds(reader.GetInt64(1)));
    }

    private static bool InitializeNativeLibrary()
    {
        SQLitePCL.Batteries_V2.Init();
        return true;
    }
}
