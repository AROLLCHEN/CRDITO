using System.Text.Encodings.Web;
using System.Text.Json;
using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Preview;
using Lcsc2Ad.Providers.Models;

var repositoryRoot = FindRepositoryRoot();
var enqueueMissing = args.Contains("--enqueue-missing", StringComparer.OrdinalIgnoreCase);
var enqueueIdIndex = Array.FindIndex(args, argument =>
    string.Equals(argument, "--enqueue-id", StringComparison.OrdinalIgnoreCase));
var enqueueId = enqueueIdIndex >= 0 && enqueueIdIndex + 1 < args.Length
    ? args[enqueueIdIndex + 1]
    : null;
var libraryRoot = @"D:\AD_Libraries\LCSC";
var options = new JsonSerializerOptions(JsonSerializerDefaults.Web)
{
    WriteIndented = true,
    Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
};

foreach (var component in MockComponentFactory.CreateAll())
{
    if (enqueueId is not null && !string.Equals(component.SourcePartId, enqueueId, StringComparison.Ordinal))
    {
        continue;
    }

    var validation = ModelValidator.Validate(component);
    if (!validation.CanImport)
    {
        throw new InvalidOperationException($"{component.SourcePartId} 校验失败，不能生成 Golden 文件。");
    }

    if (enqueueMissing)
    {
        Directory.CreateDirectory(libraryRoot);
        var version = component.ContentHash[..8];
        if (Directory.EnumerateDirectories(libraryRoot, $"*_{version}", SearchOption.TopDirectoryOnly).Any())
        {
            Console.WriteLine($"Skipped published {component.SourcePartId}");
            continue;
        }

        var pending = await new AtomicJobWriter(new AppDataPaths(), libraryRoot).CreatePendingAsync(component);
        Console.WriteLine($"Enqueued {component.SourcePartId}: {pending}");
        continue;
    }

    var target = Path.Combine(repositoryRoot, "samples", "golden", MockGoldenNaming.GetSlug(component));
    Directory.CreateDirectory(target);
    await File.WriteAllTextAsync(
        Path.Combine(target, "manifest.json"),
        JsonSerializer.Serialize(MockGoldenManifest.FromComponent(component), options));
    await File.WriteAllTextAsync(
        Path.Combine(target, "component.json"),
        JsonSerializer.Serialize(component, options));
    await File.WriteAllTextAsync(
        Path.Combine(target, "preview-symbol.svg"),
        SvgPreviewRenderer.RenderSymbol(component));
    await File.WriteAllTextAsync(
        Path.Combine(target, "preview-footprint.svg"),
        SvgPreviewRenderer.RenderFootprint(component));
    Console.WriteLine($"Generated {MockGoldenNaming.GetSlug(component)}");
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
