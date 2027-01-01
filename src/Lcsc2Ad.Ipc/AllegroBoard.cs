using System.Text;
using System.Globalization;

namespace Lcsc2Ad.Ipc;

// An editor can change drawings without changing PID. A restarted editor can reuse
// an old PID. Keep all three identity fields for the life of a color preview.
public sealed record AllegroBoard(int ProcessId, long StartedUtcTicks, string Drawing)
{
    public string FileName => Path.GetFileName(Drawing);
    public string DisplayName => $"{FileName}  ·  #{ProcessId}";
    public string Channel => $"pcb-{ProcessId.ToString(CultureInfo.InvariantCulture)}";

    public static AllegroBoard? Read(string root, int pid, long start, Encoding encoding)
    {
        var path = Path.Combine(root, $"pcb-{pid.ToString(CultureInfo.InvariantCulture)}.info");
        try
        {
            if (!File.Exists(path) || File.GetLastWriteTimeUtc(path).Ticks < start) return null;
            if (File.ReadAllLines(path, encoding) is not [var process, var name, "END"] ||
                !int.TryParse(process, out var found) || found != pid || string.IsNullOrWhiteSpace(name))
                return null;
            return new(pid, start, name.Replace('\\','/'));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    public bool Matches(string path) => string.Equals(Drawing, path.Replace('\\','/'), StringComparison.OrdinalIgnoreCase);
}
