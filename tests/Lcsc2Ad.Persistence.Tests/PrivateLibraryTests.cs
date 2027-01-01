using System.IO.Compression;
using System.Net;
using System.Text;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Persistence.Tests;

public sealed class PrivateLibraryTests : IDisposable
{
    private readonly DirectoryInfo _root=Directory.CreateTempSubdirectory("crdito-private-test-");
    private static readonly CancellationToken Token=CancellationToken.None;

    [Fact]
    public async Task FolderPickerAcceptsEitherTheSyncRootOrItsPackageFolder()
    {
        var root = _root.CreateSubdirectory("个人网盘").FullName;
        var setting = PrivateLibraryStore.FromFolder(root + Path.DirectorySeparatorChar);
        Assert.Equal(new PrivateLibrarySettings(PrivateStorage.Folder, root), setting);
        using var store = new PrivateLibraryStore(setting);
        Assert.Empty(await store.ListAsync(Token));
        Assert.Empty(Directory.EnumerateFileSystemEntries(root));
        byte[] data = [3, 2, 1];
        var part = PrivateItem.Create("C3560", "R0603", "0603", data);
        await store.WriteAsync(part, data, Token);
        var package = Path.Combine(root, "CRDITO-v1");
        var other = PrivateLibraryStore.FromFolder(package);
        Assert.Equal(setting, other);
        using var reopened = new PrivateLibraryStore(other);
        Assert.Equal(part.FileName, Assert.Single(await reopened.ListAsync(Token)).FileName);
        Assert.Equal(data, await reopened.ReadAsync(part, Token));
        Assert.Empty(Directory.EnumerateDirectories(package));
        Assert.Throws<ArgumentException>(() => PrivateLibraryStore.FromFolder("relative"));
    }

    [Theory]
    [InlineData("OLB","LCSC Part","C116589")]
    [InlineData("SchLib","Supplier Part","C116589")]
    [InlineData("PcbLib","Supplier Part",null)]
    [InlineData("OLB","Part Value",null)]
    public void NativeLibraryLookupOnlyLinksAnExplicitUnambiguousSymbolId(string kind,string field,string? expected)
    {
        var item=new LibraryItem("test","model_C116589",kind,"C116589",new() { [field]="C116589" },[]);
        Assert.Equal(expected,item.CommonPartId());
        if(expected==null) return;
        item.Properties["立创编号"]="C111";
        Assert.Null(item.CommonPartId());
    }

    [Fact]
    public async Task EmptyWebDavChecksParentWithoutUploading()
    {
        var paths=new List<string>();
        var handler=new Fake(req=>
        {
            Assert.Equal("PROPFIND",req.Method.Method);
            paths.Add(req.RequestUri!.AbsolutePath);
            return Task.FromResult(paths.Count==1 ? Text("",HttpStatusCode.NotFound) :
                Text("<multistatus xmlns='DAV:'><response><href>/vault/</href></response></multistatus>",HttpStatusCode.MultiStatus));
        });
        using var store=new PrivateLibraryStore(new(PrivateStorage.WebDav,"https://test/vault","user"),"secret",handler);
        Assert.Empty(await store.ListAsync(Token));
        Assert.Equal(["/vault/CRDITO-v1/","/vault/"],paths);
    }

