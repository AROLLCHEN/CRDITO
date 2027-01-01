namespace Lcsc2Ad.Persistence;

public sealed record CaptureLibrarySettings(bool Separate = false, string Name = "CRDITO.olb", string? Folder = null)
{
    public static string FileName(string input)
    {
        var name = input.Trim();
        if (name.EndsWith(".olb", StringComparison.OrdinalIgnoreCase)) name = name[..^4].Trim();
        var stem = name.Split('.')[0].TrimEnd().ToUpperInvariant();
        if (string.IsNullOrEmpty(name) || name.EndsWith('.') || name.Length > 240 ||
            name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || name.IndexOfAny(['{','}']) >= 0 ||
            stem is "CON" or "PRN" or "AUX" or "NUL" or "CONIN$" or "CONOUT$" ||
            stem.Length == 4 && stem[3] is >= '1' and <= '9' && (stem.StartsWith("COM") || stem.StartsWith("LPT")))
            throw new ArgumentException("请输入有效的 OLB 文件名，不要包含路径或特殊字符。");
        return name + ".olb";
    }

    public string DirectoryFor(string? design)
    {
        if (Folder != null)
        {
            if (!Path.IsPathFullyQualified(Folder)) throw new ArgumentException("请选择完整的本地库目录。");
            return Path.TrimEndingDirectorySeparator(Path.GetFullPath(Folder));
        }
        if (string.IsNullOrWhiteSpace(design) || !Path.IsPathFullyQualified(design) ||
            !Path.GetExtension(design).Equals(".dsn",StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("请先保存 Capture 工程，或在设置中指定本地库目录。");
        return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(design))!, "LIB");
    }

    public string Target(string? design, string symbol) =>
        Path.Combine(DirectoryFor(design), FileName(Separate ? symbol : Name));
}
