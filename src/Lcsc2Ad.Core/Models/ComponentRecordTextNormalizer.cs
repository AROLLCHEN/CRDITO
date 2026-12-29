using System.Net;

namespace Lcsc2Ad.Core.Models;

/// <summary>
/// Converts transport-encoded component metadata into the text used by the UI,
/// library identifiers, and Altium associations.
/// </summary>
public static class ComponentRecordTextNormalizer
{
    public static ComponentRecord Normalize(ComponentRecord component)
    {
        ArgumentNullException.ThrowIfNull(component);

        var parameters = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var parameter in component.Parameters)
        {
            parameters[Decode(parameter.Key)] = Decode(parameter.Value);
        }

        var symbol = component.Symbol is { } sourceSymbol
            ? sourceSymbol with
            {
                Pins = sourceSymbol.Pins
                    .Select(pin => pin with { Number = Decode(pin.Number), Name = Decode(pin.Name) })
                    .ToArray()
            }
            : null;
        var footprint = component.Footprint is { } sourceFootprint
            ? sourceFootprint with
            {
                Pads = sourceFootprint.Pads
                    .Select(pad => pad with { Number = Decode(pad.Number) })
                    .ToArray()
            }
            : null;
        var threeDModel = component.ThreeDModel is { } sourceThreeDModel
            ? sourceThreeDModel with
            {
                FileName = Decode(sourceThreeDModel.FileName),
                SourceUri = DecodeOptional(sourceThreeDModel.SourceUri),
                SourceTransform = DecodeOptional(sourceThreeDModel.SourceTransform)
            }
            : null;

        return component with
        {
            SourcePartId = Decode(component.SourcePartId),
            ManufacturerPartNumber = Decode(component.ManufacturerPartNumber),
            Manufacturer = Decode(component.Manufacturer),
            Name = Decode(component.Name),
            Description = DecodeOptional(component.Description),
            Category = DecodeOptional(component.Category),
            PackageName = DecodeOptional(component.PackageName),
            DatasheetUrl = DecodeOptional(component.DatasheetUrl),
            ProductUrl = DecodeOptional(component.ProductUrl),
            ProductImageUrl = DecodeOptional(component.ProductImageUrl),
            Parameters = parameters,
            Symbol = symbol?.WithTerminalDefaults(),
            Footprint = footprint,
            ThreeDModel = threeDModel
        };
    }

    public static string Decode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        // Some upstream records are encoded twice. Stop at a stable value so this
        // remains safe when the record traverses several provider/cache boundaries.
        for (var pass = 0; pass < 3; pass++)
        {
            var decoded = WebUtility.HtmlDecode(value);
            if (string.Equals(decoded, value, StringComparison.Ordinal))
            {
                break;
            }

            value = decoded;
        }

        return value;
    }

    private static string? DecodeOptional(string? value) => value is null ? null : Decode(value);
}