    [Fact]
    public async Task FolderRoundTripIsPortableVersionedAndOffline()
    {
        using var store=new PrivateLibraryStore(new(PrivateStorage.Folder,_root.FullName));
        Assert.Empty(await store.ListAsync(Token));
        var cache=_root.CreateSubdirectory("offline1").FullName;
        using var source=new JlcEdaOnlineProvider(cache);
        const string id="C3560";
        var folder=Directory.CreateDirectory(Path.Combine(cache,id)).FullName;
        var step=Path.Combine(folder,id+"-model.step");
        File.WriteAllText(step,"STEP data");
        File.WriteAllText(Path.Combine(folder,id+".symbol.easyeda-pro.jsonl"),"symbol");
        File.WriteAllText(Path.Combine(folder,id+".footprint.easyeda-pro.jsonl"),"footprint");
        var part=MockComponentFactory.Create0603Resistor() with
        {
            SourcePartId=id,Source=JlcEdaOnlineProvider.SourceName,PreviewScene=new(),
            ModelVersion=JlcEdaOnlineProvider.FullModelVersion,ThreeDModel=new(Path.GetFileName(step),"model",step)
        };
        var original=await source.SnapshotAsync(part);
        var bytes=await PortableLibrary.PackAsync(source,original,Token);
        Assert.Equal(bytes,await PortableLibrary.PackAsync(source,original,Token));
        using(var zip=new ZipArchive(new MemoryStream(bytes)))
        {
            Assert.Equal(4,zip.Entries.Count);
            using var stream=new StreamReader(zip.GetEntry("component.json")!.Open());
            Assert.DoesNotContain("offline1",stream.ReadToEnd());
        }
        var item=PrivateItem.Create(id,"电阻 10K","R/0603",bytes);
        await store.WriteAsync(item,bytes,Token);
        await store.WriteAsync(item,bytes,Token);
        Assert.Equal(item,Assert.Single(await store.ListAsync(Token)));
        var second=_root.CreateSubdirectory("offline2").FullName;
        using var dest=new JlcEdaOnlineProvider(second);
        var restored=await PortableLibrary.UnpackAsync(await store.ReadAsync(item,Token),id,dest.ManagedRoot,Token);
        Assert.Equal(original.LibraryRevision,restored.LibraryRevision);
        Assert.True(dest.HasLocalFiles(restored));
        Assert.Equal("STEP data",File.ReadAllText(restored.ThreeDModel!.LocalPath!));
        Assert.StartsWith(second,restored.ThreeDModel.LocalPath);
        Assert.True(dest.TryRestoreCachedBundle(restored));
        var db=new SqliteComponentCache(new AppDataPaths(second));
        await db.InitializeAsync();
        await db.CommitVersionAsync(restored);
        Assert.Equal(original.LibraryRevision,(await db.GetAsync(part.Source,id))!.Component.LibraryRevision);
        await Assert.ThrowsAsync<InvalidDataException>(()=>PortableLibrary.UnpackAsync(bytes,"C1",dest.ManagedRoot,Token));
        var changed=await PortableLibrary.PackAsync(source,part with { Manufacturer="two" },Token);
        await store.WriteAsync(PrivateItem.Create(id,item.Title,item.Package,changed),changed,Token);
        Assert.Equal(2,(await store.ListAsync(Token)).Length);
        File.WriteAllText(Path.Combine(_root.FullName,"CRDITO-v1",item.FileName),"partial");
        await Assert.ThrowsAsync<InvalidDataException>(()=>store.ReadAsync(item,Token));
        await Assert.ThrowsAsync<InvalidDataException>(()=>store.WriteAsync(item,bytes,Token));
    }

    [Fact]
    public async Task NativeFilesStayTogetherWithoutOverwritingLocalChanges()
    {
        var files=new[]{"test.SchLib","test.PcbLib","板.olb","board.dra","board.pad"}.Select(n=>Path.Combine(_root.FullName,n)).ToArray();
        foreach(var f in files) File.WriteAllText(f,Path.GetFileName(f));
        var blob=await PortableLibrary.PackFilesAsync(files,Token);
        var dest=Path.Combine(_root.FullName,"local");
        var result=await PortableLibrary.UnpackFilesAsync(blob,dest,Token);
        Assert.Equal(files.Length,result.Length);
        Assert.All(result,f=>Assert.Equal(Path.GetFileName(f),File.ReadAllText(f)));
        Assert.Equal(result,await PortableLibrary.UnpackFilesAsync(blob,dest,Token));
        File.WriteAllText(result[0],"changed");
        await Assert.ThrowsAsync<IOException>(()=>PortableLibrary.UnpackFilesAsync(blob,dest,Token));
        Assert.Equal("changed",File.ReadAllText(result[0]));
    }

