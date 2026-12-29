using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Media3D;

namespace Lcsc2Ad.App;

internal sealed record StepSourceMesh(MeshGeometry3D Mesh, Color? SourceColor);

internal sealed record StepMeshLoadResult(IReadOnlyList<StepSourceMesh> Meshes, bool FromCache);

internal static class StepMeshCache
{
    private const string Magic = "LCSC2AD-STEP-MESH";
    private const int FormatVersion = 2;
    private const string AlgorithmVersion = "parallel-xcaf-r60-a15-continuous-preview-v5";
    private const int MaximumMeshCount = 100_000;
    private const int MaximumVertexCount = 10_000_000;
    private const int MaximumIndexCount = 60_000_000;

    public static StepMeshLoadResult LoadOrCreate(
        string stepPath,
        Func<string, IReadOnlyList<StepSourceMesh>> factory, string? contentHash = null)
    {
        var cachePath = GetCachePath(contentHash ?? ContentHash(stepPath));
        if (File.Exists(cachePath))
        {
            try
            {
                return new StepMeshLoadResult(Read(cachePath), FromCache: true);
            }
            catch (Exception exception) when (exception is IOException or InvalidDataException or EndOfStreamException)
            {
                File.Delete(cachePath);
            }
        }

        var meshes = factory(stepPath);
        WriteAtomically(cachePath, meshes);
        return new StepMeshLoadResult(meshes, FromCache: false);
    }

    internal static string ContentHash(string stepPath)
    {
        using var stream = File.OpenRead(stepPath);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    private static string GetCachePath(string hash)
    {
        var root = Environment.GetEnvironmentVariable("LCSC2AD_MESH_CACHE_ROOT");
        if (string.IsNullOrWhiteSpace(root))
        {
            root = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "LCSC2AD",
                "cache",
                "triangulated");
        }

        root = Path.GetFullPath(root);
        Directory.CreateDirectory(root);
        return Path.Combine(root, $"{hash}-{AlgorithmVersion}.meshbin");
    }

    private static IReadOnlyList<StepSourceMesh> Read(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20, FileOptions.SequentialScan);
        using var reader = new BinaryReader(stream, Encoding.UTF8, leaveOpen: false);
        if (!string.Equals(reader.ReadString(), Magic, StringComparison.Ordinal) || reader.ReadInt32() != FormatVersion)
        {
            throw new InvalidDataException("STEP 网格缓存版本无效。");
        }

        var meshCount = ReadCount(reader, MaximumMeshCount, "分组");
        var meshes = new List<StepSourceMesh>(meshCount);
        var totalVertexCount = 0L;
        var totalIndexCount = 0L;
        for (var meshIndex = 0; meshIndex < meshCount; meshIndex++)
        {
            var hasColor = reader.ReadBoolean();
            Color? color = hasColor
                ? Color.FromArgb(reader.ReadByte(), reader.ReadByte(), reader.ReadByte(), reader.ReadByte())
                : null;
            var positionCount = ReadCount(reader, MaximumVertexCount, "顶点");
            var normalCount = ReadCount(reader, MaximumVertexCount, "法向量");
            var textureCount = ReadCount(reader, MaximumVertexCount, "纹理坐标");
            var indexCount = ReadCount(reader, MaximumIndexCount, "三角索引");
            totalVertexCount += positionCount;
            totalIndexCount += indexCount;
            if (totalVertexCount > MaximumVertexCount || totalIndexCount > MaximumIndexCount ||
                normalCount != positionCount || textureCount != positionCount || indexCount % 3 != 0)
            {
                throw new InvalidDataException("STEP 网格缓存的集合数量不一致。");
            }

            var positions = new Point3DCollection(positionCount);
            for (var index = 0; index < positionCount; index++)
            {
                positions.Add(new Point3D(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble()));
            }

            var normals = new Vector3DCollection(normalCount);
            for (var index = 0; index < normalCount; index++)
            {
                normals.Add(new Vector3D(reader.ReadDouble(), reader.ReadDouble(), reader.ReadDouble()));
            }

            var textureCoordinates = new PointCollection(textureCount);
            for (var index = 0; index < textureCount; index++)
            {
                textureCoordinates.Add(new Point(reader.ReadDouble(), reader.ReadDouble()));
            }

            var triangleIndices = new Int32Collection(indexCount);
            for (var index = 0; index < indexCount; index++)
            {
                var value = reader.ReadInt32();
                if (value < 0 || value >= positionCount)
                {
                    throw new InvalidDataException("STEP 网格缓存包含越界索引。");
                }

                triangleIndices.Add(value);
            }

            meshes.Add(new StepSourceMesh(
                new MeshGeometry3D
                {
                    Positions = positions,
                    Normals = normals,
                    TextureCoordinates = textureCoordinates,
                    TriangleIndices = triangleIndices
                },
                color));
        }

        if (stream.Position != stream.Length)
        {
            throw new InvalidDataException("STEP 网格缓存包含未识别的尾部数据。");
        }

        return meshes;
    }

    private static void WriteAtomically(string path, IReadOnlyList<StepSourceMesh> meshes)
    {
        if (meshes.Count is <= 0 or > MaximumMeshCount)
        {
            throw new InvalidDataException($"STEP 网格分组数量 {meshes.Count} 无效。");
        }

        var temporaryPath = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            using (var stream = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20, FileOptions.SequentialScan))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8, leaveOpen: false))
            {
                writer.Write(Magic);
                writer.Write(FormatVersion);
                writer.Write(meshes.Count);
                foreach (var source in meshes)
                {
                    writer.Write(source.SourceColor.HasValue);
                    if (source.SourceColor is { } color)
                    {
                        writer.Write(color.A);
                        writer.Write(color.R);
                        writer.Write(color.G);
                        writer.Write(color.B);
                    }

                    var mesh = source.Mesh;
                    writer.Write(mesh.Positions.Count);
                    writer.Write(mesh.Normals.Count);
                    writer.Write(mesh.TextureCoordinates.Count);
                    writer.Write(mesh.TriangleIndices.Count);
                    foreach (var point in mesh.Positions)
                    {
                        writer.Write(point.X);
                        writer.Write(point.Y);
                        writer.Write(point.Z);
                    }

                    foreach (var normal in mesh.Normals)
                    {
                        writer.Write(normal.X);
                        writer.Write(normal.Y);
                        writer.Write(normal.Z);
                    }

                    foreach (var textureCoordinate in mesh.TextureCoordinates)
                    {
                        writer.Write(textureCoordinate.X);
                        writer.Write(textureCoordinate.Y);
                    }

                    foreach (var triangleIndex in mesh.TriangleIndices)
                    {
                        writer.Write(triangleIndex);
                    }
                }
            }

            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static int ReadCount(BinaryReader reader, int maximum, string field)
    {
        var count = reader.ReadInt32();
        if (count <= 0 || count > maximum)
        {
            throw new InvalidDataException($"STEP 网格缓存的{field}数量 {count} 无效。");
        }

        return count;
    }
}
