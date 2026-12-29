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
    private static extern bool WritePrivateProfileString(string section, string key, string value, string path);

    public static void Ensure(string bin, string folder)
    {
        var home = Environment.GetEnvironmentVariable("HOME") ?? throw new IOException("未找到 Cadence HOME。");
        var env = Path.Combine(home, "pcbenv", "env");
        var version = Regex.Match(bin, @"(?i)SPB[_ ](\d+\.\d+)").Groups[1].Value;
        var ini = Path.Combine(home, "cdssetup", "OrCAD_Capture", version + ".0", "Capture.ini");
        if (!File.Exists(env) || !File.Exists(ini))
            throw new IOException($"请先启动并配置本机 Capture 和 Allegro。未找到 {ini} 或 {env}。");
        Configure(ini, env, folder);
    }

    public static void Configure(string ini, string env, string folder)
    {
        folder = Path.TrimEndingDirectorySeparator(Path.GetFullPath(folder));
        if (!Directory.Exists(folder) || !Regex.IsMatch(folder, @"^[a-zA-Z]:[\\/][a-zA-Z0-9_ .()\\/+~-]+$"))
            throw new IOException("请为 Allegro 选择本机英文封装目录。");
        var paths = new Dictionary<int,string>();
        var buffer = new StringBuilder(4096);
        for (int i = 0; i < 256; i++)
            if (GetPrivateProfileString(Section, "Dir"+i, "", buffer, buffer.Capacity, ini) > 0)
                paths[i] = Path.TrimEndingDirectorySeparator(buffer.ToString().Replace('/','\\'));
        var addIni = !paths.Values.Contains(folder, StringComparer.OrdinalIgnoreCase);
        var next = Enumerable.Range(0,256).First(i => !paths.ContainsKey(i));
        var original = File.ReadAllBytes(env);
        // Latin1 is a byte-preserving view; only ASCII lines are inserted.
        var text = Encoding.Latin1.GetString(original);
        var pos = text.IndexOf("### User Preferences section", StringComparison.Ordinal);
        if (pos < 0) pos = text.Length;
        var path = folder.Replace('\\','/');
        if (path.Contains(' ')) path = "\"" + path + "\"";
        var additions = new[] { "psmpath", "padpath" }
            .Where(key => !Regex.IsMatch(text, @"(?im)^\s*set\s+" + key + @"\s*=.*[ \t]" + Regex.Escape(path) + @"(?=\s|$)"))
            .Select(key => $"set {key} = ${key} {path}").ToArray();
        if (!addIni && additions.Length == 0) return;
        var backup = Directory.CreateDirectory(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LCSC2AD", "capture",
            "config-backups", Guid.NewGuid().ToString("N"))).FullName;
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
}
