using System.Security.Cryptography;
using System.Text;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Providers.Models;

/// <summary>
/// Builds a component from an already-authorized EasyEDA Pro source bundle.
/// This type deliberately performs no network access. Callers are responsible
/// for obtaining the source files under the vendor's applicable licence.
/// </summary>
public static class AuthorizedEasyEdaProSourceImporter
{
    public static ComponentRecord Import(AuthorizedEasyEdaProSource source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var partId = Require(source.PartId, nameof(source.PartId));
        var symbolPath = RequireExistingFile(source.SymbolPath, nameof(source.SymbolPath));
        var footprintPath = RequireExistingFile(source.FootprintPath, nameof(source.FootprintPath));
        var symbolText = File.ReadAllText(symbolPath, new UTF8Encoding(false, true));
        var footprintText = File.ReadAllText(footprintPath, new UTF8Encoding(false, true));
        var symbol = EasyEdaProParser.ParseSymbol(symbolText);
        var footprint = EasyEdaProParser.ParseFootprint(footprintText);

        ThreeDModel? model = null;
        var hashInputs = new List<string> { symbolText, footprintText, partId };
        if (!string.IsNullOrWhiteSpace(source.StepPath))
        {
            var stepPath = RequireExistingFile(source.StepPath, nameof(source.StepPath));
            var stepHash = HashFile(stepPath);
            var transform = string.IsNullOrWhiteSpace(source.ModelTransform) ? null : source.ModelTransform;
            model = new ThreeDModel(
                Path.GetFileName(stepPath),
                stepHash,
                stepPath,
                SourceUri: null,
                EasyEdaProParser.ParseModelPlacement(transform),
                transform);
            hashInputs.Add(stepHash);
            if (transform is not null)
            {
                hashInputs.Add(transform);
            }
        }

        var parameters = new Dictionary<string, string>(source.Parameters ?? new Dictionary<string, string>(), StringComparer.Ordinal);
        parameters["Source Symbol"] = Path.GetFileName(symbolPath);
        parameters["Source Footprint"] = Path.GetFileName(footprintPath);
        if (model is not null)
        {
            parameters["Source 3D Model"] = model.FileName;
        }

        var mpn = string.IsNullOrWhiteSpace(source.ManufacturerPartNumber) ? partId : source.ManufacturerPartNumber.Trim();
        return new ComponentRecord
        {
            Source = string.IsNullOrWhiteSpace(source.Source) ? "Authorized EasyEDA Pro source bundle" : source.Source.Trim(),
            SourcePartId = partId,
            ManufacturerPartNumber = mpn,
            Manufacturer = source.Manufacturer?.Trim() ?? string.Empty,
            Name = string.IsNullOrWhiteSpace(source.Name) ? mpn : source.Name.Trim(),
            Description = source.Description?.Trim(),
            Category = source.Category?.Trim(),
            PackageName = source.PackageName?.Trim(),
            DatasheetUrl = source.DatasheetUrl?.Trim(),
            ProductUrl = source.ProductUrl?.Trim(),
            MetadataUpdatedAt = source.MetadataUpdatedAt ?? DateTimeOffset.UtcNow,
            Parameters = parameters,
            Symbol = symbol,
            Footprint = footprint,
            ThreeDModel = model,
            ModelVersion = "easyeda-pro-authorized-source-v1",
            ContentHash = HashText(string.Join("\n", hashInputs))
        };
    }

    private static string Require(string? value, string name) =>
        string.IsNullOrWhiteSpace(value) ? throw new InvalidDataException($"{name} is required.") : value.Trim();

    private static string RequireExistingFile(string? path, string name)
    {
        var result = Require(path, name);
        if (!File.Exists(result))
        {
            throw new FileNotFoundException($"{name} does not exist.", result);
        }

        return Path.GetFullPath(result);
    }

    private static string HashFile(string path) => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))).ToLowerInvariant();

    private static string HashText(string content) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content))).ToLowerInvariant();
}

public sealed record AuthorizedEasyEdaProSource(
    string PartId,
    string SymbolPath,
    string FootprintPath,
    string? StepPath = null,
    string? ManufacturerPartNumber = null,
    string? Manufacturer = null,
    string? Name = null,
    string? Description = null,
    string? Category = null,
    string? PackageName = null,
    string? DatasheetUrl = null,
    string? ProductUrl = null,
    string? ModelTransform = null,
    string? Source = null,
    DateTimeOffset? MetadataUpdatedAt = null,
    IReadOnlyDictionary<string, string>? Parameters = null);
