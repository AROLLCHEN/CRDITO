namespace Lcsc2Ad.Providers.Models;

// Index filenames only. Allegro extraction is deferred until a footprint is previewed.
public sealed class CadenceFolderIndex
{
    private readonly ILookup<string, LibraryItem> _byName;
    public LibraryItem[] Items { get; }

    private CadenceFolderIndex(LibraryItem[] items)
    {
        Items = items;
        _byName = items.ToLookup(x => x.Name, StringComparer.OrdinalIgnoreCase);
    }

    public IEnumerable<LibraryItem> Find(string model) => _byName[ModelName(model)];

    public static string ModelName(string model)
    {
        var name = Path.GetFileName(model.Trim().Trim('"'));
        if (Path.GetExtension(name).ToLowerInvariant() is ".psm" or ".dra")
            name = Path.GetFileNameWithoutExtension(name);
        return name;
    }

    public static CadenceFolderIndex Scan(string folder, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };
        if (!Directory.Exists(folder)) throw new DirectoryNotFoundException($"封装目录不可用：{folder}");
        var files = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in Directory.EnumerateFiles(folder, "*", options))
        {
            token.ThrowIfCancellationRequested();
            var ext = Path.GetExtension(file).ToLowerInvariant();
            if (ext is not (".dra" or ".psm")) continue;
            // A source drawing and its compiled symbol in the same directory are one
            // candidate. Different directories may contain different revisions.
            var key = file[..^ext.Length];
            if (ext == ".dra") files[key] = file;
            else files.TryAdd(key, file);
        }
        var items = files.Values.Select(file =>
        {
            token.ThrowIfCancellationRequested();
            var name = Path.GetFileNameWithoutExtension(file);
            return new LibraryItem(file, name, Path.GetExtension(file)[1..].ToUpperInvariant(), name,
                new() { ["相对路径"] = Path.GetRelativePath(folder, file) }, []);
        }).OrderBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(x => x.File, StringComparer.OrdinalIgnoreCase).ToArray();
        return new(items);
    }
}
