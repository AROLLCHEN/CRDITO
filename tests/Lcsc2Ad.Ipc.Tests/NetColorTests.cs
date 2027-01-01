using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Ipc;

namespace Lcsc2Ad.Ipc.Tests;

public sealed class NetColorTests
{
    [Theory]
    [InlineData("/POWER/+3V3", NetGroup.Power)]
    [InlineData("VBATT", NetGroup.Power)]
    [InlineData("P5V", NetGroup.Power)]
    [InlineData("DDR_VDDQ", NetGroup.Power)]
    [InlineData("0", NetGroup.Ground)]
    [InlineData("AGND", NetGroup.Ground)]
    [InlineData("CLK_OUT", NetGroup.Clock)]
    [InlineData("RESET_N", NetGroup.Reset)]
    [InlineData("USB_DP", NetGroup.Positive)]
    [InlineData("PCIE_RX_N", NetGroup.Negative)]
    [InlineData("CANH", NetGroup.Data)]
    [InlineData("CS_N", NetGroup.Other)]
    [InlineData("N123456", NetGroup.Other)]
    public void CategoriesComeFromNetNames(string name, NetGroup group)
        => Assert.Equal(group, NetColorRules.Classify(name));

    [Fact]
    public void MapColorsToActivePalette()
    {
        Assert.True(NetColorRules.TryRgb(" #ff8801 ", out var rgb));
        Assert.Equal(0xFF8801, rgb);
        Assert.False(NetColorRules.TryRgb("#AA", out _));
        Assert.False(NetColorRules.TryRgb("FF 000", out _));
        NetInk[] palette = [new(3, 0x0000FF), new(44, 0xFF8000)];
        Assert.Equal(44, NetColorRules.Nearest(palette, rgb).Index);
        foreach (var plan in NetColorRules.Plans)
        {
            var mapped = plan.Match(palette);
            Assert.All(mapped, ink => Assert.Contains(ink, palette));
            Assert.Equal((int)NetGroup.Other, mapped.Length);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutomaticColorsUseRealUniqueVisibleEntriesBeyondEight(bool dark)
    {
        var palette = NetColorRules.CapturePalette;
        var colors = NetColorRules.DistinctColors(palette, dark);
        Assert.True(colors.Length > 16);
        Assert.All(colors, ink => Assert.Contains(ink, palette));
        Assert.Equal(colors.Length, colors.DistinctBy(ink => ink.Rgb).Count());
        Assert.DoesNotContain(colors, ink => ink.Rgb == (dark ? 0 : 0xFFFFFF));
        Assert.Equal(colors, NetColorRules.DistinctColors(palette.Reverse().ToArray(), dark));
    }

    [Fact]
    public void BrightAndDarkVariantsDoNotDisplaceOtherHues()
    {
        NetInk[] palette = [new(1,0xFF0000), new(2,0x00FF00), new(3,0x0070DF), new(4,0xFF00FF),
            new(5,0x008000), new(6,0xFAC800), new(7,0x00FFFF)];
        var colors = NetColorRules.DistinctColors(palette, true);
        Assert.Equal(7, colors.Length);
        Assert.Equal(0x008000, colors[^1].Rgb);
    }

    [Fact]
    public void SimilarShadesComeAfterStrongAlternatives()
    {
        NetInk[] palette = [new(1,0xFF0000), new(2,0xFF0001), new(3,0x00FF00),
            new(4,0x00FFFF), new(5,0x00FFFF), new(6,0x000000)];
        var colors = NetColorRules.DistinctColors(palette, true);
        Assert.Equal(4, colors.Length);
        Assert.Contains(colors.Take(3), c => c.Index == 3);
        Assert.Contains(colors.Take(3), c => c.Index == 4);
        Assert.Empty(NetColorRules.DistinctColors([new(1,0xFFFFFF)], false));
    }

    private static NetSnapshot WithLayers() =>
        Read("D\tpcb.brd\nC\t1\t255\t0\t0\nC\t2\t0\t0\t255\nB\t10\t12\t22\nL\t1\t1\tETCH/TOP\nL\t2\t2\tETCH/BOTTOM\nN\t1\t0\t1\tVDD\nN\t2\t2\t1\tGND\nEND\n");

    [Fact]
    public void AutoAvoidsLayerColorsAndTheirNearbyShades()
    {
        NetInk[] palette = [new(1,0xFF0000),new(2,0xF72A21),new(3,0x00FF00),new(4,0xFF0000),new(5,0x114683)];
        var list = NetColorRules.DistinctColors(palette,true,[palette[0]],0x114683);
        Assert.Equal(3,Assert.Single(list).Index);
    }

    [Fact]
    public void StylesUseTheActualStackAndIgnoreConductorNames()
    {
        BoardLayer[] layers = [new(1,"ETCH/F.Cu",1), new(2,"ETCH/L2_GND",2), new(3,"PIN/L2_GND",1),
            new(4,"ETCH/POWER",1), new(5,"ETCH/B.Cu",1), new(6,"PLAN/POWER",1), new(7,"VIA CLASS/B.Cu",1)];
        var style = BoardColorStyle.Styles.Single(s=>s.Name.Contains("嘉立创"));
        var inks = new[]{style.Top,style.Bottom,style.Via,style.Inner[0],style.Inner[1]}.Select((rgb,i)=>new NetInk(i+1,rgb)).ToArray();
        var map = style.Match(layers,inks);
        Assert.Equal(new[]{1,4,4,5,2,5,3}, layers.Select(l => map[l.Key]));
    }

    [Fact]
    public void BoardWritesAreDisjointAndVerifiedAgainstBothSets()
    {
        var before = WithLayers();
        Assert.Equal(0x0A0C16, before.Background);
        var layerEdits = new Dictionary<int,int> { [1] = 2 };
        var netEdits = new Dictionary<int,int> { [1] = 1, [2] = 1 };
        Assert.Contains("\nlayers\n",NetSnapshot.Request(NetScope.Board,Token,before,layerEdits,NetColorTarget.Layers));
        Assert.Contains("\nwhole\n",NetSnapshot.Request(NetScope.Board,Token,before,netEdits,NetColorTarget.WholeBoard));
        Assert.Throws<InvalidOperationException>(() => NetSnapshot.Request(NetScope.Board,Token,before,layerEdits,NetColorTarget.WholeBoard));
        Assert.Throws<InvalidOperationException>(() => NetSnapshot.Request(NetScope.Board,Token,Read(),layerEdits,NetColorTarget.Layers));
        Assert.Throws<InvalidOperationException>(() => NetSnapshot.Request(NetScope.Board,Token,before,
            new Dictionary<int,int>{{1,0}},NetColorTarget.Layers));

        var style = before with { Layers = [before.Layers[0] with { Color=2 }, before.Layers[1]] };
        var whole = before with { Nets = before.Nets.Select(n=>n with { Color=1 }).ToArray() };
        style.Verify(before,layerEdits,NetColorTarget.Layers);
        whole.Verify(before,netEdits,NetColorTarget.WholeBoard);
        var both = style with { Nets=whole.Nets };
        Assert.Throws<InvalidDataException>(() => both.Verify(before,layerEdits,NetColorTarget.Layers));
        Assert.Throws<InvalidDataException>(() => both.Verify(before,netEdits,NetColorTarget.WholeBoard));
    }

    [Theory]
    [InlineData("PIN/INNER")]
    [InlineData("ETCH/")]
    [InlineData("PACKAGE GEOMETRY/TOP")]
    public void RejectOrphanedOrUnexpectedBoardLayers(string path)
        => Assert.Throws<InvalidDataException>(()=>Read($"D\tTest.brd\nC\t1\t255\t0\t0\nB\t0\t0\t0\nL\t1\t1\t{path}\nEND\n"));

    [Fact]
    public void OnlyCurrentAnnouncementsIdentifyAnAllegroSession()
    {
        var root=Directory.CreateTempSubdirectory("crdito-board-");
        var file=Path.Combine(root.FullName,"pcb-71.info");
        try
        {
            var encoding=System.Text.Encoding.UTF8;
            Assert.Null(AllegroBoard.Read(root.FullName,71,0,encoding));
            File.WriteAllText(file,"71\nD:/控制/PCB.brd\n",encoding);
            Assert.Null(AllegroBoard.Read(root.FullName,71,0,encoding));
            File.WriteAllText(file,"72\nD:/控制/PCB.brd\nEND\n",encoding);
            Assert.Null(AllegroBoard.Read(root.FullName,71,0,encoding));
            File.WriteAllText(file,"71\nD:/控制/PCB.brd\nEND\n",encoding);
            var stamp=File.GetLastWriteTimeUtc(file).Ticks;
            Assert.Null(AllegroBoard.Read(root.FullName,71,stamp+1,encoding));
            var board=Assert.IsType<AllegroBoard>(AllegroBoard.Read(root.FullName,71,stamp-1,encoding));
            Assert.Equal("pcb-71",board.Channel);
            Assert.Equal("PCB.brd",board.FileName);
            Assert.True(board.Matches(@"D:\控制\PCB.brd"));
        }
        finally
        {
            File.Delete(file);
            root.Delete();
        }
    }

    [Fact]
    public void IdenticalBoardNamesNeverShareAnEditorChannel()
    {
        var a=new AllegroBoard(71,10,"D:/bridge-a/PCB.brd");
        var b=new AllegroBoard(72,10,"D:/bridge-b/PCB.brd");
        Assert.NotEqual(a.Channel,b.Channel);
        var snapshot = (WithLayers() with { Drawing=a.Drawing }).Bind(a);
        Assert.Throws<InvalidOperationException>(()=>snapshot.Bind(b));
        Assert.Throws<InvalidOperationException>(()=>snapshot.Bind(a with { StartedUtcTicks=20 }));
        Assert.Throws<InvalidOperationException>(()=>snapshot.Bind(a with { Drawing=b.Drawing }));
        Assert.Throws<InvalidOperationException>(()=>snapshot.Bind(b with { Drawing=a.Drawing }));
    }

    private static readonly Guid Token = Guid.Parse("aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa");
    private const string Board = "D\tTest.brd\nC\t17\t16\t32\t48\nN\t1\t0\t1\tCLK[0];$name\nN\t2\t17\t1\tGND\nEND\n";
    private static NetSnapshot Read(string body = Board, NetScope scope = NetScope.Board) =>
        NetSnapshot.Parse(scope, Token, $"{Token:N}\n{body}");

    [Fact]
    public void OnlyKnownNumericIdsMayBeWritten()
    {
        var snapshot = Read();
        var id = Guid.NewGuid();
        var data = NetSnapshot.Request(NetScope.Board, id, snapshot, new Dictionary<int,int>{{1,17},{2,0}});
        Assert.Equal($"{id:N}\nboard\n{Token:N}\n2\n1 17\n2 0\n", data);
        Assert.Throws<InvalidOperationException>(() => NetSnapshot.Request(NetScope.Board, id, snapshot, new Dictionary<int,int>{{3,0}}));
        Assert.Throws<InvalidOperationException>(() => NetSnapshot.Request(NetScope.Board, id, snapshot, new Dictionary<int,int>{{1,1}}));
        Assert.Throws<InvalidOperationException>(() => NetSnapshot.Request(NetScope.Page, id, snapshot, new Dictionary<int,int>{{1,17}}));
        Assert.Equal($"{id:N}\ndesign\n-\n0\n", NetSnapshot.Request(NetScope.Design, id, null, null));
    }

    [Fact]
    public void VerifyByNetNameAndDrawingEvenAfterReordering()
    {
        var before = Read();
        var updated = Read("D\tTest.brd\nC\t17\t16\t32\t48\nN\t1\t17\t1\tGND\nN\t2\t17\t1\tCLK[0];$name\nEND\n");
        var changes = new Dictionary<int,int> { [1] = 17 };
        updated.Verify(before, changes);
        Assert.Throws<InvalidDataException>(() => before.Verify(before, changes));
        Assert.Throws<InvalidDataException>(() => (updated with { Drawing="Wrong.brd" }).Verify(before, changes));
        Assert.Throws<InvalidDataException>(() => (updated with { Scope=NetScope.Page }).Verify(before, changes));
    }

    [Fact]
    public void CaptureGroupsWireSegmentsAndAllowsMixedColors()
    {
        var page = Read("D\tSheet1\nN\t1\t-1\t16\t电源\nN\t2\t28\t3\tGND\nEND\n",NetScope.Page);
        Assert.Equal(16,page.Nets[0].Segments);
        Assert.Equal(-1,page.Nets[0].Color);
        Assert.Equal("#0000FF",page.Palette.Single(c => c.Index==28).Hex);
        Assert.Throws<InvalidDataException>(() => Read("D\tSheet1\nN\t1\t48\t1\tGND\nEND\n",NetScope.Page));
    }

    [Fact]
    public void RejectIncompleteExpiredAndAmbiguousReplies()
    {
        Assert.Throws<InvalidDataException>(() => Read(Board.Replace("END\n","")));
        Assert.Throws<InvalidDataException>(() => Read(Board.Replace("GND","CLK[0];$name")));
        Assert.Throws<InvalidDataException>(() => Read(Board.Replace("C\t17","C\t16")));
        Assert.Throws<InvalidDataException>(() => NetSnapshot.Parse(NetScope.Board,Guid.NewGuid(), $"{Token:N}\n{Board}"));
        Assert.Throws<InvalidOperationException>(() => Read("ERR\tSTALE\nEND\n"));
    }
}
