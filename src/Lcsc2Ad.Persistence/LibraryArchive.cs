using System.IO.Compression;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace Lcsc2Ad.Persistence;

public sealed record LibraryReferences(string[] Files, CadenceFolder[] Folders, PreviewLink[] Previews, ProjectLibraries[] Projects)
{
    public string[]? ManualLibraryPaths { get; init; }
}

public sealed partial class SqliteComponentCache
{
    private const string ArchiveIndex = ".crdito-library.db";
    private const string ReferenceFile = "references.json";

    // Back up the same SQLite snapshot we enumerate. Never traverse external libraries,
    // unmanaged project directories or arbitrary files referenced by provider metadata.
    public async Task<int> ArchiveAsync(string archive, string source, string downloads, string models, LibraryReferences references)
    {
        var temp = Directory.CreateTempSubdirectory("crdito-backup-");
        var snapshot = Path.Combine(temp.FullName,ArchiveIndex);
        var output = archive+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            await BackupCatalogAsync(snapshot);
            var missing = 0;
            using (var file = new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            using (var zip = new ZipArchive(file,ZipArchiveMode.Create))
            {
                zip.CreateEntryFromFile(snapshot,ArchiveIndex);
                using (var info = zip.CreateEntry(ReferenceFile).Open())
                    JsonSerializer.Serialize(info,references,JsonOptions);
                using var db = OpenSnapshot(snapshot);
                using var q = db.CreateCommand();
                q.CommandText = """
                    SELECT DISTINCT id, revision, step FROM (
                        SELECT source_part_id id, json_extract(payload_json,'$.libraryRevision') revision,
                            json_extract(payload_json,'$.threeDModel.localPath') step FROM components
                        WHERE source=$s AND json_type(payload_json,'$.symbol')='object'
                        UNION ALL
                        SELECT id,revision,json_extract(payload,'$.threeDModel.localPath') FROM library_versions WHERE source=$s
                    )
                    """;
                q.Parameters.AddWithValue("$s",source);
                using var rows = q.ExecuteReader();
                var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                while (rows.Read())
                {
                    var id = rows.GetString(0);
                    var rev = rows.IsDBNull(1) ? null : rows.GetString(1);
                    if (!Regex.IsMatch(id,@"\AC\d{1,18}\z") || rev!=null && (rev.Length!=64 || !rev.All(char.IsAsciiHexDigit)))
                        throw new InvalidDataException("库记录的编号或版本无效。");
                    var root = rev==null ? downloads : models;
                    var rel = rev==null ? id : $"{id}/{rev}";
                    var folder = rev==null ? Path.Combine(root,id) : Path.Combine(root,id,rev);
                    void Add(string path,string name)
                    {
                        var entry = (rev==null ? "" : "Models/")+rel+"/"+name;
                        if (!names.Add(entry)) return;
                        if (!File.Exists(path) || !string.Equals(Path.GetDirectoryName(Path.GetFullPath(path)),Path.GetFullPath(folder),
                                StringComparison.OrdinalIgnoreCase) || File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint) ||
                            File.GetAttributes(folder).HasFlag(FileAttributes.ReparsePoint))
                        { missing++; return; }
                        zip.CreateEntryFromFile(path,entry,CompressionLevel.Fastest);
                    }
                    foreach (var suffix in new[]{".symbol.easyeda-pro.jsonl",".footprint.easyeda-pro.jsonl"})
                        Add(Path.Combine(folder,id+suffix),id+suffix);
                    if (!rows.IsDBNull(2)) Add(rows.GetString(2),id+".step");
                }
            }
            File.Move(output,archive);
            return missing;
        }
        finally
        {
            File.Delete(output);
            File.Delete(snapshot);
            if (!temp.EnumerateFileSystemInfos().Any()) temp.Delete();
        }
    }

    private static SqliteConnection OpenSnapshot(string path)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        { DataSource=path,Pooling=false,Mode=SqliteOpenMode.ReadWrite }.ToString());
        db.Open();
        return db;
    }

    public static (string Folder,LibraryReferences References) RestoreArchive(string archive,string parent,string source)
    {
        _ = NativeLibrary.Value;
        using var zip = ZipFile.OpenRead(archive);
        if (zip.GetEntry(ArchiveIndex)==null || zip.GetEntry(ReferenceFile) is not {} info || info.Length > 16*1024*1024)
            throw new InvalidDataException("不是完整的 CRDITO 备份。");
        LibraryReferences refs;
        using (var data=info.Open()) refs=JsonSerializer.Deserialize<LibraryReferences>(data,JsonOptions)
            ?? throw new InvalidDataException("未找到库引用信息。");
        var paths=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in zip.Entries)
        {
            if (!paths.Add(entry.FullName) || entry.FullName is not (ReferenceFile or ArchiveIndex) &&
                !Regex.IsMatch(entry.FullName,@"\A(?:Models/C[0-9]{1,18}/[0-9a-fA-F]{64}|C[0-9]{1,18})/C[0-9]{1,18}\.(?:(?:symbol|footprint)\.easyeda-pro\.jsonl|step)\z"))
                throw new InvalidDataException("备份含未识别或重复的文件。");
        }
        var root = Directory.CreateDirectory(Path.Combine(parent,$"CRDITO-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid():N}")).FullName;
        foreach (var entry in zip.Entries)
        {
            var dest=Path.Combine(root,entry.FullName);
            Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
            entry.ExtractToFile(dest,false);
        }
        using var db = OpenSnapshot(Path.Combine(root,ArchiveIndex));
        using var cmd = db.CreateCommand();
        cmd.CommandText="PRAGMA trusted_schema=OFF; PRAGMA quick_check;";
        if (cmd.ExecuteScalar() as string!="ok") throw new InvalidDataException("备份索引校验失败。");
        using var tx=db.BeginTransaction();
        cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE components SET payload_json=json_set(payload_json,'$.threeDModel.localPath',
                $root || CASE WHEN json_extract(payload_json,'$.libraryRevision') IS NULL THEN source_part_id
                ELSE 'Models\' || source_part_id || '\' || json_extract(payload_json,'$.libraryRevision') END
                || '\' || source_part_id || '.step')
            WHERE source=$s AND json_type(payload_json,'$.threeDModel')='object';
            UPDATE library_versions SET payload=json_set(payload,'$.threeDModel.localPath',
                $root || 'Models\' || id || '\' || revision || '\' || id || '.step')
            WHERE source=$s AND json_type(payload,'$.threeDModel')='object';
            DELETE FROM component_cards;
            """;
        cmd.Parameters.AddWithValue("$root",root+Path.DirectorySeparatorChar);
        cmd.Parameters.AddWithValue("$s",source);
        cmd.ExecuteNonQuery();
        tx.Commit();
        return (root,refs);
    }
}
