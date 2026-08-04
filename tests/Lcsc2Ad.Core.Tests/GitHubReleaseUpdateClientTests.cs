using System.Net;
using System.Security.Cryptography;
using System.Text;
using Lcsc2Ad.Core.Updates;

namespace Lcsc2Ad.Core.Tests;

public sealed class GitHubReleaseUpdateClientTests
{
    [Fact]
    public async Task CheckAsync_SelectsCrditoInstallerAndDetectsNewerVersion()
    {
        var digest = new string('a', 64);
        using var httpClient = new HttpClient(new DelegateHandler(request =>
        {
            Assert.Equal("https://api.github.com/repos/AROLLCHEN/CRDITO-Releases/releases/latest", request.RequestUri?.AbsoluteUri);
            Assert.Contains(request.Headers.UserAgent, value => value.Product?.Name == "CRDITO-Updater");
            return JsonResponse($$"""
                {
                  "tag_name": "v1.2.0",
                  "name": "CRDITO 1.2.0",
                  "body": "更新说明",
                  "html_url": "https://github.com/AROLLCHEN/CRDITO-Releases/releases/tag/v1.2.0",
                  "published_at": "2026-07-31T10:00:00Z",
                  "assets": [
                    {
                      "name": "CRDITO-Setup-1.2.0-win-x64.exe",
                      "browser_download_url": "https://github.com/AROLLCHEN/CRDITO-Releases/releases/download/v1.2.0/CRDITO-Setup-1.2.0-win-x64.exe",
                      "size": 1234,
                      "digest": "sha256:{{digest}}"
                    }
                  ]
                }
                """
            );
        }));
        var client = new GitHubReleaseUpdateClient(httpClient);

        var result = await client.CheckAsync(new Version(1, 0, 4, 0));

        Assert.True(result.IsUpdateAvailable);
        Assert.Equal(new Version(1, 2, 0), result.LatestRelease.Version);
        Assert.Equal("CRDITO-Setup-1.2.0-win-x64.exe", result.LatestRelease.InstallerName);
        Assert.Equal(digest, result.LatestRelease.InstallerSha256);
        Assert.True(result.LatestRelease.CanInstallSecurely);
    }

    [Theory]
    [InlineData("v1.0.4", "1.0.4.0")]
    [InlineData("1.0.4+build.7", "1.0.4")]
    public async Task CheckAsync_TreatsEquivalentVersionShapesAsCurrent(string tag, string current)
    {
        using var httpClient = new HttpClient(new DelegateHandler(_ => JsonResponse($$"""
            {
              "tag_name": "{{tag}}",
              "html_url": "https://github.com/AROLLCHEN/CRDITO-Releases/releases/tag/{{tag}}",
              "assets": []
            }
            """)));
        var client = new GitHubReleaseUpdateClient(httpClient);

        var result = await client.CheckAsync(Version.Parse(current));

        Assert.False(result.IsUpdateAvailable);
    }

    [Fact]
    public async Task CheckAsync_FallsBackToReleaseRedirectWhenApiIsRateLimited()
    {
        using var httpClient = new HttpClient(new DelegateHandler(request =>
        {
            var uri = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (uri.Contains("api.github.com", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.Forbidden);
            }

            if (uri.EndsWith("/releases/latest", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    RequestMessage = new HttpRequestMessage(
                        HttpMethod.Get,
                        "https://github.com/AROLLCHEN/CRDITO-Releases/releases/tag/v1.0.5")
                };
            }

            if (uri.Contains("CRDITO-Setup", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent([1, 2, 3])
            };
        }));
        var client = new GitHubReleaseUpdateClient(httpClient);

        var result = await client.CheckAsync(new Version(1, 0, 4, 0));

        Assert.True(result.IsUpdateAvailable);
        Assert.Equal(new Version(1, 0, 5), result.LatestRelease.Version);
        Assert.Equal("LCSC2AD-Setup-1.0.5-win-x64.exe", result.LatestRelease.InstallerName);
        Assert.NotNull(result.LatestRelease.ChecksumDownloadUri);
        Assert.True(result.LatestRelease.CanInstallSecurely);
    }

    [Fact]
    public async Task DownloadInstallerAsync_UsesSidecarChecksumAndReportsCompletion()
    {
        var installerBytes = Encoding.UTF8.GetBytes("verified CRDITO installer");
        var digest = Convert.ToHexString(SHA256.HashData(installerBytes)).ToLowerInvariant();
        using var httpClient = new HttpClient(new DelegateHandler(request =>
        {
            if (request.RequestUri?.AbsolutePath.EndsWith(".sha256", StringComparison.Ordinal) == true)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent($"{digest}  CRDITO-Setup-1.1.0-win-x64.exe")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new ByteArrayContent(installerBytes)
            };
        }));
        var client = new GitHubReleaseUpdateClient(httpClient);
        var release = CreateRelease(
            installerSha256: null,
            checksumUri: new Uri("https://github.com/update.exe.sha256"));
        var progressValues = new List<UpdateDownloadProgress>();
        var progress = new InlineProgress<UpdateDownloadProgress>(progressValues.Add);
        var directory = Path.Combine(Path.GetTempPath(), "Lcsc2Ad.UpdateTests", Guid.NewGuid().ToString("N"));

        try
        {
            var path = await client.DownloadInstallerAsync(release, directory, progress);

            Assert.Equal(installerBytes, await File.ReadAllBytesAsync(path));
            Assert.Contains(progressValues, value => value.Percentage == 100);
            Assert.False(File.Exists(path + ".download"));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    [Fact]
    public async Task DownloadInstallerAsync_RejectsMismatchedChecksumAndRemovesPartialFile()
    {
        using var httpClient = new HttpClient(new DelegateHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("tampered")
        }));
        var client = new GitHubReleaseUpdateClient(httpClient);
        var release = CreateRelease(installerSha256: new string('0', 64), checksumUri: null);
        var directory = Path.Combine(Path.GetTempPath(), "Lcsc2Ad.UpdateTests", Guid.NewGuid().ToString("N"));

        try
        {
            var exception = await Assert.ThrowsAsync<InvalidDataException>(() =>
                client.DownloadInstallerAsync(release, directory));

            Assert.Contains("SHA-256", exception.Message);
            Assert.False(File.Exists(Path.Combine(directory, release.InstallerName! + ".download")));
        }
        finally
        {
            if (Directory.Exists(directory))
            {
                Directory.Delete(directory, true);
            }
        }
    }

    private static UpdateRelease CreateRelease(string? installerSha256, Uri? checksumUri) => new(
        new Version(1, 1, 0),
        "v1.1.0",
        "CRDITO 1.1.0",
        "测试更新",
        new Uri("https://github.com/AROLLCHEN/CRDITO-Releases/releases/tag/v1.1.0"),
        DateTimeOffset.UtcNow,
        "CRDITO-Setup-1.1.0-win-x64.exe",
        new Uri("https://github.com/update.exe"),
        null,
        installerSha256,
        checksumUri);

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json")
    };

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(handler(request));
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
    }
}
