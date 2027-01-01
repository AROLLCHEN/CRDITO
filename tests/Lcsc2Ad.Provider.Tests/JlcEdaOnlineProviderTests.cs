using System.Net;
using System.Text;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Providers;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public sealed class JlcEdaOnlineProviderTests
{
    [Fact]
    public void Inspector_ShowsEngineeringValues_WithoutMutatingSourceOrDebugFields()
    {
        var part = MockComponentFactory.Create0603Resistor() with
        {
            Source = JlcEdaOnlineProvider.SourceName,
            SearchAttributes = new Dictionary<string, string> { ["精度"] = "1%" },
            Parameters = new Dictionary<string, string>
            {
                ["JLC EDA Device UUID"] = "internal",
                ["Experimental online source"] = "yes",
                ["Voltage - Supply"] = "5 V",
                ["Tolerance"] = "5%",
                ["绝缘类别"] = "B",
                ["3D Model Transform"] = "model transform"
            }
        };
        var fields = JlcSearchAttributes.DisplayFields(part, debug: false);
        Assert.Equal(part.SourcePartId, fields["立创编号"]);
        Assert.Equal("1%", fields["精度"]);
        Assert.Equal("5 V", fields["供电电压"]);
        Assert.Equal("B", fields["绝缘类别"]);
        Assert.DoesNotContain("internal", fields.Values);
        Assert.DoesNotContain("Experimental online source", fields.Keys);
        Assert.DoesNotContain("3D Model Transform", fields.Keys);
        Assert.Same(part.Parameters, JlcSearchAttributes.DisplayFields(part, debug: true));
        Assert.Equal("internal", part.Parameters["JLC EDA Device UUID"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SelectedRow_BatchesByUuid_AndRetriesOnlyMissingResource(bool partial)
    {
        const string search = """
            {"success":true,"result":{"productList":[{"code":"C123","model":"R1","hasDevice":"d",
            "device_info":{"uuid":"d","attributes":{"Supplier Part":"C123","Symbol":"s","Footprint":"f"}}}]}}
            """;
        var symbol = new { uuid = "s", dataStr = """
            ["DOCTYPE","SYMBOL","1.1"]
            ["PART","R1.1",{"BBOX":[-10,-10,10,10]}]
            ["PIN","p1",1,null,-20,0,10,0,null,0,0,1]
            ["ATTR","a2","p1","NUMBER","1",false,true,0,0,0,"st",0]
            """ };
        var footprint = new { uuid = "f", dataStr = """
            ["DOCTYPE","FOOTPRINT","1.8"]
            ["PAD","p1",0,"",1,"1",-10,-5,0,null,["OVAL",10,20],[],0,0,90,1,0,0,0,0,0,0]
            """ };
        static string Reply(params object[] result) =>
            System.Text.Json.JsonSerializer.Serialize(new { success = true, result });
        var handler = new StaticResponseHandler(search, partial ? Reply(footprint) : Reply(footprint, symbol), Reply(symbol));
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://pro.lceda.cn/api/") };
        var root = Directory.CreateTempSubdirectory("crdito-batch-");
        try
        {
            using var provider = new JlcEdaOnlineProvider(root.FullName, http);
            var row = Assert.Single((await provider.SearchPageAsync(new SearchQuery("C123"), 1, default)).Items);
            var bundle = await provider.GetSelectedBundleAsync(row, default);
            Assert.Equal(symbol.dataStr, File.ReadAllText(bundle.SymbolSourcePath!));
            Assert.Equal(footprint.dataStr, File.ReadAllText(bundle.FootprintSourcePath!));
            Assert.Same(bundle, await provider.GetBundleAsync("C123"));
            Assert.True(provider.MatchesSelection(row,bundle.Component));
            Assert.False(provider.MatchesSelection(row,bundle.Component with
            {
                Parameters = new Dictionary<string,string>(bundle.Component.Parameters)
                    { ["JLC EDA Footprint UUID"] = "other-footprint" }
            }));
            Assert.Equal(partial ? 3 : 2, handler.RequestCount);
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void Attributes_ExposeTechnicalFieldsButNotIdentifiers()
    {
        using var json=System.Text.Json.JsonDocument.Parse("""
            {"packageUnit":"托盘","packageNumber":250,"canPaster":true,
             "device_info":{"description":"CPU内核:ARM;导通电阻(RDS(on)):900mΩ@10V；1.1Ω@4.5V;",
             "attributes":{"CPU Core":"ARM","RAM Size":"20KB","Program Storage Size":"64KB","Oscillator Type":"内置",
             "Footprint":"123","3D Model":"123","Datasheet":"url","Name":"={Value}","EEPROM":"-"}}}
            """);
        var fields=JlcSearchAttributes.Read(json.RootElement);
        Assert.Equal("20KB",fields["RAM 容量"]);
        Assert.Equal("64KB",fields["程序存储容量"]);
        Assert.Equal("900mΩ@10V；1.1Ω@4.5V",fields["导通电阻(RDS(on))"]);
        Assert.Equal("托盘",fields["包装方式"]);
        Assert.DoesNotContain("123",fields.Values);
        Assert.DoesNotContain("EEPROM",fields.Keys);
    }

    [Fact]
    public void RangeFilter_ConvertsPrefixesAndKeepsAlternativesInSameGroup()
    {
        var part=MockComponentFactory.Create0603Resistor() with
        {
            SearchAttributes=new Dictionary<string,string>{{"阻值","1000Ω"},{"工作温度","-55℃~+125℃"}},
            DatasheetUrl="https://example.com/a.pdf"
        };
        var filter=ComponentFilter.Empty with
        {
            RequireDatasheet=true,
            Ranges=new() { ["阻值"]=new("kΩ",1000,10000),["工作温度"]=new("℃",-40,100) }
        };
        Assert.True(filter.Matches(part));
        Assert.False(filter.Matches(part with {DatasheetUrl=null}));
        Assert.False(filter.Matches(part with {SearchAttributes=new Dictionary<string,string>()}));
        Assert.True(filter.Ranges["阻值"].Contains("10kΩ"));
        Assert.False(filter.Ranges["阻值"].Contains("10mΩ"));
        Assert.False(filter.Ranges["阻值"].Contains("10kV"));
        Assert.False(filter.Ranges["工作温度"].Contains("-20℃~+125℃"));
        Assert.True(new SpecificationRange("µF",0.0000001m,0.0000001m).Contains("100nF"));
        Assert.True(new SpecificationRange("W",0.1m,0.2m).Contains("100mW"));
        Assert.True(new SpecificationRange("%",null,1m).Contains("±1%"));
    }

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
            var other = part with { SearchAttributes = new Dictionary<string,string> { ["阻值"] = "22kΩ" } };
            var (matches, counts) = filter.CountOptions(
                [part, other, part with { PackageName = "0805" }, part with { Stock = 2 },
                    other with { PackageName = "0805" }], ["封装", "阻值", "品牌"]);
            Assert.Equal(1, matches);
            Assert.Equal(1, counts[("封装", "0805")]);
            Assert.Equal(1, counts[("阻值", "22kΩ")]);
            Assert.Equal(1, counts[("品牌", "品牌A")]);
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GeometryIsAvailableBeforeStepAndNeverCachedAlone(bool cancel)
    {
        const string search = """
            {"success":true,"result":{"productList":[{"code":"C123","model":"R1","hasDevice":"d",
            "device_info":{"uuid":"d","attributes":{"Supplier Part":"C123","Symbol":"s","Footprint":"f","3D Model":"m"}}}]}}
            """;
        var reply = System.Text.Json.JsonSerializer.Serialize(new { success = true, result = new[] {
            new { uuid = "s", dataStr = """
                ["DOCTYPE","SYMBOL","1.1"]
                ["PART","R1.1",{"BBOX":[-10,-10,10,10]}]
                ["PIN","p1",1,null,-20,0,10,0,null,0,0,1]
                ["ATTR","a2","p1","NUMBER","1",false,true,0,0,0,"st",0]
                """ },
            new { uuid = "f", dataStr = """
                ["DOCTYPE","FOOTPRINT","1.8"]
                ["PAD","p1",0,"",1,"1",-10,-5,0,null,["OVAL",10,20],[],0,0,90,1,0,0,0,0,0,0]
                """ },
            new { uuid = "m", dataStr = """{"model":"test.step"}""" }
        }});
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StaticResponseHandler(search, reply) { StepGate = gate.Task };
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://pro.lceda.cn/api/") };
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var root = Directory.CreateTempSubdirectory("crdito-geometry-");
        try
        {
            using var provider = new JlcEdaOnlineProvider(root.FullName, http);
            var row = Assert.Single((await provider.SearchPageAsync(new("C123"), 1, cts.Token)).Items);
            var ready = new TaskCompletionSource<JlcEdaResourceBundle>(TaskCreationOptions.RunContinuationsAsynchronously);
            var full = provider.GetSelectedBundleAsync(row, cts.Token,
                new Progress<JlcEdaResourceBundle>(value => ready.TrySetResult(value)));
            var first = await ready.Task.WaitAsync(cts.Token);
            Assert.False(full.IsCompleted);
            Assert.Single(first.Component.Symbol!.Pins);
            Assert.Single(first.Component.Footprint!.Pads);
            Assert.Null(first.StepPath);
            Assert.False(provider.TryRestoreCachedBundle(first.Component));
            Assert.Equal(JlcEdaOnlineProvider.GeometryVersion, first.Component.ModelVersion);
            Assert.Null(provider.CachedExportModel("C123"));
            if (cancel)
            {
                cts.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => full);
                Assert.Empty(root.GetFiles("*.step", SearchOption.AllDirectories));
            }
            gate.SetResult();
            var complete = cancel ? await provider.GetSelectedBundleAsync(row, default) : await full;
            Assert.Equal(JlcEdaOnlineProvider.FullModelVersion, complete.Component.ModelVersion);
            Assert.True(File.Exists(complete.StepPath));
            Assert.NotEqual(first.Component.ContentHash, complete.Component.ContentHash);
            Assert.Equal(first.Component.ContentHash, complete.Component.GeometryHash);
            Assert.Same(complete.Component, provider.CachedExportModel("C123"));
            Assert.Same(complete, await provider.GetBundleAsync("C123"));
            Assert.Equal(cancel ? 5 : 3, handler.RequestCount);
        }
        finally { cts.Cancel(); gate.TrySetResult(); root.Delete(true); }
    }

    [Fact]
    public async Task RecentPages_RespectFiltersCancellationExplicitRefreshAndRemoval()
    {
        var handler = new StaticResponseHandler(
            """{"success":true,"result":{"total":1,"productList":[{"code":"C123","model":"OPA"}]}}""");
        using var http = new HttpClient(handler) { BaseAddress = new Uri("https://pro.lceda.cn/api/") };
        var root = Directory.CreateTempSubdirectory("crdito-search-");
        try
        {
            using var provider = new JlcEdaOnlineProvider(root.FullName, http);
            var query = new SearchQuery("OPA");
            var first = await provider.SearchPageAsync(query, 1, default, 50);
            Assert.Single(first.Items);
            Assert.Same(first, await provider.SearchPageAsync(query with { Text=" OPA " }, 1, default, 50));
            Assert.True(provider.HasRecentSearch(query, 50));
            Assert.False(provider.HasRecentSearch(query, 10));
            Assert.False(provider.HasRecentSearch(query with { InStockOnly=true }, 50));
            Assert.False(provider.HasRecentSearch(query with { HasEdaModelOnly=true }, 50));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                provider.SearchPageAsync(query, 1, new CancellationToken(true), 50));
            Assert.Equal(1, handler.RequestCount);
            Assert.NotSame(first, await provider.SearchPageAsync(query with { ForceRefresh=true }, 1, default, 50));
            Assert.Equal(2, handler.RequestCount);
            provider.Forget("C123");
            Assert.False(provider.HasRecentSearch(query, 50));
        }
        finally { root.Delete(true); }
    }

    [Theory]
    [InlineData("1",true)]
    [InlineData("2",false)]
    public async Task MissingProSymbolIsFilledOnlyWithMatchingStandardPins(string pad,bool matches)
    {
        const string search="""{"success":true,"result":{"productList":[{"code":"C123","model":"X1","hasDevice":"d"}]}}""";
        const string device="""{"success":true,"result":[{"attributes":{"Symbol":"","Manufacturer Part":"X1","Footprint":"fp"}}]}""";
        var footprint=System.Text.Json.JsonSerializer.Serialize(new { success=true, result=new[] { new { uuid="fp",
            dataStr=$"""["PAD","p1",0,"",1,"{pad}",-10,-5,0,null,["OVAL",10,20],[],0,0,90,1,0,0,0,0,0,0]""" } } });
        const string standard="""
            {"result":{"lcsc":{"number":"C123"},"dataStr":{"head":{"docType":"2","c_para":{"pre":"U?","Supplier Part":"C123","Manufacturer Part":"X1"}},
            "shape":["P~show~1~1~-20~0~180~p~0^^-20~0^^M -20 0 h 10~red^^1~-6~0~0~A~start^^1~-15~0~0~1~end","PL~-10 5 -10 -5~blue"]}}}
            """;
        using var http = new HttpClient(new StaticResponseHandler(search,device,footprint,standard)) { BaseAddress=new Uri("https://pro.lceda.cn/api/") };
        var folder=Directory.CreateTempSubdirectory("crdito-fallback-");
        try
        {
            using var provider=new JlcEdaOnlineProvider(folder.FullName,http);
            if (!matches)
            {
                await Assert.ThrowsAsync<InvalidDataException>(()=>provider.GetBundleAsync("C123"));
                return;
            }
            var part=(await provider.GetBundleAsync("C123")).Component;
            Assert.Equal("1",Assert.Single(part.Symbol!.Pins).Number);
            Assert.Equal("1",Assert.Single(part.Footprint!.Pads).Number);
            Assert.Equal("fp",part.Parameters["JLC EDA Footprint UUID"]);
            Assert.StartsWith("std-",part.Parameters["JLC EDA Symbol UUID"]);
        }
        finally { folder.Delete(true); }
    }

    private sealed class StaticResponseHandler(params string[] responses) : HttpMessageHandler
    {
        private int _requestCount;

        public int RequestCount => _requestCount;
        public Task? StepGate { get; init; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var index = Math.Min(Interlocked.Increment(ref _requestCount) - 1, responses.Length - 1);
            if (StepGate != null && request.RequestUri!.AbsolutePath.EndsWith("test.step"))
            {
                await StepGate.WaitAsync(cancellationToken);
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ISO-10303-21;" + new string(' ', 150)) };
            }
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responses[index], Encoding.UTF8, "application/json")
            };
        }
    }
}
