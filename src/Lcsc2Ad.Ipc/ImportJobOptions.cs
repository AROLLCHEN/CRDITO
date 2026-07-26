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
    /// <summary>
    /// Optional NPNP-generated libraries. Both paths must be supplied together;
    /// the AD bridge publishes these files verbatim for dense BGA packages.
    /// </summary>
    public string? PrebuiltSchematicLibraryPath { get; init; }
    public string? PrebuiltPcbLibraryPath { get; init; }
    public bool PrebuiltLibrariesDirectlyValidated { get; init; }
    public string? PrebuiltValidationReportPath { get; init; }
}

public sealed class ImportJobPolicyException(string code, string message) : InvalidOperationException(message)
{
    public string Code { get; } = code;
}
