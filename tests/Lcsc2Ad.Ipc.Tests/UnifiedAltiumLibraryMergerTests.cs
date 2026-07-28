using Lcsc2Ad.Ipc;
using Lcsc2Ad.Providers.Models;
using OriginalCircuit.Altium.Models.Pcb;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Altium.Serialization.Writers;

namespace Lcsc2Ad.Ipc.Tests;

public sealed class UnifiedAltiumLibraryMergerTests
{
    [Fact]
    public async Task MergeAsync_CombinesTwoStandardLibrariesForSubsequentPlacements()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-merge-{Guid.NewGuid():N}");
        var firstDirectory = Path.Combine(directory, "first");
        var secondDirectory = Path.Combine(directory, "second");
        Directory.CreateDirectory(directory);
        try
        {
            var first = AltiumLibraryExporter.Export(MockComponentFactory.CreateSoic8Ic(), firstDirectory);
            var second = AltiumLibraryExporter.Export(MockComponentFactory.CreateQfn32Ic(), secondDirectory);
            var merger = new NpnpUnifiedAltiumLibraryMerger();
            await merger.MergeAsync(
                directory,
                first.SchematicLibraryPath,
                first.PcbLibraryPath,
                replaceExisting: true);
            var merged = await merger.MergeAsync(
                directory,
                second.SchematicLibraryPath,
                second.PcbLibraryPath,
                replaceExisting: true);

            var schematic = ReadSchematic(merged.SchematicLibraryPath);
            var pcb = ReadPcb(merged.PcbLibraryPath);
            Assert.Equal(2, schematic.Components.Count);
            Assert.Equal(2, pcb.Components.Count);
            Assert.All(schematic.Components.Cast<SchComponent>().SelectMany(component => component.Pins.Cast<SchPin>()), pin =>
            {
                Assert.False(string.IsNullOrWhiteSpace(pin.Designator));
                Assert.True(pin.ShowDesignator);
                Assert.True(pin.ShowName);
            });
            Assert.All(pcb.Components.Cast<PcbComponent>(), component => Assert.NotEmpty(component.Pads));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void NormalizeStagedPair_PreservesFootprintAndPinTextVisibility()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-normalize-{Guid.NewGuid():N}");
        try
        {
            var exported = AltiumLibraryExporter.Export(MockComponentFactory.CreateSoic8Ic(), directory);
            var schematic = ReadSchematic(exported.SchematicLibraryPath);
            var schematicComponent = Assert.IsType<SchComponent>(Assert.Single(schematic.Components));
            foreach (var pin in schematicComponent.Pins.Cast<SchPin>())
            {
                pin.ShowName = false;
                pin.ShowDesignator = false;
            }

            using (var output = new FileStream(exported.SchematicLibraryPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                new SchLibWriter().Write(schematic, output);
            }

            var pcbBefore = ReadPcb(exported.PcbLibraryPath);
            var footprintBefore = Assert.IsType<PcbComponent>(Assert.Single(pcbBefore.Components));
            var expectedPads = footprintBefore.Pads.Count;
            var expectedPrimitives = footprintBefore.Children.Count();
            var expectedBodies = footprintBefore.ComponentBodies.Count();
            var expectedModels = pcbBefore.Models.Count;

            NpnpUnifiedAltiumLibraryMerger.NormalizeStagedPair(
                exported.SchematicLibraryPath,
                exported.PcbLibraryPath);

            var normalizedSchematic = ReadSchematic(exported.SchematicLibraryPath);
            var normalizedComponent = Assert.IsType<SchComponent>(Assert.Single(normalizedSchematic.Components));
            Assert.All(normalizedComponent.Pins.Cast<SchPin>(), pin =>
            {
                Assert.False(pin.ShowName);
                Assert.False(pin.ShowDesignator);
            });

            var normalizedPcb = ReadPcb(exported.PcbLibraryPath);
            var normalizedFootprint = Assert.IsType<PcbComponent>(Assert.Single(normalizedPcb.Components));
            Assert.Equal(expectedPads, normalizedFootprint.Pads.Count);
            Assert.Equal(expectedPrimitives, normalizedFootprint.Children.Count());
            Assert.Equal(expectedBodies, normalizedFootprint.ComponentBodies.Count());
            Assert.Equal(expectedModels, normalizedPcb.Models.Count);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    private static SchLibrary ReadSchematic(string path)
    {
        using var input = File.OpenRead(path);
        return new SchLibReader().Read(input);
    }

    private static PcbLibrary ReadPcb(string path)
    {
        using var input = File.OpenRead(path);
        return new PcbLibReader().Read(input);
    }
}
