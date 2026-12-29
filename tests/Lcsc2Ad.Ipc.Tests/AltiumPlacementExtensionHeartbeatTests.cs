using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.Ipc.Tests;

public sealed class AltiumPlacementExtensionHeartbeatTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Lcsc2Ad.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public void ProjectLibraryUsesOnlyTheActiveDirectoryAndNeverGuessesBetweenLibraries()
    {
        var folder = Directory.CreateDirectory(Path.Combine(_root, "工程 A")).FullName;
        var project = Path.Combine(folder, "主板.PrjPcb");
        File.WriteAllText(project, "");
        File.WriteAllText(Path.Combine(_root, "LCSC2AD.PcbLib"), "");
        Assert.Null(AltiumPlacementExtensionHeartbeat.ProjectFootprintLibrary(project));
        var custom = Path.Combine(folder, "封装.pcblib");
        File.WriteAllText(custom, "");
        Assert.Equal(custom, AltiumPlacementExtensionHeartbeat.ProjectFootprintLibrary(project));
        File.WriteAllText(Path.Combine(folder, "More.PcbLib"), "");
        Assert.Null(AltiumPlacementExtensionHeartbeat.ProjectFootprintLibrary(project));
        var unified = Path.Combine(folder, "LCSC2AD.PcbLib");
        File.WriteAllText(unified, "");
        Assert.Equal(unified, AltiumPlacementExtensionHeartbeat.ProjectFootprintLibrary(project));
        Assert.Null(AltiumPlacementExtensionHeartbeat.ProjectFootprintLibrary(null));
    }

    [Fact]
    public void CompactTargetRequiresFreshExplicitSupport()
    {
        var paths = new AppDataPaths(_root);
        var file = AltiumPlacementExtensionHeartbeat.GetPath(paths);
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var header = $"PID\t1234\nHEARTBEAT_UTC\t{DateTimeOffset.UtcNow:O}\n";
        File.WriteAllText(file, header);
        Assert.Equal(0, AltiumPlacementExtensionHeartbeat.CompactPlacementTarget(paths));
        File.AppendAllText(file, "COMPACT_CANVAS\t1\n");
        Assert.Equal(1234, AltiumPlacementExtensionHeartbeat.CompactPlacementTarget(paths));
        File.WriteAllText(file, $"PID\t1234\nHEARTBEAT_UTC\t{DateTimeOffset.UtcNow.AddMinutes(-1):O}\nCOMPACT_CANVAS\t1");
        Assert.Equal(0, AltiumPlacementExtensionHeartbeat.CompactPlacementTarget(paths));
    }

    [Fact]
    public void IsReady_RequiresLiveHeartbeatForRunningAdProcess()
    {
        var paths = new AppDataPaths(_root);
        paths.EnsureCreated();
        var now = new DateTimeOffset(2026, 8, 4, 2, 0, 0, TimeSpan.Zero);
        Directory.CreateDirectory(Path.GetDirectoryName(AltiumPlacementExtensionHeartbeat.GetPath(paths))!);
        File.WriteAllText(
            AltiumPlacementExtensionHeartbeat.GetPath(paths),
            "PID\t1234\nHEARTBEAT_UTC\t2026-08-04T01:59:56.0000000+00:00\n");

        Assert.True(AltiumPlacementExtensionHeartbeat.IsReady(
            paths,
            [1234],
            now,
            TimeSpan.FromSeconds(10)));
        Assert.False(AltiumPlacementExtensionHeartbeat.IsReady(
            paths,
            [5678],
            now,
            TimeSpan.FromSeconds(10)));
        Assert.False(AltiumPlacementExtensionHeartbeat.IsReady(
            paths,
            [1234],
            now.AddSeconds(20),
            TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public void ReadyCheck_IgnoresDuplicateAndStaleRecordsAndNonAdProcesses()
    {
        var paths = new AppDataPaths(_root);
        var file = AltiumPlacementExtensionHeartbeat.GetPath(paths);
        Assert.False(AltiumPlacementExtensionHeartbeat.IsReadyForRunningAltium(paths));
        Directory.CreateDirectory(Path.GetDirectoryName(file)!);
        var now = DateTimeOffset.UtcNow;
        var record = $"PID\t{Environment.ProcessId}\nHEARTBEAT_UTC\t{now:O}\n";
        File.WriteAllText(file, record);
        Assert.False(AltiumPlacementExtensionHeartbeat.IsReadyForRunningAltium(paths));
        File.AppendAllText(file, record);
        Assert.False(AltiumPlacementExtensionHeartbeat.IsReady(paths, [Environment.ProcessId], now, TimeSpan.FromSeconds(10)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
