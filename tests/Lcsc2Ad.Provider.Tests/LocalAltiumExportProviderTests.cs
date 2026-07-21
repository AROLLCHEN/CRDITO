using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public sealed class LocalAltiumExportProviderTests : IDisposable
{
    private static readonly byte[] OleMagic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"LCSC2AD Altium 库 {Guid.NewGuid():N}");

    [Fact]
    public async Task AuthorizedOleLibraries_AreInspectedWithoutParsingBinaryObjects()
    {
        var (schematic, pcb) = await WritePairAsync(validMagic: true);
        var provider = new LocalAltiumExportProvider();

        var result = await provider.InspectAsync(new LocalAltiumLibraryRequest
        {
            SchematicLibraryPath = schematic,
            PcbLibraryPath = pcb,
            UserConfirmedAuthorization = true
        });

        Assert.Equal(ModelAvailability.ManualExportRequired, result.ConversionAvailability);
        Assert.Equal(64, result.SchematicSha256.Length);
        Assert.Equal(64, result.PcbSha256.Length);
        Assert.Equal(32, result.TotalBytes);
        Assert.Contains("Altium Designer 脚本", result.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingAuthorization_IsRejected()
    {
        var provider = new LocalAltiumExportProvider();
        var exception = await Assert.ThrowsAsync<LocalEdaImportException>(() => provider.InspectAsync(new LocalAltiumLibraryRequest
        {
            SchematicLibraryPath = "missing.SchLib",
            PcbLibraryPath = "missing.PcbLib",
            UserConfirmedAuthorization = false
        }));
        Assert.Equal("E_MODEL_AUTH_REQUIRED", exception.ErrorCode);
    }

    [Fact]
    public async Task FakeExtensionWithoutOleMagic_IsRejected()
    {
        var (schematic, pcb) = await WritePairAsync(validMagic: false);
        var provider = new LocalAltiumExportProvider();

        var exception = await Assert.ThrowsAsync<LocalEdaImportException>(() => provider.InspectAsync(new LocalAltiumLibraryRequest
        {
            SchematicLibraryPath = schematic,
            PcbLibraryPath = pcb,
            UserConfirmedAuthorization = true
        }));

        Assert.Equal("E_MODEL_FORMAT_UNSUPPORTED", exception.ErrorCode);
        Assert.Contains("OLE Compound File", exception.Message, StringComparison.Ordinal);
    }

    private async Task<(string Schematic, string Pcb)> WritePairAsync(bool validMagic)
    {
        Directory.CreateDirectory(_root);
        var schematic = Path.Combine(_root, "授权 原理图库.SchLib");
        var pcb = Path.Combine(_root, "授权 封装库.PcbLib");
        var prefix = validMagic ? OleMagic : new byte[OleMagic.Length];
        var bytes = prefix.Concat(Enumerable.Range(0, 8).Select(value => (byte)value)).ToArray();
        await File.WriteAllBytesAsync(schematic, bytes);
        await File.WriteAllBytesAsync(pcb, bytes);
        return (schematic, pcb);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
