using System.Net;
using System.Text;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public sealed class JlcEdaOnlineProviderTests
{
    [Fact]
    public async Task SearchFacets_CombineAlternativesWithSpecsStockAndPrice()
    {
        var handler = new StaticResponseHandler("""
            {"success":true,"result":{"total":51,
            "paramList":[{"parameterCode":"queryProductGradePlateId","parameterValueList":["品牌A$123","品牌B$456"]}],
            "productList":[{"code":"C123","model":"R1","standard":"0603","brandName":"品牌A",
            "device_info":{"description":"阻值:10kΩ;精度:±1%;精度:±1%;"},"stockNumber":100,
            "priceList":[{"startNumber":1,"price":0.5},{"startNumber":10,"price":0.2}]}]}}
            """);
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://pro.lceda.cn/api/") };
        var root = Directory.CreateTempSubdirectory("crdito-facet-");
        try
        {
            using var provider = new JlcEdaOnlineProvider(root.FullName, http);
            var page = await provider.SearchPageAsync(new SearchQuery("R1", false, false), 1, default, 50);
            Assert.True(page.HasMore);
            Assert.Equal(new[] { "品牌A", "品牌B" }, page.Facets["品牌"]);
            var part = Assert.Single(page.Items);
            var filter = new ComponentFilter(new() { ["封装"] = ["0402", "0603"], ["阻值"] = ["10kΩ"] }, 100, 0.1m, 0.2m);
            Assert.True(filter.Matches(part));
            Assert.False(filter.Matches(part with { Stock = 99 }));
            Assert.False(filter.Matches(part with { PriceTiers = [] }));
            Assert.False(filter.Matches(part with { PackageName = "0805" }));
            Assert.False(filter.Matches(part with { SearchAttributes = new Dictionary<string,string>() }));
            Assert.False(part.Parameters.ContainsKey("阻值"));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void ClearCachedFiles_PreservesUnrelatedFilesAndExternalModels()
    {
        var root = Directory.CreateTempSubdirectory("crdito-delete-");
        try
        {
            using var provider = new JlcEdaOnlineProvider(root.FullName);
            var dir = root.CreateSubdirectory("C123").FullName;
            var external = Path.Combine(root.FullName, "C123-other.step");
            File.WriteAllText(external, "external");
            var part = MockComponentFactory.CreateAll()[0] with
            {
                Source = JlcEdaOnlineProvider.SourceName, SourcePartId = "C123",
                Parameters = new Dictionary<string,string> { ["JLC EDA Symbol UUID"] = "sym" },
                ThreeDModel = new("C123-other.step", "", external)
            };
            foreach (var name in new[] { "C123.symbol.sym.json", "C123.symbol.easyeda-pro.jsonl",
                "C123.altium-preview.json", "C123-other.step", "user.PcbLib", "user.SchLib" })
                File.WriteAllText(Path.Combine(dir, name), "test");
            provider.ClearCachedFiles(part);
            Assert.True(File.Exists(external));
            Assert.Equal(3, Directory.GetFiles(dir).Length);
            provider.ClearCachedFiles(part with { ThreeDModel = new("C123-other.step", "", Path.Combine(dir, "C123-other.step")) });
            Assert.Equal(2, Directory.GetFiles(dir).Length);
            Assert.True(File.Exists(Path.Combine(dir, "user.PcbLib")));
            Assert.True(File.Exists(Path.Combine(dir, "user.SchLib")));
            Assert.Throws<InvalidDataException>(() => provider.ClearCachedFiles(part with { SourcePartId = ".." }));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task SourceOnly_PreservesRawFieldsAndReusesBothDocuments()
    {
        var handler = new StaticResponseHandler(
            """{"success":true,"result":{"productList":[{"code":"C123","model":"part","hasDevice":"dev"}]}}""",
            """{"success":true,"result":[{"attributes":{"Symbol":"sym","Footprint":"fp"}}]}""",
            """{"success":true,"result":[{"uuid":"sym","title":"中文","dataStr":"symbol","extra":123}]}""",
            """{"success":true,"result":[{"uuid":"fp","dataStr":"footprint"}]}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://pro.lceda.cn/api/") };
        var root = Directory.CreateTempSubdirectory("crdito-json-");
        try
        {
            using var provider = new JlcEdaOnlineProvider(root.FullName, http);
            var first = root.CreateSubdirectory("first").FullName;
            Assert.Null(await provider.ExportResourcesAsync("C123", null, first, true, false, default));
            Assert.Equal(2, Directory.GetFiles(first).Length);
            Assert.Contains("\"extra\":123", File.ReadAllText(Path.Combine(first, "C123_symbol_easyeda.json")));
            Assert.Contains("footprint", File.ReadAllText(Path.Combine(first, "C123_footprint_easyeda.json")));
            var cached = MockComponentFactory.CreateAll()[0] with
            {
                SourcePartId = "C123",
                Parameters = new Dictionary<string,string>
                {
                    ["JLC EDA Symbol UUID"] = "sym", ["JLC EDA Footprint UUID"] = "fp"
                }
            };
            await provider.ExportResourcesAsync("C123", cached, root.CreateSubdirectory("second").FullName,
                true, false, default);
            Assert.Equal(4, handler.RequestCount);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public async Task SearchAsync_ReturnsEmptyResult_WhenSuccessfulResponseContainsNullResult()
    {
        var handler = new StaticResponseHandler("""
            {"success":true,"code":200,"message":"","result":null}
            """);
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://pro.lceda.cn/api/")
        };
        var cacheDirectory = Path.Combine(Path.GetTempPath(), "lcsc2ad-jlc-provider-tests", Guid.NewGuid().ToString("N"));

        try
        {
            using var provider = new JlcEdaOnlineProvider(cacheDirectory, client);

            var result = await provider.SearchAsync(new SearchQuery("C123"), CancellationToken.None);

            Assert.Empty(result.Items);
            Assert.Equal(2, handler.RequestCount);
        }
        finally
        {
            if (Directory.Exists(cacheDirectory))
            {
                Directory.Delete(cacheDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SearchAsync_RetriesNullResultAndUsesTheSecondSuccessfulResponse()
    {
        var handler = new StaticResponseHandler(
            """{"success":true,"code":200,"result":null}""",
            """{"success":true,"code":200,"result":{"productList":[{"code":"C116589","model":"AD9834BRUZ-REEL"}]}}""");
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://pro.lceda.cn/api/")
        };
        var cacheDirectory = Path.Combine(Path.GetTempPath(), "lcsc2ad-jlc-provider-tests", Guid.NewGuid().ToString("N"));

        try
        {
            using var provider = new JlcEdaOnlineProvider(cacheDirectory, client);

            var result = await provider.SearchAsync(new SearchQuery("AD9834"), CancellationToken.None);

            var component = Assert.Single(result.Items);
            Assert.Equal("C116589", component.SourcePartId);
            Assert.Equal("AD9834BRUZ-REEL", component.ManufacturerPartNumber);
            Assert.Equal(2, handler.RequestCount);
        }
        finally
        {
            if (Directory.Exists(cacheDirectory))
            {
                Directory.Delete(cacheDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SearchPageAsync_LoadsTheRequestedAdditionalPage()
    {
        var handler = new StaticResponseHandler(
            """{"success":true,"code":200,"result":{"total":20,"productList":[{"code":"C1","model":"FANHU-1","device_info":null}]}}""",
            """{"success":true,"code":200,"result":{"total":20,"productList":[{"code":"C2","model":"FANHU-2"}]}}""");
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://pro.lceda.cn/api/")
        };
        var cacheDirectory = Path.Combine(Path.GetTempPath(), "lcsc2ad-jlc-provider-tests", Guid.NewGuid().ToString("N"));

        try
        {
            using var provider = new JlcEdaOnlineProvider(cacheDirectory, client);

            var firstPage = await provider.SearchPageAsync(new SearchQuery("FANHU"), 1, CancellationToken.None);
            var secondPage = await provider.SearchPageAsync(new SearchQuery("FANHU"), 2, CancellationToken.None);

            Assert.Equal("C1", Assert.Single(firstPage.Items).SourcePartId);
            Assert.Equal("C2", Assert.Single(secondPage.Items).SourcePartId);
            Assert.True(firstPage.HasMore);
            Assert.Equal(2, handler.RequestCount);
        }
        finally
        {
            if (Directory.Exists(cacheDirectory))
            {
                Directory.Delete(cacheDirectory, recursive: true);
            }
        }
    }

    [Fact]
    public async Task SearchAsync_DecodesHtmlEntitiesBeforeCreatingAssociationIdentifiers()
    {
        var handler = new StaticResponseHandler(
            """{"success":true,"code":200,"result":{"productList":[{"code":"C442989","model":"&#25554;&#20214;,D5x11mm_C442989","standard":"&#25554;&#20214;,D5x11mm_C442989","name":"&#25554;&#20214;"}]}}""");
        using var client = new HttpClient(handler)
        {
            BaseAddress = new Uri("https://pro.lceda.cn/api/")
        };
        var cacheDirectory = Path.Combine(Path.GetTempPath(), "lcsc2ad-jlc-provider-tests", Guid.NewGuid().ToString("N"));

        try
        {
            using var provider = new JlcEdaOnlineProvider(cacheDirectory, client);

            var component = Assert.Single((await provider.SearchAsync(new SearchQuery("C442989"), CancellationToken.None)).Items);

            Assert.Equal("插件,D5x11mm_C442989", component.ManufacturerPartNumber);
            Assert.Equal("插件,D5x11mm_C442989", component.PackageName);
            Assert.Equal("插件", component.Description);
        }
        finally
        {
            if (Directory.Exists(cacheDirectory))
            {
                Directory.Delete(cacheDirectory, recursive: true);
            }
        }
    }

    private sealed class StaticResponseHandler(params string[] responses) : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => _requestCount;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Math.Min(Interlocked.Increment(ref _requestCount) - 1, responses.Length - 1);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responses[index], Encoding.UTF8, "application/json")
            });
        }
    }
}
