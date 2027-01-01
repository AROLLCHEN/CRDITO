using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Lcsc2Ad.Persistence;

// The active location is an independent per-user setting. An older release saving
// window preferences must never change the current library or its migration source.
public static class PersonalLibraryLocation
{
    private const string Index=".crdito-library.db";
    private const string DefaultFolder=@"D:\CRDITO\Library";
    private static string Pointer(AppDataPaths paths) => Path.Combine(paths.Config,"personal-library.json");
    private sealed record Location(string Directory);

    internal static string Resolve(AppDataPaths paths)
    {
        var pointer=Pointer(paths);
        if (File.Exists(pointer))
        {
            var location=JsonSerializer.Deserialize<Location>(File.ReadAllText(pointer))?.Directory;
            if (string.IsNullOrWhiteSpace(location) || !Path.IsPathFullyQualified(location))
                throw new InvalidDataException("个人总库位置配置无效。");
            if (!File.Exists(Path.Combine(location,Index)))
                throw new DirectoryNotFoundException($"无法访问个人总库 {location}。请检查磁盘和目录，未创建空库。");
            return Path.GetFullPath(location);
        }
        var legacy=Path.Combine(paths.Root,"library","Personal");
        // Keep established installations on their existing library until a verified copy is ready.
        if (File.Exists(Path.Combine(legacy,Index)) || !paths.UsesUserProfile || !OperatingSystem.IsWindows() ||
            !Directory.Exists(@"D:\")) return legacy;
        try
        {
            var drive=new DriveInfo(@"D:\");
            if (drive.DriveType!=DriveType.Fixed) return legacy;
            var destination=Directory.CreateDirectory(DefaultFolder);
            if (destination.LinkTarget!=null || destination.Parent?.LinkTarget!=null ||
                destination.EnumerateFileSystemInfos().Any()) return legacy;
            using var probe=new FileStream(Path.Combine(DefaultFolder,"."+Guid.NewGuid().ToString("N")),
                FileMode.CreateNew,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
            return DefaultFolder;
        }
        catch(Exception ex) when(ex is IOException or UnauthorizedAccessException) { return legacy; }
    }

    public static void RememberDefault(AppDataPaths paths)
    {
        if (paths.UsesUserProfile && paths.PersonalLibrary==DefaultFolder && !File.Exists(Pointer(paths))
            && File.Exists(paths.PersonalDatabase)) Save(paths,DefaultFolder);
    }

    private static void Save(AppDataPaths paths,string folder)
    {
        Directory.CreateDirectory(paths.Config);
        var file=Pointer(paths);
        var pending=file+"."+Guid.NewGuid().ToString("N")+".tmp";
        try
        {
            using (var stream=new FileStream(pending,FileMode.CreateNew,FileAccess.Write,FileShare.None))
            {
                JsonSerializer.Serialize(stream,new Location(folder));
                stream.Flush(true);
            }
            File.Move(pending,file,true);
            paths.SetPersonalLibrary(folder);
        }
        finally { File.Delete(pending); }
    }

    public static bool Overlap(string a,string b)
    {
        var left=Path.TrimEndingDirectorySeparator(Path.GetFullPath(a));
        var right=Path.TrimEndingDirectorySeparator(Path.GetFullPath(b));
        return string.Equals(left,right,StringComparison.OrdinalIgnoreCase) ||
            left.StartsWith(right+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase) ||
            right.StartsWith(left+Path.DirectorySeparatorChar,StringComparison.OrdinalIgnoreCase);
    }

    // Use a private write reservation to hold off other writers, and a second
    // connection for SQLite backup so committed WAL pages are included.
    public static async Task<int> RelocateAsync(AppDataPaths paths,string destination,
        IProgress<int>? progress=null,CancellationToken token=default)
    {
        token.ThrowIfCancellationRequested();
        var source=paths.PersonalLibrary;
        if (!Path.IsPathFullyQualified(destination)) throw new ArgumentException("请选择完整的目标目录。");
        var target=Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        if (Path.GetPathRoot(target)==target || Overlap(source,target) || Overlap(paths.LibraryDownloads,target)
            || Overlap(paths.CacheModels,target) || Overlap(paths.Config,target) || Overlap(paths.Database,target)
            || Overlap(paths.Libraries,target) || Overlap(paths.Jobs,target))
            throw new InvalidOperationException("请选择独立的空目录，不能使用当前库、缓存或配置目录。");
        if (!File.Exists(paths.PersonalDatabase)) throw new FileNotFoundException("找不到当前个人总库。");
        var root=Directory.CreateDirectory(target);
        for(DirectoryInfo? dir=root;dir!=null;dir=dir.Parent)
            if (dir.LinkTarget!=null) throw new IOException("不能将个人总库迁移到链接目录。");
        if (root.EnumerateFileSystemInfos().Any())
            throw new IOException("目标目录不是空目录。请新建一个文件夹，已有文件不会被覆盖。");
        using var reservation=Open(paths.PersonalDatabase,SqliteOpenMode.ReadWrite);
        using var writeLock=reservation.BeginTransaction(deferred:false);
        if (File.Exists(Pointer(paths)) && !StringComparer.OrdinalIgnoreCase.Equals(Resolve(paths),source))
            throw new IOException("其他窗口已更改总库位置，请重新启动软件。");
        var stage=root.CreateSubdirectory(".moving-"+Guid.NewGuid().ToString("N"));
        var stagedDb=Path.Combine(stage.FullName,Index);
        var models=Path.Combine(source,"Models");
        var pendingModels=Path.Combine(stage.FullName,"Models");
        var finalModels=Path.Combine(target,"Models");
        var finalDb=Path.Combine(target,Index);
        var files=new List<string>();
        var dirs=new List<string>();
        bool movedModels=false,movedDb=false;
        try
        {
            using(var input=Open(paths.PersonalDatabase,SqliteOpenMode.ReadOnly))
            using(var copy=Open(stagedDb,SqliteOpenMode.ReadWriteCreate))
            {
                input.BackupDatabase(copy);
                Rebase(copy,source,target);
            }
            if (Directory.Exists(models))
            {
                if (new DirectoryInfo(models).LinkTarget!=null) throw new IOException("源模型目录为链接。");
                var pending=new Stack<string>();
                pending.Push(models);
                while(pending.TryPop(out var folder))
                {
                    token.ThrowIfCancellationRequested();
                    var output=Path.Combine(stage.FullName,Path.GetRelativePath(source,folder));
                    dirs.Add(Directory.CreateDirectory(output).FullName);
                    foreach (var entry in new DirectoryInfo(folder).EnumerateFileSystemInfos())
                    {
                        token.ThrowIfCancellationRequested();
                        if (entry.LinkTarget!=null || entry.Attributes.HasFlag(FileAttributes.ReparsePoint))
                            throw new IOException($"模型库包含链接，已停止迁移。{entry.Name}");
                        if (entry is DirectoryInfo sub) { pending.Push(sub.FullName); continue; }
                        var to=Path.Combine(output,entry.Name);
                        await using var original=File.OpenRead(entry.FullName);
                        await using var copied=new FileStream(to,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,81920,true);
                        files.Add(to);
                        await original.CopyToAsync(copied,token).ConfigureAwait(false);
                        await copied.FlushAsync(token).ConfigureAwait(false);
                        original.Position=copied.Position=0;
                        var hash=await SHA256.HashDataAsync(original,token).ConfigureAwait(false);
                        var check=await SHA256.HashDataAsync(copied,token).ConfigureAwait(false);
                        if (!hash.SequenceEqual(check)) throw new IOException($"模型校验失败。{entry.Name}");
                        progress?.Report(files.Count);
                    }
                }
            }
            using (var copy=Open(stagedDb,SqliteOpenMode.ReadOnly)) Verify(copy,stage.FullName,target);
            token.ThrowIfCancellationRequested();
            if (root.EnumerateFileSystemInfos().Any(f=>f.Name!=stage.Name)) throw new IOException("目标目录内容发生变化，已停止迁移。");
            if (Directory.Exists(pendingModels)) { Directory.Move(pendingModels,finalModels); movedModels=true; }
            File.Move(stagedDb,finalDb);
            movedDb=true;
            Save(paths,target);
            return files.Count;
        }
        catch
        {
            if (movedDb) File.Move(finalDb,stagedDb);
            if (movedModels) Directory.Move(finalModels,pendingModels);
            throw;
        }
        finally
        {
            try
            {
                foreach (var name in files) File.Delete(name);
                foreach(var dir in dirs.AsEnumerable().Reverse()) if (Directory.Exists(dir)) Directory.Delete(dir);
                File.Delete(stagedDb);
                if (!stage.EnumerateFileSystemInfos().Any()) stage.Delete();
            }
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException)
            { System.Diagnostics.Debug.WriteLine(ex); }
        }
    }

    private static SqliteConnection Open(string file,SqliteOpenMode mode)
    {
        var db=new SqliteConnection(new SqliteConnectionStringBuilder
            { DataSource=file,Mode=mode,Cache=SqliteCacheMode.Private,Pooling=false,DefaultTimeout=5 }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private static void Rebase(SqliteConnection db,string source,string target)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="PRAGMA journal_mode=DELETE;";
        cmd.ExecuteScalar();
        using var tx=db.BeginTransaction();
        cmd.Transaction=tx;
        cmd.CommandText="""
            UPDATE components SET payload_json=json_set(payload_json,'$.threeDModel.localPath',
                $target || substr(json_extract(payload_json,'$.threeDModel.localPath'),length($source)+1))
            WHERE json_extract(payload_json,'$.libraryRevision') IS NOT NULL
              AND substr(json_extract(payload_json,'$.threeDModel.localPath'),1,length($source))=$source COLLATE NOCASE;
            UPDATE library_versions SET payload=json_set(payload,'$.threeDModel.localPath',
                $target || substr(json_extract(payload,'$.threeDModel.localPath'),length($source)+1))
            WHERE substr(json_extract(payload,'$.threeDModel.localPath'),1,length($source))=$source COLLATE NOCASE;
            DELETE FROM component_cards;
            """;
        cmd.Parameters.AddWithValue("$source",source+Path.DirectorySeparatorChar);
        cmd.Parameters.AddWithValue("$target",target+Path.DirectorySeparatorChar);
        cmd.ExecuteNonQuery();
        tx.Commit();
    }

    private static void Verify(SqliteConnection db,string staged,string target)
    {
        using var cmd=db.CreateCommand();
        cmd.CommandText="PRAGMA integrity_check";
        if(cmd.ExecuteScalar() as string!="ok") throw new InvalidDataException("总库完整性检查失败。");
        cmd.CommandText="PRAGMA foreign_key_check";
        if(cmd.ExecuteScalar()!=null) throw new InvalidDataException("总库关联检查失败。");
        cmd.CommandText="""
            SELECT source_part_id,json_extract(payload_json,'$.libraryRevision'),json_extract(payload_json,'$.threeDModel.localPath')
            FROM components WHERE json_extract(payload_json,'$.libraryRevision') IS NOT NULL
            UNION SELECT id,revision,json_extract(payload,'$.threeDModel.localPath') FROM library_versions
            """;
        using var reader=cmd.ExecuteReader();
        while(reader.Read())
        {
            var id=reader.GetString(0);
            var rev=reader.GetString(1);
            if(!System.Text.RegularExpressions.Regex.IsMatch(id,@"\AC[0-9]{1,18}\z") || rev.Length!=64 || !rev.All(char.IsAsciiHexDigit))
                throw new InvalidDataException("库记录的编号或版本无效。");
            var folder=Path.Combine("Models",id,rev);
            void Check(string suffix)
            {
                if (new FileInfo(Path.Combine(staged,folder,id+suffix)) is not {Exists:true,Length:>0})
                    throw new InvalidDataException($"缺少 {id+suffix}，已保留原库。");
            }
            Check(".symbol.easyeda-pro.jsonl");
            Check(".footprint.easyeda-pro.jsonl");
            if (reader.IsDBNull(2)) continue;
            if (!StringComparer.OrdinalIgnoreCase.Equals(reader.GetString(2),Path.Combine(target,folder,id+".step")))
                throw new InvalidDataException($"{id} 的 STEP 路径不属于当前库，未切换位置。");
            Check(".step");
        }
    }
}
