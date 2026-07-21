using System.Security.Cryptography;
using System.Text.Json;

namespace Lcsc2Ad.Ipc;

public sealed record JobVerificationResult(bool IsValid, string ErrorCode, string Message)
{
    public static JobVerificationResult Valid { get; } = new(true, string.Empty, string.Empty);
}

public static class JobChecksumVerifier
{
    public static async Task<JobVerificationResult> VerifyAsync(
        string jobDirectory,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(jobDirectory);
        var checksumPath = Path.Combine(jobDirectory, "checksum.json");
        if (!File.Exists(checksumPath))
        {
            return new JobVerificationResult(false, "E_JOB_CHECKSUM_MISSING", "任务缺少 checksum.json。");
        }

        Dictionary<string, string>? expected;
        try
        {
            await using var stream = File.OpenRead(checksumPath);
            expected = await JsonSerializer.DeserializeAsync<Dictionary<string, string>>(
                stream,
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        catch (JsonException exception)
        {
            return new JobVerificationResult(false, "E_JOB_CHECKSUM_FORMAT", exception.Message);
        }

        if (expected is null || expected.Count == 0)
        {
            return new JobVerificationResult(false, "E_JOB_CHECKSUM_EMPTY", "校验和列表为空。");
        }

        var actualFiles = Directory.EnumerateFiles(jobDirectory)
            .Select(Path.GetFileName)
            .Where(name => !string.Equals(name, "checksum.json", StringComparison.OrdinalIgnoreCase))
            .ToHashSet(StringComparer.Ordinal);
        if (!actualFiles.SetEquals(expected.Keys))
        {
            return new JobVerificationResult(false, "E_JOB_FILE_SET", "任务文件集合与 checksum.json 不一致。");
        }

        foreach (var entry in expected.OrderBy(entry => entry.Key, StringComparer.Ordinal))
        {
            if (!string.Equals(Path.GetFileName(entry.Key), entry.Key, StringComparison.Ordinal) || Path.IsPathRooted(entry.Key))
            {
                return new JobVerificationResult(false, "E_JOB_PATH", "校验和包含非法文件路径。");
            }

            byte[] expectedHash;
            try
            {
                expectedHash = Convert.FromHexString(entry.Value);
            }
            catch (FormatException)
            {
                return new JobVerificationResult(false, "E_JOB_CHECKSUM_FORMAT", $"{entry.Key} 的 SHA-256 格式无效。");
            }

            if (expectedHash.Length != SHA256.HashSizeInBytes)
            {
                return new JobVerificationResult(false, "E_JOB_CHECKSUM_FORMAT", $"{entry.Key} 的 SHA-256 长度无效。");
            }

            await using var file = File.OpenRead(Path.Combine(jobDirectory, entry.Key));
            var actualHash = await SHA256.HashDataAsync(file, cancellationToken).ConfigureAwait(false);
            if (!CryptographicOperations.FixedTimeEquals(expectedHash, actualHash))
            {
                return new JobVerificationResult(false, "E_JOB_CHECKSUM_MISMATCH", $"{entry.Key} 校验失败。");
            }
        }

        if (!actualFiles.Contains(AltiumBridgeSerializer.FileName))
        {
            return new JobVerificationResult(false, "E_JOB_BRIDGE_MISSING", $"任务缺少 {AltiumBridgeSerializer.FileName}。");
        }

        return JobVerificationResult.Valid;
    }
}
