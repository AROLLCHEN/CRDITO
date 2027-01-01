using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;

namespace Lcsc2Ad.Providers.Models;

public sealed record JlcEdaResourceBundle(
    ComponentRecord Component,
    string? SymbolSourcePath,
    string? FootprintSourcePath,
    string? StepPath);

public sealed record JlcEdaSearchPage(
    IReadOnlyList<ComponentRecord> Items,
    int Page,
    int Total,
    bool HasMore)
{
    public Dictionary<string, string[]> Facets { get; init; } = [];
}

/// <summary>
/// 用户主动选择后使用的实验性嘉立创 EDA 在线模型源。
/// 该源只执行按需查询，默认不启用，不读取 Cookie，也不绕过登录或验证码。
/// </summary>
public sealed partial class JlcEdaOnlineProvider : IComponentMetadataProvider, IDisposable
{
    public const string SourceName = "嘉立创EDA在线模型（实验）";

    public const string FullModelVersion = "easyeda-pro-symbol-1.1-footprint-1.8-preview-1.2-model-transform-1.0";
    public const string GeometryVersion = FullModelVersion + "-2d";

    private const string ApiRoot = "https://pro.lceda.cn/api/";
    private const string ModelRoot = "https://modules.lceda.cn/qAxj6KHrDKw4blvCG8QJPs7Y/";
    private const int MaximumJsonBytes = 16 * 1024 * 1024;
    private const long MaximumStepBytes = 64L * 1024 * 1024;
    private const int SearchPageSize = 10;
    private static readonly JsonSerializerOptions ExportJsonOptions = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _cacheRoot;
    private readonly SemaphoreSlim _requestGate = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Uri, (string Path, string Hash)> _verifiedSteps = new();
    private readonly Dictionary<string, JlcEdaResourceBundle> _bundles = new(StringComparer.OrdinalIgnoreCase);
    private readonly record struct PageKey(string Keyword, int Page, int Size, bool InStock, bool HasModel);
    private readonly Dictionary<PageKey, (long At, JlcEdaSearchPage Page)> _pages = [];
    private const int SearchCacheMs = 45_000;
    private static PageKey Key(SearchQuery query, int page, int size) =>
        new(query.Text.Trim(), page, size, query.InStockOnly, query.HasEdaModelOnly);

    private JlcEdaSearchPage? FindPage(PageKey key)
    {
        lock (_pages)
            return _pages.TryGetValue(key, out var hit) && Environment.TickCount64-hit.At < SearchCacheMs
                ? hit.Page : null;
    }

    public bool HasRecentSearch(SearchQuery query, int pageSize) =>
        !query.ForceRefresh && FindPage(Key(query,1,pageSize)) != null;
    // Keep the device snapshot only as long as its actual search row survives.
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<ComponentRecord, DeviceSnapshot> _devices = new();
    private sealed record DeviceSnapshot(string Uuid, JsonElement Attributes);
    // Rate-limit request starts without holding the gate while a response is
    // downloaded. This preserves the API pacing while allowing independent
    // symbol, footprint, and model requests to overlap their network latency.
    private DateTimeOffset _lastRequestStartedAt = DateTimeOffset.MinValue;

