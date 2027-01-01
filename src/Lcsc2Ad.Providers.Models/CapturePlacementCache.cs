using System.Security.Cryptography;
using System.Text;
using System.Xml.Linq;

namespace Lcsc2Ad.Providers.Models;

// A library digest is a fast path, not the identity of a symbol. The digest of
// the native package also covers units, pins, properties and the PCB link.
public static class CapturePlacementCache
{
    // Two placements can finish the same shared job simultaneously. Windows
    // does not permit competing renames or replacement during ReadAllLines.
    private static readonly object ReceiptIo = new();

    public static string Digest(string file)
    {
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    internal static string Fingerprint(XElement package)
    {
        var copy = new XElement(package);
        copy.Element("Defn")?.Attribute("timestamp")?.Remove();
        copy.Element("Defn")?.Attribute("timezone")?.Remove();
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(copy.ToString(SaveOptions.DisableFormatting))));
    }

    public static async Task SaveAsync(string index, string libraryHash, XElement package,
        string[] files, CancellationToken token)
    {
        var pattern = package.Element("Defn")!.Attribute("pcbFootprint")!.Value;
        var lines = new[] { CaptureLibrary.Name(package), $"{libraryHash}:{Fingerprint(package)}:{files.Length}", pattern }
            .Concat(files.Select(file => Digest(file) + "\t" + Path.GetFileName(file)));
        await WriteAsync(index, lines, token);
    }

    private static async Task WriteAsync(string index, IEnumerable<string> lines, CancellationToken token)
    {
        var pending = index + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllLinesAsync(pending, lines, token);
            token.ThrowIfCancellationRequested();
            lock (ReceiptIo) File.Move(pending, index, true);
        }
        finally { File.Delete(pending); }
    }

    public static async Task<(string Library, string Symbol, string Pattern)?> TryReadAsync(string index,
        string destination, bool manual, Func<string,string> target, Func<string,Task<XDocument>> read,
        CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string[] lines;
        lock (ReceiptIo)
        {
            if (!File.Exists(index)) return null;
            lines = File.ReadAllLines(index);
        }
        if (lines.Length < 4 || string.IsNullOrWhiteSpace(lines[0]) || lines[0] != Path.GetFileName(lines[0]) ||
            lines[0].IndexOfAny(Path.GetInvalidFileNameChars()) >= 0) return null;
        try { CaptureFootprints.ValidateName(lines[2]); }
        catch (ArgumentException) { return null; }
        var stamp = lines[1].Split(':');
        if (stamp.Length != 1 && (stamp.Length != 3 || stamp[2] != (lines.Length-3).ToString())) return null;
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var line in lines.Skip(3))
        {
            token.ThrowIfCancellationRequested();
            if (line.Split('\t') is not [var hash, var file] || file != Path.GetFileName(file) ||
                file.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || !names.Add(file)) return null;
            var path = Path.Combine(destination, file);
            if (new FileInfo(path) is not { Exists:true, Length:>0 } || Digest(path) != hash) return null;
        }
        if (!names.Contains(lines[2]+".psm") || (!(manual && names.Count == 1) &&
            (!names.Contains(lines[2]+".dra") || !names.Any(f => f.EndsWith(".pad",StringComparison.OrdinalIgnoreCase)))))
            return null;
        var library = target(lines[0]);
        if (!File.Exists(library)) return null;
        var current = Digest(library);
        if (current != stamp[0])
        {
            // Legacy receipts contain only a library hash. Revalidate them once
            // through normal generation instead of guessing which part changed.
            if (stamp.Length != 3) return null;
            var doc = await read(library);
            var package = doc.Root!.Elements("Package").SingleOrDefault(p => CaptureLibrary.Name(p) == lines[0]);
            if (package == null || Fingerprint(package) != stamp[1] || Digest(library) != current) return null;
            lines[1] = $"{current}:{stamp[1]}:{stamp[2]}";
            await WriteAsync(index, lines, token);
        }
        return (library, lines[0], lines[2]);
    }
}
