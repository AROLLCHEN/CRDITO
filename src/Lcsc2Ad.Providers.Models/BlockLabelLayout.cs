using System.Runtime.CompilerServices;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

// Plan the body before drawing native pin text. Units here are 10 mil. New
// clearances are multiples of the schematic grid, including at the corners.
public static class BlockLabelLayout
{
    internal readonly record struct Lead(int X, int Y, bool Vertical, string Name);
    internal readonly record struct Growth(int Left, int Top, int Width, int Height);
    private static int Grid(int value) => (Math.Max(0,value)+9)/10*10;

    internal static Growth Measure(int width, int height, Lead[] pins)
    {
        if (pins.Any(p => p.X<0 || p.Y<0 || p.X>width || p.Y>height ||
            (p.Vertical ? p.Y!=0 && p.Y!=height : p.X!=0 && p.X!=width))) return default;
        var across=pins.Where(p=>!p.Vertical).ToArray();
        var down=pins.Where(p=>p.Vertical).ToArray();
        static int Span(Lead p) => CaptureSymbolLayout.Span(p.Name);
        static int Required(Lead[] leads, bool vertical) => leads.GroupBy(p=>vertical ? p.X : p.Y)
            .Select(row=>row.GroupBy(p=>vertical ? p.Y : p.X).Sum(side=>side.Max(Span)+6)+8)
            .DefaultIfEmpty().Max();

        int left=0, right=0, top=0, bottom=0;
        foreach (var h in across)
        foreach (var v in down)
        {
            var dx=Span(h)+11-Math.Abs(v.X-h.X);
            var dy=Span(v)+11-Math.Abs(h.Y-v.Y);
            if (dx<=0 || dy<=0) continue;
            // Resolve perpendicular names along the less expensive axis.
            if (dx<=dy)
            {
                if (h.X==0) left=Math.Max(left,Grid(dx));
                else right=Math.Max(right,Grid(dx));
            }
            else if (v.Y==0) top=Math.Max(top,Grid(dy));
            else bottom=Math.Max(bottom,Grid(dy));
        }
        return new(left,top,Math.Max(left+right,Grid(Required(across,false)-width)),
            Math.Max(top+bottom,Grid(Required(down,true)-height)));
    }

    private static readonly ConditionalWeakTable<SymbolModel,SymbolModel> Layouts=new();

    public static SymbolModel? ForAltium(ComponentRecord part, bool names)
    {
        if (!names || part.Symbol is not { Rectangles.Count: > 0, Lines.Count: 0 } symbol ||
            part.PreviewScene?.Schematic is not { Labels.Count:0, Arcs.Count:0, Ellipses.Count:0, Polylines.Count:0 })
            return null;
        var layout=Layouts.GetValue(symbol,Fit);
        return ReferenceEquals(layout,symbol) ? null : layout;
    }

    private static SymbolModel Fit(SymbolModel model)
    {
        if (model.Rectangles.Count!=model.UnitCount) return model;
        var pins=model.Pins.ToArray();
        var rectangles=model.Rectangles.ToArray();
        var bounds=model.BoundingBox;
        var changed=false;
        const int unit=254;
        foreach (var group in pins.Select((pin,index)=>(pin,index)).GroupBy(x=>x.pin.UnitIndex))
        {
            int index=Array.FindIndex(rectangles,r=>r.UnitIndex==group.Key);
            if (index<0 || group.Count()<3 || group.Any(x=>!x.pin.IsVisible)) continue;
            var rect=rectangles[index];
            var left=Math.Min(rect.TopLeft.X,rect.BottomRight.X);
            var top=Math.Max(rect.TopLeft.Y,rect.BottomRight.Y);
            static int ToUnits(long value) => (int)Math.Round(value/(double)unit);
            var width=ToUnits(Math.Abs(rect.TopLeft.X-rect.BottomRight.X));
            var height=ToUnits(Math.Abs(rect.TopLeft.Y-rect.BottomRight.Y));
            var leads=group.Select(x=>
            {
                var p=AltiumLibraryExporter.PinInnerPoint(x.pin);
                return new Lead(ToUnits(p.X-left),ToUnits(top-p.Y),
                    x.pin.Orientation is PinOrientation.Up or PinOrientation.Down,x.pin.Name);
            }).ToArray();
            var growth=Measure(width,height,leads);
            if (growth==default) continue;
            changed=true;
            var dx=unit*growth.Width;
            var dy=unit*growth.Height;
            PointUm Resize(PointUm p) => new(p.X==left ? p.X : p.X+dx,p.Y==top ? p.Y : p.Y-dy);
            rectangles[index]=rect with {TopLeft=Resize(rect.TopLeft),BottomRight=Resize(rect.BottomRight)};
            bounds=bounds with {MaximumX=Math.Max(bounds.MaximumX,Math.Max(rect.TopLeft.X,rect.BottomRight.X)+dx),
                MinimumY=Math.Min(bounds.MinimumY,Math.Min(rect.TopLeft.Y,rect.BottomRight.Y)-dy)};
            foreach(var (pin,i) in group)
            {
                var point=pin.ConnectionPoint;
                var x=pin.Orientation switch { PinOrientation.Right=>0,PinOrientation.Left=>dx,_=>growth.Left*unit };
                var y=pin.Orientation switch { PinOrientation.Down=>0,PinOrientation.Up=>dy,_=>growth.Top*unit };
                var moved=new PointUm(point.X+x,point.Y-y);
                pins[i]=pin with { ConnectionPoint=moved };
                bounds=bounds with {MaximumX=Math.Max(bounds.MaximumX,moved.X),MinimumY=Math.Min(bounds.MinimumY,moved.Y)};
            }
        }
        return changed ? model with { Pins=pins, Rectangles=rectangles, BoundingBox=bounds } : model;
    }

    public static AltiumSchematicPreviewScene Preview(SymbolModel model, AltiumSchematicPreviewScene source)
    {
        var native=LibrarySymbolReader.Altium(AltiumLibraryExporter.BuildSymbol(model,"Preview",""));
        return source with { Pins=native.Pins, Rectangles=native.Rectangles };
    }
}
