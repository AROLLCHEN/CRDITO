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

    [Fact]
    public void MultiplePhysicalPadsMayShareOneSchematicPin()
    {
        var original = MockComponentFactory.CreateUsbTypeCConnector();
        var electricalPad = Assert.Single(original.Footprint!.Pads.Where(pad => !pad.IsMechanical).Take(1));
        var duplicateContact = electricalPad with
        {
            Center = electricalPad.Center with { X = electricalPad.Center.X + 1_000 }
        };
        var component = original with
        {
            Footprint = original.Footprint with
            {
                Pads = original.Footprint.Pads.Append(duplicateContact).ToArray()
            }
        };

        var result = ModelValidator.Validate(component);

        Assert.True(result.CanImport);
        Assert.DoesNotContain(result.Issues, issue => issue.Code == "E_VALIDATE_PAD_DUPLICATE");
    }

    [Fact]
    public void RepeatedPhysicalPadsStillRequireAMatchingSchematicPin()
    {
        var original = MockComponentFactory.CreateUsbTypeCConnector();
        var electricalPad = Assert.Single(original.Footprint!.Pads.Where(pad => !pad.IsMechanical).Take(1));
        var invalidPad = electricalPad with { Number = "SHIELD-NOT-IN-SYMBOL" };
        var component = original with
        {
            Footprint = original.Footprint with
            {
                Pads = original.Footprint.Pads.Append(invalidPad).Append(invalidPad).ToArray()
            }
        };

        var result = ModelValidator.Validate(component);

        Assert.False(result.CanImport);
        Assert.Contains(result.Issues, issue =>
            issue.Code == "E_VALIDATE_PIN_PAD_MISMATCH" &&
            issue.ObjectId == "SHIELD-NOT-IN-SYMBOL");
    }
}
