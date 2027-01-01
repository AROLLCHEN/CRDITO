using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Lcsc2Ad.Providers.Models;

// AP214 models can encode the LCEDA / EasyEDA badge entirely as unnamed B-reps.
// Match the topology and layout of all 13 glyphs; neither colour nor a corner
// position is enough. Work in the model's own units and preserve STEP IDs.
internal sealed partial class StepSurfaceMark(string source, CancellationToken token)
{
    private readonly record struct Node(int Start,int End,string Kind,int[] Refs);
    private readonly Dictionary<int,Node> nodes=new();
    private readonly record struct Box(double X0,double Y0,double Z0,double X1,double Y1,double Z1)
    {
        public double X => (X0+X1)/2;
        public double Y => (Y0+Y1)/2;
        public double W => X1-X0;
        public double H => Y1-Y0;
        public double Depth => Z1-Z0;
        public double Z => (Z0+Z1)/2;
        // Work in the two widest axes of the cloud, including side markings.
        public Box Project(int axis) => axis switch
        {
            0=>new(Y0,Z0,X0,Y1,Z1,X1),
            1=>new(X0,Z0,Y0,X1,Z1,Y1),
            _=>this
        };
        public bool Contains(Box b,double epsilon) => b.X0>=X0-epsilon && b.Y0>=Y0-epsilon &&
            b.X1<=X1+epsilon && b.Y1<=Y1+epsilon;
    }
    private readonly record struct Face(int Id,int Shell,int Outer,int Hole,Box Box);

    // Normalized centres relative to the cloud, with outer and inner edge counts.
    private static readonly (int Outer,int Hole,double X,double Y)[] Letters =
    [
        (6,0,.7387,.1974), (14,0,.8883,.1974), (12,0,1.0743,.1974), (7,7,1.265,.1974), (8,6,1.4661,.1974),
        (12,0,.7398,-.1523), (14,8,.8888,-.1839), (21,0,1.0426,-.1839), (15,0,1.1858,-.2209),
        (12,0,1.3504,-.1523), (7,7,1.541,-.1523), (8,6,1.7422,-.1523)
    ];

    public string? Clean()
    {
        if(!source.Contains("EDGE_LOOP",StringComparison.Ordinal) || !Read()) return null;
        try
        {
            var faces=CandidateFaces();
            foreach(var seed in faces.Where(f=>f.Outer==33 && f.Hole==2).OrderByDescending(f=>f.Box.Z1))
            {
                token.ThrowIfCancellationRequested();
                var axis=seed.Box.Depth<=Math.Min(seed.Box.W,seed.Box.H)?2:seed.Box.W<seed.Box.H?0:1;
                var cloud=seed with {Box=seed.Box.Project(axis)};
                var w=Math.Max(cloud.Box.W,cloud.Box.H);
                if (w<1e-6 || Math.Abs(Math.Min(cloud.Box.W,cloud.Box.H)/w-.73355)>.016) continue;
                var projected=faces.Select(f=>f with {Box=f.Box.Project(axis)}).ToArray();
                foreach(var sx in new[]{1,-1})
                foreach(var sy in new[]{1,-1})
                {
                    var mark=new List<Face>{cloud};
                    foreach(var letter in Letters)
                    {
                        var (x,y)=cloud.Box.W>cloud.Box.H ? (letter.X,letter.Y) : (-letter.Y,letter.X);
                        var candidates=projected.Where(f=>f.Outer==letter.Outer && f.Hole==letter.Hole &&
                            Math.Abs(f.Box.Z-cloud.Box.Z)<w*.24 &&
                            Math.Abs((f.Box.X-cloud.Box.X)/w-x*sx)<.024 &&
                            Math.Abs((f.Box.Y-cloud.Box.Y)/w-y*sy)<.024 &&
                            Math.Max(f.Box.W,f.Box.H)<w*.27)
                            .OrderBy(f=>Math.Abs(f.Box.Z-cloud.Box.Z)).Take(2).ToArray();
                        if(candidates.Length==0 || candidates.Length==2 &&
                            Math.Abs(candidates[0].Box.Z-candidates[1].Box.Z)<w*.0001) break;
                        mark.Add(candidates[0]);
                    }
                    if(mark.Count!=13 || mark.Select(f=>f.Id).Distinct().Count()!=13) continue;
                    var removed=new HashSet<int>();
                    if (!mark.GroupBy(f=>f.Shell).All(group=>Cut(group.Key,group.ToArray(),w,axis,removed))) continue;
                    if (Rewrite(removed) is {} result) return result;
                }
            }
        }
        catch(Exception e) when(e is InvalidDataException or KeyNotFoundException or IndexOutOfRangeException or FormatException)
        {
            // Unknown STEP topology: retain the unmodified model.
        }
        return null;
    }

