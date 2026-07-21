using Lcsc2Ad.Core.Jobs;
using Lcsc2Ad.Core.Versioning;

namespace Lcsc2Ad.Ipc;

public sealed record ImportJobManifest(
    string JobId,
    JobState State,
    DateTimeOffset CreatedAt,
    string Source,
    string SourcePartId,
    string ComponentName,
    int PinCount,
    int PadCount,
    int SymbolPrimitiveCount,
    int FootprintPrimitiveCount,
    string ContentHash,
    ImportConflictPolicy ConflictPolicy = ImportConflictPolicy.CreateNewVersion,
    IReadOnlyList<ComponentChange>? Differences = null,
    string SchemaVersion = AltiumBridgeSerializer.SchemaVersion);
