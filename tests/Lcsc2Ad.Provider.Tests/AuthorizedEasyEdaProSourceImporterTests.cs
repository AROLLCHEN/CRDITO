using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public sealed class AuthorizedEasyEdaProSourceImporterTests
{
    [Fact]
    public void Import_ReadsAuthorizedProFilesAndBuildsValidComponent()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-authorized-pro-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var symbolPath = Path.Combine(directory, "symbol.jsonl");
            var footprintPath = Path.Combine(directory, "footprint.jsonl");
            File.WriteAllText(symbolPath, """
                ["PART","unit",{"BBOX":[-10,-10,10,10]}]
                ["PIN","p1",0,0,-10,0,10,0]
                ["ATTR","", "p1", "NUMBER", "1"]
                ["ATTR","", "p1", "NAME", "IN"]
                """);
            File.WriteAllText(footprintPath, """
                ["DOCTYPE","FOOTPRINT","1.8"]
                ["PAD","p1",0,"",1,"1",0,0,0,null,["RECT",20,10],[],0,0,0,1,0,0,0,0,0,0]
                """);

            var component = AuthorizedEasyEdaProSourceImporter.Import(new AuthorizedEasyEdaProSource(
                "C123456", symbolPath, footprintPath, ManufacturerPartNumber: "TEST-PART", PackageName: "TEST-1"));

            Assert.Equal("C123456", component.SourcePartId);
            Assert.Equal("TEST-PART", component.ManufacturerPartNumber);
            Assert.Equal("1", Assert.Single(component.Symbol!.Pins).Number);
            Assert.Equal("1", Assert.Single(component.Footprint!.Pads).Number);
            Assert.True(ModelValidator.Validate(component).CanImport);
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public void Import_RejectsMissingSourceFile()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"lcsc2ad-missing-{Guid.NewGuid():N}.jsonl");
        var exception = Assert.Throws<FileNotFoundException>(() => AuthorizedEasyEdaProSourceImporter.Import(
            new AuthorizedEasyEdaProSource("C123456", missing, missing)));

        Assert.Contains("SymbolPath", exception.Message, StringComparison.Ordinal);
    }
}
