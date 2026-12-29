using System.Text.Json;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Versioning;

namespace Lcsc2Ad.Ipc.Tests;

public sealed class AtomicJobWriterTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Lcsc2Ad.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task CancelledPlacement_NeverPublishesPendingJob()
    {
        var paths = new AppDataPaths(_root);
        var writer = new AtomicJobWriter(paths);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            writer.CreatePendingAsync(MockComponentFactory.Create0603Resistor(),
                new ImportJobOptions { PlaceSchematicAfterImport = true }, new CancellationToken(true)));
        if (Directory.Exists(paths.JobsPending)) Assert.Empty(Directory.EnumerateDirectories(paths.JobsPending));
        if (Directory.Exists(paths.Temp)) Assert.Empty(Directory.EnumerateDirectories(paths.Temp));
    }

    [Fact]
    public async Task CreatePending_WritesCompleteAtomicJob()
    {
        var paths = new AppDataPaths(_root);
        var writer = new AtomicJobWriter(paths);
        var jobPath = await writer.CreatePendingAsync(MockComponentFactory.Create0603Resistor(), CancellationToken.None);

        Assert.StartsWith(paths.JobsPending, jobPath, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(jobPath, "manifest.json")));
        Assert.True(File.Exists(Path.Combine(jobPath, "component.json")));
        Assert.True(File.Exists(Path.Combine(jobPath, "validation.json")));
        Assert.True(File.Exists(Path.Combine(jobPath, AltiumBridgeSerializer.FileName)));
        Assert.True(File.Exists(Path.Combine(jobPath, "preview-symbol.svg")));
        Assert.True(File.Exists(Path.Combine(jobPath, "preview-footprint.svg")));
        Assert.True(File.Exists(Path.Combine(jobPath, "checksum.json")));
        Assert.Empty(Directory.EnumerateDirectories(paths.Temp));

        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(jobPath, "manifest.json"), CancellationToken.None));
        Assert.Equal("pending", manifest.RootElement.GetProperty("state").GetString());
        Assert.Equal(2, manifest.RootElement.GetProperty("pinCount").GetInt32());
        Assert.Equal(2, manifest.RootElement.GetProperty("padCount").GetInt32());
        Assert.Equal("2.0", manifest.RootElement.GetProperty("schemaVersion").GetString());
        Assert.Equal("createNewVersion", manifest.RootElement.GetProperty("conflictPolicy").GetString());

        var bridgeLines = await File.ReadAllLinesAsync(Path.Combine(jobPath, AltiumBridgeSerializer.FileName));
        Assert.Equal("LCSC2AD_BRIDGE\t2.0", bridgeLines[0]);
        Assert.Contains(bridgeLines, line => line.StartsWith("PIN\t1\t1\t", StringComparison.Ordinal));
        Assert.Contains(bridgeLines, line => line.StartsWith("PAD\t1\t", StringComparison.Ordinal));
        Assert.Contains(bridgeLines, line => line.StartsWith("TARGET\t", StringComparison.Ordinal) && line.EndsWith("\tCreateNewVersion", StringComparison.Ordinal));
        Assert.Contains(bridgeLines, line => line.StartsWith("PARAM\tManufacturer Part Number\tRC0603FR-0710KL", StringComparison.Ordinal));
        Assert.Contains(bridgeLines, line => line.StartsWith("PARAM\tSource Model Hash\t", StringComparison.Ordinal));
    }

    [Fact]
    public async Task BreakingOverwrite_RequiresExplicitApprovalAndRecordsDiff()
    {
        var paths = new AppDataPaths(_root);
        var writer = new AtomicJobWriter(paths);
        var existing = MockComponentFactory.Create0603Resistor();
        var pins = existing.Symbol!.Pins.ToArray();
        pins[0] = pins[0] with { Number = "99" };
        var pads = existing.Footprint!.Pads.ToArray();
        pads[0] = pads[0] with { Number = "99" };
        var changed = existing with
        {
            Symbol = existing.Symbol with { Pins = pins },
            Footprint = existing.Footprint with { Pads = pads }
        };

        var blocked = await Assert.ThrowsAsync<ImportJobPolicyException>(() => writer.CreatePendingAsync(
            changed,
            new ImportJobOptions { ConflictPolicy = ImportConflictPolicy.Overwrite, ExistingComponent = existing }));
        Assert.Equal("E_IMPORT_BREAKING_CHANGE", blocked.Code);

        var jobPath = await writer.CreatePendingAsync(
            changed,
            new ImportJobOptions
            {
                ConflictPolicy = ImportConflictPolicy.Overwrite,
                ExistingComponent = existing,
                BreakingChangeExplicitlyApproved = true
            });
        using var manifest = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(jobPath, "manifest.json")));
        Assert.Equal("overwrite", manifest.RootElement.GetProperty("conflictPolicy").GetString());
        Assert.Contains(
            manifest.RootElement.GetProperty("differences").EnumerateArray(),
            change => change.GetProperty("kind").GetString() == "breakingChange");
    }

    [Fact]
    public async Task IdenticalComponent_CanCreateRepeatedPlacementJobButNotDuplicateImport()
    {
        var paths = new AppDataPaths(_root);
        var writer = new AtomicJobWriter(paths);
        var component = MockComponentFactory.Create0603Resistor();

        var blocked = await Assert.ThrowsAsync<ImportJobPolicyException>(() => writer.CreatePendingAsync(
            component,
            new ImportJobOptions
            {
                ExistingComponent = component,
                ConflictPolicy = ImportConflictPolicy.CreateNewVersion
            }));
        Assert.Equal("IMPORT_IDENTICAL", blocked.Code);

        var placement = await writer.CreatePendingAsync(
            component,
            new ImportJobOptions
            {
                ExistingComponent = component,
                ConflictPolicy = ImportConflictPolicy.CreateNewVersion,
                PlaceSchematicAfterImport = true
            });

        var bridgeLines = await File.ReadAllLinesAsync(Path.Combine(placement, AltiumBridgeSerializer.FileName));
        Assert.Contains("ACTION\tPLACE_SCHEMATIC", bridgeLines);
        var statePath = Path.Combine(paths.PlacementStates, Path.GetFileName(placement) + ".tsv");
        Assert.True(File.Exists(statePath));
        Assert.StartsWith("ACTIVE\t", await File.ReadAllTextAsync(statePath), StringComparison.Ordinal);
    }

    [Fact]
    public async Task IdenticalPlacement_CanReusePublishedLibrariesWithoutPrebuiltFiles()
    {
        var paths = new AppDataPaths(_root);
        var component = MockComponentFactory.Create0603Resistor();

        var placement = await new AtomicJobWriter(paths).CreatePendingAsync(
            component,
            new ImportJobOptions
            {
                ExistingComponent = component,
                ConflictPolicy = ImportConflictPolicy.CreateNewVersion,
                PlaceSchematicAfterImport = true,
                ReusePublishedLibraries = true
            });

        var bridgeLines = await File.ReadAllLinesAsync(Path.Combine(placement, AltiumBridgeSerializer.FileName));
        Assert.Contains("LIBRARY_SOURCE\tPUBLISHED", bridgeLines);
        Assert.False(File.Exists(Path.Combine(placement, "prebuilt.SchLib")));
        Assert.False(File.Exists(Path.Combine(placement, "prebuilt.PcbLib")));
    }

    [Fact]
    public async Task ConcurrentPlacementRequests_CreateExactlyOnePendingJob()
    {
        var paths = new AppDataPaths(_root);
        var component = MockComponentFactory.Create0603Resistor();
        var options = new ImportJobOptions { PlaceSchematicAfterImport = true };
        var writers = new[] { new AtomicJobWriter(paths), new AtomicJobWriter(paths) };

        var attempts = writers.Select(async writer =>
        {
            try
            {
                await writer.CreatePendingAsync(component, options);
                return (Created: true, Error: (ImportJobPolicyException?)null);
            }
            catch (ImportJobPolicyException exception)
            {
                return (Created: false, Error: exception);
            }
        });
        var results = await Task.WhenAll(attempts);

        Assert.Single(results, result => result.Created);
        var blocked = Assert.Single(results, result => !result.Created);
        Assert.Equal("E_PLACEMENT_JOB_ACTIVE", blocked.Error?.Code);
        Assert.Single(Directory.EnumerateDirectories(paths.JobsPending));
    }

    [Fact]
    public async Task ProcessingPlacement_BlocksAnotherPlacementUntilItBecomesTerminal()
    {
        var paths = new AppDataPaths(_root);
        var writer = new AtomicJobWriter(paths);
        var component = MockComponentFactory.Create0603Resistor();
        var options = new ImportJobOptions { PlaceSchematicAfterImport = true };
        var pending = await writer.CreatePendingAsync(component, options);
        var processing = Path.Combine(paths.JobsProcessing, Path.GetFileName(pending));
        Directory.Move(pending, processing);

        var blocked = await Assert.ThrowsAsync<ImportJobPolicyException>(
            () => writer.CreatePendingAsync(component, options));
        Assert.Equal("E_PLACEMENT_JOB_ACTIVE", blocked.Code);

        Directory.Move(processing, Path.Combine(paths.JobsCompleted, Path.GetFileName(processing)));
        var next = await writer.CreatePendingAsync(component, options);
        Assert.True(Directory.Exists(next));
    }

    [Fact]
    public async Task ActivePlacement_DoesNotBlockLibraryOnlyExport()
    {
        var paths = new AppDataPaths(_root);
        var writer = new AtomicJobWriter(paths);
        var component = MockComponentFactory.Create0603Resistor();
        await writer.CreatePendingAsync(
            component,
            new ImportJobOptions { PlaceSchematicAfterImport = true });

        var export = await writer.CreatePendingAsync(component);

        Assert.True(Directory.Exists(export));
        Assert.Equal(2, Directory.EnumerateDirectories(paths.JobsPending).Count());
    }

    [Fact]
    public async Task IncompleteDiagnosticProcessingDirectory_DoesNotBlockPlacement()
    {
        var paths = new AppDataPaths(_root);
        paths.EnsureCreated();
        var diagnostic = Path.Combine(paths.JobsProcessing, "_diagnostic-stage-prebuilt");
        Directory.CreateDirectory(diagnostic);
        await File.WriteAllTextAsync(
            Path.Combine(diagnostic, AltiumBridgeSerializer.FileName),
            "LCSC2AD_BRIDGE\t2.0\nACTION\tPLACE_SCHEMATIC\n");

        var placement = await new AtomicJobWriter(paths).CreatePendingAsync(
            MockComponentFactory.Create0603Resistor(),
            new ImportJobOptions { PlaceSchematicAfterImport = true });

        Assert.True(Directory.Exists(placement));
    }

    [Fact]
    public async Task EveryMockComponent_CreatesCompletePendingJob()
    {
        var paths = new AppDataPaths(_root);
        var writer = new AtomicJobWriter(paths);
        foreach (var component in MockComponentFactory.CreateAll())
        {
            var jobPath = await writer.CreatePendingAsync(component, CancellationToken.None);
            Assert.True(File.Exists(Path.Combine(jobPath, "manifest.json")), component.SourcePartId);
            Assert.True(File.Exists(Path.Combine(jobPath, "preview-symbol.svg")), component.SourcePartId);
            Assert.True(File.Exists(Path.Combine(jobPath, "preview-footprint.svg")), component.SourcePartId);
        }

        Assert.Equal(10, Directory.EnumerateDirectories(paths.JobsPending).Count());
    }

    [Fact]
    public async Task CreatePending_CarriesPrebuiltLibrariesAndBridgeMarker()
    {
        var paths = new AppDataPaths(_root);
        var sourceDirectory = Path.Combine(_root, "prebuilt-source");
        Directory.CreateDirectory(sourceDirectory);
        var sch = Path.Combine(sourceDirectory, "source.SchLib");
        var pcb = Path.Combine(sourceDirectory, "source.PcbLib");
        await File.WriteAllBytesAsync(sch, new byte[2048]);
        await File.WriteAllBytesAsync(pcb, new byte[2048]);

        var job = await new AtomicJobWriter(paths).CreatePendingAsync(
            MockComponentFactory.Create0603Resistor(),
            new ImportJobOptions
            {
                PrebuiltSchematicLibraryPath = sch,
                PrebuiltPcbLibraryPath = pcb
            });

        Assert.Equal(new byte[2048], await File.ReadAllBytesAsync(Path.Combine(job, "prebuilt.SchLib")));
        Assert.Equal(new byte[2048], await File.ReadAllBytesAsync(Path.Combine(job, "prebuilt.PcbLib")));
        Assert.Contains(
            "LIBRARY_SOURCE\tPREBUILT\tprebuilt.SchLib\tprebuilt.PcbLib",
            await File.ReadAllLinesAsync(Path.Combine(job, AltiumBridgeSerializer.FileName)));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
