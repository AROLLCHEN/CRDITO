using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace Lcsc2Ad.Ipc;

public sealed record AltiumExtensionRegistrationResult(
    int RegistryCount,
    int UpdatedRegistryCount,
    IReadOnlyList<string> ExtensionDirectories);

public static class AltiumExtensionInstaller
{
    public const string ExtensionGuid = "A4D6B994-2CB7-4C93-9971-2C55B1A761A8";

    private const string ExtensionPrefix = "LCSC2ADPlacement-";

    private static readonly string[] RequiredFiles =
    [
        "LCSC2ADPlacement.dll",
        "LCSC2ADPlacement.ins",
        "LCSC2ADPlacement.rcs",
        "SDK.ticket"
    ];

    public static bool IsValidPayloadDirectory(string? sourceDirectory) =>
        !string.IsNullOrWhiteSpace(sourceDirectory) &&
        Directory.Exists(sourceDirectory) &&
        RequiredFiles.All(requiredFile => File.Exists(Path.Combine(sourceDirectory, requiredFile)));

    public static AltiumExtensionRegistrationResult Install(
        string sourceDirectory,
        string? altiumDataRoot = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceDirectory);
        var source = Path.GetFullPath(sourceDirectory);
        if (!Directory.Exists(source))
        {
            throw new DirectoryNotFoundException($"AD 扩展源目录不存在：{source}");
        }

        if (!IsValidPayloadDirectory(source))
        {
            var missingFile = RequiredFiles.FirstOrDefault(requiredFile =>
                !File.Exists(Path.Combine(source, requiredFile))) ?? "unknown";
            throw new FileNotFoundException(
                $"AD 扩展缺少必需文件：{missingFile}",
                Path.Combine(source, missingFile));
        }

        var dataRoot = ResolveDataRoot(altiumDataRoot);
        var registries = FindRegistries(dataRoot);
        var installedDirectories = new List<string>();
        var assemblyHash = Convert.ToHexString(
            SHA256.HashData(File.ReadAllBytes(Path.Combine(source, "LCSC2ADPlacement.dll"))))[..12]
            .ToLowerInvariant();

        foreach (var registryPath in registries)
        {
            var extensionsRoot = Path.GetDirectoryName(registryPath)
                ?? throw new InvalidDataException($"AD 扩展注册文件没有父目录：{registryPath}");
            var extensionDirectory = Path.Combine(extensionsRoot, ExtensionPrefix + assemblyHash);
            Directory.CreateDirectory(extensionDirectory);
            foreach (var sourceFile in Directory.EnumerateFiles(source, "*", SearchOption.TopDirectoryOnly))
            {
                var destinationFile = Path.Combine(extensionDirectory, Path.GetFileName(sourceFile));
                if (!FilesMatch(sourceFile, destinationFile))
                {
                    File.Copy(sourceFile, destinationFile, overwrite: true);
                }
            }

            UpdateRegistry(registryPath, extensionDirectory);
            installedDirectories.Add(extensionDirectory);
        }

