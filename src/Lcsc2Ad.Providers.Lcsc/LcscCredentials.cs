namespace Lcsc2Ad.Providers.Lcsc;

public sealed record LcscCredentials(string Key, string Secret)
{
    public static LcscCredentials FromEnvironment()
    {
        var key = Environment.GetEnvironmentVariable("LCSC_API_KEY");
        var secret = Environment.GetEnvironmentVariable("LCSC_API_SECRET");
        if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(secret))
        {
            throw new LcscApiException(
                "E_API_AUTH",
                "尚未配置 LCSC 官方 API 凭据。请设置 LCSC_API_KEY 和 LCSC_API_SECRET 环境变量。",
                recoverable: true);
        }

        return new LcscCredentials(key.Trim(), secret.Trim());
    }
}
