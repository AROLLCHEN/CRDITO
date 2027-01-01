using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Lcsc2Ad.Providers.Models;

public sealed partial class JlcEdaOnlineProvider
{
    // Only fill a missing resource. The package returned by the standard API
    // can have a different origin or revision from the selected Pro footprint.
    private async Task<(string Id, ComponentResource Resource)?> StandardSymbolAsync(
        string id,string? mpn,CancellationToken token)
    {
        if (!Regex.IsMatch(id,@"\AC[0-9]{1,18}\z")) return null;
        using var result=await _httpClient.GetAsync(
            "https://easyeda.com/api/products/"+id+"/components?version=6.5.51",
            HttpCompletionOption.ResponseHeadersRead,token).ConfigureAwait(false);
        result.EnsureSuccessStatusCode();
        if (result.Content.Headers.ContentLength>MaximumJsonBytes) throw new InvalidDataException("标准版资源过大。");
        await using var input=await result.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
        using var bytes=new MemoryStream();
        var buffer=new byte[32768];
        int read;
        while ((read=await input.ReadAsync(buffer,token).ConfigureAwait(false))>0)
        {
            if (bytes.Length+read>MaximumJsonBytes) throw new InvalidDataException("标准版资源过大。");
            bytes.Write(buffer,0,read);
        }
        using var doc=JsonDocument.Parse(bytes.GetBuffer().AsMemory(0,(int)bytes.Length));
        if (!doc.RootElement.TryGetProperty("result",out var item) || item.ValueKind!=JsonValueKind.Object ||
            !item.TryGetProperty("lcsc",out var lcsc) || !string.Equals(GetString(lcsc,"number"),id,StringComparison.OrdinalIgnoreCase) ||
            !item.TryGetProperty("dataStr",out var symbol) || symbol.ValueKind!=JsonValueKind.Object ||
            !symbol.TryGetProperty("head",out var head) || GetString(head,"docType")!="2" ||
            !head.TryGetProperty("c_para",out var parameters) || !symbol.TryGetProperty("shape",out var shapes) ||
            shapes.ValueKind!=JsonValueKind.Array) return null;
        if (GetString(parameters,"Supplier Part") is { Length:>0 } number && !number.Equals(id,StringComparison.OrdinalIgnoreCase) ||
            GetString(parameters,"Manufacturer Part") is { Length:>0 } model && !string.IsNullOrWhiteSpace(mpn) &&
            !model.Trim().Equals(mpn.Trim(),StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("标准版返回的器件与当前编号或型号不一致。");
        var title=GetString(item,"title") ?? id;
        var data=StandardSymbolLines(shapes,title,GetString(parameters,"pre") ?? "U?");
        if (data==null) return null;
        return ("std-"+Sha256(item.GetRawText())[..24],new(title,data,null,null,item.GetRawText()));
    }

    internal static string? StandardSymbolLines(JsonElement shapes,string title,string reference)
    {
        var rows = new List<string>();
        void Row(params object?[] fields)=>rows.Add(JsonSerializer.Serialize(fields));
        static double Parse(string s)=>double.Parse(s,CultureInfo.InvariantCulture);
        Row("DOCTYPE","SYMBOL","1.1");
        Row("PART",title+".1",new {});
        Row("ATTR","ref","","Designator",reference,false,true);
        int index=0,pins=0;
        foreach (var shape in shapes.EnumerateArray())
        {
            var data=shape.GetString() ?? "";
            var f=data.Split('~');
            var key="s"+(++index);
            switch (f[0])
            {
                case "P":
                    var sections=data.Split("^^");
                    if (sections.Length<5 || f.Length<8) return null;
                    var path=sections[2].Split('~')[0].Split(' ',StringSplitOptions.RemoveEmptyEntries);
                    var name=sections[3].Split('~');
                    var number=sections[4].Split('~');
                    if (name.Length<5 || number.Length<5 || string.IsNullOrWhiteSpace(number[4]) ||
                        path.Length<3 || path[^2] is not ("h" or "v")) return null;
                    var delta=Parse(path[^1]);
                    if (!double.IsFinite(delta) || delta==0) return null;
                    var angle=path[^2]=="h" ? (delta>0 ? 0 : 180) : (delta>0 ? 270 : 90);
                    Row("PIN",key,f[1]=="show"?1:0,null,Parse(f[4]),-Parse(f[5]),Math.Abs(delta),angle,null,0,0,1);
                    Row("ATTR",key+"n",key,"NAME",name[4],false,name[0]=="1");
                    Row("ATTR",key+"p",key,"NUMBER",number[4],false,number[0]=="1");
                    Row("ATTR",key+"t",key,"Pin Type",f[2] switch
                    { "1"=>"Input","2"=>"Output","3"=>"Bidirectional","4"=>"Power",_=>"Passive" },false,false);
                    pins++;
                    break;
                case "PL" or "PG" when f.Length>1:
                    var points=f[1].Split(' ',StringSplitOptions.RemoveEmptyEntries).Select(Parse).ToList();
                    if (points.Count<4 || points.Count%2!=0) return null;
                    if (f[0]=="PG") points.AddRange(points.Take(2).ToArray());
                    for (var i=1;i<points.Count;i+=2) points[i]=-points[i];
                    Row("POLY",key,points.ToArray());
                    break;
                case "E" when f.Length>=5:
                    Row("ELLIPSE",key,Parse(f[1]),-Parse(f[2]),Parse(f[3]),Parse(f[4]));
                    break;
                case "R" when f.Length>=7:
                    Row("RECT",key,Parse(f[1]),-Parse(f[2]),Parse(f[1])+Parse(f[5]),-Parse(f[2])-Parse(f[6]));
                    break;
                default: return null; // Never silently drop an unsupported graphic or sub-unit.
            }
        }
        return pins>0 ? string.Join("\n",rows) : null;
    }
}
