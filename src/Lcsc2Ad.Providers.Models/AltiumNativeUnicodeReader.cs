using System.Text;
using OpenMcdf;

namespace Lcsc2Ad.Providers.Models;

/// <summary>
/// Reads Altium's native %UTF8% parameter fields that are not yet exposed by
/// the third-party SchLib/PcbLib object reader.
/// </summary>
internal static class AltiumNativeUnicodeReader
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    public static string? ReadFirstComponentParameter(
        string libraryPath,
        string streamName,
        string parameterName)
    {
        using var root = RootStorage.OpenRead(libraryPath, StorageModeFlags.None);
        foreach (var entry in root.EnumerateEntries())
        {
            if (entry.Type != EntryType.Storage)
            {
                continue;
            }

            var storage = root.OpenStorage(entry.Name);
            if (!storage.TryOpenStream(streamName, out var stream))
            {
                continue;
            }

            using (stream)
            using (var buffer = new MemoryStream())
            {
                stream.CopyTo(buffer);
                var value = DecodeParameter(buffer.GetBuffer().AsSpan(0, checked((int)buffer.Length)), parameterName);
                if (value is not null)
                {
                    return value;
                }
            }
        }

        return null;
    }

    internal static string? DecodeParameter(ReadOnlySpan<byte> data, string parameterName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(parameterName);
        var marker = Encoding.ASCII.GetBytes($"|%UTF8%{parameterName}=");
        var markerIndex = data.IndexOf(marker);
        if (markerIndex < 0)
        {
            return null;
        }

        var value = data[(markerIndex + marker.Length)..];
        var terminatorIndex = value.IndexOfAny((byte)'|', (byte)0);
        if (terminatorIndex >= 0)
        {
            value = value[..terminatorIndex];
        }

        try
        {
            return StrictUtf8.GetString(value);
        }
        catch (DecoderFallbackException)
        {
            return null;
        }
    }
}
