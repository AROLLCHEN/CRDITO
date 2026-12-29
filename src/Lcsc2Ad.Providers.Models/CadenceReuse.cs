using System.Security.Cryptography;
using System.Text;

namespace Lcsc2Ad.Providers.Models;

// Allegro rewrites timestamps even when the SKILL instructions are identical.
// Bind the recipe to the exact file we published, never trust a filename alone.
internal sealed class CadenceReuse(string cache)
{
    public static CadenceReuse Local() => new(Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CRDITO", "CadencePatterns"));

    public static Dictionary<string, string> Recipes(string[] scripts)
    {
        var result = new Dictionary<string,string>(StringComparer.OrdinalIgnoreCase);
        const string prefix = "seex_padstack(\"";
        foreach (var file in scripts)
        {
            // The pattern name includes a digest of the resolved SKILL body,
            // STEP data and transform; the scratch folder is not part of it.
            var name = Path.GetFileNameWithoutExtension(file);
            result[name + ".dra"] = result[name + ".psm"] = name;
            foreach (var line in File.ReadLines(file).Select(l => l.TrimStart()))
            {
                if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var end = line.IndexOf('"', prefix.Length);
                if (end <= prefix.Length) throw new InvalidDataException("焊盘定义不完整。");
                var pad = line[prefix.Length..end] + ".pad";
                if (Path.GetFileName(pad) != pad || result.TryGetValue(pad, out var old) && old != line)
                    throw new InvalidDataException($"焊盘定义冲突：{pad}");
                result[pad] = line;
            }
        }
        return result;
    }

    private string Record(string target, string recipe)
    {
        var key = Path.GetFullPath(target).ToUpperInvariant() + "\n" + recipe;
        return Path.Combine(cache, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))));
    }

    private static byte[] Digest(string file)
    {
        using var stream = File.OpenRead(file);
        return SHA256.HashData(stream);
    }

    public bool Matches(string target, string recipe)
    {
        var path = Record(target, recipe);
        return File.Exists(target) && new FileInfo(path) is { Exists: true, Length: 32 }
            && Digest(target).SequenceEqual(File.ReadAllBytes(path));
    }

    public void Remember(string target, string recipe, string source)
    {
        try
        {
            Directory.CreateDirectory(cache);
            File.WriteAllBytes(Record(target, recipe), Digest(source));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Without a receipt the next export falls back to byte comparison.
        }
    }
}
