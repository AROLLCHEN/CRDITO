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
    public const string LibraryGeneratorVersion = AltiumComponentMetadata.LibraryGeneratorVersion;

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
        CancellationToken cancellationToken = default,
        bool deletePlacedComponentOnEscape = true,
        bool continuousPlacement = false,
        string? publishedFootprint = null,
        int compactPlacementProcessId = 0, string? selectedFootprint = null,
        UnifiedAltiumLibraryPaths? targetLibraries = null, string? targetProject = null,
        bool selectedFootprintFromFile = false)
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

        symbol = symbol.WithTerminalDefaults();
        var designItemId = GetDesignItemId(component);
        var footprintName = selectedFootprint ?? GetFootprintName(component);
        var libraryContentHash = ComputeLibraryContentHash(
            selectedFootprint == null ? component.ContentHash : "selected-pattern:" + component.ContentHash,
            designItemId,
            footprintName,
            GetSchematicDisplayProfile(component));
        var lines = new List<string>
        {
            Join("LCSC2AD_BRIDGE", SchemaVersion),
            Join("TARGET", Path.GetFullPath(libraryRoot), designItemId,
                reusePublishedLibraries ? publishedFootprint ?? footprintName : footprintName, conflictPolicy)
                + (selectedFootprint == null ? "" : selectedFootprintFromFile ? "\tFILE_PATTERN" : "\tNAMED_PATTERN"),
            Join("ACTION", placeSchematicAfterImport ? "PLACE_SCHEMATIC" : "LIBRARY_ONLY"),
            Join("COMPONENT", component.Source, component.SourcePartId, component.ManufacturerPartNumber,
                component.Manufacturer, component.Name, component.Description ?? string.Empty, libraryContentHash),
            Join("SYMBOL", symbol.UnitCount)
        };
        if (targetLibraries != null)
            lines.Add(Join("OUTPUT_PAIR", Path.GetFileName(targetLibraries.SchematicLibraryPath),
                Path.GetFileName(targetLibraries.PcbLibraryPath), targetProject ?? string.Empty));
        if (AltiumSchematicDisplayOptions.FromComponent(component) is { } display)
            lines.Add(Join("DISPLAY", display.ShowDesignator, display.ShowComment, display.ShowPinNames, display.ShowPinNumbers)
                + (display.NominalValue == null ? "" : "\t" + Join(display.NominalValue)));
        if (placeSchematicAfterImport)
        {
            if (compactPlacementProcessId > 0)
                lines.Add(Join("COMPACT_CANVAS", compactPlacementProcessId));
            lines.Add(Join("ESC_ACTION", deletePlacedComponentOnEscape ? "DELETE_COMPONENT" : "END_PLACEMENT"));
            lines.Add(Join("CONTINUOUS_PLACEMENT", continuousPlacement));
        }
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
            pad.HoleSize?.Height ?? 0, pad.IsMechanical,
            AltiumPadProjection.From(footprint, pad).Hole?.RotationDegrees ?? 0)));
        lines.AddRange(footprint.SilkScreen.Select(line => Join(
            "SILK_LINE", line.Start.X, line.Start.Y, line.End.X, line.End.Y, line.WidthUm)));
        lines.AddRange(AltiumComponentMetadata.BuildParameters(component).OrderBy(parameter => parameter.Key, StringComparer.Ordinal)
            .Select(parameter => Join("PARAM", parameter.Key, parameter.Value)));
        lines.Add(Join("END", component.Symbol.Pins.Count, component.Footprint.Pads.Count));

        // Keep the UTF-16LE container expected by already-loaded AD extensions.
        // Library identifiers remain Unicode all the way into the native
        // SchLib/PcbLib exporter; only invalid file/storage characters are replaced.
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
            else
            {
                builder.Append(character);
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
        return SanitizeLibraryIdentifier(RemoveSourcePartNumber(component.ManufacturerPartNumber, component.SourcePartId));
    }

    public static string GetFootprintName(ComponentRecord component)
    {
        ArgumentNullException.ThrowIfNull(component);
        var sourceName = component.PackageName ?? $"{component.ManufacturerPartNumber}_Footprint";
        sourceName = RemoveSourcePartNumber(sourceName, component.SourcePartId);
        var associationKey = SanitizeFootprintIdentifier(sourceName);
        if (FootprintNameCompatibility.RequiresDisambiguation(sourceName))
        {
            var model = component.ManufacturerPartNumber
                .Replace(component.SourcePartId, string.Empty, StringComparison.OrdinalIgnoreCase)
                .Trim(' ', '_', '-', '.');
            if (!string.IsNullOrWhiteSpace(model))
            {
                var modelKey = SanitizeFootprintIdentifier(model);
                if (!associationKey.EndsWith(modelKey, StringComparison.OrdinalIgnoreCase))
                {
                    associationKey = CombineCompatibilityIdentifier(associationKey, modelKey);
                }
            }
        }

        // The unified library merger compares geometry and embedded models,
        // reusing equivalent patterns or numbering actual name conflicts.
        return associationKey;
    }

    private static string CombineCompatibilityIdentifier(string associationKey, string suffix)
    {
        const int maximumLength = 100;
        const int maximumSuffixLength = 40;
        suffix = suffix.Length <= maximumSuffixLength ? suffix : suffix[..maximumSuffixLength];
        var maximumBaseLength = maximumLength - suffix.Length - 1;
        var baseName = associationKey.Length <= maximumBaseLength
            ? associationKey
            : associationKey[..maximumBaseLength].TrimEnd('-', '_', '.');
        return $"{baseName}-{suffix}";
    }

    internal static string SanitizeFootprintIdentifier(string value)
    {
        // The original JLC package name remains in component parameters. Only
        // the cross-library association key is translated to an AD-safe name.
        return SanitizeLibraryIdentifier(FootprintNameCompatibility.ToAssociationKey(value));
    }

    private static string RemoveSourcePartNumber(string value, string sourcePartId)
    {
        var result = value.Replace(sourcePartId, string.Empty, StringComparison.OrdinalIgnoreCase)
            .Trim(' ', '_', '-', '.');
        if (result.Length == 0)
        {
            result = "LCSC2AD_Component";
        }

        return result;
    }

    public static string ComputeLibraryContentHash(string sourceContentHash)
    {
        var payload = $"LCSC2AD-ALTIUM-LIBRARY\0{LibraryGeneratorVersion}\0{sourceContentHash}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    public static string ComputeLibraryContentHash(
        string sourceContentHash,
        string designItemId,
        string footprintName,
        string? schematicDisplayProfile = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(sourceContentHash);
        ArgumentException.ThrowIfNullOrWhiteSpace(designItemId);
        ArgumentException.ThrowIfNullOrWhiteSpace(footprintName);

        var payload = $"LCSC2AD-ALTIUM-LIBRARY\0{LibraryGeneratorVersion}\0{sourceContentHash}\0{designItemId}\0{footprintName}\0{schematicDisplayProfile ?? string.Empty}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    internal static string GetSchematicDisplayProfile(ComponentRecord component) =>
        component.Parameters.TryGetValue(AltiumSchematicDisplayOptions.ProfileParameter, out var value) ? value : string.Empty;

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
