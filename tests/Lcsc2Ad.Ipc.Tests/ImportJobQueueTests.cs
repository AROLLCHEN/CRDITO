using System.Text.Json;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;
using Lcsc2Ad.Core.Versioning;

namespace Lcsc2Ad.Ipc.Tests;

public sealed class ImportJobQueueTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Lcsc2Ad.Tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task ClaimNext_VerifiesChecksumAndMovesAtomicallyToProcessing()
    {
        var paths = new AppDataPaths(_root);
        var pending = await CreateWriter(paths).CreatePendingAsync(MockComponentFactory.Create0603Resistor());
        var queue = CreateQueue(paths);

        var processing = await queue.ClaimNextAsync();

        Assert.NotNull(processing);
        Assert.False(Directory.Exists(pending));
        Assert.StartsWith(paths.JobsProcessing, processing, StringComparison.OrdinalIgnoreCase);
        Assert.True(File.Exists(Path.Combine(processing, AltiumBridgeSerializer.FileName)));
    }

    [Fact]
    public async Task ClaimNext_TamperedJobIsRejectedWithReceipt()
    {
        var paths = new AppDataPaths(_root);
        var pending = await CreateWriter(paths).CreatePendingAsync(MockComponentFactory.Create0603Resistor());
        await File.AppendAllTextAsync(Path.Combine(pending, "symbol.json"), "tampered");
        var queue = CreateQueue(paths);

        var claimed = await queue.ClaimNextAsync();

        Assert.Null(claimed);
        var failed = Assert.Single(Directory.EnumerateDirectories(paths.JobsFailed));
        using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(failed, "result.json")));
        Assert.Equal("failed", receipt.RootElement.GetProperty("state").GetString());
        Assert.Equal("E_JOB_CHECKSUM_MISMATCH", receipt.RootElement.GetProperty("errorCode").GetString());
    }

    [Fact]
    public async Task ClaimNextPlacement_ClaimsPlacementAndLeavesLibraryOnlyJobPending()
    {
        var paths = new AppDataPaths(_root);
        var writer = CreateWriter(paths);
        var libraryOnly = await writer.CreatePendingAsync(MockComponentFactory.Create0603Resistor());
        var placement = await writer.CreatePendingAsync(
            MockComponentFactory.Create0603Resistor(),
            new ImportJobOptions { PlaceSchematicAfterImport = true });
        var queue = CreateQueue(paths);

        var processing = Assert.IsType<string>(await queue.ClaimNextPlacementAsync());

        Assert.Equal(Path.GetFileName(placement), Path.GetFileName(processing));
        Assert.True(Directory.Exists(libraryOnly));
    }

    [Fact]
    public async Task ClearAll_RemovesQueueStateAndDiagnosticsButPreservesLibraries()
    {
        var paths = new AppDataPaths(_root);
        var writer = new AtomicJobWriter(paths);
        var pending = await writer.CreatePendingAsync(
            MockComponentFactory.Create0603Resistor(),
            new ImportJobOptions { PlaceSchematicAfterImport = true });
        var processing = Path.Combine(paths.JobsProcessing, Path.GetFileName(pending));
        Directory.Move(pending, processing);
        var completed = Path.Combine(paths.JobsCompleted, "completed-task");
        var failed = Path.Combine(paths.JobsFailed, "failed-task");
        var diagnostic = Path.Combine(paths.Jobs, "quarantine-test", "diagnostic-task");
        var temporary = Path.Combine(paths.Temp, "temporary-task");
        var placementState = Path.Combine(paths.PlacementStates, "active-task.tsv");
        var placementCache = Path.Combine(paths.PlacementLibraryCache, "verified-library.json");
        var library = Path.Combine(paths.Libraries, "LCSC2AD.SchLib");
        Directory.CreateDirectory(completed);
        Directory.CreateDirectory(failed);
        Directory.CreateDirectory(diagnostic);
        Directory.CreateDirectory(temporary);
        Directory.CreateDirectory(paths.Libraries);
        await File.WriteAllTextAsync(library, "preserve");
        await File.WriteAllTextAsync(placementState, "ACTIVE\t2026-08-06T00:00:00Z");
        await File.WriteAllTextAsync(placementCache, "{ }");

        var result = await new ImportJobQueue(paths).ClearAllAsync();

        Assert.True(result.DeletedDirectoryCount >= 5);
        Assert.Empty(result.Failures);
        Assert.Empty(Directory.EnumerateDirectories(paths.JobsPending));
        Assert.Empty(Directory.EnumerateDirectories(paths.JobsProcessing));
        Assert.Empty(Directory.EnumerateDirectories(paths.JobsCompleted));
        Assert.Empty(Directory.EnumerateDirectories(paths.JobsFailed));
        Assert.Empty(Directory.EnumerateDirectories(paths.Temp));
        Assert.Empty(Directory.EnumerateFiles(paths.PlacementStates));
        Assert.Empty(Directory.EnumerateDirectories(paths.Jobs, "quarantine-*"));
        Assert.True(File.Exists(library));
        Assert.True(File.Exists(placementCache));
    }

    [Fact]
    public async Task Complete_MovesProcessingJobAndRecordsOutputs()
    {
        var paths = new AppDataPaths(_root);
        await CreateWriter(paths).CreatePendingAsync(MockComponentFactory.Create0603Resistor());
        var queue = CreateQueue(paths);
        var processing = Assert.IsType<string>(await queue.ClaimNextAsync());
        var output = Path.Combine(processing, "library-output");
        Directory.CreateDirectory(output);
        var bridgeTarget = (await File.ReadAllLinesAsync(Path.Combine(processing, AltiumBridgeSerializer.FileName)))
            .Single(line => line.StartsWith("TARGET\t", StringComparison.Ordinal)).Split('\t');
        var componentRecord = (await File.ReadAllLinesAsync(Path.Combine(processing, AltiumBridgeSerializer.FileName)))
            .Single(line => line.StartsWith("COMPONENT\t", StringComparison.Ordinal)).Split('\t');
        var designItemId = bridgeTarget[2];
        await File.WriteAllTextAsync(Path.Combine(output, designItemId + ".SchLib"), "schlib");
        await File.WriteAllTextAsync(Path.Combine(output, designItemId + ".PcbLib"), "pcblib");

        var completed = await queue.CompleteAsync(processing, output);

        Assert.False(Directory.Exists(processing));
        Assert.StartsWith(paths.JobsCompleted, completed, StringComparison.OrdinalIgnoreCase);
        using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(completed, "result.json")));
        Assert.Equal("completed", receipt.RootElement.GetProperty("state").GetString());
        var schematicPath = receipt.RootElement.GetProperty("schematicLibraryPath").GetString();
        Assert.NotNull(schematicPath);
        Assert.True(File.Exists(schematicPath));
        Assert.Equal(paths.UnifiedSchematicLibrary, schematicPath, ignoreCase: true);
        var cachePath = Path.Combine(paths.PlacementLibraryCache, componentRecord[7] + ".json");
        var cache = JsonSerializer.Deserialize<PlacementLibraryCacheEntry>(
            await File.ReadAllTextAsync(cachePath),
            new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(cache);
        Assert.Equal(componentRecord[7], cache.LibraryContentHash);
        Assert.Equal(schematicPath, cache.SchematicLibraryPath, ignoreCase: true);

        var latest = await queue.GetLatestCompletedAsync();
        Assert.NotNull(latest);
        Assert.Equal(completed, latest.Value.TerminalDirectory);
        Assert.Equal(Path.GetFileName(completed), latest.Value.Receipt.JobId);
        Assert.Equal(schematicPath, latest.Value.Receipt.SchematicLibraryPath);
        Assert.True(File.Exists(latest.Value.Receipt.PcbLibraryPath));
    }

    [Fact]
    public async Task StagePrebuilt_CopiesVerifiedJobLibrariesToCanonicalNames()
    {
        var paths = new AppDataPaths(_root);
        var sourceDirectory = Path.Combine(_root, "prebuilt-source");
        Directory.CreateDirectory(sourceDirectory);
        var sch = Path.Combine(sourceDirectory, "input.SchLib");
        var pcb = Path.Combine(sourceDirectory, "input.PcbLib");
        await File.WriteAllBytesAsync(sch, Enumerable.Repeat((byte)0x53, 2048).ToArray());
        await File.WriteAllBytesAsync(pcb, Enumerable.Repeat((byte)0x50, 4096).ToArray());
        await CreateWriter(paths).CreatePendingAsync(
            MockComponentFactory.Create0603Resistor(),
            new ImportJobOptions
            {
                PrebuiltSchematicLibraryPath = sch,
                PrebuiltPcbLibraryPath = pcb
            });
        var queue = CreateQueue(paths);
        var processing = Assert.IsType<string>(await queue.ClaimNextAsync());
        var output = Path.Combine(processing, "library-output");

        await queue.StagePrebuiltAsync(processing, output);

        var target = (await File.ReadAllLinesAsync(Path.Combine(processing, AltiumBridgeSerializer.FileName)))
            .Single(line => line.StartsWith("TARGET\t", StringComparison.Ordinal))
            .Split('\t')[2];
        Assert.Equal(await File.ReadAllBytesAsync(sch), await File.ReadAllBytesAsync(Path.Combine(output, target + ".SchLib")));
        Assert.Equal(await File.ReadAllBytesAsync(pcb), await File.ReadAllBytesAsync(Path.Combine(output, target + ".PcbLib")));
    }

    [Fact]
    public async Task Complete_ReplacesMatchingComponentInsideUnifiedLibrary()
    {
        var paths = new AppDataPaths(_root);
        var writer = CreateWriter(paths);
        var queue = CreateQueue(paths);
        var component = MockComponentFactory.Create0603Resistor();

        await writer.CreatePendingAsync(component);
        var firstProcessing = Assert.IsType<string>(await queue.ClaimNextAsync());
        var firstOutput = await CreateStagedOutputAsync(firstProcessing, "first");
        await queue.CompleteAsync(firstProcessing, firstOutput);

        await writer.CreatePendingAsync(component);
        var secondProcessing = Assert.IsType<string>(await queue.ClaimNextAsync());
        var secondOutput = await CreateStagedOutputAsync(secondProcessing, "duplicate");
        var completed = await queue.CompleteAsync(secondProcessing, secondOutput);

        using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(completed, "result.json")));
        Assert.Equal(string.Empty, receipt.RootElement.GetProperty("errorCode").GetString());
        var published = receipt.RootElement.GetProperty("schematicLibraryPath").GetString()!;
        Assert.Equal("duplicate", await File.ReadAllTextAsync(published));
    }

    [Fact]
    public async Task CompleteExisting_ReusesPublishedMatchingLibrariesWithoutStagingOutput()
    {
        var paths = new AppDataPaths(_root);
        var writer = CreateWriter(paths);
        var queue = CreateQueue(paths);
        var component = MockComponentFactory.Create0603Resistor();

        await writer.CreatePendingAsync(component);
        var initialProcessing = Assert.IsType<string>(await queue.ClaimNextAsync());
        var initialCompleted = await queue.CompleteAsync(
            initialProcessing,
            await CreateStagedOutputAsync(initialProcessing, "published"));
        using var initialReceipt = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(initialCompleted, "result.json")));
        var schematic = initialReceipt.RootElement.GetProperty("schematicLibraryPath").GetString()!;
        var pcb = initialReceipt.RootElement.GetProperty("pcbLibraryPath").GetString()!;

        await writer.CreatePendingAsync(
            component,
            new ImportJobOptions
            {
                ExistingComponent = component,
                PlaceSchematicAfterImport = true,
                ReusePublishedLibraries = true
            });
        var reuseProcessing = Assert.IsType<string>(await queue.ClaimNextPlacementAsync());
        var completed = await queue.CompleteExistingAsync(reuseProcessing, schematic, pcb);

        Assert.False(Directory.Exists(reuseProcessing));
        Assert.False(Directory.Exists(Path.Combine(completed, "library-output")));
        using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(completed, "result.json")));
        Assert.Equal("completed", receipt.RootElement.GetProperty("state").GetString());
        Assert.Equal("IMPORT_IDENTICAL", receipt.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal(schematic, receipt.RootElement.GetProperty("schematicLibraryPath").GetString());
        Assert.Equal(pcb, receipt.RootElement.GetProperty("pcbLibraryPath").GetString());
    }

    [Fact]
    public async Task CompleteExisting_MergesPublishedLibraryIntoProjectRoot()
    {
        var paths = new AppDataPaths(_root);
        var writer = CreateWriter(paths);
        var queue = CreateQueue(paths);
        var component = MockComponentFactory.Create0603Resistor();

        await writer.CreatePendingAsync(component);
        var initialProcessing = Assert.IsType<string>(await queue.ClaimNextAsync());
        var initialCompleted = await queue.CompleteAsync(
            initialProcessing,
            await CreateStagedOutputAsync(initialProcessing, "published"));
        using var initialReceipt = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(initialCompleted, "result.json")));
        var schematic = initialReceipt.RootElement.GetProperty("schematicLibraryPath").GetString()!;
        var pcb = initialReceipt.RootElement.GetProperty("pcbLibraryPath").GetString()!;

        await writer.CreatePendingAsync(
            component,
            new ImportJobOptions
            {
                ExistingComponent = component,
                PlaceSchematicAfterImport = true,
                ReusePublishedLibraries = true,
                PublishedSchematicLibraryPath = schematic,
                PublishedPcbLibraryPath = pcb
            });
        var reuseProcessing = Assert.IsType<string>(await queue.ClaimNextPlacementAsync());
        var projectRoot = Path.Combine(_root, "project");
        var completed = await queue.CompleteExistingAsync(reuseProcessing, schematic, pcb, projectRoot);

        using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(completed, "result.json")));
        Assert.Equal(Path.Combine(projectRoot, "LCSC2AD.SchLib"),
            receipt.RootElement.GetProperty("schematicLibraryPath").GetString(), ignoreCase: true);
        Assert.True(File.Exists(Path.Combine(projectRoot, "LCSC2AD.PcbLib")));
    }

    [Fact]
    public async Task Complete_UsesExplicitProjectLibraryRoot()
    {
        var paths = new AppDataPaths(_root);
        await CreateWriter(paths).CreatePendingAsync(MockComponentFactory.Create0603Resistor());
        var queue = CreateQueue(paths);
        var processing = Assert.IsType<string>(await queue.ClaimNextAsync());
        var projectDirectory = Path.Combine(_root, "project");

        var completed = await queue.CompleteAsync(
            processing,
            await CreateStagedOutputAsync(processing, "project-library"),
            projectDirectory);

        using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(completed, "result.json")));
        Assert.Equal(
            Path.Combine(projectDirectory, "LCSC2AD.SchLib"),
            receipt.RootElement.GetProperty("schematicLibraryPath").GetString(),
            ignoreCase: true);
        Assert.True(File.Exists(Path.Combine(projectDirectory, "LCSC2AD.PcbLib")));
        Assert.False(File.Exists(paths.UnifiedSchematicLibrary));
    }

    [Fact]
    public async Task Complete_RejectsPublishedReuseJobFromOlderBridgeScript()
    {
        var paths = new AppDataPaths(_root);
        var component = MockComponentFactory.Create0603Resistor();
        await CreateWriter(paths).CreatePendingAsync(
            component,
            new ImportJobOptions
            {
                ExistingComponent = component,
                PlaceSchematicAfterImport = true,
                ReusePublishedLibraries = true
            });
        var queue = CreateQueue(paths);
        var processing = Assert.IsType<string>(await queue.ClaimNextPlacementAsync());
        var output = await CreateStagedOutputAsync(processing, "must-not-publish");

        var exception = await Assert.ThrowsAsync<InvalidOperationException>(() => queue.CompleteAsync(processing, output));

        Assert.Contains("complete-existing", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CompleteExisting_RejectsLibraryOutsideConfiguredRoot()
    {
        var paths = new AppDataPaths(_root);
        var writer = CreateWriter(paths);
        await writer.CreatePendingAsync(MockComponentFactory.Create0603Resistor());
        var queue = CreateQueue(paths);
        var processing = Assert.IsType<string>(await queue.ClaimNextAsync());
        var outside = Path.Combine(_root, "outside.SchLib");
        await File.WriteAllTextAsync(outside, "not a library");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            queue.CompleteExistingAsync(processing, outside, outside));
    }

    [Fact]
    public async Task Complete_SkipPolicyRetainsExistingLibrary()
    {
        var paths = new AppDataPaths(_root);
        var writer = CreateWriter(paths);
        var queue = CreateQueue(paths);
        var component = MockComponentFactory.Create0603Resistor();

        await writer.CreatePendingAsync(component);
        var firstProcessing = Assert.IsType<string>(await queue.ClaimNextAsync());
        await queue.CompleteAsync(firstProcessing, await CreateStagedOutputAsync(firstProcessing, "existing"));

        await writer.CreatePendingAsync(component, new ImportJobOptions { ConflictPolicy = ImportConflictPolicy.Skip });
        var skipProcessing = Assert.IsType<string>(await queue.ClaimNextAsync());
        var completed = await queue.CompleteAsync(skipProcessing, await CreateStagedOutputAsync(skipProcessing, "new"));

        using var receipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(completed, "result.json")));
        Assert.Equal("IMPORT_SKIP_POLICY_APPLIED", receipt.RootElement.GetProperty("errorCode").GetString());
        Assert.Equal("existing", await File.ReadAllTextAsync(receipt.RootElement.GetProperty("schematicLibraryPath").GetString()!));
    }

    [Fact]
    public async Task Complete_MetadataOnlyReplacesComponentInStableUnifiedLibrary()
    {
        var paths = new AppDataPaths(_root);
        var writer = CreateWriter(paths);
        var queue = CreateQueue(paths);
        var component = MockComponentFactory.Create0603Resistor();

        await writer.CreatePendingAsync(
            component,
            new ImportJobOptions
            {
                ConflictPolicy = ImportConflictPolicy.Overwrite,
                BreakingChangeExplicitlyApproved = true
            });
        var firstProcessing = Assert.IsType<string>(await queue.ClaimNextAsync());
        var firstCompleted = await queue.CompleteAsync(firstProcessing, await CreateStagedOutputAsync(firstProcessing, "metadata-v1"));
        using var firstReceipt = JsonDocument.Parse(await File.ReadAllTextAsync(Path.Combine(firstCompleted, "result.json")));
        var stableSchematic = firstReceipt.RootElement.GetProperty("schematicLibraryPath").GetString()!;

        var updated = component with { Description = "metadata-v2" };
        await writer.CreatePendingAsync(
            updated,
            new ImportJobOptions
            {
                ConflictPolicy = ImportConflictPolicy.MetadataOnly,
                ExistingComponent = component
            });
        var secondProcessing = Assert.IsType<string>(await queue.ClaimNextAsync());
        await queue.CompleteAsync(secondProcessing, await CreateStagedOutputAsync(secondProcessing, "metadata-v2"));

        Assert.Equal("metadata-v2", await File.ReadAllTextAsync(stableSchematic));
        Assert.Equal(paths.UnifiedSchematicLibrary, stableSchematic, ignoreCase: true);
    }

    [Fact]
    public async Task Fail_RejectsPathOutsideProcessingRoot()
    {
        var paths = new AppDataPaths(_root);
        paths.EnsureCreated();
        var outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        var queue = CreateQueue(paths);

        await Assert.ThrowsAsync<InvalidOperationException>(() => queue.FailAsync(outside, "E_TEST", "test"));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static ImportJobQueue CreateQueue(AppDataPaths paths) => new(paths, new TestUnifiedLibraryMerger());

    private AtomicJobWriter CreateWriter(AppDataPaths paths) => new(paths);

    private static async Task<string> CreateStagedOutputAsync(string processing, string content)
    {
        var output = Path.Combine(processing, "library-output");
        Directory.CreateDirectory(output);
        var bridgeTarget = (await File.ReadAllLinesAsync(Path.Combine(processing, AltiumBridgeSerializer.FileName)))
            .Single(line => line.StartsWith("TARGET\t", StringComparison.Ordinal)).Split('\t');
        var designItemId = bridgeTarget[2];
        await File.WriteAllTextAsync(Path.Combine(output, designItemId + ".SchLib"), content);
        await File.WriteAllTextAsync(Path.Combine(output, designItemId + ".PcbLib"), content);
        return output;
    }

    private sealed class TestUnifiedLibraryMerger : IUnifiedAltiumLibraryMerger
    {
        public async Task<UnifiedAltiumLibraryPaths> MergeAsync(
            string libraryDirectory,
            string incomingSchematicLibraryPath,
            string incomingPcbLibraryPath,
            bool replaceExisting,
            CancellationToken cancellationToken = default)
        {
            Directory.CreateDirectory(libraryDirectory);
            var schematic = Path.Combine(libraryDirectory, "LCSC2AD.SchLib");
            var pcb = Path.Combine(libraryDirectory, "LCSC2AD.PcbLib");
            if (replaceExisting || !File.Exists(schematic))
            {
                File.Copy(incomingSchematicLibraryPath, schematic, overwrite: true);
                File.Copy(incomingPcbLibraryPath, pcb, overwrite: true);
            }

            await Task.CompletedTask;
            return new UnifiedAltiumLibraryPaths(schematic, pcb);
        }
    }
}
