using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;

namespace Lcsc2Ad.Providers.Models;

public sealed class MockMetadataProvider : IComponentMetadataProvider
{
    private readonly IReadOnlyList<ComponentRecord> _components = MockComponentFactory.CreateAll();

    public Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var text = query.Text.Trim();
        var items = _components.Where(component =>
                (!query.InStockOnly || component.Stock > 0) &&
                (!query.HasEdaModelOnly || component is { Symbol: not null, Footprint: not null }) &&
                (text.Length == 0 || SearchableFields(component).Any(value => value.Contains(text, StringComparison.OrdinalIgnoreCase))))
            .ToArray();

        return Task.FromResult(new SearchResult(items));
    }

    public Task<ComponentRecord> GetDetailsAsync(string sourcePartId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var component = _components.SingleOrDefault(item => string.Equals(item.SourcePartId, sourcePartId, StringComparison.OrdinalIgnoreCase));
        return component is null
            ? Task.FromException<ComponentRecord>(new KeyNotFoundException($"找不到 Mock 器件 {sourcePartId}。"))
            : Task.FromResult(component);
    }

    private static IEnumerable<string> SearchableFields(ComponentRecord component)
    {
        yield return component.SourcePartId;
        yield return component.ManufacturerPartNumber;
        yield return component.Manufacturer;
        yield return component.Name;
        yield return component.Description ?? string.Empty;
        yield return component.PackageName ?? string.Empty;
        foreach (var parameter in component.Parameters)
        {
            yield return parameter.Key;
            yield return parameter.Value;
        }
    }
}
