using Lcsc2Ad.Providers.Models;

if (args is not [var id, var directory] || id.Length < 2 || id[0] is not ('C' or 'c') ||
    id.AsSpan(1).ContainsAnyExceptInRange('0', '9') || string.IsNullOrWhiteSpace(directory))
{
    Console.Error.WriteLine("用法  Lcsc2Ad.DirectExport <立创编号> <空输出目录>");
    return 2;
}

try
{
    var output = Directory.CreateDirectory(Path.GetFullPath(directory));
    if (output.EnumerateFileSystemInfos().Any())
        throw new IOException("输出目录已有文件，请指定一个空目录，以免覆盖现有库。");
    using var cancellation = new CancellationTokenSource();
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; cancellation.Cancel(); };
    using var provider = new JlcEdaOnlineProvider(Path.Combine(output.FullName, "cache"));
    var files = await provider.ExportBundleAsync(id.ToUpperInvariant(), output.FullName, cancellation.Token,
        standaloneLibraries: true);
    foreach (var file in files) Console.WriteLine(file);
    return 0;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("已取消导出。");
    return 130;
}
catch (Exception ex)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}
