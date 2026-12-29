using System.Text.Json;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

// Search facets are not export parameters. Keep the supplier's original values
// (including test conditions) so a selected option matches exactly what was read.
public static class JlcSearchAttributes
{
    private static readonly Dictionary<string,string> Labels = new(StringComparer.OrdinalIgnoreCase)
    {
        ["CPU Core"]="CPU内核", ["CPU Maximum Speed"]="CPU最大主频", ["Core Size"]="CPU位数",
        ["Program Storage Size"]="程序存储容量", ["Program Memory Type"]="程序存储器类型",
        ["RAM Size"]="RAM 容量", ["Number of I/O"]="I/O 数量", ["ADC (Bit)"]="ADC 位数",
        ["Oscillator Type"]="振荡器类型", ["Operating Temperature"]="工作温度",
        ["Operating Temperature Range"]="工作温度", ["Overload Voltage (Max)"]="最大过载电压",
        ["Storage Temperature"]="存储温度", ["Voltage - Supply"]="供电电压", ["Interface"]="接口",
        ["Application Grade"]="应用等级", ["Features"]="特性", ["Frequency"]="频率",
        ["Tolerance"]="精度", ["Power(Watts)"]="功率", ["Voltage-Supply(Max)"]="工作电压",
        ["Voltage Rating"]="额定电压", ["Voltage Rating (Max)"]="最大额定电压",
        ["Temperature Coefficient"]="温度系数", ["Capacitance"]="容值", ["Resistance"]="阻值",
        ["Inductance"]="电感值", ["Current Rating"]="额定电流", ["Saturation Current"]="饱和电流",
        ["Input Voltage"]="输入电压", ["Output Voltage"]="输出电压", ["Output Current"]="输出电流",
        ["Switching Frequency"]="开关频率", ["Number of Outputs"]="输出路数",
        ["Drain to Source Voltage"]="漏源电压(Vdss)", ["Current - Continuous Drain(Id)"]="连续漏极电流(Id)",
        ["RDS(on)"]="导通电阻(RDS(on))", ["Pd - Power Dissipation"]="耗散功率(Pd)",
        ["Gate Threshold Voltage (Vgs(th))"]="阈值电压(Vgs(th))", ["Gate Charge(Qg)"]="栅极电荷(Qg)",
        ["Input Capacitance(Ciss)"]="输入电容(Ciss)", ["Reverse Transfer Capacitance (Crss@Vds)"]="反向传输电容(Crss@Vds)",
        ["Type"]="类型", ["Configuration"]="配置", ["Number"]="数量", ["Color"]="颜色",
        ["Connector Type"]="连接器类型", ["Gender"]="公母", ["Pitch"]="间距", ["Row Spacing"]="排距",
        ["Mounting Type"]="安装方式", ["Number of Pins"]="引脚数", ["Number of Rows"]="排数",
        ["Number of PINs Per Row"]="每排针数", ["Number of Contacts"]="触点数", ["Number of Ports"]="端口数",
        ["Contact Material"]="触点材料", ["Contact Plating"]="触点镀层", ["Plastic Material"]="塑胶材料",
        ["Reference Series"]="参考系列", ["Flame Retardant Rating"]="阻燃等级", ["Connect-Disconnect Life"]="插拔寿命",
        ["Pin Structure"]="引脚结构", ["Pins Structure"]="引脚结构", ["Supplementary Features"]="附加特性",
        ["Circluar Pins/Square Pins"]="针脚形状", ["Insulation Height"]="绝缘高度",
        ["Length of End Connection Pin"]="端接针长", ["Length of Mating Pin"]="配合针长",
        ["X-Length of Bottom Edge on Board (Spacing Line)"]="板上长度", ["Y-Width of Bottom Edge on Board"]="板上宽度",
        ["Z-Height of the Board"]="板上高度"
    };

    private static readonly HashSet<string> Internal = new(StringComparer.OrdinalIgnoreCase)
    {
        "Name","Description","Designator","Symbol","Footprint","3D Model","3D Model Title","3D Model Transform",
        "Manufacturer","Manufacturer Part","Supplier","Supplier Part","Supplier Footprint","LCSC Part Name",
        "JLCPCB Part Class","Datasheet","Add into BOM","Convert to PCB","Package","Category","Value","MPN",
        "Manufacturer Part Number","Supplier Part Number","BOM","Link","URL"
    };

    private static void Put(Dictionary<string,string> fields, string key, string? value)
    {
        value=value?.Trim();
        if (value is null or "" or "-" or "--" or "N/A" || value.Length>140 || value.StartsWith('=') ||
            key.Length is 0 or >70 || Guid.TryParse(value,out _)) return;
        fields.TryAdd(key,value);
    }

