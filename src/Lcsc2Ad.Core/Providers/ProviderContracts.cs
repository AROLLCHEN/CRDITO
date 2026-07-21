using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.Core.Providers;

public sealed record SearchQuery(
    string Text,
    bool InStockOnly = false,
    bool HasEdaModelOnly = false,
    bool ForceRefresh = false);

public sealed record SearchResult(IReadOnlyList<ComponentRecord> Items, bool IsFromCache = false);

public enum ModelAvailability
{
    Available,
    ModelUnavailable,
    AuthorizationRequired,
    ManualExportRequired,
    UnsupportedFormat
}

public sealed record RawEdaModel(string Format, ReadOnlyMemory<byte> Content);

public interface IComponentMetadataProvider
{
    Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken cancellationToken);
    Task<ComponentRecord> GetDetailsAsync(string sourcePartId, CancellationToken cancellationToken);
}

public interface IEdaModelProvider
{
    Task<ModelAvailability> CheckAvailabilityAsync(string sourcePartId, CancellationToken cancellationToken);
    Task<RawEdaModel> GetModelAsync(string sourcePartId, CancellationToken cancellationToken);
}
