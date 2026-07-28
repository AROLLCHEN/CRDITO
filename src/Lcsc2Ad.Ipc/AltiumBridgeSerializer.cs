using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Versioning;

namespace Lcsc2Ad.Ipc;

public static class AltiumBridgeSerializer
{
    public const string FileName = "altium-bridge.tsv";
    public const string SchemaVersion = "2.0";
    // Bump whenever the AD-side library construction changes so cached
    // SchLib/PcbLib files cannot outlive their generating implementation.
    public const string LibraryGeneratorVersion = "1.1.18";

    public static Task WriteAsync(
        string path,
        ComponentRecord component,
        string libraryRoot,
        CancellationToken cancellationToken = default) =>
        WriteAsync(path, component, libraryRoot, ImportConflictPolicy.CreateNewVersion, cancellationToken);

    public static async Task WriteAsync(
        string path,
        ComponentRecord component,
        string libraryRoot,
        ImportConflictPolicy conflictPolicy,
        CancellationToken cancellationToken = default) =>
        await WriteAsync(path, component, libraryRoot, conflictPolicy, placeSchematicAfterImport: false, usePrebuiltLibraries: false, prebuiltLibrariesDirectlyValidated: false, reusePublishedLibraries: false, cancellationToken).ConfigureAwait(false);

    public static Task WriteAsync(
        string path,
        ComponentRecord component,
        string libraryRoot,
        ImportConflictPolicy conflictPolicy,
        bool placeSchematicAfterImport,
        CancellationToken cancellationToken = default) =>
        WriteAsync(path, component, libraryRoot, conflictPolicy, placeSchematicAfterImport, false, false, false, cancellationToken);

    public static async Task WriteAsync(
        string path,
        ComponentRecord component,
        string libraryRoot,
        ImportConflictPolicy conflictPolicy,
        bool placeSchematicAfterImport,
        bool usePrebuiltLibraries,
        bool prebuiltLibrariesDirectlyValidated = false,
        bool reusePublishedLibraries = false,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(component);
        ArgumentException.ThrowIfNullOrWhiteSpace(libraryRoot);
        if (component is not { Symbol: { } symbol, Footprint: { } footprint })
        {
            throw new InvalidOperationException("Altium 桥接载荷要求符号和封装同时存在。");
        }

        if (prebuiltLibrariesDirectlyValidated && !usePrebuiltLibraries)
        {
            throw new InvalidOperationException("Only prebuilt libraries can be marked as directly validated.");
        }
        if (reusePublishedLibraries &&
            (usePrebuiltLibraries || !placeSchematicAfterImport || conflictPolicy != ImportConflictPolicy.CreateNewVersion))
        {
            throw new InvalidOperationException("Published libraries can only be reused for CreateNewVersion placement jobs without prebuilt files.");
        }

        var designItemId = GetDesignItemId(component);
        var footprintName = GetFootprintName(component);
        var libraryContentHash = ComputeLibraryContentHash(component.ContentHash, designItemId, footprintName);
        var lines = new List<string>
        {
            Join("LCSC2AD_BRIDGE", SchemaVersion),
            Join("TARGET", Path.GetFullPath(libraryRoot), designItemId, footprintName, conflictPolicy),
            Join("ACTION", placeSchematicAfterImport ? "PLACE_SCHEMATIC" : "LIBRARY_ONLY"),
            Join("COMPONENT", component.Source, component.SourcePartId, component.ManufacturerPartNumber,
                component.Manufacturer, component.Name, component.Description ?? string.Empty, libraryContentHash),
            Join("SYMBOL", symbol.UnitCount)
        };
        if (reusePublishedLibraries)
        {
            lines.Add(Join("LIBRARY_SOURCE", "PUBLISHED"));
        }
        else if (usePrebuiltLibraries)
        {
            lines.Add(Join(
                "LIBRARY_SOURCE",
                prebuiltLibrariesDirectlyValidated ? "PREBUILT_VALIDATED" : "PREBUILT",
                "prebuilt.SchLib",
                "prebuilt.PcbLib"));
        }

        lines.AddRange(symbol.Pins.Select(pin => Join(
            "PIN", pin.UnitIndex, pin.Number, pin.Name, pin.ConnectionPoint.X, pin.ConnectionPoint.Y,
            pin.LengthUm, pin.Orientation, pin.ElectricalType, pin.IsVisible)));
        lines.AddRange(symbol.Lines.Select(line => Join(
            "SYMBOL_LINE", line.UnitIndex, line.Start.X, line.Start.Y, line.End.X, line.End.Y, line.WidthUm)));
        lines.AddRange(symbol.Rectangles.Select(rectangle => Join(
            "SYMBOL_RECT", rectangle.UnitIndex, rectangle.TopLeft.X, rectangle.TopLeft.Y,
            rectangle.BottomRight.X, rectangle.BottomRight.Y, rectangle.WidthUm)));
        lines.Add(Join("FOOTPRINT", footprintName, footprint.Origin.X, footprint.Origin.Y));
        lines.AddRange(footprint.Pads.Select(pad => Join(
            "PAD", pad.Number, pad.Center.X, pad.Center.Y, pad.Size.Width, pad.Size.Height,
            pad.Kind, pad.Shape, pad.RotationDegrees, pad.HoleSize?.Width ?? 0,
            pad.HoleSize?.Height ?? 0, pad.IsMechanical)));
        lines.AddRange(footprint.SilkScreen.Select(line => Join(
            "SILK_LINE", line.Start.X, line.Start.Y, line.End.X, line.End.Y, line.WidthUm)));
        lines.AddRange(BuildParameters(component).OrderBy(parameter => parameter.Key, StringComparer.Ordinal)
            .Select(parameter => Join("PARAM", parameter.Key, parameter.Value)));
        lines.Add(Join("END", component.Symbol.Pins.Count, component.Footprint.Pads.Count));

        // Keep the UTF-16LE container expected by already-loaded AD extensions,
        // while escaping non-ASCII text so library identifiers remain stable
        // across AD22/26 script engines and system code pages.
        await File.WriteAllLinesAsync(
            path,
            lines,
            new UnicodeEncoding(bigEndian: false, byteOrderMark: true, throwOnInvalidBytes: true),
            cancellationToken).ConfigureAwait(false);
    }

