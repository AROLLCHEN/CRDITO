using Microsoft.Data.Sqlite;

namespace Lcsc2Ad.Persistence;

public sealed record ExportEntry(DateTimeOffset Time, string PartId, string Target, string Folder,
    string Outputs, string? Error)
{
    public string LocalTime => Time.ToLocalTime().ToString("yyyy-MM-dd HH:mm");
    public string Status => Error == null ? "完成" : "失败";
}

public sealed partial class SqliteComponentCache
{
    private const string EnsureExports = """
        CREATE TABLE IF NOT EXISTS export_history(
          id INTEGER PRIMARY KEY, timestamp INTEGER NOT NULL, part TEXT NOT NULL,
          target TEXT NOT NULL, folder TEXT NOT NULL, outputs TEXT NOT NULL, error TEXT);
        """;

    public async Task RecordExportsAsync(IEnumerable<ExportEntry> entries)
    {
        await using var db = await OpenConnectionAsync(default).ConfigureAwait(false);
        using var transaction = db.BeginTransaction();
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = EnsureExports;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        command.CommandText = """
            INSERT INTO export_history(timestamp,part,target,folder,outputs,error)
            VALUES($time,$part,$target,$folder,$outputs,$error);
            """;
        foreach (var entry in entries)
        {
            command.Parameters.Clear();
            command.Parameters.AddWithValue("$time", entry.Time.ToUnixTimeMilliseconds());
            command.Parameters.AddWithValue("$part", entry.PartId);
            command.Parameters.AddWithValue("$target", entry.Target);
            command.Parameters.AddWithValue("$folder", entry.Folder);
            command.Parameters.AddWithValue("$outputs", entry.Outputs);
            command.Parameters.AddWithValue("$error", (object?)entry.Error ?? DBNull.Value);
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        transaction.Commit();
    }

    public async Task<List<ExportEntry>> ReadExportsAsync(string query, int offset = 0, int limit = 101)
    {
        await using var db = await OpenConnectionAsync(default).ConfigureAwait(false);
        using var command = db.CreateCommand();
        command.CommandText = EnsureExports + """
            SELECT timestamp,part,target,folder,outputs,error FROM export_history
            WHERE $q='' OR instr(lower(part),lower($q)) OR instr(lower(outputs),lower($q))
                OR instr(lower(folder),lower($q))
            ORDER BY id DESC LIMIT $limit OFFSET $offset;
            """;
        command.Parameters.AddWithValue("$q",query.Trim());
        command.Parameters.AddWithValue("$limit", Math.Clamp(limit,1,501));
        command.Parameters.AddWithValue("$offset", Math.Max(offset,0));
        var entries = new List<ExportEntry>();
        await using var reader = await command.ExecuteReaderAsync().ConfigureAwait(false);
        while (await reader.ReadAsync().ConfigureAwait(false))
            entries.Add(new(DateTimeOffset.FromUnixTimeMilliseconds(reader.GetInt64(0)),reader.GetString(1),
                reader.GetString(2), reader.GetString(3), reader.GetString(4), reader.IsDBNull(5) ? null : reader.GetString(5)));
        return entries;
    }
}
