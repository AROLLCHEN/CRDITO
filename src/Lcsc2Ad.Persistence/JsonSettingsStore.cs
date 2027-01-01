using System.Text.Json;

namespace Lcsc2Ad.Persistence;

public sealed class JsonSettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true
    };

    private readonly string _settingsPath;
    private readonly string _defaultLibraryRoot;

    public JsonSettingsStore(AppDataPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        paths.EnsureCreated();
        _settingsPath = Path.Combine(paths.Config, "settings.json");
        _defaultLibraryRoot = paths.Libraries;
    }

    public async Task<AppSettings> LoadAsync(CancellationToken cancellationToken = default)
    {
        if (!File.Exists(_settingsPath))
        {
            return new AppSettings { LibraryRoot = _defaultLibraryRoot };
        }

        await using var stream = new FileStream(
            _settingsPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 4096,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        return await JsonSerializer.DeserializeAsync<AppSettings>(stream, JsonOptions, cancellationToken).ConfigureAwait(false)
            ?? throw new InvalidDataException("设置文件内容为空或格式无效。");
    }

    public async Task SaveAsync(AppSettings settings, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(settings);
        Validate(settings);

        var tempPath = Path.Combine(
            Path.GetDirectoryName(_settingsPath)!,
            $".{Path.GetFileName(_settingsPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await JsonSerializer.SerializeAsync(stream, settings, JsonOptions, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
            }

            if (File.Exists(_settingsPath) && !File.Exists(_settingsPath+".before-versions") && settings.SchemaVersion>=6)
            {
                using var old = JsonDocument.Parse(await File.ReadAllBytesAsync(_settingsPath,cancellationToken).ConfigureAwait(false));
                if (!old.RootElement.TryGetProperty("schemaVersion",out var version) || version.GetInt32()<6)
                    File.Copy(_settingsPath,_settingsPath+".before-versions");
            }
            File.Move(tempPath, _settingsPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                File.Delete(tempPath);
            }
        }
    }

    private static void Validate(AppSettings settings)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.SupplyCacheSeconds);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(settings.MetadataCacheHours);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.SelectedSource);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.LibraryRoot);
        _ = Path.GetFullPath(settings.LibraryRoot);
    }
}
