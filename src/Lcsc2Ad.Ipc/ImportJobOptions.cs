using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Versioning;

namespace Lcsc2Ad.Ipc;

public sealed record ImportJobOptions
{
    public ImportConflictPolicy ConflictPolicy { get; init; } = ImportConflictPolicy.CreateNewVersion;
    public ComponentRecord? ExistingComponent { get; init; }
    public bool BreakingChangeExplicitlyApproved { get; init; }
    /// <summary>
    /// After the AD bridge has written and verified both libraries, insert the
    /// schematic component into the current SchDoc.
    /// </summary>
    public bool PlaceSchematicAfterImport { get; init; }
    public int CompactPlacementProcessId { get; init; }
    /// <summary>
    /// Controls whether Esc removes the current temporary symbol or only ends
    /// the interactive placement command after AD returns from its native move.
    /// </summary>
    public bool DeletePlacedComponentOnEscape { get; init; } = true;
    /// <summary>
    /// Keep placing the same verified component until Esc is pressed.
    /// </summary>
    public bool ContinuousPlacement { get; init; }
    /// <summary>
    /// Optional locally generated libraries. Both paths must be supplied together;
    /// the AD bridge publishes these files verbatim for dense BGA packages.
    /// </summary>
    public string? PrebuiltSchematicLibraryPath { get; init; }
    public string? PrebuiltPcbLibraryPath { get; init; }
    public bool PrebuiltLibrariesDirectlyValidated { get; init; }
    public string? PrebuiltValidationReportPath { get; init; }
    /// <summary>
    /// Reuse the already published unified libraries for a placement whose
    /// component content and library generator version are known to match.
    /// </summary>
    public bool ReusePublishedLibraries { get; init; }
    /// <summary>
    /// The verified unified-library pair that contains the reusable component.
    /// It is used as the source when the AD bridge publishes to another project.
    /// </summary>
    public string? PublishedSchematicLibraryPath { get; init; }
    public string? PublishedPcbLibraryPath { get; init; }
    public string? PublishedFootprint { get; init; }
    /// <summary>Null follows the active AD project. Explicit targets must be a pair in the same directory.</summary>
    public UnifiedAltiumLibraryPaths? TargetLibraries { get; init; }
    public string? TargetProject { get; init; }
    public string? SelectedFootprint { get; init; }
    public bool SelectedFootprintFromFile { get; init; }
}

public sealed class ImportJobPolicyException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}
