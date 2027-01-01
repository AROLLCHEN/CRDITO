using System.Net;
using System.Text.Json;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

/// <summary>Optional enrichment only for an explicitly requested English export.
/// Supply and model identity always come from the selected local record.</summary>
internal static class EnglishProductMetadata
{
    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        UseCookies = false, AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5)
    })
    {
        Timeout = TimeSpan.FromSeconds(10), MaxResponseContentBufferSize = 4 * 1024 * 1024
    };
    private static readonly SemaphoreSlim RequestGate = new(1,1);
    private static long _nextStart;

    internal static async Task<ComponentRecord> ForAsync(ComponentRecord part, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        string? Field(string key) => part.Parameters.GetValueOrDefault(key + " (EN)") ??
            part.Parameters.GetValueOrDefault(key + "En");
        if (Field("Description") is { Length: > 0 } local)
            return part with
            {
                Description = local, Manufacturer = Field("Manufacturer") ?? part.Manufacturer,
                Category = Field("Category") ?? part.Category, DatasheetUrl = Field("Datasheet") ?? part.DatasheetUrl
            };
        var id = part.SourcePartId;
        if (id.Length is < 2 or > 16 || id[0] != 'C' || id.Skip(1).Any(c => !char.IsAsciiDigit(c)))
            throw new InvalidOperationException("本地器件缺少英文属性。");
        await RequestGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var delay = _nextStart - Environment.TickCount64;
            if (delay > 0) await Task.Delay(TimeSpan.FromMilliseconds(delay),token).ConfigureAwait(false);
            _nextStart = Environment.TickCount64 + 250;
        }
        finally { RequestGate.Release(); }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"https://www.lcsc.com/product-detail/{id}.html");
        request.Headers.AcceptLanguage.ParseAdd("en-US");
        request.Headers.UserAgent.ParseAdd("CRDITO/2.0 (user-initiated-export)");
        try
        {
            using var response = await Client.SendAsync(request,token).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            var html = await response.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return Parse(part, html);
        }
        catch (Exception error) when (!token.IsCancellationRequested &&
            error is HttpRequestException or OperationCanceledException or JsonException or IOException)
        {
            throw new InvalidOperationException("英文属性暂时不可用。", error);
        }
    }

    internal static ComponentRecord Parse(ComponentRecord part, string html)
    {
        static string? Field(JsonElement node, string key) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) &&
            value.ValueKind == JsonValueKind.String && value.GetString()?.Trim() is { Length: > 0 and <= 4096 } s
                ? WebUtility.HtmlDecode(s) : null;
        static JsonElement Child(JsonElement node, string key) =>
            node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;
        int start = 0;
        while ((start = html.IndexOf("<script",start,StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var end = html.IndexOf('>',start);
            if (end < 0) break;
            var tag = html.AsSpan(start,end-start);
            start = end+1;
            end = html.IndexOf("</script>",start,StringComparison.OrdinalIgnoreCase);
            if (end < 0) break;
            var body = html.AsMemory(start,end-start);
            start = end+9;
            if (!tag.Contains("application/ld+json", StringComparison.OrdinalIgnoreCase)) continue;
            using var json = JsonDocument.Parse(body);
            var product = json.RootElement;
            if (Field(product,"@type") != "Product" ||
                !string.Equals(part.SourcePartId,Field(product,"sku"),StringComparison.OrdinalIgnoreCase) ||
                Field(product,"description") is not { } description) continue;
            if (Field(product,"mpn") is { } mpn && part.ManufacturerPartNumber != part.SourcePartId &&
                !string.Equals(mpn, part.ManufacturerPartNumber.Trim(),StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("英文产品页的型号与当前器件不一致。");
            var parameters = new Dictionary<string,string>(part.Parameters);
            var properties = Child(product,"additionalProperty");
            if (properties.ValueKind == JsonValueKind.Array)
                foreach (var entry in properties.EnumerateArray())
                    if (Field(entry,"name") is { } key && Field(entry,"value") is { } value &&
                        key.Length <= 128 && key.IndexOfAny(['=', '|', '\0']) < 0 && value != "-")
                        parameters.TryAdd(key,value);
            var sheet = Field(Child(product,"subjectOf"),"url");
            if (!Uri.TryCreate(sheet,UriKind.Absolute,out var uri) || uri.Scheme != "https" ||
                !uri.Host.EndsWith(".lcsc.com",StringComparison.OrdinalIgnoreCase)) sheet = null;
            return part with
            {
                Manufacturer = Field(Child(product,"brand"),"name") ?? part.Manufacturer,
                Description = description, Category = Field(product,"category") ?? part.Category,
                DatasheetUrl = sheet ?? part.DatasheetUrl, Parameters = parameters
            };
        }
        throw new InvalidOperationException("没有找到与当前器件匹配的英文属性。");
    }
}
