namespace Lcsc2Ad.Providers.Models;

// Capture owns the interactive placement. Allegro jobs share an output folder,
// padstacks and sometimes a license, so only the latter are serialized.
public sealed class CapturePatternQueue
{
    private readonly SemaphoreSlim _compiler = new(1);
    private readonly Dictionary<string, (string Recipe, Task<CapturePatternResult> Work)> _pending =
        new(StringComparer.OrdinalIgnoreCase);

    public string? PendingRecipe(string stem)
    {
        lock (_pending)
            return _pending.TryGetValue(Path.GetFullPath(stem), out var item) ? item.Recipe : null;
    }

    public Task<CapturePatternResult> Enqueue(string stem, string recipe, Func<Task<CapturePatternResult>> build,
        Task? modelReady = null)
    {
        stem = Path.GetFullPath(stem);
        lock (_pending)
        {
            if (_pending.TryGetValue(stem, out var current))
            {
                if (current.Recipe != recipe) throw new IOException($"同名封装正在生成：{Path.GetFileName(stem)}。");
                return current.Work;
            }
            var work = Task.Run(async () =>
            {
                try
                {
                    // A slow download must not hold the compiler away from other parts.
                    if (modelReady != null) await modelReady.ConfigureAwait(false);
                    await _compiler.WaitAsync().ConfigureAwait(false);
                    try { return await build().ConfigureAwait(false); }
                    finally { _compiler.Release(); }
                }
                finally { lock (_pending) _pending.Remove(stem); }
            });
            _pending.Add(stem, (recipe, work));
            return work;
        }
    }
}

public sealed record CapturePatternResult(string[] Files, string[] Warnings, bool Complete, string? ModelHash);
