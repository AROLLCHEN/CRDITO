using System.IO;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Lcsc2Ad.App;

internal enum StepMaterialRole
{
    PackageBody,
    Metal
}

internal sealed record StepMaterialMesh(MeshGeometry3D Mesh, Color SourceColor, StepMaterialRole Role);

internal sealed record StepMaterialModel(
    IReadOnlyList<StepMaterialMesh> Parts,
    Rect3D Bounds,
    int VertexCount,
    int TriangleCount,
    string MeshSourceLabel);

/// <summary>
/// Preserves XCAF face colors from the STEP document. Uncolored documents use
/// solid identity and classify only the largest solid as the package body.
/// </summary>
internal static class StepMaterialMeshImporter
{
    private static readonly Color BodyColor = Color.FromRgb(45, 48, 54);
    private static readonly Color MetalColor = Color.FromRgb(214, 219, 228);

    public static StepMaterialModel Import(string path, string? contentHash = null)
    {
        var loaded = StepMeshCache.LoadOrCreate(path, ParallelStepMeshReader.Read, contentHash);
        if (loaded.Meshes.Count == 0)
        {
            throw new InvalidDataException("STEP 文件没有有效的三角网格。");
        }

        var coloredValues = loaded.Meshes
            .Where(mesh => mesh.SourceColor.HasValue)
            .Select(mesh => mesh.SourceColor!.Value)
            .Distinct()
            .ToArray();
        var trustSourceColors = coloredValues.Length >= 2;
        var largestUncolored = loaded.Meshes
            .Where(mesh => !mesh.SourceColor.HasValue || !trustSourceColors)
            .OrderByDescending(mesh => BoundingVolume(mesh.Mesh.Bounds))
            .FirstOrDefault();

        var grouped = new Dictionary<MaterialKey, List<MeshGeometry3D>>();
        foreach (var source in loaded.Meshes)
        {
            var key = ResolveMaterial(source, trustSourceColors, ReferenceEquals(source, largestUncolored));
            if (!grouped.TryGetValue(key, out var meshes))
            {
                meshes = [];
                grouped.Add(key, meshes);
            }

            meshes.Add(source.Mesh);
        }

        var parts = grouped
            .Select(pair => new StepMaterialMesh(Combine(pair.Value), pair.Key.Color, pair.Key.Role))
            .ToArray();
        var bounds = Rect3D.Empty;
        var vertexCount = 0;
        var triangleCount = 0;
        foreach (var source in loaded.Meshes)
        {
            bounds.Union(source.Mesh.Bounds);
            vertexCount += source.Mesh.Positions.Count;
            triangleCount += source.Mesh.TriangleIndices.Count / 3;
        }

        foreach (var part in parts)
        {
            if (part.Mesh.CanFreeze)
            {
                part.Mesh.Freeze();
            }
        }

        return new StepMaterialModel(
            parts,
            bounds,
            vertexCount,
            triangleCount,
            loaded.FromCache ? "彩色网格缓存" : "OCCT/XCAF 并行三角化");
    }

    private static MaterialKey ResolveMaterial(
        StepSourceMesh source,
        bool trustSourceColors,
        bool isLargestUncolored)
    {
        if (trustSourceColors && source.SourceColor is { } sourceColor)
        {
            return new MaterialKey(sourceColor, IsMetalColor(sourceColor)
                ? StepMaterialRole.Metal
                : StepMaterialRole.PackageBody);
        }

        return isLargestUncolored
            ? new MaterialKey(BodyColor, StepMaterialRole.PackageBody)
            : new MaterialKey(MetalColor, StepMaterialRole.Metal);
    }

    private static bool IsMetalColor(Color color)
    {
        var luminance = (0.2126 * color.R + 0.7152 * color.G + 0.0722 * color.B) / 255d;
        return luminance >= 0.58;
    }

    private static double BoundingVolume(Rect3D bounds)
    {
        return bounds.IsEmpty ? 0 : bounds.SizeX * bounds.SizeY * bounds.SizeZ;
    }

    private static MeshGeometry3D Combine(IReadOnlyList<MeshGeometry3D> meshes)
    {
        var positions = new Point3DCollection();
        var normals = new Vector3DCollection();
        var textureCoordinates = new PointCollection();
        var triangleIndices = new Int32Collection();
        foreach (var source in meshes)
        {
            var offset = positions.Count;
            foreach (var position in source.Positions)
            {
                positions.Add(position);
            }

            foreach (var normal in source.Normals)
            {
                normals.Add(normal);
            }

            foreach (var textureCoordinate in source.TextureCoordinates)
            {
                textureCoordinates.Add(textureCoordinate);
            }

            foreach (var index in source.TriangleIndices)
            {
                triangleIndices.Add(offset + index);
            }
        }

        return new MeshGeometry3D
        {
            Positions = positions,
            Normals = normals,
            TextureCoordinates = textureCoordinates,
            TriangleIndices = triangleIndices
        };
    }

    private readonly record struct MaterialKey(Color Color, StepMaterialRole Role);
}
