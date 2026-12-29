using System.Xml.Linq;
using Lcsc2Ad.Ipc;

namespace Lcsc2Ad.Ipc.Tests;

public sealed class AltiumExtensionInstallerTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "lcsc2ad-extension-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Install_IsIdempotentAndPreservesOtherExtensions()
    {
        var source = CreateSource();
        var registry = CreateRegistry();

        var first = AltiumExtensionInstaller.Install(source, _root);
        var second = AltiumExtensionInstaller.Install(source, _root);

        Assert.Equal(1, first.RegistryCount);
        Assert.Equal(1, first.UpdatedRegistryCount);
        Assert.Equal(first.ExtensionDirectories, second.ExtensionDirectories);
        var document = XDocument.Load(registry);
        var items = document.Root!.Elements("Item").ToArray();
        Assert.Equal(2, items.Length);
        Assert.Single(items, item =>
            string.Equals(
                (string?)item.Attribute("Guid"),
                AltiumExtensionInstaller.ExtensionGuid,
                StringComparison.OrdinalIgnoreCase));
        Assert.Single(items, item => (string?)item.Attribute("Guid") == "OTHER");
        var installed = items.Single(item =>
            (string?)item.Attribute("Guid") == AltiumExtensionInstaller.ExtensionGuid);
        var extensionPath = installed.Element("Path")!.Value;
        Assert.StartsWith(Path.GetDirectoryName(registry)!, extensionPath, StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith("LCSC2ADPlacement.dll", Path.Combine(extensionPath, "LCSC2ADPlacement.dll"), StringComparison.Ordinal);
        Assert.True(File.Exists(Path.Combine(extensionPath, "LCSC2ADPlacement.dll")));
        Assert.Equal("1.0.15.0", (string?)installed.Element("Version"));
        Assert.Equal("1.0.16.17", (string?)installed.Element("PlatformVersions")!.Element("DXP")!.Attribute("BuildNumber"));
        Assert.True(File.Exists(registry + ".lcsc2ad.bak"));
    }

    [Fact]
    public void Install_DoesNotRewriteMatchingPayloadFiles()
    {
        var source = CreateSource();
        AltiumExtensionInstaller.Install(source, _root);

        var registry = CreateRegistry();
        var first = AltiumExtensionInstaller.Install(source, _root);
        var payload = Path.Combine(first.ExtensionDirectories.Single(), "LCSC2ADPlacement.dll");
        File.SetAttributes(payload, File.GetAttributes(payload) | FileAttributes.ReadOnly);

        var second = AltiumExtensionInstaller.Install(source, _root);

        Assert.Equal(first.ExtensionDirectories, second.ExtensionDirectories);
        Assert.True(File.Exists(payload));
    }

    [Fact]
    public void Uninstall_RemovesOnlyLcsc2AdRegistrationAndPayload()
    {
        var source = CreateSource();
        var registry = CreateRegistry();
        var installed = AltiumExtensionInstaller.Install(source, _root);

        var result = AltiumExtensionInstaller.Uninstall(_root);

        Assert.Equal(1, result.UpdatedRegistryCount);
        var document = XDocument.Load(registry);
        Assert.DoesNotContain(document.Root!.Elements("Item"), item =>
            string.Equals(
                (string?)item.Attribute("Guid"),
                AltiumExtensionInstaller.ExtensionGuid,
                StringComparison.OrdinalIgnoreCase));
        Assert.Contains(document.Root.Elements("Item"), item => (string?)item.Attribute("Guid") == "OTHER");
        Assert.All(installed.ExtensionDirectories, directory => Assert.False(Directory.Exists(directory)));
    }

    [Fact]
    public void Install_WithoutAltium_ReturnsEmptyResult()
    {
        var result = AltiumExtensionInstaller.Install(CreateSource(), Path.Combine(_root, "missing"));

        Assert.Equal(0, result.RegistryCount);
        Assert.Equal(0, result.UpdatedRegistryCount);
        Assert.Empty(result.ExtensionDirectories);
    }

    [Fact]
    public void Install_RejectsIncompletePayload()
    {
        var source = Path.Combine(_root, "incomplete");
        Directory.CreateDirectory(source);
        File.WriteAllText(Path.Combine(source, "LCSC2ADPlacement.dll"), "assembly");

        Assert.Throws<FileNotFoundException>(() => AltiumExtensionInstaller.Install(source, _root));
    }

    private string CreateSource()
    {
        var source = Path.Combine(_root, "source");
        Directory.CreateDirectory(source);
        foreach (var name in new[]
                 {
                     "LCSC2ADPlacement.dll",
                     "LCSC2ADPlacement.ins",
                     "LCSC2ADPlacement.rcs",
                     "SDK.ticket"
                 })
        {
            File.WriteAllText(Path.Combine(source, name), name);
        }

        return source;
    }

    [Fact]
    public void InstallAndUninstallOnlyTouchProfileRegistries()
    {
        CreateRegistry();
        var agile = Path.Combine(_root, "Altium Designer Agile {TEST}");
        var real = Directory.CreateDirectory(Path.Combine(agile, "Extensions"));
        File.WriteAllText(Path.Combine(real.FullName, "ExtensionsRegistry.xml"), "<Extensions />");
        var cache = Directory.CreateDirectory(Path.Combine(agile, "WebView2Cache", "EBWebView", "Extensions"));
        var unrelated = Path.Combine(cache.FullName, "ExtensionsRegistry.xml");
        File.WriteAllText(unrelated, "not an AD registry");
        Assert.Equal(2, AltiumExtensionInstaller.Install(CreateSource(), _root).UpdatedRegistryCount);
        Assert.Equal(2, AltiumExtensionInstaller.Uninstall(_root).RegistryCount);
        Assert.Equal("not an AD registry", File.ReadAllText(unrelated));
        Assert.Single(Directory.GetFileSystemEntries(cache.FullName));
    }

    private string CreateRegistry()
    {
        var extensions = Path.Combine(_root, "Altium Designer {TEST}", "Extensions");
        Directory.CreateDirectory(extensions);
        var registry = Path.Combine(extensions, "ExtensionsRegistry.xml");
        new XDocument(
            new XElement(
                "Extensions",
                new XElement(
                    "Item",
                    new XAttribute("Guid", "OTHER"),
                    new XAttribute("HRID", "OtherExtension"),
                    new XElement("Path", "C:\\Other"))))
            .Save(registry);
        return registry;
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            foreach (var file in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
            {
                File.SetAttributes(file, FileAttributes.Normal);
            }

            Directory.Delete(_root, recursive: true);
        }
    }
}
