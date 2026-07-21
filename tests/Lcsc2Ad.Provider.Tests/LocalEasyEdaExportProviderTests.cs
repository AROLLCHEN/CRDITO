using System.Text;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public sealed class LocalEasyEdaExportProviderTests : IDisposable
{
    private const string SymbolJson = """
        {
          "head": "7~1.7.5~400~300~package`R0603`name`Authorized Resistor`pre`R?",
          "canvas": "CA~1200~1200~#FFFFFF~yes~#CCCCCC~10~1200~1200~line~10~pixel~5~400~300",
          "shape": [
            "P~show~0~1~380~300~~gge1^^380~300^^M 380 300 h 20~#880000^^1~385~297~0~A~start~~7pt^^1~375~297~0~1~end~~7pt^^^^",
            "P~show~0~2~420~300~~gge2^^420~300^^M 420 300 h -20~#880000^^1~415~297~0~B~end~~7pt^^1~425~297~0~2~start~~7pt^^^^",
            "R~390~290~~~20~20~#000000~1~0~none~gge3",
            "L~390~300~410~300~#000000~1~0~none~gge4"
          ]
        }
        """;

    private const string FootprintJson = """
        {
          "head": "4~1.7.5~400~300~package`R0603`pre`R?",
          "canvas": "CA~2400~2400~#000000~yes~#FFFFFF~10~1200~1200~line~1~mil~1~45~visible~0.5~400~300",
          "shape": [
            "PAD~RECT~395~300~4~6~1~~1~~~0~gge1",
            "PAD~RECT~405~300~4~6~1~~2~~~0~gge2",
            "TRACK~0.5~3~~393 295 407 295 407 305 393 305 393 295~gge3"
          ]
        }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), $"LCSC2AD 本地模型 {Guid.NewGuid():N}");

    [Fact]
    public async Task AuthorizedStandardExports_ConvertToValidatedMicrometerModel()
    {
        var (symbolPath, footprintPath) = await WritePairAsync(SymbolJson, FootprintJson);
        var provider = new LocalEasyEdaExportProvider();

        var component = await provider.ImportAsync(CreateRequest(symbolPath, footprintPath));

        Assert.Equal("UserExport:EasyEDA-Standard", component.Source);
        Assert.Equal("LOCAL-C100", component.SourcePartId);
        Assert.Equal("Authorized Resistor", component.Name);
        Assert.Equal("R0603", component.PackageName);
        Assert.Equal(64, component.ContentHash.Length);
        Assert.StartsWith("easyeda-std-1.7.5-1.7.5-", component.ModelVersion, StringComparison.Ordinal);
        Assert.NotNull(component.Symbol);
        Assert.NotNull(component.Footprint);
        Assert.Equal(2, component.Symbol.Pins.Count);
        Assert.Equal(2, component.Footprint.Pads.Count);
        Assert.Equal(new PointUm(-5_080, 0), component.Symbol.Pins[0].ConnectionPoint);
        Assert.Equal(5_080, component.Symbol.Pins[0].LengthUm);
        Assert.Equal(PinOrientation.Right, component.Symbol.Pins[0].Orientation);
        Assert.Equal(PinOrientation.Left, component.Symbol.Pins[1].Orientation);
        Assert.Equal(new PointUm(-1_270, 0), component.Footprint.Pads[0].Center);
        Assert.Equal(new SizeUm(1_016, 1_524), component.Footprint.Pads[0].Size);
        Assert.Equal(PadKind.SurfaceMount, component.Footprint.Pads[0].Kind);
        Assert.Equal(4, component.Footprint.SilkScreen.Count);
        Assert.Equal("User-authorized EasyEDA Standard export", component.Parameters["Model Source"]);
    }

    [Fact]
    public async Task SameInput_ProducesStableContentHash()
    {
        var (symbolPath, footprintPath) = await WritePairAsync(SymbolJson, FootprintJson);
        var provider = new LocalEasyEdaExportProvider();
        var request = CreateRequest(symbolPath, footprintPath);

        var first = await provider.ImportAsync(request);
        var second = await provider.ImportAsync(request with { Description = "metadata changed" });

        Assert.Equal(first.ContentHash, second.ContentHash);
    }

    [Fact]
    public async Task MissingAuthorization_IsRejectedBeforeFileAccess()
    {
        var provider = new LocalEasyEdaExportProvider();
        var request = CreateRequest("missing.json", "missing.json") with { UserConfirmedAuthorization = false };

        var exception = await Assert.ThrowsAsync<LocalEdaImportException>(() => provider.ImportAsync(request));

        Assert.Equal("E_MODEL_AUTH_REQUIRED", exception.ErrorCode);
    }

    [Fact]
    public async Task WrongDocumentType_ReportsExpectedAndActualType()
    {
        var (symbolPath, footprintPath) = await WritePairAsync(FootprintJson, FootprintJson);
        var provider = new LocalEasyEdaExportProvider();

        var exception = await Assert.ThrowsAsync<LocalEdaImportException>(
            () => provider.ImportAsync(CreateRequest(symbolPath, footprintPath)));

        Assert.Equal("E_MODEL_FORMAT_UNSUPPORTED", exception.ErrorCode);
        Assert.Contains("类型是 4，期望类型 7", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task UnsupportedPrimitive_IsNotSilentlyDiscarded()
    {
        var unsupported = SymbolJson.Replace(
            "\"L~390~300~410~300~#000000~1~0~none~gge4\"",
            "\"C~400~300~10~#000000~1~0~none~gge4\"",
            StringComparison.Ordinal);
        var (symbolPath, footprintPath) = await WritePairAsync(unsupported, FootprintJson);
        var provider = new LocalEasyEdaExportProvider();

        var exception = await Assert.ThrowsAsync<LocalEdaImportException>(
            () => provider.ImportAsync(CreateRequest(symbolPath, footprintPath)));

        Assert.Equal("E_MODEL_FORMAT_UNSUPPORTED", exception.ErrorCode);
        Assert.Contains("shape[3]", exception.Message, StringComparison.Ordinal);
        Assert.Contains("图元 C", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PinPadMismatch_IsRejectedByUnifiedValidator()
    {
        var mismatch = FootprintJson.Replace("~~2~~~0", "~~3~~~0", StringComparison.Ordinal);
        var (symbolPath, footprintPath) = await WritePairAsync(SymbolJson, mismatch);
        var provider = new LocalEasyEdaExportProvider();

        var exception = await Assert.ThrowsAsync<LocalEdaImportException>(
            () => provider.ImportAsync(CreateRequest(symbolPath, footprintPath)));

        Assert.Equal("E_VALIDATE_FATAL", exception.ErrorCode);
        Assert.Contains("E_VALIDATE_PIN_PAD_MISMATCH", exception.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task NonJsonExtension_IsRejectedEvenWhenContentLooksValid()
    {
        Directory.CreateDirectory(_root);
        var symbolPath = Path.Combine(_root, "符号.txt");
        var footprintPath = Path.Combine(_root, "封装.json");
        await File.WriteAllTextAsync(symbolPath, SymbolJson, Encoding.UTF8);
        await File.WriteAllTextAsync(footprintPath, FootprintJson, Encoding.UTF8);
        var provider = new LocalEasyEdaExportProvider();

        var exception = await Assert.ThrowsAsync<LocalEdaImportException>(
            () => provider.ImportAsync(CreateRequest(symbolPath, footprintPath)));

        Assert.Equal("E_MODEL_FORMAT_UNSUPPORTED", exception.ErrorCode);
    }

    private async Task<(string SymbolPath, string FootprintPath)> WritePairAsync(string symbol, string footprint)
    {
        Directory.CreateDirectory(_root);
        var symbolPath = Path.Combine(_root, "用户导出的符号.json");
        var footprintPath = Path.Combine(_root, "用户导出的封装.json");
        await File.WriteAllTextAsync(symbolPath, symbol, Encoding.UTF8);
        await File.WriteAllTextAsync(footprintPath, footprint, Encoding.UTF8);
        return (symbolPath, footprintPath);
    }

    private static LocalEdaImportRequest CreateRequest(string symbolPath, string footprintPath) => new()
    {
        SymbolFilePath = symbolPath,
        FootprintFilePath = footprintPath,
        SourcePartId = "LOCAL-C100",
        ManufacturerPartNumber = "RES-0603-10K",
        Manufacturer = "Authorized Fixture",
        UserConfirmedAuthorization = true,
        DatasheetUrl = "https://example.test/datasheet.pdf",
        Parameters = new Dictionary<string, string> { ["Resistance"] = "10 kΩ" }
    };

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