    private bool Read()
    {
        var begin=source.IndexOf("DATA;",StringComparison.Ordinal);
        var end=source.IndexOf("ENDSEC;",Math.Max(0,begin),StringComparison.Ordinal);
        if(begin<0 || end<0 || source.IndexOf("DATA;",end,StringComparison.Ordinal)>=0 ||
            source.AsSpan(begin,end-begin).Contains("/*",StringComparison.Ordinal))return false;
        var refs=new List<int>();
        for(int at=begin+5;at<end;)
        {
            if((nodes.Count&1023)==0)token.ThrowIfCancellationRequested();
            var start=at;
            while(at<end && char.IsWhiteSpace(source[at]))at++;
            if(at==end)break;
            if(source[at++]!='#' || !Number(ref at,out var id))return false;
            while(at<end && char.IsWhiteSpace(source[at]))at++;
            if(at>=end || source[at++]!='=')return false;
            var kind=at;
            var bracket=source.IndexOf('(',at,end-at);
            if(bracket<0)return false;
            var type=source.AsSpan(kind,bracket-kind).Trim().ToString();
            refs.Clear();
            var quoted=false;
            for(at=bracket;at<end;at++)
            {
                if(source[at]=='\'')quoted=!quoted;
                if(quoted)continue;
                if(source[at]==';')break;
                if(source[at]!='#')continue;
                at++;
                if(!Number(ref at,out var link))return false;
                refs.Add(link);
                at--;
            }
            if(at==end || !nodes.TryAdd(id,new Node(start,++at,type,refs.ToArray())))return false;
        }
        foreach(var node in nodes.Values)
            foreach(var link in node.Refs)
                if(!nodes.ContainsKey(link))return false;
        return true;

        bool Number(ref int i,out int n)
        {
            var start=i;
            while(i<end && char.IsAsciiDigit(source[i]))i++;
            return int.TryParse(source.AsSpan(start,i-start),out n);
        }
    }

    private int[] Links(int id,string kind)
    {
        if(nodes[id].Kind!=kind)throw new InvalidDataException();
        return nodes[id].Refs;
    }

    private int[] Loop(int bound) => Links(nodes[bound].Refs[0],"EDGE_LOOP");
    private IEnumerable<int> Edges(int bound) => Loop(bound).Select(edge=>Links(edge,"ORIENTED_EDGE")[0]);

    private Box Bounds(int bound)
    {
        double x0=double.PositiveInfinity,y0=x0,z0=x0,x1=-x0,y1=x1,z1=x1;
        foreach(var edge in Edges(bound))
        {
            var points=Links(edge,"EDGE_CURVE");
            for(int i=0;i<2;i++)
            {
                var p=nodes[Links(points[i],"VERTEX_POINT")[0]];
                if(p.Kind!="CARTESIAN_POINT")throw new InvalidDataException();
                var s=source.AsSpan(p.Start,p.End-p.Start);
                s=s[(s.LastIndexOf('(')+1)..];
                var a=s.IndexOf(',');var b=s.LastIndexOf(',');var stop=s.IndexOf(')');
                if(a<1||b<=a||stop<=b)throw new InvalidDataException();
                var x=double.Parse(s[..a],CultureInfo.InvariantCulture);
                var y=double.Parse(s[(a+1)..b],CultureInfo.InvariantCulture);
                var z=double.Parse(s[(b+1)..stop],CultureInfo.InvariantCulture);
                x0=Math.Min(x0,x);x1=Math.Max(x1,x);
                y0=Math.Min(y0,y);y1=Math.Max(y1,y);
                z0=Math.Min(z0,z);z1=Math.Max(z1,z);
            }
        }
        return new(x0,y0,z0,x1,y1,z1);
    }

