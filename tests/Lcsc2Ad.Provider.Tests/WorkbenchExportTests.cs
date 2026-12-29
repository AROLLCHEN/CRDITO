using System.Net;
using Lcsc2Ad.Providers.Models;
namespace Lcsc2Ad.Provider.Tests;

public sealed class WorkbenchExportTests
{
    [Fact]
    public void SymbolWidth_AdjustsOnlyRequestedUnit_WithoutChangingTheVerticalPin()
    {
        const string source = """
            ["PART","U.1",{"BBOX":[-10,-10,10,10]}]
            ["RECT","b",-10,-10,10,10]
            ["PART","U.2",{"BBOX":[-20,-20,20,20]}]
            ["PIN","p1",1,null,-30,10,10,0]
            ["ATTR","a","p1","NAME","EN",false,true,-18,3]
            ["PIN","p2",1,null,30,10,10,180]
            ["PIN","p3",1,null,0,30,10,270]
            ["RECT","b",-20,-20,20,20]
            """;
        var result = SymbolBodyWidth.Apply(source, new Dictionary<int,int>{{2,1}});
        Assert.Contains("[\"RECT\",\"b\",-10,-10,10,10]",result);
        Assert.Contains("[\"RECT\",\"b\",-30,-20,30,20]",result);
        Assert.Contains("null,-40,10,10,0",result);
        Assert.Contains("null,40,10,10,180",result);
        Assert.Contains("null,0,30,10,270",result);
        Assert.Contains("true,-28,3",result);
        Assert.Throws<InvalidDataException>(()=>SymbolBodyWidth.Apply(source,new Dictionary<int,int>{{1,1}}));
        Assert.Throws<InvalidDataException>(()=>SymbolBodyWidth.Apply(source.Replace("-30,10","-42,10"),new Dictionary<int,int>{{2,1}}));
    }

    private sealed class Document(string body) : HttpMessageHandler
    {
        public int Requests;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken)
        {
            Requests++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Theory]
    [InlineData("https://atta.szlcsc.com/file.pdf","<html>error page</html>",1)]
    [InlineData("https://atta.szlcsc.com/file.pdf","%PDF-1.4 truncated",1)]
    [InlineData("https://szlcsc.com.example.org/notallowed","%PDF-1.4 doc %%EOF",0)]
    public async Task InvalidDatasheet_NeverReplacesExistingDocument(string url,string body,int requests)
    {
        using var handler=new Document(body);
        using var http=new HttpClient(handler);
        var dir=Directory.CreateTempSubdirectory("crdito-spec-");
        try
        {
            var destination=Path.Combine(dir.FullName,"part.pdf");
            await File.WriteAllTextAsync(destination,"keep");
            await Assert.ThrowsAsync<InvalidDataException>(()=>DatasheetDownloader.SaveAsync(url,destination,default,http,true));
            Assert.Equal(requests,handler.Requests);
            Assert.Equal("keep",await File.ReadAllTextAsync(destination));
            Assert.Single(dir.GetFiles());
        }
        finally { dir.Delete(true); }
    }
}
