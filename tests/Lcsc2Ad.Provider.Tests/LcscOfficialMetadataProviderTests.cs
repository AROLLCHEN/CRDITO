using System.Net;
using System.Text;
using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Providers.Lcsc;

namespace Lcsc2Ad.Provider.Tests;

public sealed class LcscOfficialMetadataProviderTests
{
    private const string CategoryResponse = """
        {
          "success": true,
          "code": 200,
          "message": "",
          "result": [
            {
              "id": 10,
              "name": "Passive Components",
              "product_quantity": 3,
              "children": [
                { "id": 11, "name": "Resistors", "product_quantity": 2, "children": [] },
                { "id": 12, "name": "Capacitors", "product_quantity": 1, "children": [] }
              ]
            }
          ]
        }
        """;

    private const string CategoryProductsResponse = """
        {
          "success": true,
          "code": 200,
          "message": "",
          "result": {
            "current_page": 2,
            "page_size": 100,
            "total": 102,
            "total_page": 2,
            "product_list": [
              { "number": "C100", "quantity": 8 },
              { "number": "C101", "quantity": 0 }
            ]
          }
        }
        """;

    private const string SuccessfulSearchResponse = """
        {
          "success": true,
          "code": 200,
          "message": "",
          "result": {
            "current_page": 1,
            "page_size": 30,
            "total": 1,
            "total_page": 1,
            "product_list": [
              {
                "attributes": { "Resistance": "10kΩ", "Tolerance": "±1%" },
                "category": { "id1": 1, "id2": 2, "name1": "Resistors", "name2": "Chip Resistor" },
                "datasheet": { "pdf": "https://example.invalid/datasheet.pdf" },
                "description": "10kΩ chip resistor",
                "manufacturer": { "id": 99, "name": "Example Manufacturer" },
                "moq": 100,
                "mpn": "RC0603-10K",
                "number": "C123456",
                "order_multiple": 100,
                "package": "0603",
                "packaging": "Tape & Reel",
                "prices": [ { "currency": "CNY", "max_qty": 999, "min_qty": 100, "price": 0.0123 } ],
                "quantity": 54321,
                "title": "10kΩ 0603 Resistor"
              }
            ]
          }
        }
        """;

    [Fact]
    public void Sign_UsesStandardSha1ForOfficialCanonicalString()
    {
        var signature = LcscRequestSigner.Sign(
            "unit-test-key",
            "unit-test-secret",
            1_700_000_000,
            "1234567890abcdef");

        Assert.Equal("060fefb953ae193b338fafa86817235aedcf3ef5", signature);
    }

