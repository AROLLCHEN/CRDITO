using System.Text;
using Lcsc2Ad.Core.Providers;

namespace Lcsc2Ad.Providers.Models;

public sealed class MockEdaModelProvider : IEdaModelProvider
{
    private static readonly IReadOnlySet<string> AvailableIds = MockComponentFactory.CreateAll()
        .Select(component => component.SourcePartId)
        .ToHashSet(StringComparer.OrdinalIgnoreCase);

    public Task<ModelAvailability> CheckAvailabilityAsync(string sourcePartId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(AvailableIds.Contains(sourcePartId) ? ModelAvailability.Available : ModelAvailability.ModelUnavailable);
    }

    public Task<RawEdaModel> GetModelAsync(string sourcePartId, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (!AvailableIds.Contains(sourcePartId))
        {
            return Task.FromException<RawEdaModel>(new KeyNotFoundException($"找不到 Mock EDA 模型 {sourcePartId}。"));
        }

        return Task.FromResult(new RawEdaModel(
            "lcsc2ad-mock-json",
            Encoding.UTF8.GetBytes($"{{\"sourcePartId\":\"{sourcePartId}\",\"schemaVersion\":\"1.0\"}}")));
    }
}
