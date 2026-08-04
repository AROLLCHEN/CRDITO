using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.Ipc.Tests;

public sealed class AltiumPlacementExtensionHeartbeatTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Lcsc2Ad.Tests", Guid.NewGuid().ToString("N"));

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

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
