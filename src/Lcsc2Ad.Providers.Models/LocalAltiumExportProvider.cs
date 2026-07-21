using System.Security.Cryptography;
using Lcsc2Ad.Core.Providers;

namespace Lcsc2Ad.Providers.Models;

public sealed record LocalAltiumLibraryRequest
{
    public required string SchematicLibraryPath { get; init; }
    public required string PcbLibraryPath { get; init; }
    public bool UserConfirmedAuthorization { get; init; }
}

public sealed record LocalAltiumLibraryPair(
    string SchematicLibraryPath,
    string PcbLibraryPath,
    string SchematicSha256,
    string PcbSha256,
    long TotalBytes,
    ModelAvailability ConversionAvailability,
    string Message);

public interface ILocalAltiumExportProvider
{
    Task<LocalAltiumLibraryPair> InspectAsync(LocalAltiumLibraryRequest request, CancellationToken cancellationToken = default);
}

public sealed class LocalAltiumExportProvider : ILocalAltiumExportProvider
{
    public const long MaximumLibrarySizeBytes = 256L * 1024 * 1024;
    private static ReadOnlySpan<byte> OleCompoundFileMagic => [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];

    public async Task<LocalAltiumLibraryPair> InspectAsync(
        LocalAltiumLibraryRequest request,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (!request.UserConfirmedAuthorization)
        {
            throw new LocalEdaImportException(
                "E_MODEL_AUTH_REQUIRED",
                "必须确认 Altium 库由用户主动提供或已获得使用授权，程序才会读取。");
        }

        var schematic = ValidateLibrary(request.SchematicLibraryPath, ".SchLib", "原理图库");
        var pcb = ValidateLibrary(request.PcbLibraryPath, ".PcbLib", "PCB 库");
        var schematicHash = await InspectAndHashAsync(schematic, cancellationToken).ConfigureAwait(false);
        var pcbHash = await InspectAndHashAsync(pcb, cancellationToken).ConfigureAwait(false);
        return new LocalAltiumLibraryPair(
            schematic.FullName,
            pcb.FullName,
            schematicHash,
            pcbHash,
            checked(schematic.Length + pcb.Length),
            ModelAvailability.ManualExportRequired,
            "二进制 SchLib/PcbLib 已通过文件类型、大小和 OLE 容器检查；为避免直接解析专有二进制格式，内部模型提取必须在 Altium Designer 脚本中执行。");
    }

    private static FileInfo ValidateLibrary(string path, string expectedExtension, string label)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new LocalEdaImportException("E_FILE_NOT_FOUND", $"未指定{label}文件。", path);
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(path);
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new LocalEdaImportException("E_FILE_PATH", $"{label}路径无效：{exception.Message}", path, exception);
        }

        var info = new FileInfo(fullPath);
        if (!info.Exists)
        {
            throw new LocalEdaImportException("E_FILE_NOT_FOUND", $"找不到{label}文件：{fullPath}", fullPath);
        }

        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new LocalEdaImportException("E_FILE_REPARSE_POINT", $"出于安全原因，不读取符号链接或重解析点：{fullPath}", fullPath);
        }

        if (!string.Equals(info.Extension, expectedExtension, StringComparison.OrdinalIgnoreCase))
        {
            throw new LocalEdaImportException(
                "E_MODEL_FORMAT_UNSUPPORTED",
                $"{label}扩展名必须是 {expectedExtension}：{fullPath}",
                fullPath);
        }

        if (info.Length < OleCompoundFileMagic.Length)
        {
            throw new LocalEdaImportException("E_MODEL_PARSE", $"{label}文件太短，无法包含有效 Altium 库：{fullPath}", fullPath);
        }

        if (info.Length > MaximumLibrarySizeBytes)
        {
            throw new LocalEdaImportException(
                "E_MODEL_TOO_LARGE",
                $"{label}文件为 {info.Length:N0} 字节，超过 {MaximumLibrarySizeBytes:N0} 字节限制：{fullPath}",
                fullPath);
        }

        return info;
    }

    private static async Task<string> InspectAndHashAsync(FileInfo file, CancellationToken cancellationToken)
    {
        try
        {
            await using var stream = new FileStream(
                file.FullName,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read,
                bufferSize: 128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            var header = new byte[OleCompoundFileMagic.Length];
            await stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
            if (!header.AsSpan().SequenceEqual(OleCompoundFileMagic))
            {
                throw new LocalEdaImportException(
                    "E_MODEL_FORMAT_UNSUPPORTED",
                    $"{file.FullName} 不是 Altium 二进制库使用的 OLE Compound File 容器。",
                    file.FullName);
            }

            stream.Position = 0;
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (LocalEdaImportException)
        {
            throw;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new LocalEdaImportException("E_FILE_PERMISSION", $"无法读取文件 {file.FullName}：{exception.Message}", file.FullName, exception);
        }
    }
}
