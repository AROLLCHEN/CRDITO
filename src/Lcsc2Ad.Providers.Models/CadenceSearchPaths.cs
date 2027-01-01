using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;

namespace Lcsc2Ad.Providers.Models;

public static class CadenceSearchPaths
{
    private const string Section = "Allegro Footprints";
    [DllImport("kernel32", CharSet = CharSet.Unicode)]
    private static extern uint GetPrivateProfileString(string section, string key, string fallback, StringBuilder value, int size, string path);
    [DllImport("kernel32", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool WritePrivateProfileString(string section, string key, string? value, string path);

    public static void Ensure(string bin, string folder)
    {
        var home = Environment.GetEnvironmentVariable("HOME") ?? throw new IOException("未找到 Cadence HOME。");
        var env = Path.Combine(home, "pcbenv", "env");
        var version = Regex.Match(bin, @"(?i)SPB[_ ](\d+\.\d+)").Groups[1].Value;
        var ini = Path.Combine(home, "cdssetup", "OrCAD_Capture", version + ".0", "Capture.ini");
        if (!File.Exists(env) || !File.Exists(ini))
            throw new IOException($"请先启动并配置本机 Capture 和 Allegro。未找到 {ini} 或 {env}。");
        Configure(ini, env, folder, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LCSC2AD", "capture", "config-backups"),true);
    }

    public static void Configure(string ini, string env, string folder) =>
        Configure(ini, env, folder, Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LCSC2AD", "capture", "config-backups"));

    internal static void Configure(string ini, string env, string folder, string backupRoot, bool prefer = false)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(folder) || !Regex.IsMatch(folder, @"\A[a-zA-Z]:[\\/][\p{L}\p{M}\p{Nd}_ .()\\/+~（）【】-]+\z"))
            throw new IOException("请选择本机封装目录，避免使用引号、分号、$ 等命令字符。");
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var ansi = Encoding.GetEncoding(Encoding.GetEncoding(0).CodePage,
            EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback);
        // Legacy Capture.ini and Allegro env use the Windows system code page (e.g.
        // CP936). Reject lossy conversions before updating either search path.
        try
        {
            if (ansi.GetString(ansi.GetBytes(folder)) != folder) throw new EncoderFallbackException();
        }
        catch (EncoderFallbackException ex)
        {
            throw new IOException($"当前 Windows 代码页 {ansi.CodePage} 无法完整表示此封装目录，请更换目录或系统区域设置。", ex);
        }
        var paths = new Dictionary<int,string>();
        var buffer = new StringBuilder(4096);
        for (int i = 0; i < 256; i++)
            if (GetPrivateProfileString(Section, "Dir"+i, "", buffer, buffer.Capacity, ini) > 0)
                paths[i] = Path.TrimEndingDirectorySeparator(buffer.ToString().Replace('/','\\'));
        var addIni = !paths.Values.Contains(folder, StringComparer.OrdinalIgnoreCase);
        var next = Enumerable.Range(0,256).FirstOrDefault(i => !paths.ContainsKey(i), -1);
        if (addIni && next < 0) throw new IOException("Capture 封装搜索目录已满。");
        var original = File.ReadAllBytes(env);
        // Latin1 is only a one-to-one byte view. Encode the new path first and
        // splice those bytes without re-encoding any existing Cadence settings.
        if (original.AsSpan().StartsWith(Encoding.Unicode.Preamble) || original.AsSpan().StartsWith(Encoding.BigEndianUnicode.Preamble))
            throw new IOException("Allegro env 为 UTF-16 格式，未更改文件。");
        var encoding = original.AsSpan().StartsWith(Encoding.UTF8.Preamble) ? Encoding.UTF8 : ansi;
        var text = Encoding.Latin1.GetString(original);
        var pos = text.IndexOf("### User Preferences section", StringComparison.Ordinal);
        if (pos < 0) pos = text.Length;
        var path = folder.Replace('\\','/');
        if (path.Contains(' ')) path = "\"" + path + "\"";
        path = Encoding.Latin1.GetString(encoding.GetBytes(path));
        if (prefer)
        {
            Prefer(ini,env,folder,backupRoot,paths,next,original,text,path);
            return;
        }
        var additions = new[] { "psmpath", "padpath" }
            .Where(key => !Regex.IsMatch(text, @"(?im)^\s*set\s+" + key + @"\s*=.*[ \t]" + Regex.Escape(path) + @"(?=\s|$)"))
            .Select(key => $"set {key} = ${key} {path}").ToArray();
        if (!addIni && additions.Length == 0) return;
        var backup = Directory.CreateDirectory(Path.Combine(backupRoot, Guid.NewGuid().ToString("N"))).FullName;
        File.Copy(ini, Path.Combine(backup, "Capture.ini"));
        File.Copy(env, Path.Combine(backup, "env"));
        var stage = env + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            if (additions.Length != 0)
            {
                var updated = text.Insert(pos, "\r\n# CRDITO Capture placement\r\n" + string.Join("\r\n",additions) + "\r\n");
                File.WriteAllBytes(stage, Encoding.Latin1.GetBytes(updated));
                if (!original.SequenceEqual(File.ReadAllBytes(env))) throw new IOException("Allegro env 已更改，请重试。");
                File.Move(stage,env,true);
            }
            if (addIni && (!WritePrivateProfileString(Section,"Dir"+next,folder,ini) ||
                GetPrivateProfileString(Section,"Dir"+next,"",buffer,buffer.Capacity,ini)==0 || buffer.ToString()!=folder))
                throw new IOException($"Capture 搜索路径更新失败；备份：{backup}");
        }
        finally { File.Delete(stage); }
    }

    // Preserve user directories. Only the current project's entry goes first.
    private static void Prefer(string ini,string env,string folder,string backups,Dictionary<int,string> paths,
        int next,byte[] original,string text,string path)
    {
        const string start = "# CRDITO active library";
        const string end = "# End CRDITO active library";
        var old=Regex.Replace(text,"(?ms)^"+start+@"\r?\n.*?^"+end+@"\r?\n?", "");
        var offset=old.IndexOf("### User Preferences section",StringComparison.Ordinal);
        if(offset<0) offset=old.Length;
        var prefix=offset>0 && old[offset-1]!='\n'?"\r\n":"";
        var updated=old.Insert(offset,prefix+start+"\r\nset psmpath = "+path+" $psmpath\r\nset padpath = "+path+" $padpath\r\n"+end+"\r\n");
        var move=!string.Equals(paths.GetValueOrDefault(0),folder,StringComparison.OrdinalIgnoreCase);
        if(!move && updated==text) return;
        var backup=Directory.CreateDirectory(Path.Combine(backups,Guid.NewGuid().ToString("N"))).FullName;
        using(var from=File.Open(ini,FileMode.Open,FileAccess.Read,FileShare.ReadWrite))
        using(var to=File.Create(Path.Combine(backup,"Capture.ini"))) from.CopyTo(to);
        File.WriteAllBytes(Path.Combine(backup,"env"),original);
        var stage=env+"."+Guid.NewGuid().ToString("N")+".tmp";
        var displaced=paths.Where(kv=>string.Equals(kv.Value,folder,StringComparison.OrdinalIgnoreCase))
            .Select(kv=>kv.Key).DefaultIfEmpty(next).First();
        void Set(int key,string? value)
        {
            var buffer=new StringBuilder(4096);
            if (!WritePrivateProfileString(Section,"Dir"+key,value,ini))
                throw new IOException("无法更新 Capture 封装路径，备份位于 "+backup);
            GetPrivateProfileString(Section,"Dir"+key,"",buffer,buffer.Capacity,ini);
            if (buffer.ToString()!=(value??"")) throw new IOException("Capture 封装路径回读失败，备份位于 "+backup);
        }
        try
        {
            if (updated!=text) File.WriteAllBytes(stage,Encoding.Latin1.GetBytes(updated));
            if (move)
            {
                if (paths.TryGetValue(0,out var prior)) Set(displaced,prior);
                Set(0,folder);
            }
            if (updated!=text)
            {
                if(!original.SequenceEqual(File.ReadAllBytes(env))) throw new IOException("Allegro env 已变化，未覆盖。");
                File.Move(stage,env,true);
            }
        }
        catch
        {
            if(move)
            {
                Set(0,paths.GetValueOrDefault(0));
                if(displaced>0 && paths.ContainsKey(0)) Set(displaced,paths.GetValueOrDefault(displaced));
            }
            throw;
        }
        finally {File.Delete(stage);}
    }
}
