using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Lcsc2Ad.Persistence;

public enum PrivateStorage { Folder, WebDav, GitHub }
public sealed record PrivateLibrarySettings(PrivateStorage Kind, string Address, string User = "", string? ProtectedSecret = null);

// A self-contained file per version. Listing never needs the model bodies or a shared mutable index.
public sealed record PrivateItem
{
    public string Id { get; }
    public string Title { get; }
    public string Package { get; }
    public string Hash { get; }
    public bool Native => Id == "EDA";
    public string Target => Native ? Package : "AD / Cadence";
    public string Version => Hash[..8];
    public string FileName => $"{Id}~{Title}~{Package}~{Hash}.zip";
    private PrivateItem(string id,string title,string package,string hash) =>
        (Id,Title,Package,Hash) = (id,title,package,hash);

    public static PrivateItem Create(string id,string title,string? package,byte[] bytes)
    {
        static string Label(string? value,int limit)
        {
            var clean = Regex.Replace(value ?? "", @"[^\p{L}\p{Nd} ._()+-]", "_").Trim();
            return clean.Length == 0 ? "-" : clean[..Math.Min(limit,clean.Length)].TrimEnd();
        }
        var name=new PrivateItem(id,Label(title,42),Label(package,24),Convert.ToHexString(SHA256.HashData(bytes)));
        return Parse(name.FileName) ?? throw new InvalidDataException("无效的私有库条目。");
    }

    public static PrivateItem? Parse(string name)
    {
        if (name.Length>160 || !Regex.IsMatch(name,
            @"\A(?:C[0-9]{1,18}|EDA)~[\p{L}\p{Nd} ._()+-]{1,42}~[\p{L}\p{Nd} ._()+-]{1,24}~[0-9A-F]{64}\.zip\z")) return null;
        var fields=name[..^4].Split('~');
        return new(fields[0],fields[1],fields[2],fields[3]);
    }

    public void Verify(byte[] bytes)
    {
        if (bytes.Length>PrivateLibraryStore.MaxBytes) throw new InvalidDataException("单个私有库文件包不能大于 48 MB，请分批存入。");
        if (bytes.Length==0 || Convert.ToHexString(SHA256.HashData(bytes)) != Hash)
            throw new InvalidDataException("私有库文件不完整或内容已发生变化，请确认同步完成后重试。");
    }
}

public sealed class PrivateLibraryStore : IDisposable
{
    public const int MaxBytes=48*1024*1024;
    private const string Folder="CRDITO-v1";

