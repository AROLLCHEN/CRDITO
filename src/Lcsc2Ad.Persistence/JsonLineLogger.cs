using System.Text;
using System.Text.Json;
using Lcsc2Ad.Core.Diagnostics;

namespace Lcsc2Ad.Persistence;

public sealed class JsonLineLogger(AppDataPaths paths, TimeProvider? timeProvider = null) : IAsyncDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly TimeProvider _timeProvider = timeProvider ?? TimeProvider.System;
    private bool _disposed;

    public async Task WriteAsync(StructuredLogEntry entry, CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(entry);
        paths.EnsureCreated();

        var timestamp = entry.Timestamp == default ? _timeProvider.GetUtcNow() : entry.Timestamp;
        var safeEntry = entry with
        {
            Timestamp = timestamp,
            Message = entry.Message is null ? null : SensitiveDataRedactor.Redact(entry.Message),
            Properties = SensitiveDataRedactor.RedactProperties(entry.Properties)
        };
        var json = JsonSerializer.Serialize(safeEntry, JsonOptions);
        var filePath = Path.Combine(paths.Logs, $"lcsc2ad-{timestamp:yyyyMMdd}.jsonl");

        await _writeGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            await using var stream = new FileStream(
                filePath,
                FileMode.Append,
                FileAccess.Write,
                FileShare.Read,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough);
            var bytes = Encoding.UTF8.GetBytes(json + Environment.NewLine);
            await stream.WriteAsync(bytes, cancellationToken).ConfigureAwait(false);
            await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (!_disposed)
        {
            _disposed = true;
            _writeGate.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
