using System.Text;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.Provider.Tests;

public class CadenceSearchPathsTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ProjectFolderRoundTripsWithoutChangingOtherSettings(bool utf8Bom)
    {
        if (!OperatingSystem.IsWindows()) return;
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        var ansi = Encoding.GetEncoding(0);
        var encoding = utf8Bom ? Encoding.UTF8 : ansi;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var dir = root.CreateSubdirectory("测试 工程(原版)+1").CreateSubdirectory("FOOTPRINT").FullName;
            var env = Path.Combine(root.FullName, "env");
            var ini = Path.Combine(root.FullName, "Capture.ini");
            var backup = Path.Combine(root.FullName, "backup");
            File.WriteAllText(ini, "[Allegro Footprints]\r\nDir0=C:\\existing\r\n", ansi);
            File.WriteAllText(env, "# 保留原设置\r\n### User Preferences section\r\n", encoding);
            var oldEnv = File.ReadAllBytes(env);
            var oldIni = File.ReadAllBytes(ini);
            void Configure() => CadenceSearchPaths.Configure(ini, env, dir, backup);
            if (ansi.GetString(ansi.GetBytes(dir)) != dir)
            {
                Assert.Throws<IOException>(Configure);
                Assert.Equal(oldEnv, File.ReadAllBytes(env));
                Assert.Equal(oldIni, File.ReadAllBytes(ini));
                return;
            }
            Configure();
            Configure();
            var text = File.ReadAllText(env, encoding);
            Assert.StartsWith("# 保留原设置\r\n", text);
            foreach (var key in new[] { "psmpath", "padpath" })
                Assert.Contains($"set {key} = ${key} \"{dir.Replace('\\','/')}\"", text);
            Assert.Contains("Dir0=C:\\existing", File.ReadAllText(ini, ansi));
            Assert.Contains("Dir1=" + dir, File.ReadAllText(ini, ansi));
            var saved = Assert.Single(Directory.GetDirectories(backup));
            Assert.Equal(oldEnv, File.ReadAllBytes(Path.Combine(saved, "env")));
            Assert.Equal(oldIni, File.ReadAllBytes(Path.Combine(saved, "Capture.ini")));
        }
        finally { root.Delete(true); }
    }

    [Fact]
    public void DoesNotInsertCommandCharactersIntoEnv()
    {
        if (!OperatingSystem.IsWindows()) return;
        var root = Directory.CreateTempSubdirectory();
        try
        {
            foreach (var name in new[] { "abc;set", "$psmpath", "a#b", "%TEMP%" })
            {
                var dir = root.CreateSubdirectory(name).FullName;
                Assert.Throws<IOException>(() => CadenceSearchPaths.Configure("unused", "unused", dir, root.FullName));
            }
        }
        finally { root.Delete(true); }
    }
}
