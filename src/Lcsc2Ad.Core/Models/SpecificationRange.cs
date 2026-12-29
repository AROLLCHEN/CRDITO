using System.Globalization;

namespace Lcsc2Ad.Core.Models;

public sealed record SpecificationRange(string Unit, decimal? Low, decimal? High)
{
    private static readonly string[][] Units =
    [
        ["Ω","mΩ","kΩ","MΩ","GΩ"], ["F","pF","nF","µF","mF"], ["H","nH","µH","mH"],
        ["V","µV","mV","kV"], ["A","nA","µA","mA","kA"], ["W","µW","mW","kW"],
        ["Hz","kHz","MHz","GHz"], ["s","ps","ns","µs","ms"], ["m","µm","mm","cm"],
        ["B","KB","MB","GB"], ["%"], ["℃"], ["ppm/℃"], ["Bit"]
    ];

    public static string[] Options(string unit) => Units.FirstOrDefault(g=>g.Contains(unit)) ?? [];

    public static decimal Factor(string unit)
    {
        if (unit is "KB" or "MB" or "GB") return unit switch { "KB"=>1024, "MB"=>1048576, _=>1073741824 };
        if (unit.Length<=1 || unit=="ppm/℃") return 1;
        return unit[0] switch
        {
            'p'=>0.000000000001m, 'n'=>0.000000001m, 'µ'=>0.000001m, 'm'=>0.001m, 'c'=>0.01m,
            'k'=>1000m, 'M'=>1000000m, 'G'=>1000000000m, _=>1m
        };
    }

    public static bool TryScalar(string text,out string unit,out decimal number)
    {
        unit="";
        number=0;
        var raw=text.AsSpan().Trim();
        if (raw.Length>0 && raw[0]=='±') raw=raw[1..];
        var i=0;
        if (raw.Length>0 && raw[0] is '+' or '-') i++;
        while (i<raw.Length && (char.IsAsciiDigit(raw[i]) || raw[i]=='.')) i++;
        if (i==0 || i==raw.Length || !decimal.TryParse(raw[..i],
            NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture,out var value)) return false;
        unit=raw[i..].Trim().ToString().Replace('μ','µ').Replace("°C","℃") switch
        {
            "uF"=>"µF","uH"=>"µH","uV"=>"µV","uA"=>"µA","us"=>"µs","KΩ"=>"kΩ","bit"=>"Bit",var s=>s
        };
        if (Options(unit).Length==0) return false;
        try { number=value*Factor(unit); return true; }
        catch (OverflowException) { return false; }
    }

    public bool Contains(string? value)
    {
        if (value==null) return false;
        var parts=value.Split(['~','～'],2);
        if (!TryScalar(parts[0],out var unit,out var first) || !Options(unit).Contains(Unit)) return false;
        if (parts.Length==1) return !(first<Low || first>High);
        // A temperature or supply interval must cover the requested operating span.
        return TryScalar(parts[1],out var endUnit,out var last) && Options(unit).Contains(endUnit) &&
            first<=last && !(first>(Low??High) || last<(High??Low));
    }
}
