namespace Lcsc2Ad.Core.Diagnostics;

public sealed record AppError(
    string ErrorCode,
    string UserMessage,
    string TechnicalMessage,
    string Operation,
    string? SourcePartId,
    string? JobId,
    DateTimeOffset Timestamp,
    bool Recoverable,
    string SuggestedAction,
    Exception? InnerException = null);
