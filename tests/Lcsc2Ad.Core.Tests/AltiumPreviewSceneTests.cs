using System.Text.Json;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Tests;

public sealed class AltiumPreviewSceneTests
{
    [Fact]
    public void ConvertsAltiumRawCoordinatesToMillimeters()
    {
        Assert.Equal(25.4, AltiumPreviewUnits.RawToMillimeters(10_000_000), precision: 6);
    }

    [Fact]
    public void DeserializesNpnpPostConversionSceneContract()
    {
        const string json = """
        {
          "schema_version": 1,
          "coordinate_system": "altium-raw-y-up",
          "schematic": {
            "part_count": 2,
            "designator": {
              "text": "U?",
              "location": { "x": -2000000, "y": 1500000 },
              "color_bgr": 8388608
            },
            "comment": {
              "text": "AD9834",
              "location": { "x": -2000000, "y": -1500000 },
              "color_bgr": 8388608
            },
            "pins": [{
              "designator": "1",
              "name": "IN",
              "location": { "x": 1000000, "y": 0 },
              "length": 1000000,
              "orientation": 2,
              "show_name": true,
              "show_designator": true,
              "part": 1
            }]
          },
          "footprint": {
            "pads": [{
              "designator": "1",
              "location": { "x": -315000, "y": -157500 },
              "size_top": { "x": 300000, "y": 400000 },
              "hole_size": 0,
              "shape_top": 2,
              "rotation": 90,
              "plated": false,
              "layer": 1,
              "hole_type": 0,
              "hole_slot_length": 0,
              "hole_rotation": 0,
              "corner_radius_percentage": 0
            }],
            "tracks": [],
            "arcs": [],
            "regions": [{
              "layer": 65,
              "outline": [{ "x": 0, "y": 0 }, { "x": 10, "y": 0 }, { "x": 0, "y": 10 }],
              "kind": 0,
              "additional_params": [["V7_LAYER", "TOP"]]
            }]
          }
        }
        """;

        var scene = JsonSerializer.Deserialize<AltiumPreviewScene>(json);

        Assert.NotNull(scene);
        Assert.Equal(1, scene.SchemaVersion);
        Assert.Equal(2, scene.Schematic!.PartCount);
        Assert.Equal("U?", scene.Schematic.Designator!.Text);
        Assert.Equal(-2_000_000, scene.Schematic.Designator.Location.X);
        Assert.Equal(8_388_608, scene.Schematic.Designator.ColorBgr);
        Assert.Equal("AD9834", scene.Schematic.Comment!.Text);
        Assert.Equal(-1_500_000, scene.Schematic.Comment.Location.Y);
        Assert.Equal("IN", Assert.Single(scene.Schematic.Pins).Name);
        Assert.Equal(90, Assert.Single(scene.Footprint!.Pads).Rotation);
        Assert.Equal("TOP", Assert.Single(scene.Footprint.Regions).AdditionalParameters[0][1]);
    }
}
