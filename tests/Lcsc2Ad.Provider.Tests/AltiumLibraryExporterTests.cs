using System.Text.Json;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;
using OriginalCircuit.Altium.Models.Sch;
using OriginalCircuit.Altium.Serialization.Readers;
using OriginalCircuit.Eda.Primitives;
using AltiumPinOrientation = OriginalCircuit.Eda.Enums.PinOrientation;
using AltiumPcbPad = OriginalCircuit.Altium.Models.Pcb.PcbPad;
using CorePinElectricalType = Lcsc2Ad.Core.Models.PinElectricalType;

namespace Lcsc2Ad.Provider.Tests;

public sealed class AltiumLibraryExporterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SolidBodyIsBehindThePinsInNativeDrawingOrder(bool direct)
    {
        var root = Directory.CreateTempSubdirectory("ad-drawing-");
        try
        {
            var result = direct
                ? await DirectLibraryExporter.ExportAsync(CreateComponent(), root.FullName)
                : AltiumLibraryExporter.Export(CreateComponent(), root.FullName);
            // The high-level reader separates pins and shapes and loses z-order.
            using var file = OpenMcdf.RootStorage.OpenRead(result.SchematicLibraryPath);
            using var data = file.OpenStorage("STRICT-IC").OpenStream("Data");
            using var reader = new BinaryReader(data);
            string ReadText()
            {
                var size = reader.ReadInt32();
                Assert.InRange(size, 1, 0xffffff);
                return System.Text.Encoding.Latin1.GetString(reader.ReadBytes(size));
            }
            Assert.StartsWith("|RECORD=1|", ReadText());
            var rectangle = ReadText();
            Assert.StartsWith("|RECORD=14|", rectangle);
            Assert.Contains("|IsSolid=T", rectangle);
            Assert.Contains("|Color=128|AreaColor=11599871", rectangle);
            Assert.DoesNotContain("|LineWidth=2", rectangle);
            using var input = File.OpenRead(result.SchematicLibraryPath);
            var symbol = Assert.IsType<SchComponent>(Assert.Single(new SchLibReader().Read(input).Components));
            Assert.Equal(["VIN", "GND"], symbol.Pins.Cast<SchPin>().Select(p => p.Name));
            Assert.All(symbol.Pins.Cast<SchPin>(), p => Assert.True(p.ShowName && p.ShowDesignator && p.Color == 0));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Export_WritesAndReadsBackStrictLibrariesWithPins()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-altium-{Guid.NewGuid():N}");
        try
        {
            var result = AltiumLibraryExporter.Export(CreateComponent(), directory);

            Assert.True(File.Exists(result.SchematicLibraryPath));
            Assert.True(File.Exists(result.PcbLibraryPath));
            using (var file = OpenMcdf.RootStorage.OpenRead(result.PcbLibraryPath))
            using (var data = file.OpenStorage("Library").OpenStream("Data"))
            using (var reader = new BinaryReader(data))
            {
                var header = System.Text.Encoding.ASCII.GetString(reader.ReadBytes(reader.ReadInt32()));
                Assert.Contains("|KIND=Protel_Advanced_PCB_Library|", header);
                Assert.Contains("|V9_MASTERSTACK_ID=", header);
                Assert.Contains("|V9_STACK_LAYER4_NAME=Dielectric 1|", header);
                Assert.Equal(1, reader.ReadInt32());
            }
            Assert.True(File.Exists(result.ValidationReportPath));
            Assert.Equal(2, result.PinCount);
            Assert.Equal(3, result.PadCount);

            using var input = File.OpenRead(result.SchematicLibraryPath);
            var component = Assert.IsType<SchComponent>(Assert.Single(new SchLibReader().Read(input).Components));
            Assert.Equal("STRICT-IC", component.Name);
            Assert.Equal("STRICT-IC", component.LibReference);
            var pins = component.Pins.Cast<SchPin>().OrderBy(pin => pin.Designator).ToArray();
            Assert.Equal(["1", "2"], pins.Select(pin => pin.Designator));
            Assert.Equal(["VIN", "GND"], pins.Select(pin => pin.Name));
            Assert.Equal(-2.5, pins[0].Location.X.ToMm(), 3);
            Assert.Equal(1, pins[0].Location.Y.ToMm(), 3);
            Assert.Equal(AltiumPinOrientation.Left, pins[0].Orientation);
            Assert.Equal(2.5, pins[1].Location.X.ToMm(), 3);
            Assert.Equal(-1, pins[1].Location.Y.ToMm(), 3);
            Assert.Equal(AltiumPinOrientation.Right, pins[1].Orientation);
            Assert.All(pins, pin =>
            {
                Assert.True(pin.ShowName);
                Assert.True(pin.ShowDesignator);
            });

            using var report = JsonDocument.Parse(File.ReadAllText(result.ValidationReportPath));
            Assert.True(report.RootElement.GetProperty("passed").GetBoolean());
            var footprintReport = report.RootElement.GetProperty("footprint");
            Assert.True(footprintReport.GetProperty("pinPadMappingExact").GetBoolean());
            var pads = footprintReport.GetProperty("pads").EnumerateArray().ToArray();
            Assert.Equal(3, pads.Length);
            Assert.Equal("1", pads[0].GetProperty("designator").GetString());
            Assert.Equal("RoundedRectangle", pads[0].GetProperty("shape").GetString());
            Assert.Equal(1200, pads[0].GetProperty("sizeUm").GetProperty("width").GetInt64());
            Assert.Equal(600, pads[0].GetProperty("sizeUm").GetProperty("height").GetInt64());
            Assert.Equal(25, pads[0].GetProperty("cornerRadiusPercentage").GetByte());
            Assert.Equal(1, pads[0].GetProperty("layerId").GetInt32());
            Assert.Equal(JsonValueKind.Null, pads[0].GetProperty("hole").ValueKind);
            Assert.Equal("Round", pads[1].GetProperty("hole").GetProperty("shape").GetString());
            Assert.Equal(700, pads[1].GetProperty("hole").GetProperty("diameterUm").GetInt64());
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
    public void Export_RejectsPinPadNumberMismatchWithoutPublishingFiles()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-altium-{Guid.NewGuid():N}");
        try
        {
            var component = CreateComponent();
            component = component with
            {
                Footprint = component.Footprint! with
                {
                    Pads = component.Footprint.Pads.Select(pad => pad.Number == "2" ? pad with { Number = "3" } : pad).ToArray()
                }
            };

            var error = Assert.Throws<InvalidDataException>(() => AltiumLibraryExporter.Export(component, directory));
            Assert.Contains("编号不一致", error.Message);
            Assert.Empty(Directory.Exists(directory) ? Directory.EnumerateFiles(directory) : []);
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
    public void Export_PreservesMultipleSchematicUnitsInSchLib()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-altium-{Guid.NewGuid():N}");
        try
        {
            var source = CreateComponent();
            var component = source with
            {
                Symbol = source.Symbol! with
                {
                    Pins = source.Symbol.Pins.Select((pin, index) => pin with { UnitIndex = index + 1 }).ToArray(),
                    Lines = source.Symbol.Lines.Select((line, index) => line with { UnitIndex = index + 1 }).ToArray(),
                    Rectangles = source.Symbol.Rectangles.Select(rectangle => rectangle with { UnitIndex = 1 }).ToArray(),
                    UnitCount = 2
                }
            };

            var result = AltiumLibraryExporter.Export(component, directory);
            using var input = File.OpenRead(result.SchematicLibraryPath);
            var libraryComponent = Assert.IsType<SchComponent>(Assert.Single(new SchLibReader().Read(input).Components));
            Assert.Equal(2, libraryComponent.PartCount);
            Assert.Equal([1, 2], libraryComponent.Pins.Cast<SchPin>().OrderBy(pin => pin.Designator).Select(pin => pin.OwnerPartId));

            using var report = JsonDocument.Parse(File.ReadAllText(result.ValidationReportPath));
            Assert.Equal(2, report.RootElement.GetProperty("schematic").GetProperty("unitCount").GetInt32());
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
    public void Export_RejectsDuplicatePinNumbers()
    {
        var component = CreateComponent();
        component = component with
        {
            Symbol = component.Symbol! with
            {
                Pins = component.Symbol.Pins.Select(pin => pin with { Number = "1" }).ToArray()
            }
        };

        var error = Assert.Throws<InvalidDataException>(() => AltiumLibraryExporter.Export(component, Path.GetTempPath()));
        Assert.Contains("重复", error.Message);
    }

    [Fact]
    public void Export_AcceptsAltiumCanonicalizedSlotRotation()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-slot-{Guid.NewGuid():N}");
        try
        {
            var source = CreateComponent();
            var component = source with
            {
                Footprint = source.Footprint! with
                {
                    Pads = source.Footprint.Pads.Select(pad => pad.Number == "2"
                        ? pad with { HoleSize = new SizeUm(1200, 600) }
                        : pad).ToArray()
                }
            };

            var result = AltiumLibraryExporter.Export(component, directory);

            Assert.True(File.Exists(result.PcbLibraryPath));
            using var report = JsonDocument.Parse(File.ReadAllText(result.ValidationReportPath));
            var slot = report.RootElement.GetProperty("footprint").GetProperty("pads")
                .EnumerateArray().Single(pad => pad.GetProperty("designator").GetString() == "2")
                .GetProperty("hole");
            Assert.Equal("Slot", slot.GetProperty("shape").GetString());
            Assert.Equal(0, slot.GetProperty("rotationDegrees").GetDouble());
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
    public void Export_WritesSlotRotationRelativeToTheSourcePad()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-slot-orientation-{Guid.NewGuid():N}");
        try
        {
            var source = CreateComponent();
            var component = source with
            {
                Footprint = source.Footprint! with
                {
                    Pads = source.Footprint.Pads.Select(pad => pad.Number == "2"
                        ? pad with
                        {
                            RotationDegrees = 90,
                            HoleSize = new SizeUm(1200, 600)
                        }
                        : pad).ToArray()
                }
            };

            var result = AltiumLibraryExporter.Export(component, directory);

            using var report = JsonDocument.Parse(File.ReadAllText(result.ValidationReportPath));
            var slot = report.RootElement.GetProperty("footprint").GetProperty("pads")
                .EnumerateArray().Single(pad => pad.GetProperty("designator").GetString() == "2")
                .GetProperty("hole");
            Assert.Equal(0, slot.GetProperty("rotationDegrees").GetDouble());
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
    public void Export_WritesRotatedOvalSlotInBoardCoordinates()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-slot-oval-{Guid.NewGuid():N}");
        try
        {
            var source = CreateComponent();
            var component = source with
            {
                Footprint = source.Footprint! with
                {
                    Pads = source.Footprint.Pads.Select(pad => pad.Number == "2"
                        ? pad with
                        {
                            Size = new SizeUm(1500, 2200),
                            Shape = PadShape.Oval,
                            RotationDegrees = 90,
                            HoleSize = new SizeUm(1400, 900)
                        }
                        : pad).ToArray()
                }
            };

            var result = AltiumLibraryExporter.Export(component, directory);

            Assert.True(File.Exists(result.PcbLibraryPath));
            using var pcbInput = File.OpenRead(result.PcbLibraryPath);
            var writtenPad = Assert.IsType<AltiumPcbPad>(new PcbLibReader().Read(pcbInput).Components.Single().Pads.Single(pad => pad.Designator == "2"));
            Assert.Equal(0, writtenPad.HoleRotation);
            using var report = JsonDocument.Parse(File.ReadAllText(result.ValidationReportPath));
            var slot = report.RootElement.GetProperty("footprint").GetProperty("pads")
                .EnumerateArray().Single(pad => pad.GetProperty("designator").GetString() == "2")
                .GetProperty("hole");
            Assert.Equal(0, slot.GetProperty("rotationDegrees").GetDouble());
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
    public void Export_ValidatesMultiplePhysicalPadsSharingOneDesignator()
    {
        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-repeated-pad-{Guid.NewGuid():N}");
        try
        {
            var source = CreateComponent();
            var sharedPad = source.Footprint!.Pads.Single(pad => pad.Number == "2");
            var component = source with
            {
                Footprint = source.Footprint with
                {
                    Pads = source.Footprint.Pads.Append(sharedPad with
                    {
                        Center = sharedPad.Center with { X = sharedPad.Center.X + 2_000 }
                    }).ToArray()
                }
            };

            var result = AltiumLibraryExporter.Export(component, directory);

            using var input = File.OpenRead(result.PcbLibraryPath);
            var written = new PcbLibReader().Read(input).Components.Single().Pads
                .Where(pad => pad.Designator == "2")
                .ToArray();
            Assert.Equal(2, written.Length);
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
    public void ValidatePads_AllowsMultipleElectricalPrimitivesForCustomGeometry()
    {
        var expected = new FootprintModel(
            [
                new PadModel(
                    "2",
                    new PointUm(-1_337, 0),
                    new SizeUm(3_679, 1_900),
                    PadKind.SurfaceMount,
                    PadShape.Rectangle,
                    HasCustomGeometry: true)
            ],
            [],
            new BoundingBoxUm(-3_200, -950, 2_200, 950),
            new PointUm(0, 0));
        var actual = new[]
        {
            new AltiumPcbPad
            {
                Designator = "2",
                Location = new CoordPoint(Coord.FromMm(-2.4), Coord.FromMm(-0.35)),
                Layer = 1,
                IsPlated = false
            },
            new AltiumPcbPad
            {
                Designator = "2",
                Location = new CoordPoint(Coord.FromMm(0.82), Coord.FromMm(0.35)),
                Layer = 1,
                IsPlated = false
            }
        };

        AltiumLibraryExporter.ValidatePads(expected, actual);
    }

    private static ComponentRecord CreateComponent() => new()
    {
        Source = "test",
        SourcePartId = "C-STRICT-1",
        ManufacturerPartNumber = "STRICT-IC",
        Manufacturer = "Test",
        Name = "Strict test IC",
        Description = "Exporter round-trip fixture",
        PackageName = "TEST-SO2",
        ModelVersion = "test-1",
        ContentHash = "fixture",
        Symbol = new SymbolModel(
        [
            new SymbolPin("1", "VIN", new PointUm(-5000, 1000), 2500, PinOrientation.Right, CorePinElectricalType.Input),
            new SymbolPin("2", "GND", new PointUm(5000, -1000), 2500, PinOrientation.Left, CorePinElectricalType.Power)
        ],
        [
            new GraphicLine(new PointUm(-2500, -2500), new PointUm(2500, -2500)),
            new GraphicLine(new PointUm(2500, -2500), new PointUm(2500, 2500))
        ],
        [new GraphicRectangle(new PointUm(-2500, 2500), new PointUm(2500, -2500))],
        new BoundingBoxUm(-5000, -2500, 5000, 2500)),
        Footprint = new FootprintModel(
        [
            new PadModel("1", new PointUm(-1000, 0), new SizeUm(1200, 600), PadKind.SurfaceMount, PadShape.RoundedRectangle),
            new PadModel("2", new PointUm(1000, 0), new SizeUm(1400, 1400), PadKind.ThroughHole, PadShape.Circle, HoleSize: new SizeUm(700, 700)),
            new PadModel("", new PointUm(0, 2500), new SizeUm(1200, 1200), PadKind.NonPlatedThroughHole, PadShape.Circle, HoleSize: new SizeUm(800, 800), IsMechanical: true)
        ],
        [new GraphicLine(new PointUm(-2500, -1500), new PointUm(2500, -1500), 150)],
        new BoundingBoxUm(-2500, -1500, 2500, 3100),
        new PointUm(0, 0))
    };
}
