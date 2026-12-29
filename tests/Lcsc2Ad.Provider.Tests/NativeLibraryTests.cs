using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public sealed class NativeLibraryTests
{
    [Fact]
    public void CadenceFolders_KeepDistinctRevisionsAndOnlyCombineSiblingDrawings()
    {
        var root = Directory.CreateTempSubdirectory("crdito-index-");
        try
        {
            var a = root.CreateSubdirectory("模拟 1");
            var b = root.CreateSubdirectory("模拟 2");
            foreach (var path in new[] { "QFN.32.PSM", "qfn.32.dra", "pad.pad", "QFN.32.dra.bak" })
                File.Create(Path.Combine(a.FullName, path)).Dispose();
            File.Create(Path.Combine(b.FullName, "QFN.32.psm")).Dispose();
            var index = CadenceFolderIndex.Scan(root.FullName, default);
            Assert.Equal(2, index.Items.Length);
            Assert.Equal(["DRA", "PSM"], index.Find(" Qfn.32.PSM ").Select(x => x.Kind));
            Assert.Equal(2, index.Find("Qfn.32").Count());
            Assert.Empty(index.Find("QFN"));
            Assert.Throws<OperationCanceledException>(() => CadenceFolderIndex.Scan(root.FullName, new(true)));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Allegro_UsesBothSilkLayersAndPreservesNativePadAxesAndClosedShapes()
    {
        var result = CadenceLandPattern.Parse([
            "S!A!1!TOP!f!!OBLONG_Y!0.588!1.8!0!0!",
            "S!B!1!BOTTOM!f!!ROUNDED_RECT!0.3031!0.324!0!0!"],
            ["J!test!date!0!0!20000!15000!0.1!mm!", "S!5!1.905!2.5999!A!0!", "S!2!0!0!B!90!"],
            ["S!PACKAGE GEOMETRY!SILKSCREEN_TOP!ARC!-1.7549!-1.016!-1.7549!-1.016!-1.905!-1.016!0.1501!0.3000!CLOCKWISE!",
             "S!PACKAGE GEOMETRY!SILKSCREEN_BOTTOM!ARC!1!0!0!1!0!0!1!0.1!CLOCKWISE!",
             "S!PACKAGE GEOMETRY!SILKSCREEN_TOP!LINE!0!0!0!1!0!",
             "S!PACKAGE GEOMETRY!SILKSCREEN_TOP!LINE!0!1!1!0!0!",
             "S!PACKAGE GEOMETRY!SILKSCREEN_TOP!LINE!1!0!0!0!0!",
             "S!PACKAGE GEOMETRY!SILKSCREEN_BOTTOM!LINE!0!1!1!1!0.15!"],false);
        Assert.Null(result.Notice);
        var scene=result.Scene!;
        Assert.Equal(100,scene.Pads[0].CornerRadiusPercentage);
        Assert.Equal(25,scene.Pads[1].CornerRadiusPercentage);
        Assert.Equal(90,scene.Pads[1].Rotation);
        Assert.Equal(360,scene.Arcs[0].EndAngle);
        Assert.Equal(90,scene.Arcs[1].StartAngle);
        Assert.Equal(34,scene.Arcs[1].Layer);
        Assert.Equal(34,Assert.Single(scene.Tracks).Layer);
        Assert.Equal(3,Assert.Single(scene.Regions).Outline.Count);
    }

    [Fact]
    public void Allegro_PreservesAnglePadOffsetAndDrillAndSubtractsBoardOrigin()
    {
        var result = CadenceLandPattern.Parse([
            "S!A!1!TOP!f!!SQUARE!60!60!4!0!",
            "S!A!2!~DRILL!f!!36!0!0!0!0!",
            "S!B!1!BOTTOM!f!!RECTANGLE!50!100!0!0!"],
            ["J!test!date!0!0!20000!15000!0.1!mils!", "S!1!5000!5000!A!90!", "S!2!5100!5000!B!0!"],
            ["S!PACKAGE GEOMETRY!SILKSCREEN_TOP!LINE!5000!5000!5100!5000!6!"],true);
        Assert.Equal(2,result.Pads.Length);
        Assert.Equal(0.1016,result.Pads[0].Y,5);
        Assert.Equal(0.9144,result.Pads[0].Hole,5);
        Assert.Equal(90,result.Pads[0].Rotation);
        Assert.Equal("BOTTOM",result.Pads[1].Layer);
        Assert.Equal(2.54,result.Pads[1].X,5);
        Assert.Equal(2.54,Assert.Single(result.Lines).X2,5);
        var scene = Assert.IsType<Lcsc2Ad.Core.Models.AltiumFootprintPreviewScene>(result.Scene);
        Assert.Equal(74, scene.Pads[0].Layer);
        Assert.Equal(360000L, scene.Pads[0].HoleSize);
        Assert.Equal(90, scene.Pads[0].Rotation);
        Assert.Equal(40000L, scene.Pads[0].Location.Y);
        Assert.Equal(32, scene.Pads[1].Layer);
        Assert.Equal(1000000L, scene.Pads[1].Location.X);
        Assert.Equal(1000000L, Assert.Single(scene.Tracks).End.X);
    }

    [Fact]
    public void Allegro_RejectsUnknownUnitsAndEmptyGeometry()
    {
        Assert.Throws<InvalidDataException>(()=>CadenceLandPattern.Parse([],["J!a!b!0!0!1!1!1!unknown!"],[],false));
        Assert.Throws<InvalidDataException>(()=>CadenceLandPattern.Parse([],["J!a!b!0!0!1!1!1!mm!"],[],false));
    }
}
