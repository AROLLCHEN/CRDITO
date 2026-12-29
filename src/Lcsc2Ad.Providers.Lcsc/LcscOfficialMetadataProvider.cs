using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;

namespace Lcsc2Ad.Providers.Lcsc;

public sealed class LcscOfficialMetadataProvider : IComponentMetadataProvider
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _httpClient;
    private readonly LcscCredentials _credentials;
    private readonly LcscApiOptions _options;
    private readonly Func<DateTimeOffset> _utcNow;
    private readonly Func<string> _nonceFactory;
    private readonly Func<TimeSpan, CancellationToken, Task> _delay;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly Dictionary<string, (DateTimeOffset ExpiresAt, SearchResult Result)> _searchCache = new(StringComparer.Ordinal);
    private DateTimeOffset _lastRequestAt = DateTimeOffset.MinValue;

    public LcscOfficialMetadataProvider(
        HttpClient httpClient,
        LcscCredentials credentials,
        LcscApiOptions? options = null,
        Func<DateTimeOffset>? utcNow = null,
        Func<string>? nonceFactory = null,
        Func<TimeSpan, CancellationToken, Task>? delay = null)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _options = options ?? new LcscApiOptions();
        _utcNow = utcNow ?? (() => DateTimeOffset.UtcNow);
        _nonceFactory = nonceFactory ?? LcscRequestSigner.CreateNonce;
        _delay = delay ?? Task.Delay;
        if (_httpClient.BaseAddress is null)
        {
            _httpClient.BaseAddress = _options.BaseAddress;
        }

        _httpClient.Timeout = _options.RequestTimeout;
    }

    public static LcscOfficialMetadataProvider CreateDefault() =>
        new(new HttpClient(), LcscCredentials.FromEnvironment());

    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        var keyword = query.Text.Trim();
        if (keyword.Length == 0)
        {
            return new SearchResult([]);
        }

        if (keyword.Length > 500)
        {
            throw new ArgumentOutOfRangeException(nameof(query), "LCSC 关键词不能超过 500 个字符。");
        }

        var cacheKey = $"{keyword}|{query.InStockOnly}";
        lock (_searchCache)
        {
            if (!query.ForceRefresh && _searchCache.TryGetValue(cacheKey, out var cached) && cached.ExpiresAt > _utcNow())
            {
                return cached.Result with { IsFromCache = true };
            }
        }

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["current_page"] = "1",
            ["is_available"] = query.InStockOnly ? "true" : "false",
            ["is_pre_sale"] = "false",
            ["keyword"] = keyword,
            ["match_type"] = "fuzzy",
            ["page_size"] = Math.Clamp(_options.PageSize, 1, 30).ToString(CultureInfo.InvariantCulture),
            ["currency"] = _options.Currency
        };
        var page = await GetAsync<LcscProductPageDto>("/rest/wmsc2agent/search/product", parameters, cancellationToken);
        var items = (page.Products ?? []).Select(MapProduct).ToArray();
        var result = new SearchResult(items);
        lock (_searchCache)
        {
            _searchCache[cacheKey] = (_utcNow() + _options.SupplyCacheDuration, result);
        }

        return result;
    }

    public async Task<ComponentRecord> GetDetailsAsync(string sourcePartId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePartId);
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["product_number"] = sourcePartId.Trim(),
            ["currency"] = _options.Currency
        };
        var path = $"/rest/wmsc2agent/product/info/{Uri.EscapeDataString(sourcePartId.Trim())}";
        var product = await GetAsync<LcscProductDto>(path, parameters, cancellationToken);
        return MapProduct(product);
    }

    /// <summary>
    /// Reads the complete official LCSC category tree. The category API is the
    /// supported catalog-discovery entry point; it avoids attempting to infer
    /// a complete catalog from keyword search prefixes.
    /// </summary>
    public async Task<IReadOnlyList<LcscCatalogCategory>> GetCatalogCategoriesAsync(CancellationToken cancellationToken)
    {
        var roots = await GetAsync<IReadOnlyList<LcscCatalogCategoryDto>>(
            "/rest/wmsc2agent/category",
            new Dictionary<string, string>(StringComparer.Ordinal),
            cancellationToken).ConfigureAwait(false);
        var result = new List<LcscCatalogCategory>();
        foreach (var root in roots)
        {
            AddCategory(root, parentId: null, result);
        }

        return result;
    }

    /// <summary>
    /// Reads a page from the official category product list. user_type=2 is
    /// explicitly documented to return only product id, LCSC number and stock,
    /// which is sufficient for a complete conversion manifest.
    /// </summary>
    public async Task<LcscCatalogPage> GetCatalogPageAsync(
        int categoryId,
        int currentPage,
        int pageSize,
        CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(categoryId);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(currentPage);
        ArgumentOutOfRangeException.ThrowIfLessThan(pageSize, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(pageSize, 100);

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["category_id"] = categoryId.ToString(CultureInfo.InvariantCulture),
            ["current_page"] = currentPage.ToString(CultureInfo.InvariantCulture),
            ["page_size"] = pageSize.ToString(CultureInfo.InvariantCulture),
            ["user_type"] = "2"
        };
        var page = await GetAsync<LcscProductPageDto>(
            $"/rest/wmsc2agent/category/product/{categoryId.ToString(CultureInfo.InvariantCulture)}",
            parameters,
            cancellationToken).ConfigureAwait(false);
        if (page.CurrentPage != currentPage)
        {
            throw new LcscApiException(
                "E_API_RESPONSE_INVALID",
                $"LCSC category {categoryId} returned page {page.CurrentPage}, expected {currentPage}.",
                false);
        }

        if (page.PageSize <= 0 || page.PageSize > 100 || page.Total < 0 || page.TotalPages < 0)
        {
            throw new LcscApiException("E_API_RESPONSE_INVALID", "LCSC category response has invalid paging values.", false);
        }

        var items = (page.Products ?? [])
            .Select(product => product.Number?.Trim())
            .Select(number => string.IsNullOrWhiteSpace(number)
                ? throw new LcscApiException("E_API_RESPONSE_INVALID", "LCSC category response contains a product without number.", false)
                : number)
            .Select((number, index) => new LcscCatalogItem(number, page.Products![index].Quantity))
            .ToArray();
        return new LcscCatalogPage(categoryId, page.CurrentPage, page.PageSize, page.Total, page.TotalPages, items);
    }

    private async Task<T> GetAsync<T>(string path, IReadOnlyDictionary<string, string> parameters, CancellationToken cancellationToken)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await ThrottleAsync(cancellationToken);
                var requestUri = BuildSignedUri(path, parameters);
                using var response = await _httpClient.GetAsync(requestUri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
                var content = await response.Content.ReadAsStringAsync(cancellationToken);

                if (response.StatusCode == HttpStatusCode.TooManyRequests)
                {
                    if (attempt < _options.MaximumRetries)
                    {
                        await DelayBeforeRetryAsync(attempt, cancellationToken);
                        continue;
                    }

                    throw new LcscApiException("E_API_RATE_LIMIT", "LCSC API 请求过于频繁。", true, RetryDelay(attempt));
                }

                if ((int)response.StatusCode >= 500)
                {
                    if (attempt < _options.MaximumRetries)
                    {
                        await DelayBeforeRetryAsync(attempt, cancellationToken);
                        continue;
                    }

                    throw new LcscApiException("E_API_SERVER", $"LCSC API 服务错误：{(int)response.StatusCode}。", true);
                }

                if (!response.IsSuccessStatusCode)
                {
                    var code = response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? "E_API_AUTH" : "E_API_SERVER";
                    throw new LcscApiException(code, $"LCSC API HTTP 错误：{(int)response.StatusCode}。", code != "E_API_AUTH");
                }

                LcscResponse<T>? envelope;
                try
                {
                    envelope = JsonSerializer.Deserialize<LcscResponse<T>>(content, JsonOptions);
                }
                catch (JsonException exception)
                {
                    throw new LcscApiException("E_API_RESPONSE_INVALID", "LCSC API 返回了无法解析的 JSON。", false, innerException: exception);
                }

                if (envelope is null)
                {
                    throw new LcscApiException("E_API_RESPONSE_INVALID", "LCSC API 响应为空。", false);
                }

                if (!envelope.Success)
                {
                    if (IsMinuteRateLimit(envelope.Code, envelope.Message) && attempt < _options.MaximumRetries)
                    {
                        await DelayBeforeRetryAsync(attempt, cancellationToken);
                        continue;
                    }

                    throw MapApiError(envelope.Code, envelope.Message);
                }

                return envelope.Result ?? throw new LcscApiException("E_API_RESPONSE_INVALID", "LCSC API 成功响应缺少 result。", false);
            }
            catch (OperationCanceledException exception) when (!cancellationToken.IsCancellationRequested && attempt >= _options.MaximumRetries)
            {
                throw new LcscApiException("E_API_TIMEOUT", "LCSC API 请求超时。", true, innerException: exception);
            }
            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
            {
                await DelayBeforeRetryAsync(attempt, cancellationToken);
            }
            catch (HttpRequestException exception) when (attempt >= _options.MaximumRetries)
            {
                throw new LcscApiException("E_API_SERVER", "无法连接 LCSC API。", true, innerException: exception);
            }
            catch (HttpRequestException) when (attempt < _options.MaximumRetries)
            {
                await DelayBeforeRetryAsync(attempt, cancellationToken);
            }
        }
    }

    private static void AddCategory(LcscCatalogCategoryDto category, int? parentId, ICollection<LcscCatalogCategory> result)
    {
        if (category.Id <= 0 || string.IsNullOrWhiteSpace(category.Name) || category.ProductQuantity is < 0)
        {
            throw new LcscApiException("E_API_RESPONSE_INVALID", "LCSC category response contains an invalid category node.", false);
        }

        var children = category.Children ?? [];
        result.Add(new LcscCatalogCategory(
            category.Id,
            category.Name.Trim(),
            category.ProductQuantity ?? 0,
            children.Count == 0,
            parentId));
        foreach (var child in children)
        {
            AddCategory(child, category.Id, result);
        }
    }

    private Uri BuildSignedUri(string path, IReadOnlyDictionary<string, string> parameters)
    {
        var timestamp = _utcNow().ToUnixTimeSeconds();
        var nonce = _nonceFactory();
        var all = new Dictionary<string, string>(parameters, StringComparer.Ordinal)
        {
            ["key"] = _credentials.Key,
            ["nonce"] = nonce,
            ["signature"] = LcscRequestSigner.Sign(_credentials.Key, _credentials.Secret, timestamp, nonce),
            ["timestamp"] = timestamp.ToString(CultureInfo.InvariantCulture)
        };
        var query = string.Join("&", all.OrderBy(item => item.Key, StringComparer.Ordinal)
            .Select(item => $"{Uri.EscapeDataString(item.Key)}={Uri.EscapeDataString(item.Value)}"));
        return new Uri($"{path}?{query}", UriKind.Relative);
    }

    private ComponentRecord MapProduct(LcscProductDto product)
    {
        var number = Required(product.Number, "number");
        var mpn = Required(product.ManufacturerPartNumber, "mpn");
        var manufacturer = Required(product.Manufacturer?.Name, "manufacturer.name");
        var title = Required(product.Title, "title");
        var parameters = new Dictionary<string, string>(product.Attributes ?? new Dictionary<string, string>(), StringComparer.Ordinal)
        {
            ["MOQ"] = product.MinimumOrderQuantity?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["OrderMultiple"] = product.OrderMultiple?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["Packaging"] = product.Packaging ?? string.Empty
        };
        var prices = (product.Prices ?? [])
            .Where(price => price.MinimumQuantity.HasValue && price.Price.HasValue)
            .Select(price => new PriceTier(price.MinimumQuantity!.Value, price.Price!.Value, price.Currency ?? _options.Currency))
            .ToArray();
        var hashPayload = JsonSerializer.Serialize(product, JsonOptions);
        return ComponentRecordTextNormalizer.Normalize(new ComponentRecord
        {
            Source = "LCSC Official API",
            SourcePartId = number,
            ManufacturerPartNumber = mpn,
            Manufacturer = manufacturer,
            Name = title,
            Description = product.Description,
            Category = product.Category?.SecondaryName ?? product.Category?.PrimaryName,
            PackageName = product.Package,
            DatasheetUrl = product.Datasheet?.Pdf,
            Stock = product.Quantity,
            MetadataUpdatedAt = _utcNow(),
            SupplyDataUpdatedAt = _utcNow(),
            Parameters = parameters,
            PriceTiers = prices,
            ModelVersion = "lcsc-openapi-v1",
            ContentHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(hashPayload))).ToLowerInvariant()
        });
    }

    private async Task ThrottleAsync(CancellationToken cancellationToken)
    {
        await _requestGate.WaitAsync(cancellationToken);
        try
        {
            var remaining = _options.MinimumRequestInterval - (_utcNow() - _lastRequestAt);
            if (remaining > TimeSpan.Zero)
            {
                await _delay(remaining, cancellationToken);
            }

            _lastRequestAt = _utcNow();
        }
        finally
        {
            _requestGate.Release();
        }
    }

    private Task DelayBeforeRetryAsync(int attempt, CancellationToken cancellationToken) => _delay(RetryDelay(attempt), cancellationToken);
    private static TimeSpan RetryDelay(int attempt) => TimeSpan.FromSeconds(Math.Min(60, 1 << Math.Min(attempt, 6)));

    private static LcscApiException MapApiError(int code, string? message)
    {
        if (code is 4001 or 4002 or 4003 or 4004 or 4006 or 403 or 424 or 425 or 426 or 428 or 431 or 432 or 5003)
        {
            return new LcscApiException("E_API_AUTH", message ?? "LCSC API 鉴权失败。", true);
        }

        if (code is 4005 or 427 || code == 430 && !ContainsAny(message, "daily", "quota", "day"))
        {
            return new LcscApiException("E_API_SIGNATURE", message ?? "LCSC API 签名校验失败。", true);
        }

        if (IsMinuteRateLimit(code, message))
        {
            return new LcscApiException("E_API_RATE_LIMIT", message ?? "LCSC API 每分钟请求额度已用尽。", true, TimeSpan.FromSeconds(60));
        }

        if (code == 438 || code == 430 && ContainsAny(message, "daily", "quota", "day"))
        {
            return new LcscApiException("E_API_RATE_LIMIT", message ?? "LCSC API 每日请求额度已用尽。", true);
        }

        return code is 5001 or 5002
            ? new LcscApiException("E_API_SERVER", message ?? "LCSC API 服务错误。", true)
            : new LcscApiException("E_API_RESPONSE_INVALID", message ?? $"LCSC API 返回错误代码 {code}。", false);
    }

    private static bool IsMinuteRateLimit(int code, string? message) =>
        code == 437 || code == 429 && ContainsAny(message, "too many", "minute", "rate limit");

    private static bool ContainsAny(string? value, params string[] terms) =>
        value is not null && terms.Any(term => value.Contains(term, StringComparison.OrdinalIgnoreCase));

    private static string Required(string? value, string field) =>
        string.IsNullOrWhiteSpace(value)
            ? throw new LcscApiException("E_API_RESPONSE_INVALID", $"LCSC API 响应缺少必需字段 {field}。", false)
            : value;
}
