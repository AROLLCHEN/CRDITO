using System.IO;
using Lcsc2Ad.Core.Validation;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App.ViewModels;

public sealed partial class MainViewModel
{
    public sealed record BasicPart(string Group, string Id, string Label);
    public static IReadOnlyList<BasicPart> BasicParts { get; } = [
        new("贴片电阻", "C21189", "0 Ω · 0603"),
        new("贴片电阻", "C22859", "10 Ω · 0603"),
        new("贴片电阻", "C22775", "100 Ω · 0603"),
        new("贴片电阻", "C22962", "220 Ω · 0603"),
        new("贴片电阻", "C23138", "330 Ω · 0603"),
        new("贴片电阻", "C21190", "1 kΩ · 0603"),
        new("贴片电阻", "C22978", "3.3 kΩ · 0603"),
        new("贴片电阻", "C23162", "4.7 kΩ · 0603"),
        new("贴片电阻", "C25804", "10 kΩ · 0603"),
        new("贴片电阻", "C25803", "100 kΩ · 0603"),
        new("贴片电容", "C1588", "1 nF · 0603 · 50 V"),
        new("贴片电容", "C57112", "10 nF · 0603 · 50 V"),
        new("贴片电容", "C14663", "100 nF · 0603 · 50 V"),
        new("贴片电容", "C15849", "1 µF · 0603 · 50 V"),
        new("贴片电容", "C19702", "10 µF · 0603 · 10 V"),
        new("贴片电容", "C15850", "10 µF · 0805 · 25 V"),
        new("贴片电容", "C12891", "22 µF · 1206 · 25 V"),
        new("磁性与保护", "C1046", "电感 10 µH · 0805"),
        new("磁性与保护", "C1002", "磁珠 600 Ω · 0603"),
        new("磁性与保护", "C7519", "USBLC6-2SC6"),
        new("磁性与保护", "C21023", "自恢复保险丝 0.2 A"),
        new("二极管与指示灯", "C2128", "1N4148WS · SOD-323"),
        new("二极管与指示灯", "C8678", "SS34 · SMA"),
        new("二极管与指示灯", "C12770", "稳压管 5.6 V · SOD-123"),
        new("二极管与指示灯", "C2286", "红色 LED · 0603"),
        new("二极管与指示灯", "C2290", "白色 LED · 0603"),
        new("三极管与 MOS 管", "C2146", "S8050 · SOT-23"),
        new("三极管与 MOS 管", "C8545", "2N7002 · SOT-23"),
        new("三极管与 MOS 管", "C20917", "AO3400A · SOT-23"),
        new("电源与运放", "C6186", "AMS1117-3.3 · SOT-223"),
        new("电源与运放", "C6187", "AMS1117-5.0 · SOT-223"),
        new("电源与运放", "C7950", "LM358DR2G · SOIC-8"),
        new("连接器与按键", "C124375", "排针 1×2 · 2.54 mm"),
        new("连接器与按键", "C124376", "排针 1×3 · 2.54 mm"),
        new("连接器与按键", "C393939", "USB Type-C · 16 针"),
        new("连接器与按键", "C318884", "轻触按键 · 5.1 mm")
    ];

    internal static readonly HashSet<string> BasicIds = BasicParts.Select(p => p.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);

    public sealed record BasicResult(string Id, bool Reused, string? Error);

    public async Task<BasicResult[]> ImportBasicPartsAsync(IEnumerable<string> selection,
        IProgress<BasicResult>? progress, CancellationToken token)
    {
        var ids = BasicParts.Select(p => p.Id).Intersect(selection, StringComparer.OrdinalIgnoreCase).ToArray();
        if (ids.Length == 0) return [];
        CheckLibraryIdle();
        Exporting = true;
        var results = new BasicResult[ids.Length];
        try
        {
            var options = new ParallelOptions { MaxDegreeOfParallelism = 3, CancellationToken = token };
            await Parallel.ForEachAsync(Enumerable.Range(0, ids.Length), options, async (i, ct) =>
            {
                var id = ids[i];
                try
                {
                    var cached = (await _library.GetAsync(JlcEdaOnlineProvider.SourceName, id, ct))?.Component;
                    var reuse = cached != null && HasReusableModels(cached) && _jlcEdaProvider.HasLocalFiles(cached);
                    if (!reuse && cached != null) _jlcEdaProvider.Forget(id);
                    var part = reuse ? cached! : (await _jlcEdaProvider.GetBundleAsync(id, ct)).Component;
                    if (part.SourcePartId != id || !HasReusableModels(part) || !_jlcEdaProvider.HasLocalFiles(part)
                        || part.Symbol!.Pins.Count == 0 || part.Footprint!.Pads.Count == 0)
                        throw new InvalidDataException("器件编号或符号、封装文件不完整。");
                    var validation = ModelValidator.Validate(part);
                    if (!validation.CanImport)
                        throw new InvalidDataException(validation.Issues.First(x => x.Severity >= ValidationSeverity.Error).Message);
                    if (!reuse) await KeepModelAsync(part,ct);
                    results[i] = new(id, reuse, null);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested) { results[i] = new(id, false, ex.Message); }
                progress?.Report(results[i]);
            });
            return results;
        }
        finally
        {
            IncludeLibraryIds(results.OfType<BasicResult>().Where(row => row.Error == null).Select(row => row.Id));
            Exporting = false;
        }
    }
}
