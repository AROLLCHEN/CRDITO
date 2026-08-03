using System.Text;

namespace Lcsc2Ad.Ipc;

internal static class ImportJobClassifier
{
    public static bool IsAtomicPlacementJob(string jobDirectory)
    {
        return File.Exists(Path.Combine(jobDirectory, "manifest.json")) &&
               File.Exists(Path.Combine(jobDirectory, "checksum.json")) &&
               RequestsSchematicPlacement(jobDirectory);
    }

    public static bool RequestsSchematicPlacement(string jobDirectory)
    {
        var bridgePath = Path.Combine(jobDirectory, AltiumBridgeSerializer.FileName);
        if (!File.Exists(bridgePath))
        {
            return false;
        }

        try
        {
            // Bridge files have existed as UTF-8 and UTF-16LE. BOM detection
            // keeps active-job checks compatible with both formats.
            using var reader = new StreamReader(
                bridgePath,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true);
            while (reader.ReadLine() is { } line)
            {
                if (string.Equals(line, "ACTION\tPLACE_SCHEMATIC", StringComparison.Ordinal))
                {
                    return true;
                }
            }
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }

        return false;
    }
}
