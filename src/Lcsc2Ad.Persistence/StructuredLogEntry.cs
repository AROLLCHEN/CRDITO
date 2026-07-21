namespace Lcsc2Ad.Persistence;

public sealed record StructuredLogEntry
{
    public DateTimeOffset Timestamp { get; init; } = DateTimeOffset.UtcNow;
    public required string ApplicationVersion { get; init; }
    public required string Level { get; init; }
    public required string Operation { get; init; }
    public required string CorrelationId { get; init; }
    public string? JobId { get; init; }
    public string? SourcePartId { get; init; }
    public string? Provider { get; init; }
    public long? DurationMs { get; init; }
    public required string Result { get; init; }
    public string? ErrorCode { get; init; }
    public string? Message { get; init; }
    public IReadOnlyDictionary<string, object?> Properties { get; init; } = new Dictionary<string, object?>();
}
