using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Core.Tests;

public sealed class ModelValidatorTests
{
    [Fact]
    public void AllMockComponents_AreImportable()
    {
        var failures = MockComponentFactory.CreateAll()
            .Select(component => (component.SourcePartId, Result: ModelValidator.Validate(component)))
            .Where(item => !item.Result.CanImport)
            .ToArray();

        Assert.Empty(failures);
    }

    [Fact]
    public void DuplicatePin_IsRejected()
    {
        var original = MockComponentFactory.Create0603Resistor();
        var duplicatePin = original.Symbol!.Pins[0] with { Name = "DUPLICATE" };
        var invalid = original with
        {
            Symbol = original.Symbol with { Pins = original.Symbol.Pins.Append(duplicatePin).ToArray() }
        };

        var result = ModelValidator.Validate(invalid);
        Assert.False(result.CanImport);
        Assert.Contains(result.Issues, issue => issue.Code == "E_VALIDATE_PIN_DUPLICATE");
    }

    [Fact]
    public void MechanicalPads_DoNotRequireSymbolPins()
    {
        var component = MockComponentFactory.CreateUsbTypeCConnector();
        var result = ModelValidator.Validate(component);
        Assert.True(result.CanImport);
        Assert.Contains(component.Footprint!.Pads, pad => pad.IsMechanical);
    }
}
