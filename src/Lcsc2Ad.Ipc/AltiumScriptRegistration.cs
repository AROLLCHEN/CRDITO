namespace Lcsc2Ad.Ipc;

public sealed record AltiumScriptRegistrationResult(
    AltiumExtensionRegistrationResult ExtensionRegistration,
    int RefreshedBridgeFileCount,
    bool HasBridgeProject,
    bool HasBridgeHost,
    string UserBridgeDirectory);

public static class AltiumScriptRegistration
{
    private const string BridgeProjectFileName = "LCSC2ADBridge.PrjScr";
    private const string BridgeHostFileName = "Lcsc2Ad.BridgeHost.exe";

    public static AltiumScriptRegistrationResult Repair(
        string extensionSourceDirectory,
        string? commonBridgeDirectory = null,
        string? userBridgeDirectory = null,
        string? altiumDataRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(extensionSourceDirectory);

        var commonBridge = Path.GetFullPath(commonBridgeDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
            "LCSC2AD",
            "bridge"));
        var userBridge = Path.GetFullPath(userBridgeDirectory ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LCSC2AD",
            "bridge"));

        var refreshedFileCount = RefreshPerUserBridgeFiles(commonBridge, userBridge);
        var extensionRegistration = AltiumExtensionInstaller.Install(
            extensionSourceDirectory,
            altiumDataRoot);

        return new AltiumScriptRegistrationResult(
            extensionRegistration,
            refreshedFileCount,
            File.Exists(Path.Combine(userBridge, BridgeProjectFileName)) ||
            File.Exists(Path.Combine(commonBridge, BridgeProjectFileName)),
            File.Exists(Path.Combine(userBridge, BridgeHostFileName)) ||
            File.Exists(Path.Combine(commonBridge, BridgeHostFileName)),
            userBridge);
    }

    private static int RefreshPerUserBridgeFiles(string commonBridgeDirectory, string userBridgeDirectory)
    {
        if (!Directory.Exists(commonBridgeDirectory) ||
            string.Equals(commonBridgeDirectory, userBridgeDirectory, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        Directory.CreateDirectory(userBridgeDirectory);
        var refreshedFileCount = 0;
        foreach (var sourcePath in Directory.EnumerateFiles(commonBridgeDirectory, "*", SearchOption.TopDirectoryOnly))
        {
            var destinationPath = Path.Combine(userBridgeDirectory, Path.GetFileName(sourcePath));
            File.Copy(sourcePath, destinationPath, overwrite: true);
            refreshedFileCount++;
        }

        return refreshedFileCount;
    }
}
