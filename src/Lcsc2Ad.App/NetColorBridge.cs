using System.Diagnostics;
using System.IO;
using System.Text;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Ipc;

namespace Lcsc2Ad.App;

internal static class NetColorBridge
{
    private static readonly string DirectoryPath=Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"LCSC2AD","NetColors");

    private static string FileName(NetScope scope) => scope==NetScope.Board ? "netColors.il" : "netColors.tcl";
    private const string SkillPath = "strcat(getShellEnvVar(\"LOCALAPPDATA\") \"/LCSC2AD/NetColors/netColors.il\")";

    // Use the vendor command line to load a fixed resource. The request files
    // never contain executable Tcl/SKILL or interpolated user net names.
    public static string Prepare(NetScope scope)
    {
        Directory.CreateDirectory(DirectoryPath);
        var name=FileName(scope);
        var path=Path.Combine(DirectoryPath,name);
        using var script=typeof(NetColorBridge).Assembly.GetManifestResourceStream("CRDITO."+name)
            ?? throw new IOException("缺少网络配色脚本。");
        using var reader=new StreamReader(script);
        var source=reader.ReadToEnd();
        if(!File.Exists(path) || File.ReadAllText(path)!=source)
        {
            if(File.Exists(path) && File.ReadLines(path).FirstOrDefault()?.Contains("CRDITO net colors")!=true)
                throw new IOException("已存在非 CRDITO 的同名脚本：" + path);
            var stage=path+"."+Guid.NewGuid().ToString("N")+".tmp";
            try
            {
                File.WriteAllText(stage,source,new UTF8Encoding(false));
                File.Move(stage,path,true);
            }
            finally { File.Delete(stage); }
        }
        return scope==NetScope.Board ? $"skill load({SkillPath})"
            : "source [file join $::env(LOCALAPPDATA) LCSC2AD NetColors netColors.tcl]";
    }

    public static void Register(NetScope scope)
    {
        Prepare(scope);
        if(scope==NetScope.Board)
        {
            var home=Environment.GetEnvironmentVariable("HOME");
            if(string.IsNullOrEmpty(home) || !Path.IsPathFullyQualified(home) || !Directory.Exists(Path.Combine(home,"pcbenv")))
                throw new IOException("没找到 Cadence 的 HOME/pcbenv，请改用单次连接命令。");
            var path=Path.Combine(home,"pcbenv","allegro.ilinit");
            var line=$"when(isFile({SkillPath}) load({SkillPath})) ; CRDITO net colors";
            if (File.Exists(path))
            {
                var bytes=File.ReadAllBytes(path);
                if (bytes.Contains((byte)0)) throw new IOException("启动文件不是兼容的文本格式。请使用单次连接命令。");
                if (Encoding.Latin1.GetString(bytes).Split('\n').Any(s=>s.Trim()==line)) return;
                File.Copy(path,path+".crdito-"+Guid.NewGuid().ToString("N")+".bak");
            }
            File.AppendAllText(path,"\r\n"+line+"\r\n",Encoding.ASCII);
        }
        else
        {
            using var app=CaptureInstance();
            var path=Path.GetFullPath(Path.Combine(Path.GetDirectoryName(app.MainModule!.FileName)!,
                "..","capture","tclscripts","capAutoLoad","crditoNetColors.tcl"));
            const string loader="# CRDITO net colors loader\r\nif {[info exists ::env(LOCALAPPDATA)]} {\r\n    catch {source [file join $::env(LOCALAPPDATA) LCSC2AD NetColors netColors.tcl]}\r\n}\r\n";
            if (File.Exists(path))
            {
                if(File.ReadAllText(path)==loader)return;
                throw new IOException("已有其他同名脚本，未覆盖。请用单次连接命令。");
            }
            File.WriteAllText(path,loader,Encoding.ASCII);
        }
    }

    private static Process CaptureInstance()
    {
        const string name="Capture";
        var apps=Process.GetProcessesByName(name);
        if(apps.Length==1)return apps[0];
        foreach(var app in apps) app.Dispose();
        throw new InvalidOperationException(apps.Length==0
            ? $"请先打开 {name} 和目标图纸。"
            : $"检测到多个 {name} 实例。请只保留目标实例，避免改错图纸。");
    }

    private static Encoding BoardEncoding()
    {
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        return Encoding.GetEncoding(0);
    }

    // Ignore background symbol compilers (-nograph), which are also named allegro.exe.
    public static (AllegroBoard[] Boards, int Editors) Discover()
    {
        var boards = new List<AllegroBoard>();
        int visible = 0;
        var encoding = BoardEncoding();
        foreach (var process in Process.GetProcessesByName("allegro"))
        {
            using (process)
            {
                try
                {
                    if (process.MainWindowHandle == IntPtr.Zero) continue;
                    visible++;
                    if (AllegroBoard.Read(DirectoryPath, process.Id, process.StartTime.ToUniversalTime().Ticks, encoding) is { } board)
                        boards.Add(board);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
                {
                    // An editor may exit between enumeration and its announcement.
                }
            }
        }
        return (boards.OrderBy(board => board.DisplayName, StringComparer.OrdinalIgnoreCase).ToArray(), visible);
    }

    public static async Task<NetSnapshot> ExchangeAsync(NetScope scope, NetSnapshot? previous,
        IReadOnlyDictionary<int,int>? changes, CancellationToken token, NetColorTarget target = NetColorTarget.Selected,
        AllegroBoard? board = null)
    {
        Directory.CreateDirectory(DirectoryPath);
        if (scope == NetScope.Board)
        {
            if (board == null || previous != null && previous.Board != board || !Discover().Boards.Contains(board))
                throw new InvalidOperationException("目标 PCB 已关闭或已切换，请重新选择板图。");
            var result = await SendAsync(Path.Combine(DirectoryPath, board.Channel), scope, previous, changes, token, target);
            return result.Bind(board);
        }

        using var editor = CaptureInstance();
        return await SendAsync(Path.Combine(DirectoryPath,"capture"),scope,previous,changes,token,target).ConfigureAwait(false);
    }

    internal static async Task<NetSnapshot> SendAsync(string stem,NetScope scope,NetSnapshot? previous,
        IReadOnlyDictionary<int,int>? changes,CancellationToken token, NetColorTarget target = NetColorTarget.Selected)
    {
        var request=stem+".req";
        var reply=stem+".reply";
        var stage=stem+".tmp";
        var id=Guid.NewGuid();
        var payload=NetSnapshot.Request(scope,id,previous,changes,target);
        using var gate=new FileStream(stem+".lock",FileMode.OpenOrCreate,FileAccess.Write,FileShare.None,1,FileOptions.DeleteOnClose);
        if(File.Exists(request) && DateTime.UtcNow-File.GetLastWriteTimeUtc(request)<TimeSpan.FromSeconds(10))
            throw new IOException("上一个配色操作仍在处理中，请稍后再试。");
        var encoding=scope==NetScope.Board ? BoardEncoding() : Encoding.UTF8;
        var sent=false;
        try
        {
            File.Delete(reply);
            await File.WriteAllTextAsync(stage,payload,Encoding.ASCII,token).ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
            File.Move(stage,request,true);
            sent=true;
            var sw=Stopwatch.StartNew();
            while(sw.Elapsed<TimeSpan.FromSeconds(18))
            {
                await Task.Delay(60,token).ConfigureAwait(false);
                if(File.Exists(request) && sw.Elapsed>TimeSpan.FromSeconds(3) && previous==null &&
                    !File.Exists(reply)) break;
                if(!File.Exists(reply))continue;
                string result;
                try { result=await File.ReadAllTextAsync(reply,encoding,token).ConfigureAwait(false); }
                catch(IOException){continue;}
                if(!result.StartsWith(id.ToString("N"),StringComparison.Ordinal) ||
                   !result.TrimEnd('\n','\r').EndsWith("\nEND",StringComparison.Ordinal))continue;
                File.Delete(reply);
                var snapshot=NetSnapshot.Parse(scope,id,result);
                if(previous!=null) snapshot.Verify(previous,changes!,target);
                return snapshot;
            }
            throw new TimeoutException(previous==null
                ? "未收到编辑器响应。请先连接脚本，并结束当前的交互命令。"
                : "未确认配色结果。请重新读取图纸，不要重复提交。");
        }
        finally
        {
            File.Delete(stage);
            if(sent && File.Exists(request)) File.Delete(request);
        }
    }
}
