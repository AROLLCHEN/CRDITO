using System.Text;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Ipc;

public enum NetColorTarget { Selected, WholeBoard, Layers }

public sealed record NetSnapshot(NetScope Scope, string Id, string Drawing, IReadOnlyList<NetInk> Palette,
    IReadOnlyList<ColorNet> Nets)
{
    public IReadOnlyList<BoardLayer> Layers { get; init; } = [];
    public int? Background { get; init; }
    public AllegroBoard? Board { get; init; }

    public NetSnapshot Bind(AllegroBoard board)
    {
        if (Scope != NetScope.Board || !board.Matches(Drawing) || Board != null && Board != board)
            throw new InvalidOperationException("Allegro 已切换板图，请重新选择 PCB 并读取网络。");
        return this with { Board = board };
    }

    public static string Request(NetScope scope, Guid id, NetSnapshot? snapshot,
        IReadOnlyDictionary<int,int>? changes, NetColorTarget target = NetColorTarget.Selected)
    {
        if ((snapshot == null) != (changes == null) || snapshot != null &&
            (snapshot.Scope != scope || !Guid.TryParseExact(snapshot.Id,"N",out _) || changes!.Count==0))
            throw new InvalidOperationException("请重新读取当前设计，再勾选需要修改的网络。");
        if (target != NetColorTarget.Selected && (scope != NetScope.Board || snapshot?.Layers.Count is not > 0 ||
            target == NetColorTarget.WholeBoard && changes!.Count != snapshot.Nets.Count))
            throw new InvalidOperationException("请先连接新版脚本并读取完整板图。");
        var command = target switch
        {
            NetColorTarget.Selected => scope.ToString().ToLowerInvariant(),
            NetColorTarget.Layers => "layers",
            NetColorTarget.WholeBoard => "whole",
            _ => throw new ArgumentOutOfRangeException(nameof(target))
        };
        var text=new StringBuilder().Append(id.ToString("N")).Append('\n')
            .Append(command).Append('\n')
            .Append(snapshot?.Id ?? "-").Append('\n').Append(changes?.Count ?? 0).Append('\n');
        if (changes!=null)
        {
            var keys = target == NetColorTarget.Layers ? snapshot!.Layers.Select(l=>l.Key).ToHashSet()
                : snapshot!.Nets.Select(n=>n.Key).ToHashSet();
            var colors = snapshot.Palette.Select(c=>c.Index).ToHashSet();
            if (target == NetColorTarget.Selected) colors.Add(0);
            foreach (var (key,color) in changes)
            {
                if (!keys.Contains(key) || !colors.Contains(color))
                    throw new InvalidOperationException("所选网络或色号已失效，请重新读取。");
                text.Append(key).Append(' ').Append(color).Append('\n');
            }
        }
        return text.ToString();
    }

    public static NetSnapshot Parse(NetScope scope, Guid id, string text)
    {
        using var lines=new StringReader(text);
        var token=id.ToString("N");
        if (lines.ReadLine()!=token) throw new InvalidDataException("网络配色响应已过期，请重新读取。");
        string? title=null;
        var colors=new Dictionary<int,NetInk>();
        if (scope!=NetScope.Board)
            foreach(var ink in NetColorRules.CapturePalette) colors.Add(ink.Index,ink);
        var nets=new List<ColorNet>();
        var layers=new List<BoardLayer>();
        var paths=new HashSet<string>(StringComparer.Ordinal);
        int? background = null;
        var names=new HashSet<string>(StringComparer.Ordinal);
        while(lines.ReadLine() is {} line)
        {
            var fields=line.Split('\t');
            switch(fields)
            {
                case ["ERR",var error]: throw new InvalidOperationException(Message(error));
                case ["D",var design] when title==null && design.Length>0: title=design; break;
                case ["C",var code,var r,var g,var b] when scope==NetScope.Board && int.TryParse(code,out var i) && i>0 &&
                    byte.TryParse(r,out var red) && byte.TryParse(g,out var green) && byte.TryParse(b,out var blue) &&
                    colors.TryAdd(i,new(i,(red<<16)|(green<<8)|blue)): break;
                case ["B",var br,var bg,var bb] when scope == NetScope.Board && background == null &&
                    byte.TryParse(br,out var redBg) && byte.TryParse(bg,out var greenBg) && byte.TryParse(bb,out var blueBg):
                    background = (redBg<<16)|(greenBg<<8)|blueBg;
                    break;
                case ["L",var number,var slot,var path] when scope == NetScope.Board &&
                    int.TryParse(number,out var k) && k == layers.Count+1 && int.TryParse(slot,out var ci) &&
                    colors.ContainsKey(ci) && path.Split('/',2) is ["ETCH" or "PIN" or "PLAN" or "VIA CLASS", { Length: > 0 }] && paths.Add(path):
                    layers.Add(new(k,path,ci));
                    break;
                case ["N",var row,var current,var count,var name] when int.TryParse(row,out var key) &&
                    key==nets.Count+1 && name.Length>0 && names.Add(name) && int.TryParse(current,out var color) &&
                    (color is -1 or 0 || colors.ContainsKey(color)) && int.TryParse(count,out var segments) && segments>0:
                    nets.Add(new(key,name,color,segments));
                    break;
                case ["END"] when title!=null && colors.Count>0 && lines.ReadLine()==null:
                    if (layers.Count > 0 && (background == null || layers.Any(l => !paths.Contains("ETCH/" + l.Name))))
                        throw new InvalidDataException("板层信息不完整，请重新读取。");
                    return new(scope,token,title,colors.Values.ToArray(),nets) { Layers=layers, Background=background };
                default: throw new InvalidDataException("网络或色板数据不完整，请重新读取。");
            }
        }
        throw new InvalidDataException("网络数据传输未完成。");
    }

    public void Verify(NetSnapshot previous,IReadOnlyDictionary<int,int> changes, NetColorTarget target = NetColorTarget.Selected)
    {
        if (Scope==previous.Scope && Drawing==previous.Drawing && Background==previous.Background &&
            Palette.SequenceEqual(previous.Palette) && Layers.Count==previous.Layers.Count)
        {
            var actual=Nets.ToDictionary(n=>n.Name,StringComparer.Ordinal);
            var layers = Layers.ToDictionary(l => l.Path, StringComparer.Ordinal);
            var layerMode = target == NetColorTarget.Layers;
            var layersOk = previous.Layers.All(l => layers.TryGetValue(l.Path,out var result) &&
                result.Color == (layerMode ? changes.GetValueOrDefault(l.Key,l.Color) : l.Color));
            if(layersOk && actual.Count == previous.Nets.Count && previous.Nets.All(old =>
                actual.TryGetValue(old.Name,out var n) &&
                n.Color == (layerMode ? old.Color : changes.GetValueOrDefault(old.Key,old.Color)))) return;
        }
        throw new InvalidDataException("图层或网络颜色与预期不一致。请重新读取并检查图纸。");
    }

    private static string Message(string code) => code switch
    {
        "NO_BOARD" => "请在 Allegro 中打开 PCB 板图。",
        "NO_PAGE" => "请在 Capture 中打开可编辑的原理图页。",
        "LOCKED" => "存在锁定的图页或导线，未改色。",
        "PLACING" => "请先在 Capture 中结束器件放置。",
        "STALE" => "目标图纸、网络或色板已变化，未改色。请重新读取。",
        "PARTIAL" => "部分颜色未能恢复，请在 Cadence 中检查后再保存。",
        "WRITE_FAILED" => "颜色写入未通过回读，已尝试恢复原色。请重新读取。",
        "API_ERROR" => "Allegro 未能完成操作，请查看命令窗口并重新读取。",
        _ => "Cadence 未能完成网络配色：" + code
    };
}
