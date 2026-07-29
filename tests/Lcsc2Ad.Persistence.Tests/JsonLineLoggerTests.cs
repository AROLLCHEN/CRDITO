using System.Text.Json;
using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.Persistence.Tests;

public sealed class JsonLineLoggerTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lcsc2ad-tests", Guid.NewGuid().ToString("N"));

    [Fact]
    public async Task WriteAsync_ProducesValidJsonLineAndRedactsSecrets()
    {
        var paths = new AppDataPaths(_root);
        await using var logger = new JsonLineLogger(paths);
        var timestamp = new DateTimeOffset(2026, 7, 18, 12, 0, 0, TimeSpan.Zero);
        var entry = new StructuredLogEntry
        {
            Timestamp = timestamp,
            ApplicationVersion = "1.0.0-test",
            Level = "Information",
            Operation = "provider.search",
            CorrelationId = "corr-1",
            Provider = "LCSC",
            DurationMs = 12,
            Result = "success",
            Message = "request?key=topsecret&nonce=123",
            Properties = new Dictionary<string, object?>
            {
                ["api_key"] = "topsecret",
                ["url"] = "https://example.test?signature=abcdef&value=ok"
            }
        };

        await logger.WriteAsync(entry);

        var logPath = Path.Combine(paths.Logs, "lcsc2ad-20260718.jsonl");
        var line = Assert.Single(await File.ReadAllLinesAsync(logPath));
        Assert.DoesNotContain("topsecret", line, StringComparison.Ordinal);
        Assert.DoesNotContain("abcdef", line, StringComparison.Ordinal);
        using var json = JsonDocument.Parse(line);
        Assert.Equal("provider.search", json.RootElement.GetProperty("operation").GetString());
        Assert.Equal("***", json.RootElement.GetProperty("properties").GetProperty("api_key").GetString());
    }

    [Fact]
    public async Task WriteAsync_WhenDisposedDuringQueuedWrites_DoesNotThrow()
    {
        var logger = new JsonLineLogger(new AppDataPaths(_root));
        var writes = Enumerable.Range(0, 32)
            .Select(index => logger.WriteAsync(new StructuredLogEntry
            {
                ApplicationVersion = "test",
                Level = "Information",
                Operation = "shutdown.race",
                CorrelationId = index.ToString(),
                Result = "success"
            }));

        await logger.DisposeAsync();
        await Task.WhenAll(writes);
        await logger.WriteAsync(new StructuredLogEntry
        {
            ApplicationVersion = "test",
            Level = "Information",
            Operation = "shutdown.after-dispose",
            CorrelationId = "final",
            Result = "success"
        });
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }
}
