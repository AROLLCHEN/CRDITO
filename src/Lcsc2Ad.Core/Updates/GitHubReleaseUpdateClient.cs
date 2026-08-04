using System.Net.Http.Headers;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Lcsc2Ad.Core.Updates;

public sealed class GitHubReleaseUpdateClient
{
    public const string DefaultOwner = "AROLLCHEN";
    public const string DefaultRepository = "CRDITO-Releases";

    private static readonly Regex Sha256Pattern = new(
        "(?<![0-9a-fA-F])[0-9a-fA-F]{64}(?![0-9a-fA-F])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private readonly HttpClient _httpClient;
    private readonly string _owner;
    private readonly string _repository;

    public GitHubReleaseUpdateClient(
        HttpClient httpClient,
        string owner = DefaultOwner,
        string repository = DefaultRepository)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _owner = string.IsNullOrWhiteSpace(owner) ? throw new ArgumentException("GitHub 所有者不能为空。", nameof(owner)) : owner;
        _repository = string.IsNullOrWhiteSpace(repository) ? throw new ArgumentException("GitHub 仓库不能为空。", nameof(repository)) : repository;
    }

    public async Task<UpdateCheckResult> CheckAsync(Version currentVersion, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(currentVersion);

        using var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"https://api.github.com/repos/{Uri.EscapeDataString(_owner)}/{Uri.EscapeDataString(_repository)}/releases/latest");
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("CRDITO-Updater", FormatVersion(currentVersion)));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        request.Headers.Add("X-GitHub-Api-Version", "2022-11-28");

        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests or HttpStatusCode.NotFound)
        {
            return await CheckFromReleaseRedirectAsync(currentVersion, cancellationToken).ConfigureAwait(false);
        }

        response.EnsureSuccessStatusCode();

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        var payload = await JsonSerializer.DeserializeAsync<GitHubReleasePayload>(stream, cancellationToken: cancellationToken)
            .ConfigureAwait(false)
            ?? throw new InvalidDataException("GitHub Release 返回了空数据。");

        var latestVersion = ParseVersion(payload.TagName)
            ?? throw new InvalidDataException($"无法识别 Release 版本号：{payload.TagName}");
        var assets = payload.Assets ?? [];
        var installer = SelectInstaller(assets, latestVersion);
        var checksum = installer is null
            ? null
            : assets.FirstOrDefault(asset =>
                string.Equals(asset.Name, installer.Name + ".sha256", StringComparison.OrdinalIgnoreCase));

        var release = new UpdateRelease(
            latestVersion,
            payload.TagName ?? $"v{FormatVersion(latestVersion)}",
            string.IsNullOrWhiteSpace(payload.Name) ? $"CRDITO {FormatVersion(latestVersion)}" : payload.Name.Trim(),
            payload.Body?.Trim() ?? string.Empty,
            ParseHttpsUri(payload.HtmlUrl),
            payload.PublishedAt,
            installer?.Name,
            ParseHttpsUri(installer?.BrowserDownloadUrl),
            installer?.Size,
            NormalizeSha256(installer?.Digest),
            ParseHttpsUri(checksum?.BrowserDownloadUrl));

        return new UpdateCheckResult(
            currentVersion,
            release,
            CompareVersions(latestVersion, currentVersion) > 0);
    }

    private async Task<UpdateCheckResult> CheckFromReleaseRedirectAsync(
        Version currentVersion,
        CancellationToken cancellationToken)
    {
        var latestReleaseUri = new Uri($"https://github.com/{Uri.EscapeDataString(_owner)}/{Uri.EscapeDataString(_repository)}/releases/latest");
        using var request = CreateGitHubRequest(HttpMethod.Get, latestReleaseUri, "text/html");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            throw new UpdateSourceUnavailableException(
                "GitHub 更新仓库当前不可公开访问。请将 Release 所在仓库设为公开后重试。");
        }

        response.EnsureSuccessStatusCode();

        var releasePageUri = response.RequestMessage?.RequestUri ?? latestReleaseUri;
        var tagName = ExtractReleaseTag(releasePageUri)
            ?? throw new InvalidDataException("GitHub 最新版本地址中没有可识别的版本标签。");
        var latestVersion = ParseVersion(tagName)
            ?? throw new InvalidDataException($"无法识别 Release 版本号：{tagName}");
        var versionText = FormatVersion(latestVersion);
        var candidateNames = new[]
        {
            $"CRDITO-Setup-{versionText}-win-x64.exe",
            $"LCSC2AD-Setup-{versionText}-win-x64.exe"
        };

        AssetProbe? installer = null;
        foreach (var candidateName in candidateNames)
        {
            var candidateUri = BuildReleaseAssetUri(tagName, candidateName);
            var probe = await ProbeAssetAsync(candidateName, candidateUri, cancellationToken).ConfigureAwait(false);
            if (probe is not null)
            {
                installer = probe;
                break;
            }
        }

        AssetProbe? checksum = null;
        if (installer is not null)
        {
            var checksumName = installer.Name + ".sha256";
            checksum = await ProbeAssetAsync(
                    checksumName,
                    BuildReleaseAssetUri(tagName, checksumName),
                    cancellationToken)
                .ConfigureAwait(false);
        }

        var release = new UpdateRelease(
            latestVersion,
            tagName,
            $"CRDITO {versionText}",
            "GitHub API 当前受到访问频率限制。更新内容可在发布页查看。",
            releasePageUri,
            null,
            installer?.Name,
            installer?.DownloadUri,
            installer?.Size,
            null,
            checksum?.DownloadUri);

        return new UpdateCheckResult(
            currentVersion,
            release,
            CompareVersions(latestVersion, currentVersion) > 0);
    }

    public async Task<string> DownloadInstallerAsync(
        UpdateRelease release,
        string destinationDirectory,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(release);
        if (release.InstallerDownloadUri is null || string.IsNullOrWhiteSpace(release.InstallerName))
        {
            throw new InvalidOperationException("此 Release 没有可用的 Windows x64 安装包。");
        }

        var expectedSha256 = release.InstallerSha256;
        if (expectedSha256 is null && release.ChecksumDownloadUri is not null)
        {
            expectedSha256 = await DownloadChecksumAsync(release.ChecksumDownloadUri, cancellationToken).ConfigureAwait(false);
        }

        if (expectedSha256 is null)
        {
            throw new InvalidDataException("Release 未提供 SHA-256，已阻止安装未经校验的更新包。");
        }

        Directory.CreateDirectory(destinationDirectory);
        var safeFileName = Path.GetFileName(release.InstallerName);
        if (string.IsNullOrWhiteSpace(safeFileName) || !string.Equals(safeFileName, release.InstallerName, StringComparison.Ordinal))
        {
            throw new InvalidDataException("安装包文件名无效。");
        }

        var destinationPath = Path.Combine(destinationDirectory, safeFileName);
        if (File.Exists(destinationPath) &&
            string.Equals(await ComputeSha256Async(destinationPath, cancellationToken).ConfigureAwait(false), expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            progress?.Report(new UpdateDownloadProgress(release.InstallerSize ?? new FileInfo(destinationPath).Length, release.InstallerSize, 100));
            return destinationPath;
        }

        var partialPath = destinationPath + ".download";
        try
        {
            using var request = CreateGitHubRequest(HttpMethod.Get, release.InstallerDownloadUri, "application/octet-stream");
            using var response = await _httpClient.SendAsync(
                    request,
                    HttpCompletionOption.ResponseHeadersRead,
                    cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();

            var totalBytes = response.Content.Headers.ContentLength ?? release.InstallerSize;
            await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            await using var output = new FileStream(
                partialPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                128 * 1024,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            var buffer = new byte[128 * 1024];
            long receivedBytes = 0;
            int read;
            while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                hash.AppendData(buffer, 0, read);
                receivedBytes += read;
                int? percentage = totalBytes is > 0
                    ? (int)Math.Clamp(receivedBytes * 100 / totalBytes.Value, 0, 100)
                    : null;
                progress?.Report(new UpdateDownloadProgress(receivedBytes, totalBytes, percentage));
            }

            await output.FlushAsync(cancellationToken).ConfigureAwait(false);
            await output.DisposeAsync().ConfigureAwait(false);
            var actualSha256 = Convert.ToHexString(hash.GetHashAndReset()).ToLowerInvariant();
            if (!string.Equals(actualSha256, expectedSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("更新包 SHA-256 校验失败，文件可能不完整或已被篡改。");
            }

            File.Move(partialPath, destinationPath, true);
            progress?.Report(new UpdateDownloadProgress(receivedBytes, totalBytes, 100));
            return destinationPath;
        }
        catch
        {
            TryDelete(partialPath);
            throw;
        }
    }

    public static Version? ParseVersion(string? tagName)
    {
        if (string.IsNullOrWhiteSpace(tagName))
        {
            return null;
        }

        var value = tagName.Trim();
        if (value.StartsWith('v') || value.StartsWith('V'))
        {
            value = value[1..];
        }

        var suffixIndex = value.IndexOfAny(['-', '+']);
        if (suffixIndex >= 0)
        {
            value = value[..suffixIndex];
        }

        return Version.TryParse(value, out var version) && version.Major >= 0
            ? version
            : null;
    }

    public static int CompareVersions(Version left, Version right)
    {
        ArgumentNullException.ThrowIfNull(left);
        ArgumentNullException.ThrowIfNull(right);
        var leftParts = NormalizeVersionParts(left);
        var rightParts = NormalizeVersionParts(right);
        for (var index = 0; index < leftParts.Length; index++)
        {
            var comparison = leftParts[index].CompareTo(rightParts[index]);
            if (comparison != 0)
            {
                return comparison;
            }
        }

        return 0;
    }

    public static string FormatVersion(Version version)
    {
        ArgumentNullException.ThrowIfNull(version);
        return version.Revision > 0
            ? $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}.{version.Revision}"
            : $"{version.Major}.{version.Minor}.{Math.Max(0, version.Build)}";
    }

    private async Task<string?> DownloadChecksumAsync(Uri uri, CancellationToken cancellationToken)
    {
        using var request = CreateGitHubRequest(HttpMethod.Get, uri, "application/octet-stream");
        using var response = await _httpClient.SendAsync(request, cancellationToken).ConfigureAwait(false);
        response.EnsureSuccessStatusCode();
        var text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        return NormalizeSha256(text);
    }

    private async Task<AssetProbe?> ProbeAssetAsync(string name, Uri uri, CancellationToken cancellationToken)
    {
        using var request = CreateGitHubRequest(HttpMethod.Get, uri, "application/octet-stream");
        using var response = await _httpClient.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            return null;
        }

        response.EnsureSuccessStatusCode();
        return new AssetProbe(name, uri, response.Content.Headers.ContentLength);
    }

    private HttpRequestMessage CreateGitHubRequest(HttpMethod method, Uri uri, string accept)
    {
        var request = new HttpRequestMessage(method, uri);
        request.Headers.UserAgent.Add(new ProductInfoHeaderValue("CRDITO-Updater", "1.0"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue(accept));
        return request;
    }

    private Uri BuildReleaseAssetUri(string tagName, string assetName) => new(
        $"https://github.com/{Uri.EscapeDataString(_owner)}/{Uri.EscapeDataString(_repository)}/releases/download/" +
        $"{Uri.EscapeDataString(tagName)}/{Uri.EscapeDataString(assetName)}");

    private static string? ExtractReleaseTag(Uri releasePageUri)
    {
        var segments = releasePageUri.AbsolutePath
            .Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var index = 0; index < segments.Length - 1; index++)
        {
            if (string.Equals(segments[index], "tag", StringComparison.OrdinalIgnoreCase))
            {
                return Uri.UnescapeDataString(segments[index + 1]);
            }
        }

        return null;
    }

    private static GitHubAssetPayload? SelectInstaller(IReadOnlyList<GitHubAssetPayload> assets, Version version)
    {
        var versionText = FormatVersion(version);
        var preferredNames = new[]
        {
            $"CRDITO-Setup-{versionText}-win-x64.exe",
            $"LCSC2AD-Setup-{versionText}-win-x64.exe"
        };

        foreach (var name in preferredNames)
        {
            var exact = assets.FirstOrDefault(asset => string.Equals(asset.Name, name, StringComparison.OrdinalIgnoreCase));
            if (exact is not null)
            {
                return exact;
            }
        }

        return assets.FirstOrDefault(asset =>
            asset.Name is not null &&
            asset.Name.EndsWith("-win-x64.exe", StringComparison.OrdinalIgnoreCase) &&
            asset.Name.Contains("Setup", StringComparison.OrdinalIgnoreCase));
    }

    private static string? NormalizeSha256(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var match = Sha256Pattern.Match(value);
        return match.Success ? match.Value.ToLowerInvariant() : null;
    }

    private static Uri? ParseHttpsUri(string? value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == Uri.UriSchemeHttps
            ? uri
            : null;

    private static int[] NormalizeVersionParts(Version version) =>
        [version.Major, version.Minor, Math.Max(0, version.Build), Math.Max(0, version.Revision)];

    private static async Task<string> ComputeSha256Async(string path, CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            128 * 1024,
            FileOptions.Asynchronous | FileOptions.SequentialScan);
        var digest = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(digest).ToLowerInvariant();
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class GitHubReleasePayload
    {
        [JsonPropertyName("tag_name")]
        public string? TagName { get; init; }

        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("body")]
        public string? Body { get; init; }

        [JsonPropertyName("html_url")]
        public string? HtmlUrl { get; init; }

        [JsonPropertyName("published_at")]
        public DateTimeOffset? PublishedAt { get; init; }

        [JsonPropertyName("assets")]
        public GitHubAssetPayload[]? Assets { get; init; }
    }

    private sealed class GitHubAssetPayload
    {
        [JsonPropertyName("name")]
        public string? Name { get; init; }

        [JsonPropertyName("browser_download_url")]
        public string? BrowserDownloadUrl { get; init; }

        [JsonPropertyName("size")]
        public long? Size { get; init; }

        [JsonPropertyName("digest")]
        public string? Digest { get; init; }
    }

    private sealed record AssetProbe(string Name, Uri DownloadUri, long? Size);
}

public sealed record UpdateCheckResult(
    Version CurrentVersion,
    UpdateRelease LatestRelease,
    bool IsUpdateAvailable);

public sealed record UpdateRelease(
    Version Version,
    string TagName,
    string Name,
    string ReleaseNotes,
    Uri? ReleasePageUri,
    DateTimeOffset? PublishedAt,
    string? InstallerName,
    Uri? InstallerDownloadUri,
    long? InstallerSize,
    string? InstallerSha256,
    Uri? ChecksumDownloadUri)
{
    public bool HasInstaller => InstallerDownloadUri is not null && !string.IsNullOrWhiteSpace(InstallerName);
    public bool HasIntegrityCheck => InstallerSha256 is not null || ChecksumDownloadUri is not null;
    public bool CanInstallSecurely => HasInstaller && HasIntegrityCheck;
}

public sealed record UpdateDownloadProgress(long ReceivedBytes, long? TotalBytes, int? Percentage);

public sealed class UpdateSourceUnavailableException(string message) : InvalidOperationException(message);
