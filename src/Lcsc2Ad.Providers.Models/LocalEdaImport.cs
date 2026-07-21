using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

public sealed record LocalEdaImportRequest
{
    public required string SymbolFilePath { get; init; }
    public required string FootprintFilePath { get; init; }
    public required string SourcePartId { get; init; }
    public required string ManufacturerPartNumber { get; init; }
    public required string Manufacturer { get; init; }
    public string? Name { get; init; }
    public string? Description { get; init; }
    public string? Category { get; init; }
    public string? PackageName { get; init; }
    public string? DatasheetUrl { get; init; }
    public string? ProductUrl { get; init; }
    public IReadOnlyDictionary<string, string> Parameters { get; init; } = new Dictionary<string, string>();
    public bool UserConfirmedAuthorization { get; init; }
}

public sealed class LocalEdaImportException : IOException
{
    public LocalEdaImportException(string errorCode, string message, string? filePath = null, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        FilePath = filePath;
    }

    public string ErrorCode { get; }
    public string? FilePath { get; }
}

public interface ILocalEdaExportProvider
{
    Task<ComponentRecord> ImportAsync(LocalEdaImportRequest request, CancellationToken cancellationToken = default);
}