    public JlcEdaOnlineProvider(string cacheRoot, HttpClient? httpClient = null, string? managedRoot = null, string? responses = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(cacheRoot);
        _cacheRoot = Path.GetFullPath(cacheRoot);
        ManagedRoot = Path.GetFullPath(managedRoot ?? Path.Combine(_cacheRoot, "Models"));
        ResponseCache = Path.GetFullPath(responses ?? _cacheRoot);
        Directory.CreateDirectory(_cacheRoot);
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? new HttpClient
        {
            BaseAddress = new Uri(ApiRoot),
            Timeout = TimeSpan.FromSeconds(30)
        };
        _httpClient.DefaultRequestHeaders.UserAgent.Clear();
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("LCSC2AD", "1.1"));
        _httpClient.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("(+user-initiated-model-preview)"));
    }

    public async Task<SearchResult> SearchAsync(SearchQuery query, CancellationToken cancellationToken)
    {
        var page = await SearchPageAsync(query, 1, cancellationToken).ConfigureAwait(false);
        return new SearchResult(page.Items);
    }

    public async Task<JlcEdaSearchPage> SearchPageAsync(SearchQuery query, int page, CancellationToken cancellationToken,
        int pageSize = SearchPageSize)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentOutOfRangeException.ThrowIfLessThan(page, 1);
        if (string.IsNullOrWhiteSpace(query.Text))
        {
            return new JlcEdaSearchPage([], page, 0, false);
        }

        var keyword = query.Text.Trim();
        cancellationToken.ThrowIfCancellationRequested();
        var cacheKey = Key(query,page,pageSize);
        if (!query.ForceRefresh && FindPage(cacheKey) is {} hit) return hit;
        if (query.ForceRefresh)
        {
            lock (_pages)
                foreach (var stale in _pages.Keys.Where(k => k.Keyword == keyword).ToArray())
                    _pages.Remove(stale);
        }
        using var document = await SearchProductsWithRetryAsync(keyword, cancellationToken, page, pageSize).ConfigureAwait(false);
        if (!TryGetSearchProducts(document.RootElement, out var products))
        {
            return new JlcEdaSearchPage([], page, 0, false);
        }

        var total = GetSearchResultTotal(document.RootElement);
        var items = products.EnumerateArray()
            .Select(product =>
            {
                var row = MapSearchProduct(product);
                if (ReadSnapshot(product) is { } snapshot) _devices.Add(row, snapshot);
                return row;
            })
            .Where(component => !query.InStockOnly || component.Stock > 0)
            .Where(component => !query.HasEdaModelOnly || HasModelReference(component))
            .OrderByDescending(component => string.Equals(component.SourcePartId, keyword, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var result = new JlcEdaSearchPage(items, page, total, products.GetArrayLength() > 0 && page * pageSize < total);
        if (page == 1 && document.RootElement.GetProperty("result").TryGetProperty("paramList", out var facets)
            && facets.ValueKind == JsonValueKind.Array)
        {
            foreach (var facet in facets.EnumerateArray())
            {
                var key = GetString(facet, "parameterCode") switch
                {
                    "queryProductTypeCode" => "分类",
                    "queryProductStandard" => "封装",
                    "queryProductGradePlateId" => "品牌",
                    _ => null
                };
                if (key == null || !facet.TryGetProperty("parameterValueList", out var values)
                    || values.ValueKind != JsonValueKind.Array) continue;
                result.Facets[key] = values.EnumerateArray().Where(v => v.ValueKind == JsonValueKind.String)
                    .Select(v => System.Text.RegularExpressions.Regex.Replace(v.GetString()!, @"\$[0-9]+$", ""))
                    .Where(v => v.Length > 0).Distinct().ToArray();
            }
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (items.Length > 0 && pageSize <= 100)
        {
            lock (_pages)
            {
                if (_pages.Count >= 24) _pages.Remove(_pages.MinBy(p => p.Value.At).Key);
                _pages[cacheKey] = (Environment.TickCount64, result);
            }
        }
        return result;
    }

    public async Task<ComponentRecord> GetDetailsAsync(string sourcePartId, CancellationToken cancellationToken) =>
        (await GetBundleAsync(sourcePartId, cancellationToken).ConfigureAwait(false)).Component;

    /// <summary>
    /// Restores a previously persisted, fully parsed bundle after application
    /// restart. The caller owns freshness policy; this method only accepts a
    /// complete cache entry whose source files are still available.
    /// </summary>
    public bool HasLocalFiles(ComponentRecord component)
    {
        if (component.ModelVersion == GeometryVersion) return false;
        var id = SanitizeFileName(component.SourcePartId.Trim().ToUpperInvariant());
        var folder = ModelFolder(component);
        static bool Ready(string path) => new FileInfo(path) is { Exists: true, Length: > 0 };
        return Ready(Path.Combine(folder, $"{id}.symbol.easyeda-pro.jsonl")) &&
               Ready(Path.Combine(folder, $"{id}.footprint.easyeda-pro.jsonl")) &&
               (component.ThreeDModel is null ||
                component.ThreeDModel.LocalPath is { Length: > 0 } model && Ready(model));
    }

    public void ClearCachedFiles(ComponentRecord part)
    {
        var id = part.SourcePartId;
        if (part.Source != SourceName || !System.Text.RegularExpressions.Regex.IsMatch(id, @"\AC[0-9]+\z"))
            throw new InvalidDataException("无效的本地器件编号。");
        var directory = Path.Combine(_cacheRoot, id);
        if (!Directory.Exists(directory)) return;
        if (new DirectoryInfo(directory).Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("已跳过链接目录 " + directory);
        var names = new List<string>
        {
            $"{id}.symbol.easyeda-pro.jsonl", $"{id}.footprint.easyeda-pro.jsonl", $"{id}.altium-preview.json",
            $"{id}.capture-source.json"
        };
        foreach (var key in new[] { "Symbol", "Footprint" })
            if (part.Parameters.TryGetValue($"JLC EDA {key} UUID", out var uuid) && !string.IsNullOrWhiteSpace(uuid))
                names.Add($"{id}.{key.ToLowerInvariant()}.{SanitizeFileName(uuid)}.json");
        if (part.ThreeDModel?.LocalPath is { Length: > 0 } step &&
            string.Equals(Path.GetDirectoryName(Path.GetFullPath(step)), directory, StringComparison.OrdinalIgnoreCase) &&
            Path.GetFileName(step).StartsWith(id + "-", StringComparison.OrdinalIgnoreCase) &&
            step.EndsWith(".step", StringComparison.OrdinalIgnoreCase))
            names.Add(Path.GetFileName(step));
        foreach (var name in names)
        {
            var file = new FileInfo(Path.Combine(directory, name));
            if (file.Exists && !file.Attributes.HasFlag(FileAttributes.ReparsePoint)) file.Delete();
        }
    }

    public void Forget(string id)
    {
        lock (_bundles) _bundles.Remove(id);
        lock (_pages)
            foreach (var key in _pages.Where(p=>p.Value.Page.Items.Any(c=>c.SourcePartId==id)).Select(p=>p.Key).ToArray())
                _pages.Remove(key);
    }

    // A catalogue row can change device or geometry while keeping its LCSC
    // number. Never let the in-process or SQLite path mask that replacement.
    public bool MatchesSelection(ComponentRecord row, ComponentRecord cached)
    {
        if (!string.Equals(row.SourcePartId,cached.SourcePartId,StringComparison.OrdinalIgnoreCase) ||
            row.Source!=SourceName || cached.Source!=SourceName) return false;
        if (!_devices.TryGetValue(row,out var selected)) return true;
        bool Same(string field,string? expected) =>
            string.Equals(cached.Parameters.GetValueOrDefault("JLC EDA "+field+" UUID") ?? "",
                expected ?? "",StringComparison.OrdinalIgnoreCase);
        return Same("Device",selected.Uuid) && Same("Symbol",GetString(selected.Attributes,"Symbol")) &&
            Same("Footprint",GetString(selected.Attributes,"Footprint")) &&
            Same("3D",GetString(selected.Attributes,"3D Model"));
    }

    public ComponentRecord? RecentModel(ComponentRecord row)
    {
        lock (_bundles)
        {
            var model=_bundles.GetValueOrDefault(row.SourcePartId)?.Component;
            return model is { ModelVersion:FullModelVersion, PreviewScene:not null } &&
                MatchesSelection(row,model) ? model : null;
        }
    }

    public ComponentRecord? CachedExportModel(string id)
    {
        ComponentRecord? model;
        lock (_bundles) model = _bundles.GetValueOrDefault(id)?.Component;
        return model is { ModelVersion: FullModelVersion, PreviewScene: not null } && HasLocalFiles(model)
            ? model : null;
    }

    private const string CurrentPreview = "CRDITO native v1";
    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<AltiumPreviewScene,AltiumFootprintPreviewScene> _refreshed = new();

    public static bool NeedsNativePattern(ComponentRecord? part) =>
        part is { Source:SourceName, PreviewScene.Footprint:not null } &&
        part.Parameters.GetValueOrDefault("Preview scene") != CurrentPreview &&
        System.Text.RegularExpressions.Regex.IsMatch(part.SourcePartId,@"\AC[0-9]{1,18}\z");

    public async Task<AltiumFootprintPreviewScene?> RefreshLegacyPatternAsync(ComponentRecord part,CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!NeedsNativePattern(part)) return part.PreviewScene?.Footprint;
        if (_refreshed.TryGetValue(part.PreviewScene!,out var ready)) return ready;
        var stem=Path.Combine(ModelFolder(part),part.SourcePartId);
        var symbol=stem+".symbol.easyeda-pro.jsonl";
        var footprint=stem+".footprint.easyeda-pro.jsonl";
        if (!File.Exists(symbol) || !File.Exists(footprint)) return null;
        // No model-version migration, network request, or write to the user's library.
        var temp=Directory.CreateTempSubdirectory("crdito-scene-");
        try
        {
            var scene=await DirectLibraryExporter.ExportPreviewSceneAsync(part.ManufacturerPartNumber,
                symbol,footprint,Path.Combine(temp.FullName,"scene.json"),token).ConfigureAwait(false);
            if (scene.Footprint==null) return null;
            return _refreshed.GetValue(part.PreviewScene!, _=>scene.Footprint);
        }
        finally { NativeLibrary.Cleanup(temp); }
    }

    public bool TryRestoreCachedBundle(ComponentRecord component)
    {
        ArgumentNullException.ThrowIfNull(component);
        if (!string.Equals(component.Source, SourceName, StringComparison.Ordinal) ||
            component.Symbol is null ||
            component.Footprint is null)
        {
            return false;
        }

        var normalized = component.SourcePartId.Trim().ToUpperInvariant();
        var componentCache = ModelFolder(component);
        var symbolPath = Path.Combine(componentCache, $"{SanitizeFileName(normalized)}.symbol.easyeda-pro.jsonl");
        var footprintPath = Path.Combine(componentCache, $"{SanitizeFileName(normalized)}.footprint.easyeda-pro.jsonl");
        if (!HasLocalFiles(component))
        {
            return false;
        }

        var bundle = new JlcEdaResourceBundle(
            component,
            symbolPath,
            footprintPath,
            component.ThreeDModel?.LocalPath);
        lock (_bundles)
        {
            _bundles[normalized] = bundle;
        }

        return true;
    }

    private static DeviceSnapshot? ReadSnapshot(JsonElement product)
    {
        var uuid = GetString(product, "hasDevice");
        if (string.IsNullOrWhiteSpace(uuid) || !product.TryGetProperty("device_info", out var info)
            || !string.Equals(GetString(info, "uuid"), uuid, StringComparison.OrdinalIgnoreCase)
            || !info.TryGetProperty("attributes", out var attrs)
            || string.IsNullOrWhiteSpace(GetString(attrs, "Symbol"))
            || string.IsNullOrWhiteSpace(GetString(attrs, "Footprint"))
            || !string.Equals(GetString(attrs, "Supplier Part"), GetString(product, "code"), StringComparison.OrdinalIgnoreCase))
            return null;
        return new(uuid, attrs.Clone());
    }

    public Task<JlcEdaResourceBundle> GetSelectedBundleAsync(ComponentRecord row, CancellationToken token,
        IProgress<JlcEdaResourceBundle>? geometryReady = null) =>
        GetBundleCoreAsync(row.SourcePartId, row, token, geometryReady);

    public Task<JlcEdaResourceBundle> GetBundleAsync(string sourcePartId, CancellationToken cancellationToken = default) =>
        GetBundleCoreAsync(sourcePartId, null, cancellationToken);

    private async Task<JlcEdaResourceBundle> GetBundleCoreAsync(string sourcePartId, ComponentRecord? row,
        CancellationToken cancellationToken, IProgress<JlcEdaResourceBundle>? geometryReady = null)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(sourcePartId);
        var normalized = sourcePartId.Trim().ToUpperInvariant();
        lock (_bundles)
        {
            if (_bundles.TryGetValue(normalized, out var cached) &&
                (row == null || MatchesSelection(row,cached.Component)))
            {
                return cached;
            }
        }

        if (row != null && _devices.TryGetValue(row, out var snapshot))
            return await LoadDeviceAsync(normalized, row, snapshot.Uuid, snapshot.Attributes, cancellationToken, geometryReady).ConfigureAwait(false);
        var (baseComponent, deviceUuid, attributes) = await ResolveDeviceAsync(normalized, cancellationToken).ConfigureAwait(false);
        return await LoadDeviceAsync(normalized, baseComponent, deviceUuid, attributes, cancellationToken, geometryReady).ConfigureAwait(false);
    }

    private async Task<(ComponentRecord, string, JsonElement)> ResolveDeviceAsync(string normalized, CancellationToken cancellationToken)
    {
        using var search = await SearchProductsWithRetryAsync(normalized, cancellationToken).ConfigureAwait(false);
        var product = GetRequiredResult(search.RootElement).GetProperty("productList").EnumerateArray()
            .FirstOrDefault(item => string.Equals(GetString(item, "code"), normalized, StringComparison.OrdinalIgnoreCase));
        if (product.ValueKind == JsonValueKind.Undefined)
        {
            throw new KeyNotFoundException($"未找到立创编号 {normalized}。请从搜索结果中选择准确编号。");
        }

        var baseComponent = MapSearchProduct(product);
        if (ReadSnapshot(product) is { } snapshot)
            return (baseComponent, snapshot.Uuid, snapshot.Attributes);
        var deviceUuid = GetString(product, "hasDevice");
        if (string.IsNullOrWhiteSpace(deviceUuid))
        {
            throw new InvalidDataException($"器件 {normalized} 没有关联的 EDA Device。");
        }

        using var deviceDocument = await PostFormAsync(
            "devices/searchByIds",
            new Dictionary<string, string> { ["uuids[]"] = deviceUuid },
            cancellationToken).ConfigureAwait(false);
        var device = FirstResult(deviceDocument.RootElement);
        var attributes = device.TryGetProperty("attributes", out var attributeElement) && attributeElement.ValueKind == JsonValueKind.Object
            ? attributeElement
            : throw new InvalidDataException($"器件 {normalized} 的 Device 响应缺少 attributes。");

        return (baseComponent, deviceUuid, attributes.Clone());
    }

    // Capture placement can start as soon as the 2D source is available.
    // No need to rebuild the preview or wait for the STEP file.
    public async Task<string> GetFootprintSourceAsync(string id, ComponentRecord? cached, CancellationToken token)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"\AC[0-9]{1,18}\z"))
            throw new ArgumentException("无效的立创编号。");
        var root = Path.Combine(_cacheRoot, id);
        if (cached?.LibraryRevision != null && cached.SourcePartId == id)
        {
            var saved = Path.Combine(ModelFolder(cached), $"{id}.footprint.easyeda-pro.jsonl");
            if (!File.Exists(saved)) throw new FileNotFoundException("正式库缺少封装源文件，请从备份恢复。",saved);
            return saved;
        }
        var path = Path.Combine(root, $"{id}.footprint.easyeda-pro.jsonl");
        if (cached?.SourcePartId == id && cached.Source == SourceName && cached.Footprint != null &&
            new FileInfo(path) is { Exists: true, Length: > 0 }) return path;
        var uuid = GetString((await ResolveDeviceAsync(id, token).ConfigureAwait(false)).Item3, "Footprint");
        if (string.IsNullOrWhiteSpace(uuid)) throw new InvalidDataException($"{id} 缺少专业版封装。");
        var resource = await TryGetComponentResourceAsync(uuid, token).ConfigureAwait(false)
            ?? throw new InvalidDataException($"{id} 缺少专业版封装数据。");
        Directory.CreateDirectory(root);
        await WriteTextIfChangedAsync(path, resource.DataStr, token).ConfigureAwait(false);
        return path;
    }

    public async Task<string?> ExportResourcesAsync(string id, ComponentRecord? cached, string directory,
        bool sources, bool model, CancellationToken token)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(id, @"\AC[0-9]+\z"))
            throw new ArgumentException("无效的立创编号。");
        var root = Path.Combine(_cacheRoot, id);
        Directory.CreateDirectory(root);
        string? step = model && File.Exists(cached?.ThreeDModel?.LocalPath) ? cached.ThreeDModel.LocalPath : null;
        JsonElement? attributes = null;
        async Task<string?> Uuid(string key)
        {
            if (cached?.Parameters.TryGetValue("JLC EDA " + key + " UUID", out var uuid) == true &&
                !string.IsNullOrWhiteSpace(uuid)) return uuid;
            attributes ??= (await ResolveDeviceAsync(id, token).ConfigureAwait(false)).Item3;
            return GetString(attributes.Value, key);
        }
        if (sources)
        {
            foreach (var key in new[] { "Symbol", "Footprint" })
            {
                var uuid = await Uuid(key);
                if (string.IsNullOrWhiteSpace(uuid)) throw new InvalidDataException($"缺少 {key} UUID");
                var name = $"{id}.{key.ToLowerInvariant()}.{SanitizeFileName(uuid)}.json";
                var file = Path.Combine(Directory.CreateDirectory(Path.Combine(ResponseCache,id)).FullName,name);
                if (!File.Exists(file) && File.Exists(Path.Combine(root,name))) file = Path.Combine(root,name);
                if (!File.Exists(file))
                {
                    ComponentResource? resource;
                    if (key=="Symbol" && uuid.StartsWith("std-",StringComparison.Ordinal))
                    {
                        var standard=await StandardSymbolAsync(id,cached?.ManufacturerPartNumber,token).ConfigureAwait(false);
                        resource=standard?.Id==uuid ? standard?.Resource : null;
                    }
                    else resource=await TryGetComponentResourceAsync(uuid, token).ConfigureAwait(false);
                    if (resource==null) throw new InvalidDataException($"缺少 {key} 源数据");
                    await WriteTextIfChangedAsync(file, resource.Raw, token).ConfigureAwait(false);
                }
                File.Copy(file, Path.Combine(directory, $"{id}_{key.ToLowerInvariant()}_easyeda.json"));
            }
        }
        if (model && step == null)
        {
            var uuid = await Uuid("3D Model");
            if (!string.IsNullOrWhiteSpace(uuid) && await TryGetComponentResourceAsync(uuid, token) is { } resource)
            {
                using var data = JsonDocument.Parse(resource.DataStr);
                if (GetString(data.RootElement, "model") is { Length: > 0 } name)
                {
                    step = Path.Combine(root, $"{id}-{SanitizeFileName(name)}.step");
                    await DownloadStepIfNeededAsync(new Uri(ModelRoot + Uri.EscapeDataString(name)), step, token);
                }
            }
        }
        return step;
    }

    private async Task<JlcEdaResourceBundle> LoadDeviceAsync(string normalized, ComponentRecord baseComponent,
        string deviceUuid, JsonElement attributes, CancellationToken cancellationToken, IProgress<JlcEdaResourceBundle>? geometryReady)
    {
        var symbolUuid = GetString(attributes, "Symbol");
        var footprintUuid = GetString(attributes, "Footprint");
        var modelUuid = GetString(attributes, "3D Model");
        var componentCache = Path.Combine(_cacheRoot, SanitizeFileName(normalized));
        Directory.CreateDirectory(componentCache);
        var responseFolder = Directory.CreateDirectory(Path.Combine(ResponseCache,SanitizeFileName(normalized))).FullName;

        SymbolModel? symbol = null;
        FootprintModel? footprint = null;
        Task<string>? stepDownload = null;
        Uri? modelUrl = null;
        AltiumPreviewScene? previewScene = null;
        string? symbolPath = null;
        string? footprintPath = null;
        string? stepPath = null;
        string? previewModelFileUuid = null;
        string? previewModelPath = null;
        var contentHashes = new List<string>();

        var resources = await LoadResourcesAsync([symbolUuid, footprintUuid, modelUuid], cancellationToken).ConfigureAwait(false);
        var symbolResource = resources.GetValueOrDefault(symbolUuid ?? "");
        string? supplementalNote = null;
        if (symbolResource == null && string.IsNullOrWhiteSpace(symbolUuid))
        {
            try
            {
                if (await StandardSymbolAsync(normalized,GetString(attributes,"Manufacturer Part"),cancellationToken)
                    .ConfigureAwait(false) is {} standard)
                {
                    symbolUuid = standard.Id;
                    symbolResource = standard.Resource;
                    supplementalNote = "原理图由 EasyEDA 标准版按立创编号补全";
                }
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested &&
                ex is HttpRequestException or IOException or InvalidDataException or JsonException or FormatException or OperationCanceledException)
            { supplementalNote = "标准版原理图不可用 · "+ex.Message; }
        }
        if (!string.IsNullOrWhiteSpace(symbolUuid))
        {
            symbolPath = Path.Combine(componentCache, $"{SanitizeFileName(normalized)}.symbol.easyeda-pro.jsonl");
            if (symbolResource is not null)
            {
                await WriteTextIfChangedAsync(Path.Combine(responseFolder, $"{normalized}.symbol.{SanitizeFileName(symbolUuid)}.json"), symbolResource.Raw, cancellationToken).ConfigureAwait(false);
                symbol = EasyEdaProParser.ParseSymbol(symbolResource.DataStr);
                await WriteTextIfChangedAsync(symbolPath, symbolResource.DataStr, cancellationToken).ConfigureAwait(false);
                contentHashes.Add(Sha256(symbolResource.DataStr));
            }
            else
            {
                symbol = TryReadCachedSymbol(symbolPath);
                if (symbol is null)
                {
                    symbolPath = null;
                }
                else
                {
                    contentHashes.Add(Sha256(await File.ReadAllTextAsync(symbolPath, cancellationToken).ConfigureAwait(false)));
                }
            }
        }

        var footprintResource = resources.GetValueOrDefault(footprintUuid ?? "");
        if (!string.IsNullOrWhiteSpace(footprintUuid))
        {
            footprintPath = Path.Combine(componentCache, $"{SanitizeFileName(normalized)}.footprint.easyeda-pro.jsonl");
            if (footprintResource is not null)
            {
                await WriteTextIfChangedAsync(Path.Combine(responseFolder, $"{normalized}.footprint.{SanitizeFileName(footprintUuid)}.json"), footprintResource.Raw, cancellationToken).ConfigureAwait(false);
                footprint = EasyEdaProParser.ParseFootprint(footprintResource.DataStr);
                await WriteTextIfChangedAsync(footprintPath, footprintResource.DataStr, cancellationToken).ConfigureAwait(false);
                contentHashes.Add(Sha256(footprintResource.DataStr));
            }
            else
            {
                footprint = TryReadCachedFootprint(footprintPath);
                if (footprint is null)
                {
                    footprintPath = null;
                }
                else
                {
                    contentHashes.Add(Sha256(await File.ReadAllTextAsync(footprintPath, cancellationToken).ConfigureAwait(false)));
                }
            }
        }

        var modelResource = resources.GetValueOrDefault(modelUuid ?? "");
        if (!string.IsNullOrWhiteSpace(modelUuid))
        {
            if (modelResource is not null)
            {
                previewModelFileUuid = modelResource.ModelFileUuid;
                previewModelPath = modelResource.ModelPath;
                using var modelData = JsonDocument.Parse(modelResource.DataStr);
                var modelFile = GetString(modelData.RootElement, "model");
                if (!string.IsNullOrWhiteSpace(modelFile))
                {
                    modelUrl = new Uri(ModelRoot + Uri.EscapeDataString(modelFile));
                    stepPath = Path.Combine(componentCache, $"{SanitizeFileName(normalized)}-{SanitizeFileName(modelFile)}.step");
                    stepDownload = DownloadStepIfNeededAsync(modelUrl, stepPath, cancellationToken);
                }
            }
        }

        var parameters = new Dictionary<string, string>(baseComponent.Parameters, StringComparer.Ordinal);
        parameters["JLC EDA 3D Model UUID"] = modelUuid ?? string.Empty;
        if (!string.IsNullOrWhiteSpace(previewModelFileUuid))
        {
            parameters["JLC EDA 3D Preview UUID"] = previewModelFileUuid;
        }

        if (!string.IsNullOrWhiteSpace(previewModelPath))
        {
            parameters["JLC EDA 3D Preview Path"] = previewModelPath;
        }
        foreach (var property in attributes.EnumerateObject())
        {
            var value = PrimitiveToString(property.Value);
            if (!string.IsNullOrWhiteSpace(value) && value.Length <= 4096)
            {
                parameters[property.Name] = value;
            }
        }

        if (supplementalNote!=null) parameters["符号来源"]=supplementalNote;
        parameters["JLC EDA Device UUID"] = deviceUuid;
        parameters["JLC EDA Symbol UUID"] = symbolUuid ?? string.Empty;
        parameters["JLC EDA Footprint UUID"] = footprintUuid ?? string.Empty;
        parameters["JLC EDA 3D UUID"] = modelUuid ?? string.Empty;
        parameters["Online model mode"] = "Experimental, user initiated, cached";

        var geometryHash = Sha256(string.Join("|", contentHashes.Prepend(baseComponent.ContentHash)));
        ComponentRecord BuildComponent(ThreeDModel? model, string version) =>
            ComponentRecordTextNormalizer.Normalize(baseComponent with
            {
                Parameters = parameters,
                Symbol = symbol,
                Footprint = footprint,
                PreviewScene = previewScene,
                ThreeDModel = model,
                ModelVersion = version,
                GeometryHash = geometryHash,
                ContentHash = model == null ? geometryHash :
                    Sha256(string.Join("|", contentHashes.Prepend(baseComponent.ContentHash))),
                MetadataUpdatedAt = DateTimeOffset.UtcNow
            });

        async Task LoadGeometryAsync()
        {
            if (!string.IsNullOrWhiteSpace(symbolPath) && File.Exists(symbolPath) &&
                !string.IsNullOrWhiteSpace(footprintPath) && File.Exists(footprintPath))
            {
                try
                {
                    var previewPath = Path.Combine(
                        responseFolder,
                        $"{SanitizeFileName(normalized)}.altium-preview.json");
                    previewScene = await DirectLibraryExporter.ExportPreviewSceneAsync(
                        baseComponent.ManufacturerPartNumber,
                        symbolPath,
                        footprintPath,
                        previewPath,
                        cancellationToken).ConfigureAwait(false);
                    parameters["Preview scene"] = CurrentPreview;
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception exception) when (exception is IOException or JsonException or InvalidOperationException)
                {
                    parameters["Preview scene fallback"] = exception.Message;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            if (geometryReady != null && symbolUuid?.StartsWith("std-",StringComparison.Ordinal)!=true && stepDownload is { IsCompletedSuccessfully: false } &&
                symbol != null && footprint != null)
                geometryReady.Report(new(BuildComponent(null, GeometryVersion), symbolPath, footprintPath, null));
        }

        // Both tasks are observed on failure/cancellation. A partial result is never
        // committed to the cache or used to sign an AD library with an embedded STEP.
        ThreeDModel? threeDModel = null;
        var geometry = LoadGeometryAsync();
        if (stepDownload != null)
        {
            await Task.WhenAll(geometry, stepDownload).ConfigureAwait(false);
            var stepHash = await stepDownload.ConfigureAwait(false);
            var sourceTransform = GetString(attributes, "3D Model Transform");
            threeDModel = new ThreeDModel(Path.GetFileName(stepPath!), stepHash, stepPath!,
                modelUrl!.ToString(), EasyEdaProParser.ParseModelPlacement(sourceTransform), sourceTransform);
            contentHashes.Add(stepHash);
            if (!string.IsNullOrWhiteSpace(sourceTransform)) contentHashes.Add(Sha256(sourceTransform));
        }
        else await geometry.ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        if (symbolUuid?.StartsWith("std-",StringComparison.Ordinal)==true && symbol!=null && footprint!=null)
        {
            var pins=symbol.Pins.Select(p=>p.Number).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var pads=footprint.Pads.Select(p=>p.Number).Where(x=>!string.IsNullOrWhiteSpace(x));
            if (!pins.SetEquals(pads))
                throw new InvalidDataException("补全符号的引脚与专业版封装焊盘编号不一致，已停止自动组合。");
        }
        var bundle = new JlcEdaResourceBundle(BuildComponent(threeDModel, FullModelVersion), symbolPath, footprintPath, stepPath);
        lock (_bundles)
        {
            _bundles[normalized] = bundle;
        }

        return bundle;
    }

    public async Task<IReadOnlyList<string>> ExportBundleAsync(
        string sourcePartId,
        string destinationDirectory,
        CancellationToken cancellationToken = default,
        string? componentName = null,
        string? footprintName = null,
        AltiumSchematicDisplayOptions? schematicDisplay = null,
        bool standaloneLibraries = false)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(destinationDirectory);
        var destination = Path.GetFullPath(destinationDirectory);
        Directory.CreateDirectory(destination);
        var bundle = await GetBundleAsync(sourcePartId, cancellationToken).ConfigureAwait(false);
        var stem = SanitizeFileName(bundle.Component.SourcePartId);
        var written = new List<string>();
        var resolvedFootprintName = string.IsNullOrWhiteSpace(footprintName)
            ? SanitizeFileName(bundle.Component.PackageName ?? bundle.Component.SourcePartId)
            : footprintName.Trim();
        var linkedPcbLibraryFileName = standaloneLibraries
            ? $"{SanitizeFileName(resolvedFootprintName)}.PcbLib"
            : null;

        CopyResource(bundle.SymbolSourcePath, Path.Combine(destination, $"{stem}.symbol.easyeda-pro.jsonl"), written);
        CopyResource(bundle.FootprintSourcePath, Path.Combine(destination, $"{stem}.footprint.easyeda-pro.jsonl"), written);
        string? exportedStep=null;
        if (File.Exists(bundle.StepPath))
        {
            exportedStep=Path.Combine(destination,$"{stem}.step");
            if (string.Equals(Path.GetFullPath(bundle.StepPath),exportedStep,StringComparison.OrdinalIgnoreCase))
                throw new IOException("请将 STEP 导出到原始模型目录之外。");
            var pending=exportedStep+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                await DirectLibraryExporter.PrepareStepAsync(bundle.StepPath,pending,cancellationToken).ConfigureAwait(false);
                File.Move(pending,exportedStep,true);
            }
            finally { File.Delete(pending); }
            written.Add(exportedStep);
        }

        var componentPath = Path.Combine(destination, $"{stem}.component.json");
        await File.WriteAllTextAsync(
            componentPath,
            JsonSerializer.Serialize(bundle.Component, ExportJsonOptions),
            Encoding.UTF8,
            cancellationToken).ConfigureAwait(false);
        written.Add(componentPath);

        cancellationToken.ThrowIfCancellationRequested();
        var altium = await DirectLibraryExporter.ExportAsync(
            bundle.Component,
            destination,
            cancellationToken,
            bundle.SymbolSourcePath,
            bundle.FootprintSourcePath,
            exportedStep,
            componentName,
            footprintName,
            schematicDisplay,
            linkedPcbLibraryFileName).ConfigureAwait(false);
        written.Add(altium.SchematicLibraryPath);
        written.Add(altium.PcbLibraryPath);
        written.Add(altium.ValidationReportPath);
        return written;
    }

    private async Task<JsonDocument> SearchProductsAsync(string keyword, CancellationToken cancellationToken, int page, int pageSize) =>
        await PostFormAsync(
            "eda/product/search",
            new Dictionary<string, string>
            {
                ["keyword"] = keyword,
                ["needAggs"] = "true",
                ["currPage"] = page.ToString(CultureInfo.InvariantCulture),
                ["pageSize"] = pageSize.ToString(CultureInfo.InvariantCulture)
            },
            cancellationToken).ConfigureAwait(false);

    private async Task<JsonDocument> SearchProductsWithRetryAsync(string keyword, CancellationToken cancellationToken, int page = 1, int pageSize = SearchPageSize)
    {
        var document = await SearchProductsAsync(keyword, cancellationToken, page, pageSize).ConfigureAwait(false);
        if (!HasNullSearchResult(document.RootElement))
        {
            return document;
        }

        document.Dispose();
        await Task.Delay(TimeSpan.FromMilliseconds(350), cancellationToken).ConfigureAwait(false);
        return await SearchProductsAsync(keyword, cancellationToken, page, pageSize).ConfigureAwait(false);
    }

    private async Task<Dictionary<string, ComponentResource?>> LoadResourcesAsync(string?[] keys, CancellationToken token)
    {
        var ids = keys.OfType<string>().Where(id => !string.IsNullOrWhiteSpace(id))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var found = new Dictionary<string, ComponentResource?>(StringComparer.OrdinalIgnoreCase);
        if (ids.Length > 1)
        {
            var fields = ids.Select(id => KeyValuePair.Create("uuids[]", id)).Append(KeyValuePair.Create("dataStr", "yes"));
            try
            {
                using var doc = await PostFormAsync("components/searchByIds?forceOnline=1", fields, token).ConfigureAwait(false);
                var result = GetRequiredResult(doc.RootElement);
                if (result.ValueKind == JsonValueKind.Array)
                    foreach (var item in result.EnumerateArray())
                    {
                        var id = GetString(item, "uuid");
                        if (id != null && ids.Contains(id, StringComparer.OrdinalIgnoreCase)
                            && !string.IsNullOrWhiteSpace(GetString(item, "dataStr")))
                            found[id] = ReadResource(item, id);
                    }
            }
            catch (Exception ex) when (ex is InvalidDataException or HttpRequestException
                { StatusCode: HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge })
            {
                // Older endpoints and oversized combined responses need individual requests.
            }
        }
        foreach (var id in ids)
            if (!found.ContainsKey(id))
                found[id] = await TryGetComponentResourceAsync(id, token).ConfigureAwait(false);
        return found;
    }

    private async Task<ComponentResource?> TryGetComponentResourceAsync(string uuid, CancellationToken cancellationToken)
    {
        using var document = await PostFormAsync(
            "components/searchByIds?forceOnline=1",
            new Dictionary<string, string>
            {
                ["uuids[]"] = uuid,
                ["dataStr"] = "yes"
            },
            cancellationToken).ConfigureAwait(false);
        var result = GetRequiredResult(document.RootElement);
        if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
        {
            return null;
        }

        var resource = result[0];
        if (GetString(resource, "uuid") is { Length: > 0 } actual && !actual.Equals(uuid, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"EDA 资源编号不匹配：{uuid}。");
        return ReadResource(resource, uuid);
    }

    private static ComponentResource ReadResource(JsonElement resource, string uuid)
    {
        var dataStr = GetString(resource, "dataStr");
        if (string.IsNullOrWhiteSpace(dataStr))
        {
            throw new InvalidDataException($"EDA 资源 {uuid} 没有返回 dataStr。");
        }

        return new ComponentResource(
            GetString(resource, "title") ?? uuid,
            dataStr,
            GetString(resource, "3d_model_uuid"),
            GetString(resource, "path"), resource.GetRawText());
    }

    private static SymbolModel? TryReadCachedSymbol(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return EasyEdaProParser.ParseSymbol(File.ReadAllText(path));
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private static FootprintModel? TryReadCachedFootprint(string path)
    {
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            return EasyEdaProParser.ParseFootprint(File.ReadAllText(path));
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    private async Task<JsonDocument> PostFormAsync(
        string relativeUri,
        IEnumerable<KeyValuePair<string, string>> fields,
        CancellationToken cancellationToken)
    {
        await _requestGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        var requestGateReleased = false;
        try
        {
            var remaining = TimeSpan.FromMilliseconds(250) - (DateTimeOffset.UtcNow - _lastRequestStartedAt);
            if (remaining > TimeSpan.Zero)
            {
                await Task.Delay(remaining, cancellationToken).ConfigureAwait(false);
            }

            using var content = new FormUrlEncodedContent(fields);
            _lastRequestStartedAt = DateTimeOffset.UtcNow;
            _requestGate.Release();
            requestGateReleased = true;

            using var response = await _httpClient.PostAsync(relativeUri, content, cancellationToken).ConfigureAwait(false);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throw new HttpRequestException("嘉立创EDA在线接口触发限流，请稍后手动重试。", null, response.StatusCode);
            }

            response.EnsureSuccessStatusCode();
            var bytes = await response.Content.ReadAsByteArrayAsync(cancellationToken).ConfigureAwait(false);
            if (bytes.Length == 0 || bytes.Length > MaximumJsonBytes)
            {
                throw new InvalidDataException($"EDA 接口响应大小异常：{bytes.Length} 字节。");
            }

            var document = JsonDocument.Parse(bytes);
            if (document.RootElement.ValueKind == JsonValueKind.String && document.RootElement.GetString() is { Length: > 0 } nestedJson)
            {
                document.Dispose();
                document = JsonDocument.Parse(nestedJson);
            }

            ValidateEnvelope(document.RootElement);
            return document;
        }
        finally
        {
            // The gate is released immediately after the request is started so
            // other independent requests can overlap. If cancellation occurs
            // before that point, release only this request's acquisition.
            if (!requestGateReleased)
            {
                _requestGate.Release();
            }
        }
    }

    private async Task<string> DownloadStepIfNeededAsync(Uri uri, string targetPath, CancellationToken cancellationToken)
    {
        if (File.Exists(targetPath))
        {
            return await HashFileAsync(targetPath, cancellationToken).ConfigureAwait(false);
        }

        var temporaryPath = targetPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (_verifiedSteps.TryGetValue(uri, out var previous))
            {
                try
                {
                    if (new FileInfo(previous.Path).Length is > 0 and <= MaximumStepBytes)
                    {
                        File.Copy(previous.Path, temporaryPath);
                        if (await HashFileAsync(temporaryPath, cancellationToken).ConfigureAwait(false) == previous.Hash)
                        {
                            File.Move(temporaryPath, targetPath);
                            _verifiedSteps[uri] = (targetPath, previous.Hash);
                            return previous.Hash;
                        }
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // The source part may have been removed from the local library.
                }
                File.Delete(temporaryPath);
            }
            using var request = new HttpRequestMessage(HttpMethod.Get, uri);
            using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaximumStepBytes)
            {
                throw new InvalidDataException($"STEP 文件超过 {MaximumStepBytes / 1024 / 1024} MB 安全上限。");
            }

            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var output = new FileStream(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024, true);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[64 * 1024];
            long total = 0;
            while (true)
            {
                var read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                total += read;
                if (total > MaximumStepBytes)
                {
                    throw new InvalidDataException($"STEP 文件超过 {MaximumStepBytes / 1024 / 1024} MB 安全上限。");
                }

                hash.AppendData(buffer, 0, read);
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            if (total < 128)
            {
                throw new InvalidDataException("下载的 STEP 文件内容过短。");
            }

            output.Close();
            var prefixLength = (int)Math.Min(1024, total);
            var prefix = new byte[prefixLength];
            await using (var validation = File.OpenRead(temporaryPath))
            {
                _ = await validation.ReadAsync(prefix, cancellationToken).ConfigureAwait(false);
            }

            if (!Encoding.ASCII.GetString(prefix).Contains("ISO-10303-21", StringComparison.Ordinal))
            {
                throw new InvalidDataException("下载内容不是有效的 ISO-10303-21 STEP 文件。");
            }

            File.Move(temporaryPath, targetPath, overwrite: false);
            var digest = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            _verifiedSteps[uri] = (targetPath, digest);
            return digest;
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static ComponentRecord MapSearchProduct(JsonElement product)
    {
        var code = RequiredString(product, "code");
        var model = GetString(product, "model") ?? code;
        long? stock = long.TryParse(GetString(product, "stockNumber"), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedStock)
            ? parsedStock
            : null;
        var parameters = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["JLC EDA Device UUID"] = GetString(product, "hasDevice") ?? string.Empty,
            ["Package"] = GetString(product, "standard") ?? string.Empty,
            ["Category"] = GetString(product, "catalogName") ?? string.Empty,
            ["Experimental online source"] = "User initiated; no cookies; no background crawling"
        };
        var prices = new List<PriceTier>();
        if (product.TryGetProperty("priceList", out var priceList) && priceList.ValueKind == JsonValueKind.Array)
        {
            foreach (var price in priceList.EnumerateArray())
            {
                if (TryGetInt64(price, "startNumber", out var quantity) && TryGetDecimal(price, "price", out var unitPrice))
                {
                    prices.Add(new PriceTier(quantity, unitPrice, "CNY"));
                }
            }
        }

        var id = GetString(product, "id");
        var pdf = GetString(product, "pdfFileUrl");
        var datasheet = string.IsNullOrWhiteSpace(pdf)
            ? null
            : pdf.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                ? pdf
                : "https://atta.szlcsc.com" + (pdf.StartsWith('/') ? pdf : "/" + pdf);
        var snapshot = string.Join("|", code, model, GetString(product, "brandName"), stock, GetString(product, "updateTime"));
        return ComponentRecordTextNormalizer.Normalize(new ComponentRecord
        {
            Source = SourceName,
            SourcePartId = code,
            ManufacturerPartNumber = model,
            Manufacturer = GetString(product, "brandName") ?? "未知厂商",
            SearchAttributes = JlcSearchAttributes.Read(product),
            Name = model,
            Description = GetString(product, "name"),
            Category = GetString(product, "catalogName"),
            PackageName = GetString(product, "standard"),
            DatasheetUrl = datasheet,
            ProductUrl = string.IsNullOrWhiteSpace(id) ? null : $"https://item.szlcsc.com/{Uri.EscapeDataString(id)}.html",
            ProductImageUrl = ResolveProductImageUrl(product),
            Stock = stock,
            MetadataUpdatedAt = DateTimeOffset.UtcNow,
            SupplyDataUpdatedAt = DateTimeOffset.UtcNow,
            Parameters = parameters,
            PriceTiers = prices,
            ModelVersion = "online-model-not-loaded",
            ContentHash = Sha256(snapshot)
        });
    }

    private static string? ResolveProductImageUrl(JsonElement product)
    {
        var candidates = new List<string?>
        {
            GetString(product, "image")?.Split("<$>", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).FirstOrDefault()
        };
        if (product.TryGetProperty("device_info", out var device) &&
            device.ValueKind == JsonValueKind.Object &&
            device.TryGetProperty("images", out var images) &&
            images.ValueKind == JsonValueKind.Array)
        {
            candidates.AddRange(images.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null));
        }

        foreach (var candidate in candidates)
        {
            var normalized = candidate?.StartsWith("//", StringComparison.Ordinal) == true
                ? "https:" + candidate
                : candidate;
            if (Uri.TryCreate(normalized, UriKind.Absolute, out var uri) &&
                (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
            {
                return uri.AbsoluteUri;
            }
        }

        return null;
    }

    private static bool HasModelReference(ComponentRecord component) =>
        component.Parameters.TryGetValue("JLC EDA Device UUID", out var uuid) && !string.IsNullOrWhiteSpace(uuid);

    private static bool TryGetSearchProducts(JsonElement root, out JsonElement products)
    {
        products = default;
        return root.TryGetProperty("result", out var result) &&
               result.ValueKind == JsonValueKind.Object &&
               result.TryGetProperty("productList", out products) &&
               products.ValueKind == JsonValueKind.Array;
    }

    private static bool HasNullSearchResult(JsonElement root) =>
        root.TryGetProperty("result", out var result) && result.ValueKind == JsonValueKind.Null;

    private static int GetSearchResultTotal(JsonElement root)
    {
        if (root.TryGetProperty("result", out var result) &&
            result.ValueKind == JsonValueKind.Object &&
            result.TryGetProperty("total", out var total) &&
            total.TryGetInt32(out var value))
        {
            return Math.Max(0, value);
        }

        return 0;
    }

    private static JsonElement GetRequiredResult(JsonElement root) =>
        root.TryGetProperty("result", out var result)
            ? result
            : throw new InvalidDataException("EDA 接口响应缺少 result。");

    private static JsonElement FirstResult(JsonElement root)
    {
        var result = GetRequiredResult(root);
        if (result.ValueKind != JsonValueKind.Array || result.GetArrayLength() == 0)
        {
            throw new InvalidDataException("EDA 接口没有返回资源记录。");
        }

        return result[0];
    }

    private static void ValidateEnvelope(JsonElement root)
    {
        int? code = root.TryGetProperty("code", out var value) && value.TryGetInt32(out var parsed) ? parsed : null;
        var success = root.TryGetProperty("success", out var successValue) && successValue.ValueKind == JsonValueKind.True;
        var ok = root.TryGetProperty("ok", out var okValue) && okValue.ValueKind == JsonValueKind.True;
        if (code is not (0 or 200) && !success && !ok)
        {
            throw new InvalidDataException($"EDA 接口返回失败状态 code={code?.ToString() ?? "missing"}。");
        }
    }

    private static string RequiredString(JsonElement element, string name) =>
        GetString(element, name) is { Length: > 0 } value
            ? value
            : throw new InvalidDataException($"EDA 响应缺少字段 {name}。");

    private static string? GetString(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value)
            ? PrimitiveToString(value)
            : null;

    private static string? PrimitiveToString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False => value.GetRawText(),
        _ => null
    };

    private static bool TryGetInt64(JsonElement element, string name, out long value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) &&
               (property.TryGetInt64(out value) || long.TryParse(property.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value));
    }

    private static bool TryGetDecimal(JsonElement element, string name, out decimal value)
    {
        value = 0;
        return element.TryGetProperty(name, out var property) &&
               (property.TryGetDecimal(out value) || decimal.TryParse(property.ToString(), NumberStyles.Number, CultureInfo.InvariantCulture, out value));
    }

    private static async Task WriteTextIfChangedAsync(string path, string content, CancellationToken cancellationToken)
    {
        if (File.Exists(path) && string.Equals(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false), content, StringComparison.Ordinal))
        {
            return;
        }

        var temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await File.WriteAllTextAsync(temporaryPath, content, Encoding.UTF8, cancellationToken).ConfigureAwait(false);
            File.Move(temporaryPath, path, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }

    private static async Task<string> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 64 * 1024, true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private static void CopyResource(string? source, string destination, ICollection<string> written)
    {
        if (string.IsNullOrWhiteSpace(source) || !File.Exists(source))
        {
            return;
        }

        File.Copy(source, destination, overwrite: true);
        written.Add(destination);
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars().ToHashSet();
        var sanitized = new string(value.Select(character => invalid.Contains(character) ? '_' : character).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(sanitized) ? "component" : sanitized;
    }

    private static string Sha256(string value) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();

    public void Dispose()
    {
        _requestGate.Dispose();
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    private sealed record ComponentResource(string Title, string DataStr, string? ModelFileUuid, string? ModelPath, string Raw);
}

public static class EasyEdaProParser
{
    private static readonly Encoding GbkEncoding = CreateGbkEncoding();

    private const double SymbolUnitUm = 254.0;
    private const double FootprintUnitUm = 25.4;

    public static ThreeDModelPlacement? ParseModelPlacement(string? transform)
        => JlcModelTransform.Parse(transform);

    public static SymbolModel ParseSymbol(string dataStr)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataStr);
        var pins = new Dictionary<string, MutablePin>(StringComparer.Ordinal);
        var lines = new List<GraphicLine>();
        var rectangles = new List<GraphicRectangle>();
        var bounds = new List<PointUm>();
        BoundingBoxUm? declaredBounds = null;
        var currentUnit = 0;

        foreach (var item in ParseLines(dataStr))
        {
            var type = GetArrayString(item, 0);
            switch (type)
            {
                case "PART":
                    // A single EasyEDA Pro symbol file may contain many PART records.
                    // Each PART is an independently placeable schematic unit in Altium.
                    currentUnit++;
                    if (item.GetArrayLength() > 2 && item[2].ValueKind == JsonValueKind.Object && item[2].TryGetProperty("BBOX", out var bbox))
                    {
                        declaredBounds = ParseBoundingBox(bbox, SymbolUnitUm);
                    }
                    break;
                case "PIN" when item.GetArrayLength() >= 8:
                    {
                        var id = GetArrayString(item, 1) ?? Guid.NewGuid().ToString("N");
                        var point = Point(item[4].GetDouble(), item[5].GetDouble(), SymbolUnitUm);
                        var length = Scale(item[6].GetDouble(), SymbolUnitUm);
                        var rotation = item[7].GetDouble();
                        pins[id] = new MutablePin(id, point, length, ToPinOrientation(rotation), Math.Max(1, currentUnit));
                        bounds.Add(point);
                        bounds.Add(PinInnerPoint(point, length, ToPinOrientation(rotation)));
                        break;
                    }
                case "ATTR" when item.GetArrayLength() > 4:
                    {
                        var parent = GetArrayString(item, 2);
                        if (parent is not null && pins.TryGetValue(parent, out var pin))
                        {
                            var name = GetArrayString(item, 3);
                            var value = GetArrayString(item, 4) ?? string.Empty;
                            if (string.Equals(name, "NAME", StringComparison.OrdinalIgnoreCase))
                            {
                                pin.Name = NormalizeExternalPinName(value);
                            }
                            else if (string.Equals(name, "NUMBER", StringComparison.OrdinalIgnoreCase))
                            {
                                pin.Number = ComponentRecordTextNormalizer.Decode(value);
                            }
                            else if (string.Equals(name, "Pin Type", StringComparison.OrdinalIgnoreCase))
                            {
                                pin.ElectricalType = ToElectricalType(value);
                            }
                        }

                        break;
                    }
                case "RECT" when item.GetArrayLength() >= 6:
                    {
                        var first = Point(item[2].GetDouble(), item[3].GetDouble(), SymbolUnitUm);
                        var second = Point(item[4].GetDouble(), item[5].GetDouble(), SymbolUnitUm);
                        rectangles.Add(new GraphicRectangle(first, second, UnitIndex: Math.Max(1, currentUnit)));
                        bounds.Add(first);
                        bounds.Add(second);
                        break;
                    }
                case "ELLIPSE" when item.GetArrayLength() >= 6:
                    AddEllipseAsLines(
                        lines,
                        item[2].GetDouble(),
                        item[3].GetDouble(),
                        item[4].GetDouble(),
                        item[5].GetDouble(),
                        SymbolUnitUm,
                        bounds,
                        Math.Max(1, currentUnit));
                    break;
                case "POLY":
                    AddPathArrays(item, lines, SymbolUnitUm, bounds, Math.Max(1, currentUnit));
                    break;
            }
        }

        if (pins.Count == 0)
        {
            throw new InvalidDataException("EasyEDA Pro 原理图数据没有 PIN 图元。");
        }

        var symbolPins = pins.Values.Select(pin => new SymbolPin(
            string.IsNullOrWhiteSpace(pin.Number) ? "?" : pin.Number,
            pin.Name,
            pin.Point,
            pin.LengthUm,
            pin.Orientation,
            pin.ElectricalType,
            UnitIndex: pin.UnitIndex)).ToArray();
        if (declaredBounds is { } box)
        {
            bounds.Add(new PointUm(box.MinimumX, box.MinimumY));
            bounds.Add(new PointUm(box.MaximumX, box.MaximumY));
        }

        // 嘉立创源文件中的 PART 就是原理图单元的唯一依据。不能根据引脚数量
        // 自动拆分，否则预览、导出库和嘉立创原始分页会出现不一致。
        return new SymbolModel(symbolPins, lines, rectangles, CalculateBounds(bounds), Math.Max(1, currentUnit))
            .WithTerminalDefaults();
    }

    public static FootprintModel ParseFootprint(string dataStr)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(dataStr);
        var pads = new List<PadModel>();
        var silk = new List<GraphicLine>();
        var bounds = new List<PointUm>();
        var documentCircleMarkers = new List<(double X, double Y, double Radius)>();
        var multilayerFillCircles = new List<(double X, double Y, double Radius)>();
        var topSilkCircleMarkers = new List<(double X, double Y, double Radius)>();

        foreach (var item in ParseLines(dataStr))
        {
            var type = GetArrayString(item, 0);
            switch (type)
            {
                case "PAD" when item.GetArrayLength() > 14:
                    {
                        var layer = item[4].TryGetInt32(out var parsedLayer) ? parsedLayer : 0;
                        var number = ComponentRecordTextNormalizer.Decode(GetArrayString(item, 5) ?? string.Empty);
                        var center = Point(item[6].GetDouble(), item[7].GetDouble(), FootprintUnitUm, invertY: false);
                        var shapeData = item[10];
                        var sourceShape = GetArrayString(shapeData, 0);
                        var (width, height) = ParsePadDimensions(shapeData, number);
                        // EasyEDA Pro PAD fields have independent meanings: item 8 is always the
                        // copper-pad orientation, while item 14 is the drill direction relative
                        // to that pad. A zero copper angle is a valid value and must never fall
                        // back to the drill direction. The shape dimensions are local dimensions
                        // and therefore must not be swapped here.
                        var rotation = item[8].TryGetDouble(out var placementAngle)
                            ? NormalizeAngle(placementAngle)
                            : 0;
                        var drillDirection = item[14].TryGetDouble(out var drillAngle)
                            ? NormalizeAngle(drillAngle)
                            : 0;
                        var size = new SizeUm(
                            Scale(width, FootprintUnitUm),
                            Scale(height, FootprintUnitUm));
                        var customOutline = IsCustomPadGeometry(sourceShape)
                            ? ParseCustomPadOutline(shapeData[1])
                            : null;
                        var padShape = customOutline is { Count: >= 3 }
                            ? PadShape.Custom
                            : ToPadShape(sourceShape);
                        // EasyEDA Pro currently emits both PAD layouts in production data:
                        // older records store the drill after the copper shape (item 11), while
                        // newer through-hole records store it before the copper shape (item 9).
                        var hole = ParseHole(item[11]) ?? ParseHole(item[9]);
                        var mechanical = string.IsNullOrWhiteSpace(number);
                        var kind = hole is null
                            ? PadKind.SurfaceMount
                            : mechanical
                                ? PadKind.NonPlatedThroughHole
                                : PadKind.ThroughHole;
                        var copperLayer = hole is not null || layer == 12
                            ? PadCopperLayer.MultiLayer
                            : layer == 2
                                ? PadCopperLayer.Bottom
                                : PadCopperLayer.Top;
                        var pad = new PadModel(
                            number,
                            center,
                            size,
                            kind,
                            padShape,
                            rotation,
                            hole,
                            mechanical,
                            HasCustomGeometry: IsCustomPadGeometry(sourceShape),
                            HoleRotationDegrees: hole is null ? null : drillDirection,
                            CopperLayer: copperLayer,
                            CustomOutline: customOutline);
                        pads.Add(pad);
                        AddPadBounds(bounds, pad);
                        break;
                    }
                case "POLY" when item.GetArrayLength() > 6 && IsLayer(item[4], 13):
                    AddCircleShapes(item[6], documentCircleMarkers);
                    break;
                case "FILL" when item.GetArrayLength() > 7 && IsLayer(item[4], 12):
                    AddCircleShapes(item[7], multilayerFillCircles);
                    break;
                case "POLY" when item.GetArrayLength() > 6 && IsPreviewLayer(item[4]):
                    if (!TryGetCircleShape(item[6], out var topSilkCircle))
                    {
                        AddPathElement(item[6], silk, FootprintUnitUm, bounds, invertY: false);
                    }
                    else
                    {
                        topSilkCircleMarkers.Add(topSilkCircle);
                    }
                    break;
                case "FILL" when item.GetArrayLength() > 7 && IsPreviewLayer(item[4]):
                    if (!TryGetCircleShape(item[7], out var topSilkFillCircle))
                    {
                        AddPathElement(item[7], silk, FootprintUnitUm, bounds, invertY: false);
                    }
                    else
                    {
                        topSilkCircleMarkers.Add(topSilkFillCircle);
                    }
                    break;
            }
        }

        foreach (var circle in multilayerFillCircles.Where(circle => HasMatchingCircleMarker(circle, documentCircleMarkers)))
        {
            var diameter = Scale(circle.Radius * 2, FootprintUnitUm);
            var center = Point(circle.X, circle.Y, FootprintUnitUm, invertY: false);
            var size = new SizeUm(diameter, diameter);
            var pad = new PadModel(
                string.Empty,
                center,
                size,
                PadKind.NonPlatedThroughHole,
                PadShape.Circle,
                HoleSize: size,
                IsMechanical: true);
            pads.Add(pad);
            AddPadBounds(bounds, pad);
        }

        foreach (var circle in SelectTopSilkCircleMarkers(topSilkCircleMarkers, pads))
        {
            AddEllipseAsLines(
                silk,
                circle.X,
                circle.Y,
                circle.Radius,
                circle.Radius,
                FootprintUnitUm,
                bounds,
                invertY: false);
        }

        if (pads.Count == 0)
        {
            throw new InvalidDataException("EasyEDA Pro PCB 封装数据没有 PAD 图元。");
        }

        return new FootprintModel(pads, silk, CalculateBounds(bounds), new PointUm(0, 0));
    }

    private static IEnumerable<JsonElement> ParseLines(string dataStr)
    {
        foreach (var line in dataStr.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            using var document = JsonDocument.Parse(line);
            if (document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0)
            {
                yield return document.RootElement.Clone();
            }
        }
    }

    private static void AddPathArrays(JsonElement item, ICollection<GraphicLine> lines, double scale, ICollection<PointUm> bounds, int unitIndex = 1)
    {
        for (var index = 1; index < item.GetArrayLength(); index++)
        {
            if (item[index].ValueKind == JsonValueKind.Array)
            {
                AddPathElement(item[index], lines, scale, bounds, unitIndex);
            }
        }
    }

    private static void AddPathElement(
        JsonElement element,
        ICollection<GraphicLine> lines,
        double scale,
        ICollection<PointUm> bounds,
        int unitIndex = 1,
        bool invertY = false)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() == 0)
        {
            return;
        }

        if (element[0].ValueKind == JsonValueKind.Array)
        {
            foreach (var nested in element.EnumerateArray())
            {
                AddPathElement(nested, lines, scale, bounds, unitIndex, invertY);
            }

            return;
        }

        if (string.Equals(GetArrayString(element, 0), "CIRCLE", StringComparison.OrdinalIgnoreCase) && element.GetArrayLength() >= 4)
        {
            AddEllipseAsLines(lines, element[1].GetDouble(), element[2].GetDouble(), element[3].GetDouble(), element[3].GetDouble(), scale, bounds, unitIndex, invertY);
            return;
        }

        if (element.GetArrayLength() >= 2 &&
            element[0].ValueKind == JsonValueKind.Number &&
            element[1].ValueKind == JsonValueKind.Number)
        {
            AddCommandPath(element, lines, scale, bounds, unitIndex, invertY);
            return;
        }

        var numbers = element.EnumerateArray()
            .Where(value => value.ValueKind == JsonValueKind.Number)
            .Select(value => value.GetDouble())
            .ToArray();
        var points = new List<PointUm>();
        for (var index = 0; index + 1 < numbers.Length; index += 2)
        {
            points.Add(Point(numbers[index], numbers[index + 1], scale, invertY));
        }

        for (var index = 1; index < points.Count; index++)
        {
            lines.Add(new GraphicLine(points[index - 1], points[index], UnitIndex: unitIndex));
        }

        foreach (var point in points)
        {
            bounds.Add(point);
        }
    }

    private static void AddCommandPath(
        JsonElement element,
        ICollection<GraphicLine> lines,
        double scale,
        ICollection<PointUm> bounds,
        int unitIndex,
        bool invertY)
    {
        var currentX = element[0].GetDouble();
        var currentY = element[1].GetDouble();
        bounds.Add(Point(currentX, currentY, scale, invertY));
        var index = 2;
        while (index < element.GetArrayLength())
        {
            if (element[index].ValueKind == JsonValueKind.String)
            {
                var command = element[index].GetString();
                if (string.Equals(command, "L", StringComparison.OrdinalIgnoreCase))
                {
                    index++;
                    continue;
                }

                if (string.Equals(command, "ARC", StringComparison.OrdinalIgnoreCase) &&
                    index + 3 < element.GetArrayLength() &&
                    element[index + 1].ValueKind == JsonValueKind.Number &&
                    element[index + 2].ValueKind == JsonValueKind.Number &&
                    element[index + 3].ValueKind == JsonValueKind.Number)
                {
                    var sweep = element[index + 1].GetDouble();
                    var endX = element[index + 2].GetDouble();
                    var endY = element[index + 3].GetDouble();
                    AddArcAsLines(lines, currentX, currentY, endX, endY, sweep, scale, bounds, unitIndex, invertY);
                    currentX = endX;
                    currentY = endY;
                    index += 4;
                    continue;
                }

                // 未知路径命令的参数布局不可靠；丢弃该路径剩余部分，避免生成跨封装的伪线段。
                return;
            }

            if (index + 1 < element.GetArrayLength() &&
                element[index].ValueKind == JsonValueKind.Number &&
                element[index + 1].ValueKind == JsonValueKind.Number)
            {
                var endX = element[index].GetDouble();
                var endY = element[index + 1].GetDouble();
                var start = Point(currentX, currentY, scale, invertY);
                var end = Point(endX, endY, scale, invertY);
                lines.Add(new GraphicLine(start, end, UnitIndex: unitIndex));
                bounds.Add(start);
                bounds.Add(end);
                currentX = endX;
                currentY = endY;
                index += 2;
                continue;
            }

            index++;
        }
    }

    private static void AddArcAsLines(
        ICollection<GraphicLine> lines,
        double startX,
        double startY,
        double endX,
        double endY,
        double sweepDegrees,
        double scale,
        ICollection<PointUm> bounds,
        int unitIndex,
        bool invertY)
    {
        var chordX = endX - startX;
        var chordY = endY - startY;
        var chord = Math.Sqrt(chordX * chordX + chordY * chordY);
        var normalizedSweep = Math.Clamp(sweepDegrees, -359.999, 359.999);
        var sweepRadians = normalizedSweep * Math.PI / 180.0;
        if (chord < 1e-9 || Math.Abs(sweepRadians) < 1e-6 || Math.Abs(Math.Sin(sweepRadians / 2)) < 1e-9)
        {
            return;
        }

        var midpointX = (startX + endX) / 2;
        var midpointY = (startY + endY) / 2;
        var centerOffset = chord / (2 * Math.Tan(sweepRadians / 2));
        var centerX = midpointX - chordY / chord * centerOffset;
        var centerY = midpointY + chordX / chord * centerOffset;
        var radius = Math.Sqrt(Math.Pow(startX - centerX, 2) + Math.Pow(startY - centerY, 2));
        var startAngle = Math.Atan2(startY - centerY, startX - centerX);
        var segments = Math.Clamp((int)Math.Ceiling(Math.Abs(normalizedSweep) / 12), 2, 64);
        var previous = Point(startX, startY, scale, invertY);
        bounds.Add(previous);
        for (var segment = 1; segment <= segments; segment++)
        {
            var angle = startAngle + sweepRadians * segment / segments;
            var next = segment == segments
                ? Point(endX, endY, scale, invertY)
                : Point(centerX + radius * Math.Cos(angle), centerY + radius * Math.Sin(angle), scale, invertY);
            lines.Add(new GraphicLine(previous, next, UnitIndex: unitIndex));
            bounds.Add(next);
            previous = next;
        }
    }

    private static void AddEllipseAsLines(
        ICollection<GraphicLine> lines,
        double centerX,
        double centerY,
        double radiusX,
        double radiusY,
        double scale,
        ICollection<PointUm> bounds,
        int unitIndex = 1,
        bool invertY = true)
    {
        const int segments = 32;
        var points = Enumerable.Range(0, segments)
            .Select(index =>
            {
                var angle = 2 * Math.PI * index / segments;
                return Point(centerX + radiusX * Math.Cos(angle), centerY + radiusY * Math.Sin(angle), scale, invertY);
            })
            .ToArray();
        for (var index = 0; index < points.Length; index++)
        {
            lines.Add(new GraphicLine(points[index], points[(index + 1) % points.Length], UnitIndex: unitIndex));
            bounds.Add(points[index]);
        }
    }

    private static SizeUm? ParseHole(JsonElement holeData)
    {
        if (holeData.ValueKind != JsonValueKind.Array || holeData.GetArrayLength() < 2)
        {
            return null;
        }

        var numbers = holeData.EnumerateArray()
            .Where(value => value.ValueKind == JsonValueKind.Number)
            .Select(value => value.GetDouble())
            .ToArray();
        if (numbers.Length == 0)
        {
            return null;
        }

        var width = Scale(numbers[0], FootprintUnitUm);
        var height = Scale(numbers.Length > 1 ? numbers[1] : numbers[0], FootprintUnitUm);
        // EasyEDA uses ["ROUND", 0, 0] as the explicit no-drill marker for
        // surface-mount pads. It is not a zero-diameter plated through-hole.
        if (width <= 0 || height <= 0)
        {
            return null;
        }

        return new SizeUm(width, height);
    }

    private static (double Width, double Height) ParsePadDimensions(JsonElement shapeData, string designator)
    {
        if (shapeData.ValueKind != JsonValueKind.Array || shapeData.GetArrayLength() < 2)
        {
            throw new InvalidDataException($"EasyEDA Pro 焊盘 {designator} 缺少有效形状数据。");
        }

        if (shapeData.GetArrayLength() > 2 &&
            shapeData[1].ValueKind == JsonValueKind.Number &&
            shapeData[2].ValueKind == JsonValueKind.Number)
        {
            return (shapeData[1].GetDouble(), shapeData[2].GetDouble());
        }

        if (shapeData[1].ValueKind == JsonValueKind.Array)
        {
            var points = ReadPadPathPoints(shapeData[1]);
            if (points.Count >= 2)
            {
                var width = points.Max(point => point.X) - points.Min(point => point.X);
                var height = points.Max(point => point.Y) - points.Min(point => point.Y);
                if (width > 0 && height > 0)
                {
                    return (width, height);
                }
            }
        }

        throw new InvalidDataException(
            $"EasyEDA Pro 焊盘 {designator} 的 {GetArrayString(shapeData, 0) ?? "未知"} 形状尺寸无法解析。");
    }

    private static List<(double X, double Y)> ReadPadPathPoints(JsonElement path)
    {
        var points = new List<(double X, double Y)>();
        if (path.ValueKind != JsonValueKind.Array)
        {
            return points;
        }

        if (path.GetArrayLength() > 0 && path[0].ValueKind == JsonValueKind.Array)
        {
            foreach (var nested in path.EnumerateArray())
            {
                points.AddRange(ReadPadPathPoints(nested));
            }

            return points;
        }

        var index = 0;
        while (index < path.GetArrayLength())
        {
            if (path[index].ValueKind == JsonValueKind.String)
            {
                if (string.Equals(path[index].GetString(), "ARC", StringComparison.OrdinalIgnoreCase) &&
                    index + 3 < path.GetArrayLength() &&
                    path[index + 2].ValueKind == JsonValueKind.Number &&
                    path[index + 3].ValueKind == JsonValueKind.Number)
                {
                    points.Add((path[index + 2].GetDouble(), path[index + 3].GetDouble()));
                    index += 4;
                    continue;
                }

                index++;
                continue;
            }

            if (index + 1 < path.GetArrayLength() &&
                path[index].ValueKind == JsonValueKind.Number &&
                path[index + 1].ValueKind == JsonValueKind.Number)
            {
                points.Add((path[index].GetDouble(), path[index + 1].GetDouble()));
                index += 2;
                continue;
            }

            index++;
        }

        return points;
    }

    private static IReadOnlyList<PointUm>? ParseCustomPadOutline(JsonElement path)
    {
        var points = ReadPadPathPoints(path);
        if (points.Count < 3)
        {
            return null;
        }

        var result = points
            .Select(point => Point(point.X, point.Y, FootprintUnitUm, invertY: false))
            .ToArray();
        return result.Length >= 3 ? result : null;
    }

    private static void AddPadBounds(ICollection<PointUm> bounds, PadModel pad)
    {
        var angle = pad.RotationDegrees * Math.PI / 180d;
        var halfWidth = pad.Size.Width / 2d;
        var halfHeight = pad.Size.Height / 2d;
        var extentX = Math.Abs(halfWidth * Math.Cos(angle)) + Math.Abs(halfHeight * Math.Sin(angle));
        var extentY = Math.Abs(halfWidth * Math.Sin(angle)) + Math.Abs(halfHeight * Math.Cos(angle));
        bounds.Add(new PointUm(
            checked((long)Math.Floor(pad.Center.X - extentX)),
            checked((long)Math.Floor(pad.Center.Y - extentY))));
        bounds.Add(new PointUm(
            checked((long)Math.Ceiling(pad.Center.X + extentX)),
            checked((long)Math.Ceiling(pad.Center.Y + extentY))));
    }

    private static BoundingBoxUm ParseBoundingBox(JsonElement element, double scale)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() < 4)
        {
            throw new InvalidDataException("EasyEDA Pro PART.BBOX 无效。");
        }

        return CalculateBounds(
        [
            Point(element[0].GetDouble(), element[1].GetDouble(), scale),
            Point(element[2].GetDouble(), element[3].GetDouble(), scale)
        ]);
    }

    private static BoundingBoxUm CalculateBounds(IReadOnlyCollection<PointUm> points)
    {
        if (points.Count == 0)
        {
            throw new InvalidDataException("EasyEDA Pro 图元没有可计算的边界。");
        }

        return new BoundingBoxUm(points.Min(point => point.X), points.Min(point => point.Y), points.Max(point => point.X), points.Max(point => point.Y));
    }

    // The AD footprint preview and exported Top Overlay must use exactly the
    // EasyEDA top-silkscreen layer. Component shape/marking and assembly layers
    // describe editor aids rather than printable silkscreen; treating them as
    // silk produces duplicate outlines and false pin-one circles.
    private static bool IsPreviewLayer(JsonElement element)
    {
        if (!element.TryGetInt32(out var layer))
        {
            return false;
        }

        return layer == 3;
    }

    private static bool IsLayer(JsonElement element, int expected) =>
        element.TryGetInt32(out var layer) && layer == expected;

    private static void AddCircleShapes(
        JsonElement element,
        ICollection<(double X, double Y, double Radius)> circles)
    {
        if (element.ValueKind != JsonValueKind.Array || element.GetArrayLength() == 0)
        {
            return;
        }

        if (element[0].ValueKind == JsonValueKind.Array)
        {
            foreach (var nested in element.EnumerateArray())
            {
                AddCircleShapes(nested, circles);
            }
            return;
        }

        if (string.Equals(GetArrayString(element, 0), "CIRCLE", StringComparison.OrdinalIgnoreCase) &&
            element.GetArrayLength() >= 4 &&
            element[1].TryGetDouble(out var x) &&
            element[2].TryGetDouble(out var y) &&
            element[3].TryGetDouble(out var radius) &&
            radius > 0)
        {
            circles.Add((x, y, radius));
        }
    }

    private static bool HasMatchingCircleMarker(
        (double X, double Y, double Radius) circle,
        IReadOnlyCollection<(double X, double Y, double Radius)> markers) =>
        markers.Any(marker =>
            Math.Abs(marker.X - circle.X) < 0.001 &&
            Math.Abs(marker.Y - circle.Y) < 0.001 &&
            marker.Radius > 0 &&
            marker.Radius <= circle.Radius);

    private static bool TryGetCircleShape(JsonElement element, out (double X, double Y, double Radius) circle)
    {
        circle = default;
        if (element.ValueKind != JsonValueKind.Array ||
            !string.Equals(GetArrayString(element, 0), "CIRCLE", StringComparison.OrdinalIgnoreCase) ||
            element.GetArrayLength() < 4 ||
            !element[1].TryGetDouble(out var x) ||
            !element[2].TryGetDouble(out var y) ||
            !element[3].TryGetDouble(out var radius) ||
            radius <= 0)
        {
            return false;
        }

        circle = (x, y, radius);
        return true;
    }

    internal static IEnumerable<(double X, double Y, double Radius)> SelectTopSilkCircleMarkers(
        IReadOnlyCollection<(double X, double Y, double Radius)> markers,
        IReadOnlyCollection<PadModel> pads)
    {
        var pinOne = pads.FirstOrDefault(pad =>
            !pad.IsMechanical && string.Equals(pad.Number.Trim(), "1", StringComparison.Ordinal));
        if (pinOne is null || markers.Count < 2)
        {
            return markers;
        }

        // Some EasyEDA footprints include both a body dot and a second outer
        // circle for pin 1 on Top Silk. In AD this looks like an accidental
        // middle marker. Keep the actual locator next to pad 1, while retaining
        // circles that are not part of this duplicated pin-one annotation.
        var reach = Math.Max(pinOne.Size.Width, pinOne.Size.Height) * 2;
        var markerCandidates = markers
            .Where(marker =>
            {
                var center = Point(marker.X, marker.Y, FootprintUnitUm, invertY: false);
                var deltaX = center.X - pinOne.Center.X;
                var deltaY = center.Y - pinOne.Center.Y;
                return Math.Sqrt(deltaX * (double)deltaX + deltaY * (double)deltaY) <= reach &&
                    Scale(marker.Radius * 2, FootprintUnitUm) <= Math.Max(pinOne.Size.Width, pinOne.Size.Height);
            })
            .ToArray();

        if (markerCandidates.Length < 2)
        {
            return markers;
        }

        var nearest = markerCandidates.MinBy(marker =>
        {
            var center = Point(marker.X, marker.Y, FootprintUnitUm, invertY: false);
            var deltaX = center.X - pinOne.Center.X;
            var deltaY = center.Y - pinOne.Center.Y;
            return deltaX * (double)deltaX + deltaY * (double)deltaY;
        });

        return markers.Where(marker => !markerCandidates.Contains(marker) || marker.Equals(nearest));
    }

    private static PointUm Point(double x, double y, double scale, bool invertY = false) =>
        new(Scale(x, scale), invertY ? -Scale(y, scale) : Scale(y, scale));
    private static long Scale(double value, double scale) => checked((long)Math.Round(value * scale, MidpointRounding.AwayFromZero));
    private static long NormalizeAngle(double angle) => checked((long)Math.Round(((angle % 360) + 360) % 360, MidpointRounding.AwayFromZero));
    private static string? GetArrayString(JsonElement element, int index) =>
        element.ValueKind == JsonValueKind.Array && index >= 0 && index < element.GetArrayLength() && element[index].ValueKind == JsonValueKind.String
            ? element[index].GetString()
            : null;

    internal static string NormalizeExternalPinName(string value)
    {
        var repaired = RepairMisdecodedGbkText(ComponentRecordTextNormalizer.Decode(value));
        return repaired
            .Replace('\u2010', '-')
            .Replace('\u2011', '-')
            .Replace('\u2012', '-')
            .Replace('\u2013', '-')
            .Replace('\u2014', '-')
            .Replace('\u2212', '-')
            .Replace('\uFF0D', '-');
    }

    private static string RepairMisdecodedGbkText(string value)
    {
        if (value.Length == 0 || value.Any(IsCjk))
        {
            return value;
        }

        var bytes = new byte[value.Length];
        var byteCount = 0;
        var suspiciousCount = 0;
        foreach (var character in value)
        {
            if (!TryGetWindows1252Byte(character, out var result))
            {
                return value;
            }

            bytes[byteCount++] = result;
            if (result >= 0x80)
            {
                suspiciousCount++;
            }
        }

        if (suspiciousCount < 2)
        {
            return value;
        }

        try
        {
            var decoded = GbkEncoding.GetString(bytes, 0, byteCount);
            return decoded.Any(IsCjk) ? decoded : value;
        }
        catch (DecoderFallbackException)
        {
            return value;
        }
    }

    private static Encoding CreateGbkEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
    }

    private static bool TryGetWindows1252Byte(char character, out byte value)
    {
        value = character switch
        {
            '\u20AC' => 0x80,
            '\u201A' => 0x82,
            '\u0192' => 0x83,
            '\u201E' => 0x84,
            '\u2026' => 0x85,
            '\u2020' => 0x86,
            '\u2021' => 0x87,
            '\u02C6' => 0x88,
            '\u2030' => 0x89,
            '\u0160' => 0x8A,
            '\u2039' => 0x8B,
            '\u0152' => 0x8C,
            '\u017D' => 0x8E,
            '\u2018' => 0x91,
            '\u2019' => 0x92,
            '\u201C' => 0x93,
            '\u201D' => 0x94,
            '\u2022' => 0x95,
            '\u2013' => 0x96,
            '\u2014' => 0x97,
            '\u02DC' => 0x98,
            '\u2122' => 0x99,
            '\u0161' => 0x9A,
            '\u203A' => 0x9B,
            '\u0153' => 0x9C,
            '\u017E' => 0x9E,
            '\u0178' => 0x9F,
            <= '\u00FF' => (byte)character,
            _ => 0
        };
        return character <= '\u00FF' || character is
            '\u20AC' or '\u201A' or '\u0192' or '\u201E' or '\u2026' or '\u2020' or '\u2021' or '\u02C6' or
            '\u2030' or '\u0160' or '\u2039' or '\u0152' or '\u017D' or '\u2018' or '\u2019' or '\u201C' or
            '\u201D' or '\u2022' or '\u2013' or '\u2014' or '\u02DC' or '\u2122' or '\u0161' or '\u203A' or
            '\u0153' or '\u017E' or '\u0178';
    }

    private static bool IsCjk(char character) => character is
        >= '\u3400' and <= '\u4DBF' or
        >= '\u4E00' and <= '\u9FFF' or
        >= '\uF900' and <= '\uFAFF';

    private static PinOrientation ToPinOrientation(double angle)
    {
        var normalized = NormalizeAngle(angle);
        return normalized switch
        {
            >= 315 or < 45 => PinOrientation.Right,
            >= 45 and < 135 => PinOrientation.Up,
            >= 135 and < 225 => PinOrientation.Left,
            _ => PinOrientation.Down
        };
    }

    private static PinElectricalType ToElectricalType(string value) => value.Trim().ToUpperInvariant() switch
    {
        "INPUT" or "IN" => PinElectricalType.Input,
        "OUTPUT" or "OUT" => PinElectricalType.Output,
        "BIDIRECTIONAL" or "BIDIRECTIONAL I/O" or "I/O" or "IO" or "INPUT/OUTPUT" => PinElectricalType.Bidirectional,
        "POWER" or "POWER INPUT" or "POWER OUTPUT" or "PWR" => PinElectricalType.Power,
        _ => PinElectricalType.Passive
    };

    private static PadShape ToPadShape(string? value) => value?.ToUpperInvariant() switch
    {
        "ELLIPSE" or "CIRCLE" or "ROUND" => PadShape.Circle,
        "OVAL" => PadShape.Oval,
        "ROUNDRECT" or "ROUNDED_RECT" => PadShape.RoundedRectangle,
        _ => PadShape.Rectangle
    };

    private static bool IsCustomPadGeometry(string? value) => value?.Trim().ToUpperInvariant() switch
    {
        "RECT" or "RECTANGLE" or "ELLIPSE" or "CIRCLE" or "ROUND" or "OVAL" or "ROUNDRECT" or "ROUNDED_RECT" => false,
        _ => true
    };

    private static PointUm PinInnerPoint(PointUm point, long length, PinOrientation orientation) => orientation switch
    {
        PinOrientation.Left => point with { X = point.X - length },
        PinOrientation.Right => point with { X = point.X + length },
        PinOrientation.Up => point with { Y = point.Y + length },
        PinOrientation.Down => point with { Y = point.Y - length },
        _ => point
    };

    private sealed class MutablePin(string id, PointUm point, long lengthUm, PinOrientation orientation, int unitIndex)
    {
        public string Id { get; } = id;
        public PointUm Point { get; } = point;
        public long LengthUm { get; } = lengthUm;
        public PinOrientation Orientation { get; } = orientation;
        public int UnitIndex { get; } = unitIndex;
        public string Number { get; set; } = string.Empty;
        public string Name { get; set; } = string.Empty;
        public PinElectricalType ElectricalType { get; set; } = PinElectricalType.Passive;
    }
}