    [Fact]
    public async Task Search_MapsDocumentedFieldsAndNeverSendsSecret()
    {
        var handler = new RecordingHandler(_ => JsonResponse(SuccessfulSearchResponse));
        using var client = new HttpClient(handler);
        var provider = CreateProvider(client);

        var result = await provider.SearchAsync(new SearchQuery("电阻"), CancellationToken.None);

        var component = Assert.Single(result.Items);
        Assert.Equal("C123456", component.SourcePartId);
        Assert.Equal("RC0603-10K", component.ManufacturerPartNumber);
        Assert.Equal("Example Manufacturer", component.Manufacturer);
        Assert.Equal("Chip Resistor", component.Category);
        Assert.Equal("0603", component.PackageName);
        Assert.Equal(54_321, component.Stock);
        Assert.Equal(0.0123m, Assert.Single(component.PriceTiers).UnitPrice);
        Assert.Null(component.Symbol);
        Assert.Null(component.Footprint);

        var uri = Assert.Single(handler.RequestUris).OriginalString;
        Assert.Contains("keyword=%E7%94%B5%E9%98%BB", uri, StringComparison.Ordinal);
        Assert.Contains("key=test-key", uri, StringComparison.Ordinal);
        Assert.Contains("nonce=1234567890abcdef", uri, StringComparison.Ordinal);
        Assert.Contains("signature=", uri, StringComparison.Ordinal);
        Assert.DoesNotContain("test-secret", uri, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Search_CachesForSupplyTtlAndForceRefreshBypassesCache()
    {
        var handler = new RecordingHandler(_ => JsonResponse(SuccessfulSearchResponse));
        using var client = new HttpClient(handler);
        var provider = CreateProvider(client);

        var first = await provider.SearchAsync(new SearchQuery("0603"), CancellationToken.None);
        var cached = await provider.SearchAsync(new SearchQuery("0603"), CancellationToken.None);
        var refreshed = await provider.SearchAsync(new SearchQuery("0603", ForceRefresh: true), CancellationToken.None);

        Assert.False(first.IsFromCache);
        Assert.True(cached.IsFromCache);
        Assert.False(refreshed.IsFromCache);
        Assert.Equal(2, handler.RequestUris.Count);
    }

    [Fact]
    public async Task RateLimit_RetriesIdempotentGetWithExponentialDelay()
    {
        var responseIndex = 0;
        var delays = new List<TimeSpan>();
        var handler = new RecordingHandler(_ => JsonResponse(responseIndex++ == 0
            ? "{\"success\":false,\"code\":429,\"message\":\"Too many requests\",\"result\":null}"
            : SuccessfulSearchResponse));
        using var client = new HttpClient(handler);
        var provider = CreateProvider(
            client,
            new LcscApiOptions { MinimumRequestInterval = TimeSpan.Zero, MaximumRetries = 1 },
            (delay, _) =>
            {
                delays.Add(delay);
                return Task.CompletedTask;
            });

        var result = await provider.SearchAsync(new SearchQuery("0603"), CancellationToken.None);

        Assert.Single(result.Items);
        Assert.Equal(2, handler.RequestUris.Count);
        Assert.Equal([TimeSpan.FromSeconds(1)], delays);
    }

    [Fact]
    public async Task InvalidSuccessPayload_IsRejectedInsteadOfGuessingFields()
    {
        const string invalid = "{\"success\":true,\"code\":200,\"message\":\"\",\"result\":{\"product_list\":[{\"number\":\"C1\"}]}}";
        var handler = new RecordingHandler(_ => JsonResponse(invalid));
        using var client = new HttpClient(handler);
        var provider = CreateProvider(client);

        var exception = await Assert.ThrowsAsync<LcscApiException>(() =>
            provider.SearchAsync(new SearchQuery("C1"), CancellationToken.None));
        Assert.Equal("E_API_RESPONSE_INVALID", exception.ErrorCode);
    }

    [Fact]
    public async Task CatalogCategories_FlattensTheOfficialTreeAndIdentifiesLeafCategories()
    {
        var handler = new RecordingHandler(_ => JsonResponse(CategoryResponse));
        using var client = new HttpClient(handler);
        var provider = CreateProvider(client);

        var categories = await provider.GetCatalogCategoriesAsync(CancellationToken.None);

        Assert.Equal([10, 11, 12], categories.Select(category => category.Id));
        Assert.False(categories.Single(category => category.Id == 10).IsLeaf);
        Assert.True(categories.Single(category => category.Id == 11).IsLeaf);
        Assert.Equal(10, categories.Single(category => category.Id == 11).ParentId);
        Assert.Equal(2, categories.Single(category => category.Id == 11).ProductCount);
        Assert.Equal("/rest/wmsc2agent/category", Assert.Single(handler.RequestUris).AbsolutePath);
    }

    [Fact]
    public async Task CatalogPage_RequestsDocumentedCompactProductList()
    {
        var handler = new RecordingHandler(_ => JsonResponse(CategoryProductsResponse));
        using var client = new HttpClient(handler);
        var provider = CreateProvider(client);

        var page = await provider.GetCatalogPageAsync(11, 2, 100, CancellationToken.None);

        Assert.Equal(11, page.CategoryId);
        Assert.Equal(2, page.CurrentPage);
        Assert.Equal(102, page.Total);
        Assert.Equal(["C100", "C101"], page.Items.Select(item => item.PartNumber));
        Assert.Equal([8, 0], page.Items.Select(item => item.Quantity));
        var uri = Assert.Single(handler.RequestUris).OriginalString;
        Assert.Contains("/rest/wmsc2agent/category/product/11", uri, StringComparison.Ordinal);
        Assert.Contains("category_id=11", uri, StringComparison.Ordinal);
        Assert.Contains("current_page=2", uri, StringComparison.Ordinal);
        Assert.Contains("page_size=100", uri, StringComparison.Ordinal);
        Assert.Contains("user_type=2", uri, StringComparison.Ordinal);
        Assert.DoesNotContain("test-secret", uri, StringComparison.Ordinal);
    }

    private static LcscOfficialMetadataProvider CreateProvider(
        HttpClient client,
        LcscApiOptions? options = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null) =>
        new(
            client,
            new LcscCredentials("test-key", "test-secret"),
            options ?? new LcscApiOptions { MinimumRequestInterval = TimeSpan.Zero, MaximumRetries = 0 },
            () => DateTimeOffset.FromUnixTimeSeconds(1_524_662_065),
            () => "1234567890abcdef",
            delay);

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class RecordingHandler(Func<HttpRequestMessage, HttpResponseMessage> responseFactory) : HttpMessageHandler
    {
        public List<Uri> RequestUris { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestUris.Add(request.RequestUri ?? throw new InvalidOperationException("请求 URI 为空。"));
            return Task.FromResult(responseFactory(request));
        }
    }
}