    internal static string SanitizeLibraryIdentifier(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value.Trim())
        {
            if (character < ' ' || character is '<' or '>' or ':' or '"' or '/' or '\\' or '|' or '?' or '*')
            {
                builder.Append('_');
            }
            else if (character <= '\x7f')
            {
                builder.Append(character);
            }
            else if (character <= '\uffff')
            {
                // AD resolves model names through an ANSI code page in some
                // releases, so generated library identifiers must be ASCII.
                builder.Append('U');
                builder.Append(((int)character).ToString("X4", CultureInfo.InvariantCulture));
            }
            else
            {
                builder.Append('U');
                builder.Append(((int)character).ToString("X6", CultureInfo.InvariantCulture));
            }
        }

        var result = builder.ToString().Trim(' ', '.');
        if (result.Length == 0)
        {
            result = "LCSC2AD_Component";
        }

        return result.Length <= 100 ? result : result[..100];
    }

    public static string GetDesignItemId(ComponentRecord component)
    {
        ArgumentNullException.ThrowIfNull(component);
        return SanitizeLibraryIdentifier($"{component.ManufacturerPartNumber}_{component.SourcePartId}");
    }

    public static string GetFootprintName(ComponentRecord component)
    {
        ArgumentNullException.ThrowIfNull(component);
        return SanitizeLibraryIdentifier($"{component.PackageName ?? "Footprint"}_{component.SourcePartId}");
    }

    private static IReadOnlyDictionary<string, string> BuildParameters(ComponentRecord component)
    {
        var parameters = new Dictionary<string, string>(component.Parameters, StringComparer.Ordinal)
        {
            ["Comment"] = component.ManufacturerPartNumber,
            ["Description"] = component.Description ?? string.Empty,
            ["Manufacturer"] = component.Manufacturer,
            ["Manufacturer Part Number"] = component.ManufacturerPartNumber,
            ["LCSC Part Number"] = component.SourcePartId,
            ["Package"] = component.PackageName ?? string.Empty,
            ["Datasheet"] = component.DatasheetUrl ?? string.Empty,
            ["Product URL"] = component.ProductUrl ?? string.Empty,
            ["Source"] = component.Source,
            ["Source Model Version"] = component.ModelVersion,
            ["Source Model Hash"] = component.ContentHash,
            ["Imported At"] = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
            ["Last Supply Update"] = component.SupplyDataUpdatedAt?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty,
            ["Stock Snapshot"] = component.Stock?.ToString(CultureInfo.InvariantCulture) ?? string.Empty,
            ["Price Currency"] = component.PriceTiers.FirstOrDefault()?.Currency ?? string.Empty,
            ["Minimum Unit Price"] = component.PriceTiers.Count == 0
                ? string.Empty
                : component.PriceTiers.Min(tier => tier.UnitPrice).ToString(CultureInfo.InvariantCulture),
            ["Library Generator"] = "LCSC2AD",
            ["Library Generator Version"] = LibraryGeneratorVersion
        };
        return parameters;
    }

    public static string ComputeLibraryContentHash(string sourceContentHash)
    {
        var payload = $"LCSC2AD-ALTIUM-LIBRARY\0{LibraryGeneratorVersion}\0{sourceContentHash}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    public static string ComputeLibraryContentHash(
        string sourceContentHash,
        string designItemId,
        string footprintName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceContentHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(designItemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(footprintName);

        var payload = $"LCSC2AD-ALTIUM-LIBRARY\0{LibraryGeneratorVersion}\0{sourceContentHash}\0{designItemId}\0{footprintName}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static string Join(params object?[] values) => string.Join('\t', values.Select(value => Escape(ConvertValue(value))));

    private static string ConvertValue(object? value) => value switch
    {
        null => string.Empty,
        bool boolean => boolean ? "1" : "0",
        IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
        _ => value.ToString() ?? string.Empty
    };

    private static string Escape(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var character in value)
        {
            builder.Append(character switch
            {
                '\\' => "\\\\",
                '\t' => "\\t",
                '\r' => "\\r",
                '\n' => "\\n",
                <= '\x7f' => character,
                _ => $"\\u{(int)character:X4}"
            });
        }

        return builder.ToString();
    }
}