    [Theory]
    [InlineData("../bad.olb")]
    [InlineData("COM1.olb")]
    [InlineData("C:\\bad.olb")]
    [InlineData("nested/a.SchLib")]
    [InlineData("run.exe")]
    public async Task RejectsUnexpectedRemoteNames(string name)
    {
        using var ms=new MemoryStream();
        using(var zip=new ZipArchive(ms,ZipArchiveMode.Create,true)) zip.CreateEntry(name);
        Assert.Null(PrivateItem.Parse(name));
        await Assert.ThrowsAsync<InvalidDataException>(()=>PortableLibrary.UnpackFilesAsync(ms.ToArray(),_root.FullName,Token));
    }

    private sealed class Fake(Func<HttpRequestMessage,Task<HttpResponseMessage>> response): HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken cancellationToken) => response(request);
    }
    private static HttpResponseMessage Text(string text,HttpStatusCode status=HttpStatusCode.OK) =>
        new(status) { Content=new StringContent(text,Encoding.UTF8,"application/json") };

    [Fact]
    public async Task BrowserLoginOffersOnlyPrivateWritableActiveRepositoriesAcrossPages()
    {
        var calls=0;
        var handler=new Fake(request=>
        {
            Assert.Equal(HttpMethod.Get,request.Method);
            Assert.Equal("api.github.com",request.RequestUri!.Host);
            Assert.Equal("/user/repos",request.RequestUri.AbsolutePath);
            Assert.Contains("visibility=private",request.RequestUri.Query);
            Assert.Equal("Bearer example",request.Headers.Authorization!.ToString());
            Assert.EndsWith("page="+(++calls),request.RequestUri.Query);
            var available="""{"full_name":"example/alpha","private":true,"permissions":{"push":true}}""";
            return Task.FromResult(Text(calls==1 ? "["+string.Join(",",Enumerable.Repeat(available,100))+"]" :
                """
                [{"full_name":"example/alpha","private":true,"permissions":{"push":true}},
                 {"full_name":"example/parts","private":true,"permissions":{"push":true}},
                 {"full_name":"example/public","private":false,"permissions":{"push":true}},
                 {"full_name":"example/archived","private":true,"archived":true,"permissions":{"push":true}},
                 {"full_name":"example/disabled","private":true,"disabled":true,"permissions":{"push":true}},
                 {"full_name":"example/read","private":true,"permissions":{"push":false}},
                 {"full_name":"example/unknown","private":true}]
                """));
        });
        Assert.Equal(["example/alpha","example/parts"],await PrivateLibraryStore.GitHubRepositoriesAsync("example",Token,handler));
        Assert.Equal(2,calls);
    }

    [Fact]
    public async Task BrowserLoginDoesNotFollowRedirectOrExposeGrantOnFailure()
    {
        var calls=0;
        var handler=new Fake(request=>
        {
            calls++;
            var redirect=Text("sensitive",HttpStatusCode.Redirect);
            redirect.Headers.Location=new Uri("https://another.example.invalid");
            return Task.FromResult(redirect);
        });
        var error=await Assert.ThrowsAsync<IOException>(()=>PrivateLibraryStore.GitHubRepositoriesAsync("sensitive",Token,handler));
        Assert.DoesNotContain("sensitive",error.Message);
        Assert.Equal(1,calls);
    }

    [Fact]
    public async Task WebDavUsesDepthOneEscapedUrlsAndConditionalWrites()
    {
        var data="component"u8.ToArray();
        var item=PrivateItem.Create("C1","芯片 + A","QFN",data);
        var calls=new List<string>();
        var handler=new Fake(async req=>
        {
            calls.Add(req.Method.Method);
            Assert.Equal("Basic",req.Headers.Authorization!.Scheme);
            Assert.Equal("test",req.RequestUri!.Host);
            if (req.Method.Method=="PROPFIND")
            {
                Assert.Equal("1",Assert.Single(req.Headers.GetValues("Depth")));
                return Text($"<d:multistatus xmlns:d='DAV:'><d:response><d:href>/dav/CRDITO-v1/{Uri.EscapeDataString(item.FileName)}</d:href></d:response></d:multistatus>",HttpStatusCode.MultiStatus);
            }
            if (req.Method.Method=="MKCOL") return Text("",HttpStatusCode.MethodNotAllowed);
            Assert.EndsWith(Uri.EscapeDataString(item.FileName),req.RequestUri.AbsoluteUri);
            if (req.Method.Method=="PUT")
            {
                Assert.Equal("*",req.Headers.IfNoneMatch.ToString());
                Assert.Equal(data,await req.Content!.ReadAsByteArrayAsync());
                return Text("",HttpStatusCode.PreconditionFailed);
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content=new ByteArrayContent(data) };
        });
        using var store=new PrivateLibraryStore(new(PrivateStorage.WebDav,"https://test/dav/","user"),"secret",handler);
        Assert.Equal(item,Assert.Single(await store.ListAsync(Token)));
        await store.WriteAsync(item,data,Token);
        Assert.Equal(["PROPFIND","MKCOL","PUT","GET"],calls);
        Assert.Throws<ArgumentException>(()=>new PrivateLibraryStore(new(PrivateStorage.WebDav,"http://test","user"),"secret"));
    }

    [Fact]
    public async Task GithubRequiresPrivateRepositoryForEveryOperationAndReadsTree()
    {
        var data="part"u8.ToArray();
        var item=PrivateItem.Create("C3","test","QFN",data);
        bool open=false;
        int writes=0;
        var handler=new Fake(async req=>
        {
            Assert.Equal("api.github.com",req.RequestUri!.Host);
            Assert.Equal("Bearer",req.Headers.Authorization!.Scheme);
            var path=req.RequestUri.AbsolutePath;
            if(path=="/repos/my/repo") return Text(open ? """{"private":false,"default_branch":"main"}""" : """{"private":true,"default_branch":"dev"}""");
            if(path.EndsWith("/trees/dev",StringComparison.Ordinal))
                return Text("""{"tree":[{"type":"tree","mode":"040000","sha":"abc","path":"CRDITO-v1"}],"truncated":false}""");
            if(path.EndsWith("/trees/abc",StringComparison.Ordinal))
                return Text($$"""{"tree":[{"type":"blob","mode":"100644","sha":"123","path":"{{item.FileName}}"}],"truncated":false}""");
            Assert.EndsWith("/contents/CRDITO-v1/"+item.FileName,path);
            if(req.Method==HttpMethod.Put)
            {
                var payload=await req.Content!.ReadAsStringAsync();
                Assert.Contains(Convert.ToBase64String(data),payload);
                Assert.DoesNotContain("secret",payload);
                writes++;
                return Text("{}",HttpStatusCode.Created);
            }
            Assert.Equal("application/vnd.github.raw+json",req.Headers.Accept.ToString());
            return new HttpResponseMessage(HttpStatusCode.OK) { Content=new ByteArrayContent(data) };
        });
        using var store=new PrivateLibraryStore(new(PrivateStorage.GitHub,"my/repo"),"secret",handler);
        Assert.Equal(item,Assert.Single(await store.ListAsync(Token)));
        await store.WriteAsync(item,data,Token);
        Assert.Equal(data,await store.ReadAsync(item,Token));
        open=true;
        await Assert.ThrowsAsync<InvalidOperationException>(()=>store.WriteAsync(item,data,Token));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>store.ListAsync(Token));
        await Assert.ThrowsAsync<InvalidOperationException>(()=>store.ReadAsync(item,Token));
        Assert.Equal(1,writes);
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        _root.Delete(true);
    }
}