    private List<Face> CandidateFaces()
    {
        var result=new List<Face>();
        foreach(var (shell,node) in nodes)
        {
            if(node.Kind!="CLOSED_SHELL")continue;
            foreach(var id in node.Refs)
            {
                var face=nodes[id];
                if(face.Kind!="ADVANCED_FACE" || face.Refs.Length is not (2 or 3) ||
                    nodes[face.Refs[^1]].Kind is not ("PLANE" or "CYLINDRICAL_SURFACE"))continue;
                var outer=face.Refs.FirstOrDefault(b=>nodes[b].Kind=="FACE_OUTER_BOUND");
                if(outer==0)continue;
                var edges=Loop(outer).Length;
                if(edges is not (6 or 7 or 8 or 12 or 14 or 15 or 21 or 33))continue;
                var hole=face.Refs.FirstOrDefault(b=>nodes[b].Kind=="FACE_BOUND");
                var bounds=Bounds(outer);
                result.Add(new(id,shell,edges,hole==0?0:Loop(hole).Length,bounds));
            }
        }
        return result;
    }

    private bool Cut(int shell,Face[] glyphs,double width,int axis,HashSet<int> removed)
    {
        var surface=nodes[shell].Refs;
        // A raised imprint meets one larger surface through complete inner loops.
        // Flood from each cap through shared edges, stopping at that surface.
        var owners=new Dictionary<int,List<int>>();
        var loops=new Dictionary<int,int[]>();
        foreach(var face in surface)
        {
            var bounds=Links(face,"ADVANCED_FACE")[..^1];
            loops.Add(face,bounds);
            foreach(var bound in bounds)
                foreach(var e in Edges(bound))
                {
                    if(!owners.TryGetValue(e,out var list)) owners.Add(e,list=[]);
                    list.Add(face);
                }
        }
        var cut=new HashSet<int>();
        var holes=new HashSet<int>();
        var hosts=new HashSet<int>();
        foreach(var glyph in glyphs)
        {
            var pending=new Queue<int>();
            pending.Enqueue(glyph.Id);
            while(pending.TryDequeue(out var face))
            {
                if(!cut.Add(face))continue;
                foreach(var bound in loops[face])
                {
                    var box=Bounds(bound).Project(axis);
                    if(!glyph.Box.Contains(box,width*.024) || Math.Abs(box.Z1-glyph.Box.Z1)>width*.25 ||
                        Math.Abs(box.Z0-glyph.Box.Z0)>width*.25)return false;
                    foreach(var edge in Edges(bound))
                    {
                        if(owners[edge].Count!=2)return false;
                        foreach(var next in owners[edge])
                        {
                            if(cut.Contains(next))continue;
                            if(loops[next].Length<=2 || nodes[nodes[next].Refs[^1]].Kind is not ("PLANE" or "CYLINDRICAL_SURFACE"))pending.Enqueue(next);
                            else hosts.Add(next);
                        }
                    }
                }
            }
        }

        if(cut.Count==surface.Length)
        {
            var solids=nodes.Where(pair=>pair.Value.Kind=="MANIFOLD_SOLID_BREP" &&
                pair.Value.Refs is [var id] && id==shell).Select(p=>p.Key).ToArray();
            if(solids.Length!=1 || hosts.Count!=0)return false;
            removed.Add(solids[0]);
            removed.Add(shell);
        }
        else
        {
            if(hosts.Count!=1)return false;
            var host=hosts.Single();
            foreach(var bound in loops[host])
            {
                var edges=Edges(bound).ToArray();
                var affected=edges.Count(e=>owners[e].Any(cut.Contains));
                if(affected==0)continue;
                if(affected!=edges.Length || nodes[bound].Kind!="FACE_BOUND")return false;
                holes.Add(bound);
            }
            if(holes.Count!=glyphs.Length || loops[host].Length<=holes.Count)return false;
            removed.UnionWith(holes);
        }
        removed.UnionWith(cut);
        return true;
    }

