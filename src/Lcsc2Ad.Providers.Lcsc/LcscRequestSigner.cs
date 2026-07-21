using System.Security.Cryptography;
using System.Text;

namespace Lcsc2Ad.Providers.Lcsc;

public static class LcscRequestSigner
{
    private const string NonceAlphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789";

    public static string Sign(string key, string secret, long timestamp, string nonce)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        ArgumentException.ThrowIfNullOrWhiteSpace(secret);
        if (nonce.Length != 16)
        {
            throw new ArgumentException("LCSC nonce 必须是 16 个字符。", nameof(nonce));
        }

        var canonical = $"key={key}&nonce={nonce}&secret={secret}&timestamp={timestamp}";
        return Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(canonical))).ToLowerInvariant();
    }

    public static string CreateNonce()
    {
        Span<byte> random = stackalloc byte[16];
        RandomNumberGenerator.Fill(random);
        Span<char> nonce = stackalloc char[16];
        for (var index = 0; index < random.Length; index++)
        {
            nonce[index] = NonceAlphabet[random[index] % NonceAlphabet.Length];
        }

        return new string(nonce);
    }
}
