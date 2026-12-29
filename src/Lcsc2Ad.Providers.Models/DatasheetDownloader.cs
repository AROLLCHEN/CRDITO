using System.Net;

namespace Lcsc2Ad.Providers.Models;

/// <summary>Only accepts the direct documents supplied by the LCSC catalogue.</summary>
public static class DatasheetDownloader
{
    private const int MaxBytes = 64 * 1024 * 1024;
    private static readonly HttpClient Client = new(new HttpClientHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false
    }) { Timeout = TimeSpan.FromSeconds(45) };

    public static async Task SaveAsync(string? url, string destination, CancellationToken token,
        HttpClient? client = null, bool overwrite = false)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
            throw new InvalidDataException("器件没有可下载的数据手册。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(75));
        for (var redirect = 0; redirect <= 3; redirect++)
        {
            if (uri.Scheme != Uri.UriSchemeHttps || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
                !new[] { "szlcsc.com", "lcsc.com", "lceda.cn" }.Any(host =>
                    uri.IdnHost.Equals(host, StringComparison.OrdinalIgnoreCase) ||
                    uri.IdnHost.EndsWith("." + host, StringComparison.OrdinalIgnoreCase)))
                throw new InvalidDataException("非商城直链，请用“打开数据手册”查看。");
            using var response = await (client ?? Client).GetAsync(uri, HttpCompletionOption.ResponseHeadersRead,
                timeout.Token).ConfigureAwait(false);
            if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Redirect or
                HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect &&
                response.Headers.Location is { } location)
            {
                uri = new Uri(uri, location);
                continue;
            }
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength > MaxBytes)
                throw new InvalidDataException("数据手册超过 64 MB，请用浏览器下载。");
            var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                await using var source = await response.Content.ReadAsStreamAsync(timeout.Token).ConfigureAwait(false);
                await using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None, 65536, true))
                {
                    var buffer = new byte[65536];
                    int n;
                    while ((n = await source.ReadAsync(buffer, timeout.Token).ConfigureAwait(false)) > 0)
                    {
                        if (output.Length + n > MaxBytes) throw new InvalidDataException("数据手册超过 64 MB。");
                        await output.WriteAsync(buffer.AsMemory(0,n), timeout.Token).ConfigureAwait(false);
                    }
                    output.Position = 0;
                    if (output.Length < 10 || await output.ReadAsync(buffer.AsMemory(0,5), timeout.Token) != 5 ||
                        !buffer.AsSpan(0,5).SequenceEqual("%PDF-"u8))
                        throw new InvalidDataException("收到的文件不是 PDF，未保存网页内容。");
                    var tail = (int)Math.Min(output.Length, 4096);
                    output.Position = output.Length - tail;
                    await output.ReadExactlyAsync(buffer.AsMemory(0,tail), timeout.Token).ConfigureAwait(false);
                    if (buffer.AsSpan(0,tail).IndexOf("%%EOF"u8) < 0)
                        throw new InvalidDataException("数据手册下载不完整。");
                }
                token.ThrowIfCancellationRequested();
                File.Move(temp, destination, overwrite);
                return;
            }
            finally { File.Delete(temp); }
        }
        throw new InvalidDataException("数据手册重定向次数过多。");
    }
}