        return new AltiumExtensionRegistrationResult(
            registries.Count,
            installedDirectories.Count,
            installedDirectories);
    }

    public static AltiumExtensionRegistrationResult Uninstall(string? altiumDataRoot = null)
    {
        var dataRoot = ResolveDataRoot(altiumDataRoot);
        var registries = FindRegistries(dataRoot);
        var removedDirectories = new List<string>();
        var updatedCount = 0;

        foreach (var registryPath in registries)
        {
            var extensionsRoot = Path.GetDirectoryName(registryPath)
                ?? throw new InvalidDataException($"AD 扩展注册文件没有父目录：{registryPath}");
            var document = XDocument.Load(registryPath, LoadOptions.PreserveWhitespace);
            var root = document.Root
                ?? throw new InvalidDataException($"AD 扩展注册文件没有根元素：{registryPath}");
            var matchingItems = root.Elements("Item")
                .Where(item => string.Equals(
                    (string?)item.Attribute("Guid"),
                    ExtensionGuid,
                    StringComparison.OrdinalIgnoreCase))
                .ToArray();

            if (matchingItems.Length > 0)
            {
                foreach (var item in matchingItems)
                {
                    item.Remove();
                }

                SaveAtomically(document, registryPath);
                updatedCount++;
            }

            foreach (var directory in Directory.EnumerateDirectories(
                         extensionsRoot,
                         ExtensionPrefix + "*",
                         SearchOption.TopDirectoryOnly))
            {
                try
                {
                    Directory.Delete(directory, recursive: true);
                    removedDirectories.Add(directory);
                }
                catch (IOException)
                {
                    // AD may still have the old assembly loaded. Registration is
                    // already removed; Windows can delete the directory later.
                }
                catch (UnauthorizedAccessException)
                {
                    // Keep uninstall best-effort when a running AD instance owns
                    // the directory. No unrelated extension is ever removed.
                }
            }
        }

        return new AltiumExtensionRegistrationResult(
            registries.Count,
            updatedCount,
            removedDirectories);
    }

    private static string ResolveDataRoot(string? altiumDataRoot)
    {
        var root = string.IsNullOrWhiteSpace(altiumDataRoot)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "Altium")
            : altiumDataRoot;
        return Path.GetFullPath(root);
    }

    private static IReadOnlyList<string> FindRegistries(string dataRoot)
    {
        if (!Directory.Exists(dataRoot))
        {
            return [];
        }

        // AD profiles keep their registry directly under Extensions. Recursing
        // through WebView2Cache fails on protected browser data on AD26.
        return Directory.EnumerateDirectories(dataRoot, "*", SearchOption.TopDirectoryOnly)
            .Prepend(dataRoot)
            .Select(profile => Path.Combine(profile, "Extensions", "ExtensionsRegistry.xml"))
            .Where(File.Exists)
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static void UpdateRegistry(string registryPath, string extensionDirectory)
    {
        var document = XDocument.Load(registryPath, LoadOptions.PreserveWhitespace);
        var root = document.Root
            ?? throw new InvalidDataException($"AD 扩展注册文件没有根元素：{registryPath}");
        var matchingItems = root.Elements("Item")
            .Where(item => string.Equals(
                (string?)item.Attribute("Guid"),
                ExtensionGuid,
                StringComparison.OrdinalIgnoreCase))
            .ToArray();
        var item = matchingItems.FirstOrDefault();
        if (item is null)
        {
            item = new XElement("Item");
            root.Add(item);
        }

        foreach (var duplicate in matchingItems.Skip(1))
        {
            duplicate.Remove();
        }

        item.SetAttributeValue("HRID", "LCSC2ADPlacement");
        item.SetAttributeValue("Guid", ExtensionGuid);
        var now = DateTime.UtcNow.ToOADate().ToString(CultureInfo.InvariantCulture);
        var values = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["Path"] = extensionDirectory,
            ["Status"] = "0",
            ["VaultGuid"] = string.Empty,
            ["CreatedBy"] = "LCSC2AD",
            ["CategoryGuid"] = "793A1F67-0B22-4E01-A5DE-3176A1E8C60D",
            ["CategoryName"] = string.Empty,
            ["ReadMe"] = string.Empty,
            ["Help"] = string.Empty,
            ["Requirements"] = string.Empty,
            ["Title"] = "LCSC2AD placement bridge",
            ["ShortDescription"] = "Places validated LCSC2AD symbols into the active schematic.",
            ["LongDescription"] = "Resident local bridge for validated library generation and native schematic placement.",
            ["SmallImage"] = string.Empty,
            ["LargeImage"] = string.Empty,
            ["Version"] = "1.0.17.0",
            ["VersionGuid"] = "387AFD73-E269-4549-A816-97B355A31864",
            ["ReleasedDate"] = now,
            ["ReleaseNotes"] = string.Empty,
            ["DateInstalled"] = now
        };
        foreach (var (name, value) in values)
        {
            SetElementValue(item, name, value);
        }

        var platformVersions = item.Element("PlatformVersions");
        if (platformVersions is null)
        {
            platformVersions = new XElement("PlatformVersions");
            item.Add(platformVersions);
        }

        SetBuildNumber(platformVersions, "DXP", "1.0.16.17");
        SetBuildNumber(platformVersions, "EDP", "10.0.16.17");
        SetBuildNumber(platformVersions, "MaxDXP", "0.0.0.0");
        SetBuildNumber(platformVersions, "MaxEDP", "0.0.0.0");
        SaveAtomically(document, registryPath);
    }

    private static void SetElementValue(XElement parent, string name, string value)
    {
        var element = parent.Element(name);
        if (element is null)
        {
            element = new XElement(name);
            parent.Add(element);
        }

        element.Value = value;
    }

    private static void SetBuildNumber(XElement parent, string name, string buildNumber)
    {
        var element = parent.Element(name);
        if (element is null)
        {
            element = new XElement(name);
            parent.Add(element);
        }

        element.SetAttributeValue("BuildNumber", buildNumber);
    }

    private static bool FilesMatch(string sourceFile, string destinationFile)
    {
        if (!File.Exists(destinationFile))
        {
            return false;
        }

        var sourceInfo = new FileInfo(sourceFile);
        var destinationInfo = new FileInfo(destinationFile);
        if (sourceInfo.Length != destinationInfo.Length)
        {
            return false;
        }

        return SHA256.HashData(File.ReadAllBytes(sourceFile))
            .AsSpan()
            .SequenceEqual(SHA256.HashData(File.ReadAllBytes(destinationFile)));
    }

    private static void SaveAtomically(XDocument document, string registryPath)
    {
        var backupPath = registryPath + ".lcsc2ad.bak";
        if (!File.Exists(backupPath))
        {
            File.Copy(registryPath, backupPath);
        }

        var temporaryPath = registryPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        var settings = new XmlWriterSettings
        {
            Encoding = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),
            Indent = true,
            NewLineChars = Environment.NewLine
        };
        try
        {
            using (var writer = XmlWriter.Create(temporaryPath, settings))
            {
                document.Save(writer);
            }

            File.Move(temporaryPath, registryPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporaryPath))
            {
                File.Delete(temporaryPath);
            }
        }
    }
}