    // The picker may point to the sync root or to our package folder on a
    // second computer. Only normalize new choices, never rewrite saved paths.
    public static PrivateLibrarySettings FromFolder(string selected)
    {
        if (!Path.IsPathFullyQualified(selected)) throw new ArgumentException("请选择网盘文件夹。");
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(selected));
        if (Path.GetFileName(root).Equals(Folder, StringComparison.OrdinalIgnoreCase) &&
            Path.GetDirectoryName(root) is { } parent)
            root = parent;
        return new(PrivateStorage.Folder, root);
    }

    private readonly PrivateStorage _kind;
    private readonly string _root;
    private readonly HttpClient? _http;
    private static readonly HttpMethod Find = new("PROPFIND");
    private static readonly HttpMethod Make = new("MKCOL");

    public PrivateLibraryStore(PrivateLibrarySettings setting,string secret = "",HttpMessageHandler? handler = null)
    {
        _kind=setting.Kind;
        var address=setting.Address.Trim();
        if (_kind == PrivateStorage.Folder)
        {
            if (!Path.IsPathFullyQualified(address)) throw new ArgumentException("请选择同步文件夹。");
            _root=Path.GetFullPath(address);
            return;
        }
        if (string.IsNullOrWhiteSpace(secret)) throw new ArgumentException("请填写应用密码或访问令牌。");
        AuthenticationHeaderValue auth;
        if (_kind == PrivateStorage.WebDav)
        {
            if (!Uri.TryCreate(address,UriKind.Absolute,out var url) || url.Scheme!="https" ||
                url.UserInfo!="" || url.Query!="" || url.Fragment!="" || string.IsNullOrWhiteSpace(setting.User) ||
                setting.User.Contains(':')) throw new ArgumentException("请填写 HTTPS WebDAV 目录地址和用户名。");
            _root=url.AbsoluteUri.TrimEnd('/')+"/";
            auth=new("Basic",Convert.ToBase64String(Encoding.UTF8.GetBytes(setting.User+":"+secret)));
        }
        else
        {
            if (_kind!=PrivateStorage.GitHub || !Regex.IsMatch(address,@"\A[A-Za-z0-9-]+/[A-Za-z0-9_.-]+\z") ||
                address.Split('/')[1] is "." or "..") throw new ArgumentException("仓库请填写 账户名/仓库名。");
            _root="https://api.github.com/repos/"+address;
            if (secret.Trim().Any(c=>char.IsControl(c) || char.IsWhiteSpace(c) || !char.IsAscii(c)))
                throw new ArgumentException("请检查 GitHub 访问令牌的格式。");
            auth=new("Bearer",secret.Trim());
        }
        _http=Client(auth, handler);
    }

    private static HttpClient Client(AuthenticationHeaderValue auth,HttpMessageHandler? handler)
    {
        var client=new HttpClient(handler ?? new HttpClientHandler { AllowAutoRedirect=false, UseCookies=false })
            { Timeout=TimeSpan.FromSeconds(75) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CRDITO/1.0");
        client.DefaultRequestHeaders.Authorization=auth;
        return client;
    }

    private sealed record Access(bool Push);
    private sealed record GitHubRepository(string Full_name,bool Private,bool Archived,bool Disabled, Access? Permissions);

    public static async Task<string[]> GitHubRepositoriesAsync(string grant,CancellationToken token,
        HttpMessageHandler? handler=null)
    {
        using var http=Client(new("Bearer",grant),handler);
        http.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        var names=new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // Keep every request on api.github.com, including pagination.
        for (var page=1;;page++)
        {
            using var response=await http.GetAsync(
                $"https://api.github.com/user/repos?visibility=private&sort=full_name&per_page=100&page={page}",token);
            Ensure(response);
            var repos=await response.Content.ReadFromJsonAsync<GitHubRepository[]>(token)
                ?? throw new InvalidDataException("GitHub 未返回仓库列表。");
            foreach(var repo in repos)
                if (repo is { Private:true, Archived:false, Disabled:false, Permissions.Push:true } &&
                    !string.IsNullOrWhiteSpace(repo.Full_name))
                    names.Add(repo.Full_name);
            if (repos.Length<100) break;
        }
        return names.Order(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    public async Task<PrivateItem[]> ListAsync(CancellationToken token)
    {
        IEnumerable<string> names;
        if (_kind==PrivateStorage.Folder)
        {
            var dir=LocalDirectory();
            names=Directory.Exists(dir) ? Directory.EnumerateFiles(dir,"*.zip")
                .Where(f=>new FileInfo(f).LinkTarget==null).Select(f=>Path.GetFileName(f)) : [];
        }
        else if (_kind==PrivateStorage.WebDav)
        {
            using var res=await Send(Find,_root+Folder+"/",token);
            if (res.StatusCode==HttpStatusCode.NotFound)
            {
                using var parent=await Send(Find,_root,token,depth:0);
                await DavNames(parent,token);
                return [];
            }
            names=await DavNames(res,token);
        }
        else
        {
            var branch=await PrivateBranch(token);
            var root=await Tree(branch,token,true);
            var dir=root.FirstOrDefault(x=>x.Type=="tree" && x.Path==Folder);
            if (dir==null) return [];
            names=(await Tree(dir.Sha,token,false)).Where(x=>x.Type=="blob" && x.Mode=="100644").Select(x=>x.Path);
        }
        token.ThrowIfCancellationRequested();
        return names.Select(PrivateItem.Parse).OfType<PrivateItem>().DistinctBy(x=>x.FileName)
            .OrderBy(x=>x.Title,StringComparer.OrdinalIgnoreCase).ThenBy(x=>x.Id).ToArray();
    }

    public async Task<byte[]> ReadAsync(PrivateItem item,CancellationToken token)
    {
        byte[] bytes;
        if (_kind==PrivateStorage.Folder)
        {
            var file=Path.Combine(LocalDirectory(),item.FileName);
            if (new FileInfo(file).LinkTarget!=null) throw new IOException("跳过链接文件。");
            await using var stream=File.OpenRead(file);
            bytes=await Limited(stream,MaxBytes,token);
        }
        else
        {
            if (_kind==PrivateStorage.GitHub) await PrivateBranch(token);
            using var response=await Send(HttpMethod.Get,Url(item),token,raw:true);
            Ensure(response);
            bytes=await Limited(await response.Content.ReadAsStreamAsync(token),MaxBytes,token);
        }
        item.Verify(bytes);
        return bytes;
    }

    public async Task WriteAsync(PrivateItem item,byte[] bytes,CancellationToken token)
    {
        item.Verify(bytes);
        if (_kind==PrivateStorage.Folder)
        {
            var folder=Directory.CreateDirectory(LocalDirectory()).FullName;
            var path=Path.Combine(folder,item.FileName);
            if (!File.Exists(path))
            {
                var stage=Path.Combine(folder,"."+Guid.NewGuid().ToString("N")+".tmp");
                try
                {
                    await File.WriteAllBytesAsync(stage,bytes,token);
                    try { File.Move(stage,path); return; }
                    catch(IOException) when(File.Exists(path)) { }
                }
                finally { File.Delete(stage); }
            }
            await ReadAsync(item,token);
            return;
        }
        if (_kind==PrivateStorage.GitHub)
        {
            await PrivateBranch(token);
            using var result=await Send(HttpMethod.Put,Url(item),token,JsonContent.Create(new
                { message="CRDITO "+item.Id+" "+item.Version, content=Convert.ToBase64String(bytes) }));
            if (result.StatusCode is not (HttpStatusCode.Conflict or HttpStatusCode.UnprocessableEntity))
            { Ensure(result); return; }
        }
        else
        {
            using var dir=await Send(Make,_root+Folder+"/",token);
            if (dir.StatusCode!=HttpStatusCode.MethodNotAllowed) Ensure(dir);
            using var result=await Send(HttpMethod.Put,Url(item),token,new ByteArrayContent(bytes));
            if (result.StatusCode!=HttpStatusCode.PreconditionFailed) { Ensure(result); return; }
        }
        // A parallel write is successful only when the existing object is identical.
        await ReadAsync(item,token);
    }

    private string LocalDirectory()
    {
        if (!Directory.Exists(_root)) throw new DirectoryNotFoundException("同步目录不可用，请检查网络或同步客户端。");
        var dir=Path.Combine(_root,Folder);
        if (File.Exists(dir) || new DirectoryInfo(dir).LinkTarget!=null)
            throw new IOException("私有库子目录被占用或为链接。");
        return dir;
    }
    private string Url(PrivateItem item) =>
        _root+(_kind==PrivateStorage.GitHub ? "/contents/" : "")+Folder+"/"+Uri.EscapeDataString(item.FileName);

    private async Task<HttpResponseMessage> Send(HttpMethod method,string url,CancellationToken token,
        HttpContent? body=null,bool raw=false,int depth=1)
    {
        using var req=new HttpRequestMessage(method,url) { Content=body };
        if (_kind==PrivateStorage.GitHub)
            req.Headers.Accept.ParseAdd(raw ? "application/vnd.github.raw+json" : "application/vnd.github+json");
        else if (method==Find)
        {
            req.Headers.Add("Depth",depth==0 ? "0" : "1");
            req.Content=new StringContent("""<d:propfind xmlns:d="DAV:"><d:prop><d:resourcetype/></d:prop></d:propfind>""",Encoding.UTF8,"application/xml");
        }
        else if (method==HttpMethod.Put)
        {
            req.Headers.IfNoneMatch.Add(EntityTagHeaderValue.Any);
            req.Content!.Headers.ContentType=new("application/zip");
        }
        return await _http!.SendAsync(req,HttpCompletionOption.ResponseHeadersRead,token);
    }

    private static void Ensure(HttpResponseMessage response)
    {
        if (!response.IsSuccessStatusCode)
            throw new IOException($"私有库请求失败 (HTTP {(int)response.StatusCode})，请检查目录、仓库权限和登录信息。");
    }

    private static async Task<string[]> DavNames(HttpResponseMessage response,CancellationToken token)
    {
        Ensure(response);
        XNamespace d="DAV:";
        using var buffer=new MemoryStream(await Limited(await response.Content.ReadAsStreamAsync(token),16*1024*1024,token));
        using var reader=XmlReader.Create(buffer,new XmlReaderSettings { DtdProcessing=DtdProcessing.Prohibit, XmlResolver=null });
        var doc=XDocument.Load(reader);
        if (doc.Root?.Name!=d+"multistatus") throw new InvalidDataException("该地址没有返回 WebDAV 目录。");
        return doc.Root.Elements(d+"response").Select(x=>x.Element(d+"href")?.Value ?? "")
            .Select(x=>Uri.UnescapeDataString(x.Split('/')[^1])).ToArray();
    }
    private sealed record Repository(bool Private,string Default_branch);
    private sealed record Entry(string Path,string Type,string Mode,string Sha);
    private sealed record GitTree(bool Truncated,Entry[] Tree);
    private async Task<string> PrivateBranch(CancellationToken token)
    {
        using var response=await Send(HttpMethod.Get,_root,token);
        Ensure(response);
        var repo=await response.Content.ReadFromJsonAsync<Repository>(token);
        if (repo is not {Private:true} || string.IsNullOrWhiteSpace(repo.Default_branch))
            throw new InvalidOperationException("请使用 GitHub 私有仓库，已阻止访问公开库。");
        return repo.Default_branch;
    }
    private async Task<Entry[]> Tree(string reference,CancellationToken token,bool root)
    {
        using var response=await Send(HttpMethod.Get,_root+"/git/trees/"+Uri.EscapeDataString(reference),token);
        if (root && response.StatusCode==HttpStatusCode.Conflict) return [];
        Ensure(response);
        var data=await response.Content.ReadFromJsonAsync<GitTree>(token);
        if (data is not { Truncated:false, Tree:not null }) throw new InvalidDataException("仓库目录不完整。");
        return data.Tree;
    }

    private static async Task<byte[]> Limited(Stream source,int max,CancellationToken token)
    {
        using var data=new MemoryStream();
        var block=new byte[81920];
        int count;
        while ((count=await source.ReadAsync(block,token))!=0)
        {
            if (data.Length+count>max) throw new InvalidDataException("文件或目录超过大小上限。");
            data.Write(block,0,count);
        }
        return data.ToArray();
    }

    public void Dispose() => _http?.Dispose();
}