    private static void Spec(Dictionary<string,string> fields,string name,string? value,bool allowUnknown)
    {
        if (name=="JLCPCB Part Class")
        {
            Put(fields,"SMT 库",value switch { "Basic Part"=>"基础库", "Extended Part"=>"扩展库", _=>value });
            return;
        }
        if (name=="Value")
        {
            if (value!=null && !fields.ContainsValue(value)) Put(fields,"标称值",value);
            return;
        }
        if (Internal.Contains(name) || name.StartsWith("JLC EDA ",StringComparison.OrdinalIgnoreCase)) return;
        if (!Labels.TryGetValue(name,out var key))
        {
            if (!allowUnknown || name.Contains("UUID",StringComparison.OrdinalIgnoreCase) ||
                name.Contains("Model",StringComparison.OrdinalIgnoreCase)) return;
            key=name;
        }
        if (name=="Type" && fields.GetValueOrDefault("电阻类型")==value) return;
        Put(fields,key,value);
    }

    public static Dictionary<string,string> Read(JsonElement product)
    {
        var fields=new Dictionary<string,string>();
        string? Text(JsonElement element,string key) =>
            element.ValueKind==JsonValueKind.Object && element.TryGetProperty(key,out var v)
                && v.ValueKind is JsonValueKind.String or JsonValueKind.Number ? v.ToString() : null;
        product.TryGetProperty("device_info",out var device);
        JsonElement attributes=default;
        if (device.ValueKind==JsonValueKind.Object) device.TryGetProperty("attributes",out attributes);
        var description=Text(device,"description") ?? Text(attributes,"Description");
        if (description!=null)
        {
            // A full-width semicolon can also separate two measurements of the same MOSFET.
            string? previous=null;
            foreach(var entry in description.Split([';', '；'],StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries))
            {
                var pair=entry.Split([':', '：'],2,StringSplitOptions.TrimEntries);
                if (pair.Length==2)
                {
                    previous=pair[0];
                    Put(fields,previous,pair[1]);
                }
                else if(previous!=null && fields.TryGetValue(previous,out var first) && first.Length+entry.Length<140)
                    fields[previous]=first+"；"+entry;
            }
        }
        if (attributes.ValueKind==JsonValueKind.Object)
            foreach(var attr in attributes.EnumerateObject())
                if (attr.Value.ValueKind is JsonValueKind.String or JsonValueKind.Number)
                    Spec(fields,attr.Name,attr.Value.ToString(),true);
        Spec(fields,"JLCPCB Part Class",Text(product,"JLCPCB Part Class"),false);
        Put(fields,"包装方式",Text(product,"productArrange") ?? Text(product,"packageUnit"));
        Put(fields,"整包数量",Text(product,"packageNumber"));
        Put(fields,"销售单位",Text(product,"stockUnit"));
        if (product.TryGetProperty("canPaster",out var smt) && smt.ValueKind is JsonValueKind.True or JsonValueKind.False)
            Put(fields,"支持贴装",smt.GetBoolean()?"是":"否");
        if (Text(attributes,"3D Model") is { Length: >0 }) Put(fields,"模型资源","有 3D 模型");
        return fields;
    }

    // Presentation only. Keep supplier data intact for export and debugging.
    public static IReadOnlyDictionary<string, string> DisplayFields(ComponentRecord part, bool debug)
    {
        if (debug || part.Source != JlcEdaOnlineProvider.SourceName) return part.Parameters;
        var fields = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        Put(fields, "制造商型号", part.ManufacturerPartNumber);
        Put(fields, "立创编号", part.SourcePartId);
        Put(fields, "品牌", part.Manufacturer);
        Put(fields, "封装", part.PackageName);
        Put(fields, "分类", part.Category);
        foreach (var (key, value) in part.SearchAttributes) Put(fields, key, value);
        foreach (var (key, value) in part.Parameters)
        {
            if (key is "Experimental online source" or "Online model mode" ||
                key.StartsWith("JLC EDA ", StringComparison.OrdinalIgnoreCase) ||
                key.Contains("UUID", StringComparison.OrdinalIgnoreCase)) continue;
            if (Internal.Contains(key) || Labels.ContainsKey(key)) Spec(fields, key, value, false);
            else if (!string.IsNullOrWhiteSpace(value) && !Guid.TryParse(value, out _)) fields.TryAdd(key, value);
        }
        if (!string.IsNullOrWhiteSpace(part.DatasheetUrl)) fields.TryAdd("数据手册", part.DatasheetUrl);
        return fields;
    }

    public static ComponentRecord EnrichCached(ComponentRecord part)
    {
        var fields=new Dictionary<string,string>(part.SearchAttributes);
        foreach(var (key,value) in part.Parameters) Spec(fields,key,value,false);
        if(part.ThreeDModel!=null) Put(fields,"模型资源","有 3D 模型");
        return fields.Count==part.SearchAttributes.Count ? part : part with {SearchAttributes=fields};
    }
}
