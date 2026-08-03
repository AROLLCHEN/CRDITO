using System.Diagnostics;
using System.Text;
using System.Text.Json;
using Lcsc2Ad.Providers.Models;
using OpenMcdf;
using OriginalCircuit.Altium.Serialization.Readers;

namespace Lcsc2Ad.Provider.Tests;

public sealed class AltiumNativeUnicodeReaderTests
{
    [Fact]
    public void DecodeParameter_ReturnsNativeChineseWithoutChangingCharacters()
    {
        var prefix = Encoding.ASCII.GetBytes("|RECORD=45|MODELTYPE=PCBLIB|%UTF8%MODELNAME=");
        var suffix = Encoding.ASCII.GetBytes("|DATAFILECOUNT=1\0");
        var data = prefix.Concat(Encoding.UTF8.GetBytes("插件,D10xL17mm")).Concat(suffix).ToArray();

        var value = AltiumNativeUnicodeReader.DecodeParameter(data, "MODELNAME");

        Assert.Equal("插件,D10xL17mm", value);
    }

    [Fact]
    public void DecodeParameter_DoesNotTreatHtmlEntityFallbackAsNativeUnicode()
    {
        var data = Encoding.ASCII.GetBytes("|PATTERN=&#25554;&#20214;,D10xL17mm|HEIGHT=0\0");

        Assert.Null(AltiumNativeUnicodeReader.DecodeParameter(data, "PATTERN"));
    }

    [Fact]
    public void ReadFirstComponentParameter_ReadsNativeFieldFromCompoundLibraryStream()
    {
        var path = Path.Combine(Path.GetTempPath(), $"lcsc2ad-unicode-{Guid.NewGuid():N}.SchLib");
        try
        {
            using (var root = RootStorage.Create(path))
            {
                var component = root.CreateStorage("DEVICE");
                using var stream = component.CreateStream("Data");
                var data = Encoding.ASCII.GetBytes("|RECORD=45|%UTF8%MODELNAME=")
                    .Concat(Encoding.UTF8.GetBytes("插件,D10xL17mm"))
                    .Concat(Encoding.ASCII.GetBytes("|MODELTYPE=PCBLIB\0"))
                    .ToArray();
                stream.Write(data);
                root.Flush();
            }

            Assert.Equal(
                "插件,D10xL17mm",
                AltiumNativeUnicodeReader.ReadFirstComponentParameter(path, "Data", "MODELNAME"));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task NpnpUnicodePcbLib_KeepsNativePatternAndLegacyIndexInSync()
    {
        var repository = FindRepositoryRoot();
        var backend = Path.Combine(repository, "external", "npnp", "target", "release", "npnp.exe");
        if (!File.Exists(backend))
        {
            return;
        }

        var directory = Path.Combine(Path.GetTempPath(), $"lcsc2ad-unicode-pcb-{Guid.NewGuid():N}");
        Directory.CreateDirectory(directory);
        try
        {
            var fixturePath = Path.Combine(
                repository,
                "external",
                "npnp",
                "tests",
                "fixtures",
                "easyeda_footprint.json");
            using var fixture = JsonDocument.Parse(await File.ReadAllTextAsync(fixturePath));
            var source = fixture.RootElement.GetProperty("result").GetProperty("dataStr").GetString();
            Assert.False(string.IsNullOrWhiteSpace(source));
            var sourcePath = Path.Combine(directory, "footprint.jsonl");
            await File.WriteAllTextAsync(sourcePath, source, Encoding.UTF8);

            var startInfo = new ProcessStartInfo
            {
                FileName = backend,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            foreach (var argument in new[]
                     {
                         "export-pcblib-source", "--input", sourcePath,
                         "--component-name", "插件,D10xL17mm",
                         "--output", directory, "--force"
                     })
            {
                startInfo.ArgumentList.Add(argument);
            }

            using var process = Process.Start(startInfo);
            Assert.NotNull(process);
            var output = process.StandardOutput.ReadToEndAsync();
            var error = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            Assert.True(process.ExitCode == 0, $"{await error}\n{await output}");

            var pcbLibPath = Assert.Single(Directory.GetFiles(directory, "*.PcbLib"));
            using var input = File.OpenRead(pcbLibPath);
            Assert.Empty(new PcbLibReader().Read(input).Components);
            Assert.Equal(
                "插件,D10xL17mm",
                AltiumNativeUnicodeReader.ReadFirstComponentParameter(pcbLibPath, "Parameters", "PATTERN"));

            var nativeMarker = Encoding.ASCII.GetBytes("|%UTF8%PATTERN=")
                .Concat(Encoding.UTF8.GetBytes("插件,D10xL17mm"))
                .ToArray();
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var legacyName = Encoding.GetEncoding(936).GetBytes("插件,D10xL17mm");
            var foundNativePattern = false;
            var foundNativeLegacyDataHeader = false;
            using (var root = RootStorage.OpenRead(pcbLibPath, StorageModeFlags.None))
            {
                Assert.True(root.TryOpenStorage("插件,D10xL17mm", out var nativeComponentStorage));
                Assert.NotNull(nativeComponentStorage);
                foreach (var entry in root.EnumerateEntries().Where(entry => entry.Type == EntryType.Storage))
                {
                    var storage = root.OpenStorage(entry.Name);
                    if (!storage.TryOpenStream("Parameters", out var parameterStream))
                    {
                        continue;
                    }

                    using (parameterStream)
                    using (var buffer = new MemoryStream())
                    {
                        parameterStream.CopyTo(buffer);
                        var bytes = buffer.ToArray();
                        foundNativePattern |= bytes.AsSpan().IndexOf(nativeMarker) >= 0 &&
                                              bytes.AsSpan().IndexOf("|PATTERN="u8) < 0;
                    }

                    if (storage.TryOpenStream("Data", out var dataStream))
                    {
                        using (dataStream)
                        using (var buffer = new MemoryStream())
                        {
                            dataStream.CopyTo(buffer);
                            foundNativeLegacyDataHeader |= buffer.ToArray().AsSpan().IndexOf(legacyName) >= 0;
                        }
                    }
                }
            }
            Assert.True(foundNativePattern, "PcbLib 参数必须只保存原生 UTF-8 PATTERN。");
            Assert.True(foundNativeLegacyDataHeader, "PcbLib 组件数据头必须与原生中文名称一致。");
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "LCSC2AD.slnx")))
            {
                return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("未找到测试仓库根目录。");
    }
}
