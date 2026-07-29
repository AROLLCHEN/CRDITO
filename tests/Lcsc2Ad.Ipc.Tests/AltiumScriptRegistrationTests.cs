using Lcsc2Ad.Ipc;

namespace Lcsc2Ad.Ipc.Tests;

public sealed class AltiumScriptRegistrationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        Path.GetTempPath(),
        "lcsc2ad-script-registration-tests-" + Guid.NewGuid().ToString("N"));

    [Fact]
    public void Repair_RefreshesBridgeFilesAndRegistersExtension()
    {
        var extensionSource = CreateExtensionSource();
        var commonBridge = Path.Combine(_root, "common", "bridge");
        var userBridge = Path.Combine(_root, "user", "bridge");
        Directory.CreateDirectory(commonBridge);
        File.WriteAllText(Path.Combine(commonBridge, "LCSC2ADBridge.PrjScr"), "Project");
        File.WriteAllText(Path.Combine(commonBridge, "LCSC2ADBridge.pas"), "Script");
        File.WriteAllText(Path.Combine(commonBridge, "Lcsc2Ad.BridgeHost.exe"), "Host");
        File.WriteAllText(Path.Combine(commonBridge, "Lcsc2Ad.BridgeHost.dll"), "Assembly");
        var registryRoot = CreateRegistryRoot();

        var result = AltiumScriptRegistration.Repair(
            extensionSource,
            commonBridge,
            userBridge,
            registryRoot);

        Assert.Equal(1, result.ExtensionRegistration.UpdatedRegistryCount);
        Assert.Equal(4, result.RefreshedBridgeFileCount);
        Assert.True(result.HasBridgeProject);
        Assert.True(result.HasBridgeHost);
        Assert.Equal("Script", File.ReadAllText(Path.Combine(userBridge, "LCSC2ADBridge.pas")));
        Assert.True(File.Exists(Path.Combine(userBridge, "Lcsc2Ad.BridgeHost.dll")));
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private string CreateExtensionSource()
    {
        var source = Path.Combine(_root, "extension-source");
        Directory.CreateDirectory(source);
        foreach (var fileName in new[]
                 {
                     "LCSC2ADPlacement.dll",
                     "LCSC2ADPlacement.ins",
                     "LCSC2ADPlacement.rcs",
                     "SDK.ticket"
                 })
        {
            File.WriteAllText(Path.Combine(source, fileName), fileName);
        }

        return source;
    }

    private string CreateRegistryRoot()
    {
        var extensions = Path.Combine(_root, "Altium Designer {TEST}", "Extensions");
        Directory.CreateDirectory(extensions);
        File.WriteAllText(Path.Combine(extensions, "ExtensionsRegistry.xml"), "<Extensions />");
        return _root;
    }
}
