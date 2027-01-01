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
        const string stack = "crditoStack(\"";
        const string shape = "crditoShape(\"";
        foreach (var file in scripts)
        {
            // The pattern name includes a digest of the resolved SKILL body,
            // STEP data and transform; the scratch folder is not part of it.
            var name = Path.GetFileNameWithoutExtension(file);
            result[name + ".dra"] = result[name + ".psm"] = name;
            foreach (var line in File.ReadLines(file).Select(l => l.TrimStart()))
            {
                var prefix = line.StartsWith(shape, StringComparison.Ordinal) ? shape : stack;
                if (!line.StartsWith(prefix, StringComparison.Ordinal)) continue;
                var end = line.IndexOf('"', prefix.Length);
                if (end <= prefix.Length) throw new InvalidDataException("焊盘定义不完整。");
                var pad = line[prefix.Length..end] + (prefix == shape ? ".ssm" : ".pad");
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
        return new FileInfo(target) is { Exists:true, Length:>0 } && new FileInfo(path) is { Exists: true, Length: 32 }
            && Digest(target).SequenceEqual(File.ReadAllBytes(path));
    }

    internal bool CanUpgrade(string stem, string? flatRecipe) => flatRecipe != null &&
        Matches(stem + ".dra", flatRecipe) && Matches(stem + ".psm", flatRecipe);

    // The OLB references this exact name. Upgrade only an intact generated
    // pair, with the PSM published last. Keep manual libraries and edits intact.
    internal void UpgradePair(string stem, string flatRecipe, string build, string recipe)
    {
        if (!CanUpgrade(stem, flatRecipe)) throw new IOException("封装已被修改，未替换。");
        var nonce = Guid.NewGuid().ToString("N");
        var files = new[] { stem + ".dra", stem + ".psm" };
        var replaced = new Stack<string>();
        try
        {
            foreach (var file in files)
                File.Copy(Path.Combine(build, Path.GetFileName(file)), file + nonce + ".tmp");
            foreach (var file in files)
            {
                if (!Matches(file, flatRecipe)) throw new IOException($"封装已变化：{file}");
                File.Replace(file + nonce + ".tmp", file, file + nonce + ".old");
                replaced.Push(file);
            }
            foreach (var file in files)
                Remember(file, recipe, Path.Combine(build, Path.GetFileName(file)));
        }
        catch
        {
            foreach (var file in replaced) File.Move(file + nonce + ".old", file, true);
            throw;
        }
        finally
        {
            foreach (var file in files) File.Delete(file + nonce + ".tmp");
        }
        foreach (var file in files) File.Delete(file + nonce + ".old");
    }

    public void Remember(string target, string recipe, string source)
    {
        try
        {
            Directory.CreateDirectory(cache);
            var path=Record(target,recipe);
            var pending=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllBytes(pending,Digest(source));
                File.Move(pending,path,true);
            }
            finally { File.Delete(pending); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Without a receipt the next export falls back to byte comparison.
        }
    }
}