    [GeneratedRegex(@"\(\s*#\d+(?:\s*,\s*#\d+)*\s*\)",RegexOptions.NonBacktracking)]
    private static partial Regex Members();

    private string? Rewrite(HashSet<int> removed)
    {
        const string appearance="MECHANICAL_DESIGN_GEOMETRIC_PRESENTATION_REPRESENTATION";
        foreach(var (id,node) in nodes)
            if(node.Kind=="STYLED_ITEM" && removed.Contains(node.Refs[^1]))removed.Add(id);
        var updated=new Dictionary<int,(string Text,int[] Links)>();
        foreach(var (id,node) in nodes)
        {
            if(removed.Contains(id)||!node.Refs.Any(removed.Contains))continue;
            if(node.Kind is not ("CLOSED_SHELL" or "ADVANCED_FACE" or "ADVANCED_BREP_SHAPE_REPRESENTATION"
                or "PRESENTATION_LAYER_ASSIGNMENT" or appearance))return null;
            var text=source[node.Start..node.End];
            var group=Members().Match(text);
            if(!group.Success)return null;
            var members=group.Value[1..^1].Split(',').Select(s=>int.Parse(s.Trim()[1..],CultureInfo.InvariantCulture)).ToArray();
            var keep=members.Where(x=>!removed.Contains(x)).ToArray();
            if(keep.Length==0)
            {
                if(node.Kind is not ("PRESENTATION_LAYER_ASSIGNMENT" or appearance))return null;
                removed.Add(id);
                continue;
            }
            if(members.Length-keep.Length!=node.Refs.Count(removed.Contains))return null;
            if(node.Kind=="ADVANCED_BREP_SHAPE_REPRESENTATION" &&
                !keep.Any(k=>nodes[k].Kind=="MANIFOLD_SOLID_BREP"))return null;
            var replacement="("+string.Join(",",keep.Select(n=>"#"+n))+")";
            updated[id]=(text[..group.Index]+replacement+text[(group.Index+group.Length)..],
                node.Refs.Where(n=>!removed.Contains(n)).ToArray());
        }
        // Trace surviving roots, retaining shared STEP entities byte for byte.
        var roots=nodes.Keys.ToHashSet();
        foreach(var node in nodes.Values)roots.ExceptWith(node.Refs);
        roots.ExceptWith(removed);
        var live=new HashSet<int>();
        var todo=new Stack<int>(roots);
        while(todo.TryPop(out int i))
        {
            if(removed.Contains(i))return null;
            if(!live.Add(i))continue;
            foreach(var j in updated.TryGetValue(i,out var edit)?edit.Links:nodes[i].Refs)todo.Push(j);
        }
        if (!live.Any(i=>nodes[i].Kind is "MANIFOLD_SOLID_BREP" or "BREP_WITH_VOIDS"))return null;
        var result=new StringBuilder(source.Length);
        int at=0;
        foreach(var (id,n) in nodes)
        {
            if(at==0)result.Append(source.AsSpan(0,n.Start));
            if(live.Contains(id))
            {
                if(updated.TryGetValue(id,out var edit))result.Append(edit.Text);
                else result.Append(source.AsSpan(n.Start,n.End-n.Start));
            }
            at=n.End;
        }
        return result.Append(source.AsSpan(at)).ToString();
    }
}
