namespace Lcsc2Ad.Providers.Models;

public static class LibraryAudit
{
    public static (string[] Missing, string[] Extra) Pins(LibraryItem symbol, LandPattern board)
    {
        var pins = symbol.Pins.Select(p=>p.Number.Trim()).Where(x=>x.Length>0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var pads = board.Pads.Select(p=>p.Number.Trim()).Where(x=>x.Length>0).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (pins.Except(pads,pins.Comparer).Order().ToArray(), pads.Except(pins,pins.Comparer).Order().ToArray());
    }

    // Candidates only. This does not establish PCB or electrical equivalence.
    public static string[] PadDescription(LandPattern board) => board.Pads.Select(p =>
        FormattableString.Invariant($"{p.Number}  {p.X:0.####}, {p.Y:0.####}  ·  {p.Width:0.####} × {p.Height:0.####}  ·  {p.Rotation:0.###}°  ·  {p.Shape}  {p.Layer}  Ø{p.Hole:0.####}  {p.Stack}"))
        .Order(StringComparer.Ordinal).ToArray();

    public static IEnumerable<string> Scan(string directory, CancellationToken token)
    {
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true, IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System
        };
        foreach (var path in Directory.EnumerateFiles(directory,"*",options))
        {
            token.ThrowIfCancellationRequested();
            if (Path.GetExtension(path).ToLowerInvariant() is ".olb" or ".pcblib" or ".schlib" or ".dra" or ".psm")
                yield return path;
        }
    }

    public static (string[] Libraries, string[] FootprintFolders) ScanDirectories(
        IEnumerable<string> directories, CancellationToken token)
    {
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var folders = new List<string>();
        foreach (var root in directories.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            token.ThrowIfCancellationRequested();
            var hasPatterns = false;
            foreach (var path in Scan(root, token))
            {
                if (Path.GetExtension(path).ToLowerInvariant() is ".dra" or ".psm") hasPatterns = true;
                else files.Add(path);
            }
            if (hasPatterns) folders.Add(root);
        }
        return (files.ToArray(), folders.ToArray());
    }

    public static string CsvRow(params string?[] fields)
    {
        static string Escape(string? value)
        {
            var text = value ?? "";
            if (text.TrimStart().FirstOrDefault() is '=' or '+' or '-' or '@') text = "'" + text;
            return '"' + text.Replace("\"","\"\"") + '"';
        }
        return string.Join(",", fields.Select(Escape));
    }
}
