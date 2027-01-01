using System.Text;
using System.Text.RegularExpressions;

namespace Lcsc2Ad.Providers.Models;

/// <summary>Remove a named EDA decoration or a verified surface badge.
/// Unrecognised assemblies and ambiguous topology stay intact.</summary>
internal static partial class StepDecoration
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking;
    [GeneratedRegex(@"^\s*#(\d+)\s*=\s*(.*)$", Options | RegexOptions.Singleline)]
    private static partial Regex Entity();
    [GeneratedRegex(@"^MANIFOLD_SOLID_BREP\s*\(\s*'(?:EASYEDA|JLCEDA|LCEDA|JLCPCB|JLC)[ _-]*LOGO'\s*,\s*#(\d+)\s*\)\s*$", Options)]
    private static partial Regex Logo();
    [GeneratedRegex(@"^ADVANCED_BREP_SHAPE_REPRESENTATION\s*\(\s*'[^']*'\s*,\s*\(([\s,#0-9]+)\)\s*,\s*#\d+\s*\)\s*$", Options)]
    private static partial Regex Assembly();
    [GeneratedRegex(@"#(\d+)", Options)]
    private static partial Regex Reference();

    internal static async Task<string> CopyAsync(string input, string output, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        var source = new FileInfo(input);
        if (source.Length > 32 * 1024 * 1024)
        {
            await using var read = source.OpenRead();
            await using var write = new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true);
            await read.CopyToAsync(write,token).ConfigureAwait(false);
            return "kept";
        }
        var bytes = await File.ReadAllBytesAsync(input,token).ConfigureAwait(false);
        var status = "kept";
        if (bytes.AsSpan().IndexOf("ISO-10303-21;"u8) < 0 || bytes.AsSpan().IndexOf("END-ISO-10303-21;"u8) < 0)
            status = "unreadable";
        else
        {
            // Latin-1 here is a reversible byte mapping. Never normalise a STEP
            // file's encoding, line endings, product metadata or local origin.
            var text = Encoding.Latin1.GetString(bytes);
            var clean=text.Contains("LOGO",StringComparison.OrdinalIgnoreCase) ? TryClean(text,token) : null;
            clean ??=new StepSurfaceMark(text,token).Clean();
            if (clean!=null)
            {
                bytes = Encoding.Latin1.GetBytes(clean);
                status = "removed";
            }
            else if (!text.Contains("LOGO",StringComparison.OrdinalIgnoreCase) &&
                text.Contains("EDGE_LOOP",StringComparison.Ordinal)) status="absent";
        }
        token.ThrowIfCancellationRequested();
        await using var destination = new FileStream(output,FileMode.CreateNew,FileAccess.Write,FileShare.None,65536,true);
        await destination.WriteAsync(bytes,token).ConfigureAwait(false);
        return status;
    }

    private sealed record Item(int Start, int Length, string Body, int BodyOffset, string[] Links);

    private static string? TryClean(string source, CancellationToken token)
    {
        var begin = source.IndexOf("DATA;",StringComparison.OrdinalIgnoreCase);
        if (begin < 0) return null;
        begin += 5;
        var end = source.IndexOf("ENDSEC;", begin, StringComparison.OrdinalIgnoreCase);
        if (end < begin || source.IndexOf("DATA;",end,StringComparison.OrdinalIgnoreCase) >= 0 ||
            source.AsSpan(begin,end-begin).Contains("/*",StringComparison.Ordinal)) return null;

        var items = new Dictionary<string,Item>();
        var logos = new HashSet<string>();
        var at = begin;
        while (at < end)
        {
            token.ThrowIfCancellationRequested();
            var stop = source.IndexOf(';',at,end-at);
            if (stop < 0)
            {
                if (source.AsSpan(at,end-at).Trim().IsEmpty) break;
                return null;
            }
            var statement = Entity().Match(source[at..stop]);
            if (!statement.Success) return null;
            var id = statement.Groups[1].Value;
            var body = statement.Groups[2].Value;
            // Skip quoted text entirely when resolving entity references.
            var parts = body.Split('\'');
            if (parts.Length % 2 == 0) return null;
            var links = parts.Where((_,i) => i%2 == 0)
                .SelectMany(s => Reference().Matches(s).Select(m => m.Groups[1].Value)).ToArray();
            if (!items.TryAdd(id,new Item(at,stop-at+1,body,statement.Groups[2].Index,links))) return null;
            if (Logo().IsMatch(body)) logos.Add(id);
            at = stop + 1;
        }
        if (logos.Count == 0 || items.Values.Any(e => e.Links.Any(id => !items.ContainsKey(id)))) return null;
        var users = items.SelectMany(kv => kv.Value.Links.Select(key => (key,owner:kv.Key)))
            .ToLookup(x => x.key,x => x.owner);
        var replacements = new Dictionary<string,string>();
        foreach (var id in logos)
        {
            var logo = items[id];
            if (logo.Links.Length != 1 || users[id].Count() != 1 ||
                !items[logo.Links[0]].Body.StartsWith("CLOSED_SHELL",StringComparison.OrdinalIgnoreCase) ||
                users[logo.Links[0]].Count() != 1) return null;
            var parentId = users[id].Single();
            var owner = items[parentId];
            var group = Assembly().Match(owner.Body).Groups[1];
            if (!group.Success) return null;
            var names = group.Value.Split(',',StringSplitOptions.TrimEntries);
            if (!names.Contains("#" + id) || names.Any(n => n.Length < 2 || n[0] != '#' || !items.ContainsKey(n[1..])))
                return null;
            var remaining = names.Where(n => !logos.Contains(n[1..])).ToArray();
            if (!remaining.Any(n => items[n[1..]].Body.StartsWith("MANIFOLD_SOLID_BREP",StringComparison.OrdinalIgnoreCase)))
                return null;
            var offset = owner.Start + owner.BodyOffset + group.Index;
            replacements[parentId] = source[owner.Start..offset] + string.Join(',',remaining) +
                source[(offset + group.Length)..(owner.Start + owner.Length)];
        }

        // Remove only dependencies exclusively reachable from a removed solid.
        // Other solids, shared curves, styles and placements keep their IDs.
        var drop = new HashSet<string>(logos);
        var pending = new Queue<string>(logos);
        while (pending.TryDequeue(out var parent))
            foreach (var dep in items[parent].Links)
                if (!drop.Contains(dep) && users[dep].All(drop.Contains))
                {
                    drop.Add(dep);
                    pending.Enqueue(dep);
                }
        if (replacements.Keys.Any(drop.Contains)) return null;
        var result = new StringBuilder(source.Length).Append(source.AsSpan(0,begin));
        foreach (var (id,item) in items)
        {
            if (drop.Contains(id)) continue;
            if (replacements.TryGetValue(id,out var changed)) result.Append(changed);
            else
            {
                if (item.Links.Any(drop.Contains)) return null;
                result.Append(source.AsSpan(item.Start,item.Length));
            }
        }
        return result.Append(source.AsSpan(at)).ToString();
    }
}
