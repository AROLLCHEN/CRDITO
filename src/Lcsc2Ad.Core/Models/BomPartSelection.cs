using System.Text.RegularExpressions;
using Microsoft.VisualBasic.FileIO;

namespace Lcsc2Ad.Core.Models;

public sealed record BomPartSelection(string[] Ids, int Duplicates, int NotFitted, int Invalid)
{
    private static string Key(string text) => Regex.Replace(text.Trim().ToUpperInvariant(), @"[\s._#\-:：/]+", "");

    public static BomPartSelection Parse(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 4_000_000)
            throw new InvalidDataException("请从 Excel 复制含表头的 BOM，最多 400 万字符。");
        using var input = new StringReader(text.TrimStart('\uFEFF'));
        using var reader = new TextFieldParser(input) { HasFieldsEnclosedInQuotes = true };
        reader.SetDelimiters(text.Contains('\t') ? "\t" : ",");
        var labels = (reader.ReadFields() ?? []).Select(Key).ToArray();
        var identifiers = Enumerable.Range(0,labels.Length).Where(i => labels[i] is
            "立创编号" or "立创料号" or "嘉立创编号" or "嘉立创料号" or "立创商城编号" or "立创商城料号" or "LCSC" or
            "LCSC编号" or "LCSC料号" or "LCSCPART" or "LCSCPARTNUMBER" or "LCSCPARTNO" or "LCSCCODE" or "LCSCPCB" or
            "JLCPCBPART" or "JLCPCBPARTNUMBER" or "SUPPLIERPART" or "SUPPLIERPARTNUMBER").ToArray();
        if (identifiers.Length != 1)
            throw new InvalidDataException("请复制包含一个明确的“立创编号”或“LCSC Part #”表头的区域，不读取位号列。");
        var idColumn = identifiers[0];
        var flags = Enumerable.Range(0,labels.Length).Where(i => labels[i] is "DNP" or "DNI" or "DNL" or
            "不装" or "不贴" or "不贴装" or "不上件" or "装配" or "贴装" or "POPULATE" or "FITTED").ToArray();
        var unique = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var parts = new List<string>();
        int duplicates = 0, skipped = 0, invalid = 0;
        while (!reader.EndOfData)
        {
            var fields = reader.ReadFields();
            if (fields == null) break;
            if (idColumn >= fields.Length) { invalid++; continue; }
            if (flags.Any(i => i < fields.Length && Excluded(labels[i], Key(fields[i]))))
            { skipped++; continue; }
            var id = fields[idColumn].Trim().ToUpperInvariant();
            if (!Regex.IsMatch(id, @"\AC[0-9]{1,18}\z")) { invalid++; continue; }
            if (unique.Add(id)) parts.Add(id); else duplicates++;
        }
        return new(parts.ToArray(),duplicates,skipped,invalid);
    }

    private static bool Excluded(string label,string value) =>
        value is "DNP" or "DNI" or "DNL" or "不贴" or "不装" or "不贴装" or "不上件" or "NOTFITTED"
        || (label is "贴装" or "装配" or "POPULATE" or "FITTED"
            ? value is "0" or "N" or "NO" or "FALSE" or "否"
            : value is "1" or "Y" or "YES" or "TRUE" or "是" or "X" or "✓");
}
