using Lcsc2Ad.Ipc;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Ipc.Tests;

public sealed class AltiumBridgeSerializerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "Lcsc2Ad.Tests", Guid.NewGuid().ToString("N"));

    [Theory]
    [InlineData(true, 123, true)]
    [InlineData(true, 0, false)]
    [InlineData(false, 123, false)]
    public async Task CompactGestureOnlyAppliesToExplicitPlacement(bool place, int target, bool expected)
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, AltiumBridgeSerializer.FileName);
        await AltiumBridgeSerializer.WriteAsync(path, MockComponentFactory.Create0603Resistor(), _root,
            Lcsc2Ad.Core.Versioning.ImportConflictPolicy.CreateNewVersion, place, false, compactPlacementProcessId: target);
        var rows = await File.ReadAllLinesAsync(path);
        Assert.Equal(expected, rows.Any(row => row.StartsWith("COMPACT_CANVAS\t", StringComparison.Ordinal)));
        if (expected) Assert.Contains("COMPACT_CANVAS\t123", rows.Take(10));
    }

    [Fact]
    public async Task WriteAsync_PreservesUnicodeAndEscapesRecordDelimiters()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, AltiumBridgeSerializer.FileName);
        var component = MockComponentFactory.Create0603Resistor() with
        {
            Description = "中文\t说明\r\n第二行"
        };

        await AltiumBridgeSerializer.WriteAsync(path, component, @"D:\AD_Libraries\LCSC");

        var bytes = await File.ReadAllBytesAsync(path);
        var lines = await File.ReadAllLinesAsync(path);
        Assert.Equal(0xFF, bytes[0]);
        Assert.Equal(0xFE, bytes[1]);
        Assert.Contains(lines, line => line.Contains("\\u4E2D\\u6587\\t\\u8BF4\\u660E\\r\\n\\u7B2C\\u4E8C\\u884C", StringComparison.Ordinal));
        Assert.DoesNotContain(lines, line => line.Contains('\r') || line.Contains('\n'));
    }

    [Fact]
    public async Task WriteAsync_EmitsEverySupportedPrimitiveType()
    {
        Directory.CreateDirectory(_root);
        var recordKinds = new HashSet<string>(StringComparer.Ordinal);
        var index = 0;
        foreach (var component in MockComponentFactory.CreateAll())
        {
            var path = Path.Combine(_root, $"{index++}-{AltiumBridgeSerializer.FileName}");
            await AltiumBridgeSerializer.WriteAsync(path, component, _root);
            recordKinds.UnionWith((await File.ReadAllLinesAsync(path)).Select(line => line.Split('\t')[0]));
        }

        recordKinds = recordKinds
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("PIN", recordKinds);
        Assert.Contains("SYMBOL_LINE", recordKinds);
        Assert.Contains("SYMBOL_RECT", recordKinds);
        Assert.Contains("PAD", recordKinds);
        Assert.Contains("SILK_LINE", recordKinds);
        Assert.Contains("PARAM", recordKinds);
        Assert.Contains("END", recordKinds);
    }

    [Fact]
    public async Task WriteAsync_EmitsExplicitSchematicPlacementAction()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, AltiumBridgeSerializer.FileName);

        await AltiumBridgeSerializer.WriteAsync(
            path,
            MockComponentFactory.Create0603Resistor(),
            _root,
            Lcsc2Ad.Core.Versioning.ImportConflictPolicy.CreateNewVersion,
            placeSchematicAfterImport: true);

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Contains("ACTION\tPLACE_SCHEMATIC", lines);
        Assert.Contains("ESC_ACTION\tDELETE_COMPONENT", lines);
    }

    [Fact]
    public async Task WriteAsync_CanKeepThePlacedComponentWhenEscapeEndsPlacement()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, AltiumBridgeSerializer.FileName);

        await AltiumBridgeSerializer.WriteAsync(
            path,
            MockComponentFactory.Create0603Resistor(),
            _root,
            Lcsc2Ad.Core.Versioning.ImportConflictPolicy.CreateNewVersion,
            placeSchematicAfterImport: true,
            usePrebuiltLibraries: false,
            deletePlacedComponentOnEscape: false);

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Contains("ESC_ACTION\tEND_PLACEMENT", lines);
    }

    [Fact]
    public async Task WriteAsync_EmitsContinuousPlacementOption()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, AltiumBridgeSerializer.FileName);

        await AltiumBridgeSerializer.WriteAsync(
            path,
            MockComponentFactory.Create0603Resistor(),
            _root,
            Lcsc2Ad.Core.Versioning.ImportConflictPolicy.CreateNewVersion,
            placeSchematicAfterImport: true,
            usePrebuiltLibraries: false,
            continuousPlacement: true);

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Contains("CONTINUOUS_PLACEMENT\t1", lines);
    }

    [Fact]
    public async Task WriteAsync_UsesVersionedStableLibraryHashAndPreservesSourceHash()
    {
        Directory.CreateDirectory(_root);
        var component = MockComponentFactory.Create0603Resistor();
        var firstPath = Path.Combine(_root, $"first-{AltiumBridgeSerializer.FileName}");
        var secondPath = Path.Combine(_root, $"second-{AltiumBridgeSerializer.FileName}");

        await AltiumBridgeSerializer.WriteAsync(firstPath, component, _root);
        await AltiumBridgeSerializer.WriteAsync(secondPath, component, _root);

        var firstLines = await File.ReadAllLinesAsync(firstPath);
        var secondLines = await File.ReadAllLinesAsync(secondPath);
        var firstLibraryHash = firstLines.Single(line => line.StartsWith("COMPONENT\t", StringComparison.Ordinal)).Split('\t')[7];
        var secondLibraryHash = secondLines.Single(line => line.StartsWith("COMPONENT\t", StringComparison.Ordinal)).Split('\t')[7];

        Assert.Equal(64, firstLibraryHash.Length);
        Assert.NotEqual(component.ContentHash, firstLibraryHash);
        Assert.Equal(firstLibraryHash, secondLibraryHash);
        Assert.Equal("1.1.52", AltiumBridgeSerializer.LibraryGeneratorVersion);
        Assert.Contains($"PARAM\tSource Model Hash\t{component.ContentHash}", firstLines);
        Assert.Contains($"PARAM\tLibrary Generator Version\t{AltiumBridgeSerializer.LibraryGeneratorVersion}", firstLines);
    }

    [Fact]
    public async Task WriteAsync_RebuildsLibraryHashWhenLibraryIdentifiersChange()
    {
        Directory.CreateDirectory(_root);
        var component = MockComponentFactory.Create0603Resistor();
        var renamedPackage = component with { PackageName = "Different_Footprint" };
        var firstPath = Path.Combine(_root, $"first-{AltiumBridgeSerializer.FileName}");
        var secondPath = Path.Combine(_root, $"second-{AltiumBridgeSerializer.FileName}");

        await AltiumBridgeSerializer.WriteAsync(firstPath, component, _root);
        await AltiumBridgeSerializer.WriteAsync(secondPath, renamedPackage, _root);

        var firstHash = (await File.ReadAllLinesAsync(firstPath))
            .Single(line => line.StartsWith("COMPONENT\t", StringComparison.Ordinal)).Split('\t')[7];
        var secondHash = (await File.ReadAllLinesAsync(secondPath))
            .Single(line => line.StartsWith("COMPONENT\t", StringComparison.Ordinal)).Split('\t')[7];

        Assert.Equal(component.ContentHash, renamedPackage.ContentHash);
        Assert.NotEqual(firstHash, secondHash);
    }

    [Fact]
    public void GetFootprintName_MapsChinesePackageNamesToEnglishAssociationKeys()
    {
        var component = MockComponentFactory.Create0603Resistor() with
        {
            SourcePartId = "C171434",
            PackageName = "插件,D8xL9mm"
        };

        var name = AltiumBridgeSerializer.GetFootprintName(component);
        Assert.Matches("^Through-Hole-D8xL9mm$", name);
        Assert.DoesNotContain(component.SourcePartId, name, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("贴片,0603", "SMD-0603")]
    [InlineData("排针,2.54mm,2x5P", "PIN_HEADER-2.54mm-2x5P")]
    [InlineData("牛角座", "BOX_HEADER")]
    [InlineData("铝电解电容,插件,D10xL12.5mm", "ALUMINUM_ELECTROLYTIC_CAPACITOR-THT-D10xL12.5mm")]
    [InlineData("轻触开关,贴片,6x6mm", "TACT_SWITCH-SMD-6x6mm")]
    public void GetFootprintName_MapsCommonChineseFootprintTerms(string packageName, string expected)
    {
        var component = MockComponentFactory.Create0603Resistor() with { PackageName = packageName };

        Assert.Equal(expected, AltiumBridgeSerializer.GetFootprintName(component));
    }

    [Fact]
    public void GetFootprintName_UsesStableCompatibilityKeyForUnknownSpecialChineseName()
    {
        var component = MockComponentFactory.Create0603Resistor() with { PackageName = "异形座,D5mm" };

        var first = AltiumBridgeSerializer.GetFootprintName(component);
        var second = AltiumBridgeSerializer.GetFootprintName(component);
        Assert.Equal(first, second);
        Assert.StartsWith("SPECIAL-", first, StringComparison.Ordinal);
        Assert.Contains("-SOCKET-D5mm-", first, StringComparison.Ordinal);
        Assert.Matches("-RC0603FR-0710KL$", first);
        Assert.DoesNotContain('异', first);
        Assert.DoesNotContain('形', first);
        Assert.DoesNotContain('座', first);
    }

    [Fact]
    public void FootprintCompatibility_LoadsTheOfficialJlcMappingDataset()
    {
        Assert.True(FootprintNameCompatibility.ExactMappingCount >= 180);
    }

    [Fact]
    public void GetFootprintName_UsesOfficialJlcEnglishFootprintWhenTheChineseNameIsUnambiguous()
    {
        var component = MockComponentFactory.Create0603Resistor() with
        {
            PackageName = "插件,D10xL12.5mm"
        };

        Assert.Matches(
            "^Through-Hole-D10xL12.5mm$",
            AltiumBridgeSerializer.GetFootprintName(component));
    }

    [Fact]
    public void GetFootprintName_AppendsMpnForAnOfficiallyAmbiguousChineseFootprint()
    {
        var component = MockComponentFactory.Create0603Resistor() with
        {
            SourcePartId = "C123456",
            ManufacturerPartNumber = "HX-DC005B_C123456",
            PackageName = "插件"
        };

        var name = AltiumBridgeSerializer.GetFootprintName(component);
        Assert.Matches("^Through-Hole-HX-DC005B$", name);
        Assert.DoesNotContain("C123456", name, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void LibraryNames_DoNotContainTheLcscPartNumber()
    {
        var component = MockComponentFactory.Create0603Resistor() with
        {
            SourcePartId = "C123456",
            ManufacturerPartNumber = "RC0603-10K_C123456",
            PackageName = "0603_C123456"
        };

        Assert.Equal("RC0603-10K", AltiumBridgeSerializer.GetDesignItemId(component));
        Assert.Matches("^0603$", AltiumBridgeSerializer.GetFootprintName(component));
    }

    [Fact]
    public void GetFootprintName_RemovesParenthesesFromTheAltiumAssociationKey()
    {
        var component = MockComponentFactory.Create0603Resistor() with
        {
            PackageName = "LQFP-100(14x14)"
        };

        Assert.Matches("^LQFP-100-14x14$", AltiumBridgeSerializer.GetFootprintName(component));
    }

    [Fact]
    public void GetFootprintName_UsesReadableTitleAndKeepsContentIdentitySeparate()
    {
        var first = MockComponentFactory.Create0603Resistor() with
        {
            SourcePartId = "C100001",
            ManufacturerPartNumber = "CONN-A_C100001",
            PackageName = "Connector",
            ContentHash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"
        };
        var second = first with
        {
            SourcePartId = "C100002",
            ManufacturerPartNumber = "CONN-B_C100002",
            ContentHash = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb"
        };

        var firstName = AltiumBridgeSerializer.GetFootprintName(first);
        var secondName = AltiumBridgeSerializer.GetFootprintName(second);

        Assert.Matches("^Connector$", firstName);
        Assert.Matches("^Connector$", secondName);
        Assert.Equal(firstName, secondName);
        Assert.NotEqual(AltiumBridgeSerializer.ComputeLibraryContentHash(first.ContentHash),
            AltiumBridgeSerializer.ComputeLibraryContentHash(second.ContentHash));
        Assert.DoesNotContain(first.SourcePartId, firstName, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(second.SourcePartId, secondName, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task SelectedFootprint_UsesExactLinkAndDoesNotReuseAutomaticIdentity()
    {
        Directory.CreateDirectory(_root);
        var part = MockComponentFactory.Create0603Resistor();
        var path = Path.Combine(_root, AltiumBridgeSerializer.FileName);
        async Task<string[]> Payload(string? selected)
        {
            await AltiumBridgeSerializer.WriteAsync(path, part, _root,
                Lcsc2Ad.Core.Versioning.ImportConflictPolicy.CreateNewVersion, true, true, true,
                selectedFootprint: selected);
            return await File.ReadAllLinesAsync(path);
        }
        var automatic = await Payload(null);
        var manual = await Payload(AltiumBridgeSerializer.GetFootprintName(part));
        Assert.NotEqual(automatic.Single(x => x.StartsWith("COMPONENT\t")), manual.Single(x => x.StartsWith("COMPONENT\t")));
        var changed = await Payload("R_0402");
        Assert.Equal("R_0402", changed.Single(x => x.StartsWith("TARGET\t")).Split('\t')[3]);
        Assert.Equal("R_0402", changed.Single(x => x.StartsWith("FOOTPRINT\t")).Split('\t')[1]);
    }

    [Fact]
    public async Task WriteAsync_MarksPrebuiltLibrariesForBridgeStaging()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, AltiumBridgeSerializer.FileName);
        await AltiumBridgeSerializer.WriteAsync(
            path,
            MockComponentFactory.Create0603Resistor(),
            _root,
            Lcsc2Ad.Core.Versioning.ImportConflictPolicy.CreateNewVersion,
            placeSchematicAfterImport: true,
            usePrebuiltLibraries: true);

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Contains("LIBRARY_SOURCE\tPREBUILT\tprebuilt.SchLib\tprebuilt.PcbLib", lines);
    }

    [Fact]
    public async Task WriteAsync_MarksDirectlyValidatedPrebuiltLibraries()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, AltiumBridgeSerializer.FileName);
        await AltiumBridgeSerializer.WriteAsync(
            path,
            MockComponentFactory.Create0603Resistor(),
            _root,
            Lcsc2Ad.Core.Versioning.ImportConflictPolicy.CreateNewVersion,
            placeSchematicAfterImport: true,
            usePrebuiltLibraries: true,
            prebuiltLibrariesDirectlyValidated: true);

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Contains("LIBRARY_SOURCE\tPREBUILT_VALIDATED\tprebuilt.SchLib\tprebuilt.PcbLib", lines);
    }

    [Fact]
    public async Task WriteAsync_MarksPublishedLibrariesForIdenticalPlacementReuse()
    {
        Directory.CreateDirectory(_root);
        var path = Path.Combine(_root, AltiumBridgeSerializer.FileName);
        await AltiumBridgeSerializer.WriteAsync(
            path,
            MockComponentFactory.Create0603Resistor(),
            _root,
            Lcsc2Ad.Core.Versioning.ImportConflictPolicy.CreateNewVersion,
            placeSchematicAfterImport: true,
            usePrebuiltLibraries: false,
            reusePublishedLibraries: true);

        var lines = await File.ReadAllLinesAsync(path);
        Assert.Contains("LIBRARY_SOURCE\tPUBLISHED", lines);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
