using System.Text;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public sealed class StepSurfaceMarkTests
{
    [Fact]
    public void RemovesCompleteBadgeButKeepsBodyAndPinOne()
    {
        var clean=new StepSurfaceMark(Example(),default).Clean();
        Assert.NotNull(clean);
        Assert.Contains("MANIFOLD_SOLID_BREP('SOIC14'",clean);
        Assert.Contains("MANIFOLD_SOLID_BREP('pin 1'",clean);
        Assert.DoesNotContain("MANIFOLD_SOLID_BREP('decoration'",clean);
        Assert.DoesNotContain("STYLED_ITEM",clean);
        Assert.Null(new StepSurfaceMark(clean,default).Clean());
    }

    [Fact]
    public void PartialTextOrThickGeometryIsNotRemoved()
    {
        Assert.Null(new StepSurfaceMark(Example(incomplete:true),default).Clean());
        Assert.Null(new StepSurfaceMark(Example(depth:1),default).Clean());
    }

    // Construct the edge incidence of a thin extrusion without a vendor file.
    private static string Example(bool incomplete=false,double depth=.001)
    {
        var sb=new StringBuilder("ISO-10303-21;\nDATA;\n");
        int last=0;
        int Add(string body)
        {
            sb.Append('#').Append(++last).Append('=').Append(body).AppendLine(";");
            return last;
        }
        string List(IEnumerable<int> ids)=>string.Join(",",ids.Select(i=>"#"+i));
        var plane=Add("PLANE('')");
        var body=Add($"MANIFOLD_SOLID_BREP('SOIC14',#{plane})");
        var pin=Add($"MANIFOLD_SOLID_BREP('pin 1',#{plane})");
        var solids=new List<int>{body,pin};
        void Glyph(int outer,int inner,double x,double y,double w=.13,double h=.2)
        {
            var sides=new List<int>();
            int Loop(int[] edges,string type)
            {
                var refs=edges.Select(edge=>Add($"ORIENTED_EDGE('',*,*,#{edge},.T.)"));
                var loop=Add($"EDGE_LOOP('',({List(refs)}))");
                return Add($"{type}('',#{loop},.T.)");
            }
            int Edge(int a,int b)=>Add($"EDGE_CURVE('',#{a},#{b},#{plane},.T.)");
            (int Top,int Bottom) Bound(int edges,string type)
            {
                var topPoints=new int[edges];var basePoints=new int[edges];var vertical=new int[edges];
                for(var j=0;j<edges;j++)
                {
                    var u=x+(j%2==0?-1:1)*w/2;
                    var v=y+(j%2==0?-1:1)*h/2;
                    var p=Add(FormattableString.Invariant($"CARTESIAN_POINT('',({u},{v},0))"));
                    var q=Add(FormattableString.Invariant($"CARTESIAN_POINT('',({u},{v},{depth}))"));
                    basePoints[j]=Add($"VERTEX_POINT('',#{p})");
                    topPoints[j]=Add($"VERTEX_POINT('',#{q})");
                    vertical[j]=Edge(basePoints[j],topPoints[j]);
                }
                var a=new int[edges];var b=new int[edges];
                for(int i=0;i<edges;i++)
                {
                    int j=(i+1)%edges;
                    a[i]=Edge(topPoints[i],topPoints[j]);b[i]=Edge(basePoints[i],basePoints[j]);
                    var rim=Loop([a[i],vertical[j],b[i],vertical[i]],"FACE_OUTER_BOUND");
                    sides.Add(Add($"ADVANCED_FACE('',(#{rim}),#{plane},.T.)"));
                }
                return (Loop(a,type),Loop(b,type));
            }
            var bounds=new List<(int Top,int Bottom)>{Bound(outer,"FACE_OUTER_BOUND")};
            if(inner>0)bounds.Add(Bound(inner,"FACE_BOUND"));
            var top=Add($"ADVANCED_FACE('',({List(bounds.Select(b=>b.Top))}),#{plane},.T.)");
            var bottom=Add($"ADVANCED_FACE('',({List(bounds.Select(b=>b.Bottom))}),#{plane},.F.)");
            var shell=Add($"CLOSED_SHELL('',(#{top},#{bottom},{List(sides)}))");
            var brep=Add($"MANIFOLD_SOLID_BREP('decoration',#{shell})");
            solids.Add(brep);
            var style=Add($"STYLED_ITEM('',(#{plane}),#{brep})");
            Add($"PRESENTATION_LAYER_ASSIGNMENT('','',(#{style}))");
        }
        Glyph(33,2,0,0,1,.7335);
        Glyph(6,0,.739,.197);Glyph(14,0,.888,.197);Glyph(12,0,1.074,.197);
        Glyph(7,7,1.265,.197);Glyph(8,6,1.466,.197);
        Glyph(12,0,.74,-.152);Glyph(14,8,.889,-.184);Glyph(21,0,1.043,-.184);
        Glyph(15,0,1.186,-.221);Glyph(12,0,1.35,-.152);Glyph(7,7,1.541,-.152);
        if (!incomplete) Glyph(8,6,1.742,-.152);
        Add($"ADVANCED_BREP_SHAPE_REPRESENTATION('IC',({List(solids)}),#{plane})");
        return sb.Append("ENDSEC;\nEND-ISO-10303-21;").ToString();
    }
}
