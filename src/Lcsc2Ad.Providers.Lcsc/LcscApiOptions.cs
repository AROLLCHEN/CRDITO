namespace Lcsc2Ad.Providers.Lcsc;

public sealed record LcscApiOptions
{
    public Uri BaseAddress { get; init; } = new("https://ips.lcsc.com", UriKind.Absolute);
    public TimeSpan RequestTimeout { get; init; } = TimeSpan.FromSeconds(20);
    public TimeSpan SupplyCacheDuration { get; init; } = TimeSpan.FromSeconds(60);
    public TimeSpan MinimumRequestInterval { get; init; } = TimeSpan.FromMilliseconds(500);
    public int PageSize { get; init; } = 30;
    public int MaximumRetries { get; init; } = 4;
    public string Currency { get; init; } = "CNY";
}
