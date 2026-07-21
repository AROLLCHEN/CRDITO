using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public static class MockGoldenNaming
{
    public static string GetSlug(ComponentRecord component) => component.SourcePartId switch
    {
        "C-MOCK-0603-R" => "0603-resistor",
        "C-MOCK-0402-C" => "0402-capacitor",
        "C-MOCK-SOT23-Q" => "sot23-transistor",
        "C-MOCK-SOIC8-IC" => "soic8-ic",
        "C-MOCK-QFN32-IC" => "qfn32-exposed-pad",
        "C-MOCK-DIP8-IC" => "dip8-ic",
        "C-MOCK-USBC" => "usb-type-c",
        "C-MOCK-QUAD-OPAMP" => "quad-opamp",
        "C-MOCK-DIODE" => "polarized-diode",
        "C-MOCK-SLOT-CONN" => "slotted-connector",
        _ => throw new ArgumentOutOfRangeException(nameof(component), component.SourcePartId, "未知 Mock 器件。")
    };
}
