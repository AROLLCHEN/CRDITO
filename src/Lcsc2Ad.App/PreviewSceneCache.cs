using System.IO;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

// Only cache immutable CPU buffers. GL resources always belong to their host.
internal sealed class PreviewSceneCache
{
    private const long MaxBytes = 64L * 1024 * 1024;
    private readonly LinkedList<(Key Key, string Hash, Prepared Value)> _recent = new();
    private long _bytes;
    private readonly record struct Key(string File, long Length, long Modified, ThreeDModelPlacement? Placement);
    internal sealed record Prepared(OpenGlPreviewScene Scene, int Materials, string Source)
    {
        public long Bytes => 4L * (Scene.Vertices.LongLength + Scene.Indices.LongLength);
    }

    // The UI may take a ready mesh, but must never wait for another model's triangulation.
    public Prepared? TryGetReady(FileInfo file, ThreeDModelPlacement? placement)
    {
        if (!Monitor.TryEnter(_recent)) return null;
        try { return Find(new Key(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, placement)); }
        finally { Monitor.Exit(_recent); }
    }

    private Prepared? Find(Key key)
    {
        for (var node = _recent.First; node != null; node = node.Next)
        {
            if (node.Value.Key != key) continue;
            if (node != _recent.First)
            {
                _recent.Remove(node);
                _recent.AddFirst(node);
            }
            return node.Value.Value;
        }
        return null;
    }

    // Serializing cache misses also prevents multiple obsolete selections
    // from competing for all OCCT worker threads during rapid navigation.
    public Prepared Get(string path, ThreeDModelPlacement? placement, CancellationToken token)
    {
        lock (_recent)
        {
            token.ThrowIfCancellationRequested();
            var file = new FileInfo(path);
            var key = new Key(file.FullName, file.Length, file.LastWriteTimeUtc.Ticks, placement);
            if (Find(key) is { } ready) return ready;
            // Different part numbers frequently store the very same STEP under
            // different paths. Reuse buffers only for identical placements.
            var hash = StepMeshCache.ContentHash(path);
            token.ThrowIfCancellationRequested();
            for (var node = _recent.First; node != null; node = node.Next)
            {
                if (node.Value.Hash != hash || node.Value.Key.Placement != placement) continue;
                var hit = node.Value.Value;
                _recent.Remove(node);
                _recent.AddFirst((key, hash, hit));
                return hit;
            }
            var temp = Path.Combine(Path.GetTempPath(),"crdito-preview-"+Guid.NewGuid().ToString("N")+".step");
            StepMaterialModel model;
            try
            {
                var state=DirectLibraryExporter.PrepareStepAsync(path,temp,token).GetAwaiter().GetResult();
                token.ThrowIfCancellationRequested();
                // Mesh keys describe the bytes OCCT actually sees. Never load a
                // previously cached marked mesh for an unmarked preview.
                model=StepMaterialMeshImporter.Import(temp,state=="removed"?StepMeshCache.ContentHash(temp):hash);
            }
            finally { File.Delete(temp); }
            token.ThrowIfCancellationRequested();
            var result = new Prepared(OpenGlPreviewScene.Create(model, placement), model.Parts.Count, model.MeshSourceLabel);
            if (result.Bytes > MaxBytes) return result;
            while (_recent.Count >= 12 || _bytes + result.Bytes > MaxBytes)
            {
                _bytes -= _recent.Last!.Value.Value.Bytes;
                _recent.RemoveLast();
            }
            _recent.AddFirst((key, hash, result));
            _bytes += result.Bytes;
            return result;
        }
    }
}
