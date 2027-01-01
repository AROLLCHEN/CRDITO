namespace Lcsc2Ad.Persistence;

// Automatic outputs are scoped to the active design. Keep stored OLB/footprint
// associations intact even when that design is not currently visible.
public sealed class LibrarySources
{
    public HashSet<string> Master { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Project { get; } = new(StringComparer.OrdinalIgnoreCase);
    public HashSet<string> Manual { get; }

    public LibrarySources(AppSettings settings, string root, string? project)
    {
        AddProfile(Master, ProjectLibraries.At("", Path.Combine(root, "Cadence"), true));
        AddProfile(Master, ProjectLibraries.At("", Path.Combine(root, "Altium"), false));
        if (project != null && Path.IsPathFullyQualified(project))
        {
            if (ProjectLibraries.For(settings.Projects, project) is { UseProjectPaths: true } saved)
                AddProfile(Project, saved);
            else
                AddConventional(Project, project);
        }

        Manual = settings.ManualLibraryPaths?.ToHashSet(StringComparer.OrdinalIgnoreCase) ?? LegacyManual(settings);
    }

    private HashSet<string> LegacyManual(AppSettings settings)
    {
        var manual = new HashSet<string>(settings.LinkedLibraries ?? [], StringComparer.OrdinalIgnoreCase);
        manual.UnionWith((settings.CadenceFolders ?? []).Select(f => f.Path));
        var generated = new HashSet<string>(Master, StringComparer.OrdinalIgnoreCase);
        foreach (var profile in settings.Projects)
        {
            AddConventional(generated, profile.Project);
            AddProfile(generated, profile);
        }
        manual.ExceptWith(generated);
        return manual;
    }

    private static void AddConventional(HashSet<string> paths, string project)
    {
        if (!Path.IsPathFullyQualified(project) || Path.GetDirectoryName(project) is not { } dir) return;
        AddProfile(paths, ProjectLibraries.At(project, dir,
            Path.GetExtension(project).Equals(".dsn", StringComparison.OrdinalIgnoreCase)));
    }

    private static void AddProfile(HashSet<string> paths, ProjectLibraries profile)
    {
        if (profile.Schematic is { } sch) paths.Add(sch);
        if (profile.Pcb is { } pcb) paths.Add(pcb);
        if (profile.CaptureOutput is { } folder) paths.Add(folder);
        if (profile.PatternSource is { } source) paths.Add(source);
        if (profile.Capture is { Separate: false } capture)
        {
            try { paths.Add(capture.Target(profile.Project, "")); }
            catch (Exception e) when (e is ArgumentException or InvalidOperationException or IOException)
            { /* An obsolete setting must not block access to the personal library. */ }
        }
    }

    public bool Includes(string path) => Master.Contains(path) || Project.Contains(path) || Manual.Contains(path);
}
