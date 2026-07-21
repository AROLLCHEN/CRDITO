using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using Lcsc2Ad.App;

if (args.Length != 1)
{
    Console.Error.WriteLine("用法: Lcsc2Ad.StepBenchmark <STEP 文件>");
    return 2;
}

var stepPath = Path.GetFullPath(args[0]);
if (!File.Exists(stepPath))
{
    Console.Error.WriteLine($"STEP 文件不存在: {stepPath}");
    return 2;
}

var repositoryRoot = FindRepositoryRoot();
var runId = DateTimeOffset.UtcNow.ToString("yyyyMMddHHmmssfff");
var benchmarkRoot = Path.Combine(repositoryRoot, "artifacts", "benchmark", runId);
var meshCacheRoot = Path.Combine(benchmarkRoot, "cache");
Directory.CreateDirectory(meshCacheRoot);
Environment.SetEnvironmentVariable("LCSC2AD_MESH_CACHE_ROOT", meshCacheRoot);

Console.WriteLine("[1/3] 首次并行三角化");
var cold = Measure(stepPath);
if (!string.Equals(cold.Model.MeshSourceLabel, "OCCT/XCAF 并行三角化", StringComparison.Ordinal))
{
    throw new InvalidDataException($"首次加载来源异常: {cold.Model.MeshSourceLabel}");
}

Console.WriteLine("[2/3] 相同 STEP 网格缓存读取");
var warm = Measure(stepPath);
if (!string.Equals(warm.Model.MeshSourceLabel, "彩色网格缓存", StringComparison.Ordinal))
{
    throw new InvalidDataException($"第二次加载没有命中缓存: {warm.Model.MeshSourceLabel}");
}

if (!GeometryMatches(cold.Model, warm.Model))
{
    throw new InvalidDataException("并行三角化结果与缓存回读结果的几何统计不一致。");
}

var cachePath = Directory.EnumerateFiles(meshCacheRoot, "*.meshbin").Single();
await File.WriteAllBytesAsync(cachePath, [0x4C, 0x43, 0x53, 0x43, 0x32, 0x41, 0x44]);
Console.WriteLine("[3/3] 损坏缓存自动丢弃并重新三角化");
var recovery = Measure(stepPath);
if (!string.Equals(recovery.Model.MeshSourceLabel, "OCCT/XCAF 并行三角化", StringComparison.Ordinal) ||
    !GeometryMatches(cold.Model, recovery.Model))
{
    throw new InvalidDataException("损坏缓存后的自动恢复结果不正确。");
}

var snapshotPath = await StepSnapshotRenderer.RenderBottomAsync(
    cold.Model,
    Path.Combine(benchmarkRoot, "step-preview-bottom.png"));

var result = new
{
    format = "LCSC2AD STEP benchmark v1",
    generatedAtUtc = DateTimeOffset.UtcNow,
    machine = new
    {
        processorCount = Environment.ProcessorCount,
        os = Environment.OSVersion.ToString(),
        framework = Environment.Version.ToString()
    },
    input = new
    {
        path = stepPath,
        length = new FileInfo(stepPath).Length
    },
    geometry = new
    {
        cold.Model.VertexCount,
        cold.Model.TriangleCount,
        materialPartCount = cold.Model.Parts.Count,
        materials = cold.Model.Parts.Select((part, index) => new
        {
            index,
            role = part.Role.ToString(),
            color = $"#{part.SourceColor.A:X2}{part.SourceColor.R:X2}{part.SourceColor.G:X2}{part.SourceColor.B:X2}",
            vertexCount = part.Mesh.Positions.Count,
            triangleCount = part.Mesh.TriangleIndices.Count / 3,
            part.Mesh.Bounds
        }).ToArray(),
        cold.Model.Bounds
    },
    cold = new
    {
        source = cold.Model.MeshSourceLabel,
        elapsedMilliseconds = cold.Elapsed.TotalMilliseconds
    },
    warm = new
    {
        source = warm.Model.MeshSourceLabel,
        elapsedMilliseconds = warm.Elapsed.TotalMilliseconds
    },
    corruptCacheRecovery = new
    {
        source = recovery.Model.MeshSourceLabel,
        elapsedMilliseconds = recovery.Elapsed.TotalMilliseconds,
        geometryMatches = true
    },
    speedup = cold.Elapsed.TotalMilliseconds / Math.Max(0.001, warm.Elapsed.TotalMilliseconds),
    snapshot = Path.GetFileName(snapshotPath),
    cacheFiles = Directory.EnumerateFiles(meshCacheRoot).Select(path => new
    {
        name = Path.GetFileName(path),
        length = new FileInfo(path).Length
    })
};

var resultPath = Path.Combine(benchmarkRoot, "step-triangulation.json");
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};
await File.WriteAllTextAsync(resultPath, JsonSerializer.Serialize(result, options));

Console.WriteLine($"首次: {cold.Elapsed.TotalMilliseconds:N1} ms");
Console.WriteLine($"缓存: {warm.Elapsed.TotalMilliseconds:N1} ms");
Console.WriteLine($"加速: {result.speedup:N1}x");
Console.WriteLine($"损坏缓存恢复: {recovery.Elapsed.TotalMilliseconds:N1} ms");
Console.WriteLine($"顶点/三角面: {cold.Model.VertexCount:N0}/{cold.Model.TriangleCount:N0}");
Console.WriteLine($"底视图快照: {snapshotPath}");
Console.WriteLine($"结果: {resultPath}");
return 0;

static (StepMaterialModel Model, TimeSpan Elapsed) Measure(string stepPath)
{
    var started = Stopwatch.GetTimestamp();
    var model = StepMaterialMeshImporter.Import(stepPath);
    return (model, Stopwatch.GetElapsedTime(started));
}

static bool GeometryMatches(StepMaterialModel left, StepMaterialModel right)
{
    return left.VertexCount == right.VertexCount &&
           left.TriangleCount == right.TriangleCount &&
           left.Bounds == right.Bounds &&
           left.Parts.Count == right.Parts.Count &&
           left.Parts.Zip(right.Parts).All(pair =>
               pair.First.Role == pair.Second.Role &&
               pair.First.SourceColor == pair.Second.SourceColor &&
               pair.First.Mesh.Positions.Count == pair.Second.Mesh.Positions.Count &&
               pair.First.Mesh.TriangleIndices.Count == pair.Second.Mesh.TriangleIndices.Count &&
               pair.First.Mesh.Bounds == pair.Second.Mesh.Bounds);
}

static string FindRepositoryRoot()
{
    var directory = new DirectoryInfo(AppContext.BaseDirectory);
    while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "LCSC2AD.slnx")))
    {
        directory = directory.Parent;
    }

    return directory?.FullName ?? throw new DirectoryNotFoundException("找不到解决方案根目录。");
}
