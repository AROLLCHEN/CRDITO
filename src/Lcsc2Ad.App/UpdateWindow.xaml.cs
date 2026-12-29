using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Windows;
using Lcsc2Ad.Core.Updates;

namespace Lcsc2Ad.App;

public partial class UpdateWindow : Window
{
    private readonly UpdateRelease _release;
    private readonly Func<IProgress<UpdateDownloadProgress>, CancellationToken, Task<string>> _downloadInstallerAsync;
    private CancellationTokenSource? _downloadCancellation;
    private bool _isDownloading;
    private bool _allowClose;

    public UpdateWindow(
        Version currentVersion,
        UpdateRelease release,
        Func<IProgress<UpdateDownloadProgress>, CancellationToken, Task<string>> downloadInstallerAsync)
    {
        InitializeComponent();
        _release = release ?? throw new ArgumentNullException(nameof(release));
        _downloadInstallerAsync = downloadInstallerAsync ?? throw new ArgumentNullException(nameof(downloadInstallerAsync));

        var current = GitHubReleaseUpdateClient.FormatVersion(currentVersion);
        var latest = GitHubReleaseUpdateClient.FormatVersion(release.Version);
        VersionSummaryText.Text = $"当前版本 {current}  ·  最新版本 {latest}";
        LatestVersionText.Text = $"v{latest}";
        ReleaseNotesTextBox.Text = string.IsNullOrWhiteSpace(release.ReleaseNotes)
            ? "此版本没有提供更新说明。"
            : release.ReleaseNotes;
        ReleasePageButton.IsEnabled = release.ReleasePageUri is not null;
        InstallButton.IsEnabled = release.CanInstallSecurely;
        IntegrityStatusText.Text = release.CanInstallSecurely
            ? "安装前校验 SHA-256"
            : release.HasInstaller
                ? "该版本没有校验文件，请从发布页手动下载"
                : "该版本没有可用的 Windows x64 安装包";
        if (!release.CanInstallSecurely)
        {
            IntegrityStatusTextLine.Kind = NoticeKind.Warning;
            InstallButton.Visibility = Visibility.Collapsed;
        }

        Closing += UpdateWindow_OnClosing;
    }

    private async void InstallButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_isDownloading || !_release.CanInstallSecurely)
        {
            return;
        }

        _isDownloading = true;
        _downloadCancellation = new CancellationTokenSource();
        SetDownloadState(true);
        var progress = new Progress<UpdateDownloadProgress>(UpdateProgress);

        try
        {
            var installerPath = await _downloadInstallerAsync(progress, _downloadCancellation.Token);
            DownloadStatusTextLine.Kind = NoticeKind.Success;
            DownloadStatusText.Text = "校验完成，正在启动安装程序…";
            DownloadProgressBar.IsIndeterminate = false;
            DownloadProgressBar.Value = 100;
            Process.Start(new ProcessStartInfo(installerPath) { UseShellExecute = true });
            _allowClose = true;
            Application.Current.Shutdown();
        }
        catch (OperationCanceledException)
        {
            DownloadStatusTextLine.Kind = NoticeKind.Info;
            DownloadStatusText.Text = "下载已取消";
            SetDownloadState(false);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or InvalidDataException)
        {
            DownloadStatusTextLine.Kind = NoticeKind.Error;
            DownloadStatusText.Text = "更新失败";
            SetDownloadState(false);
            Notices.Error(this, exception.Message, "无法完成更新");
        }
        finally
        {
            _downloadCancellation?.Dispose();
            _downloadCancellation = null;
            _isDownloading = false;
        }
    }

    private void UpdateProgress(UpdateDownloadProgress progress)
    {
        DownloadProgressBar.IsIndeterminate = progress.Percentage is null;
        if (progress.Percentage is { } percentage)
        {
            DownloadProgressBar.Value = percentage;
            DownloadStatusText.Text = $"正在下载… {percentage}%";
        }
        else
        {
            DownloadStatusText.Text = "正在下载…";
        }

        DownloadSizeText.Text = progress.TotalBytes is > 0
            ? $"{FormatBytes(progress.ReceivedBytes)} / {FormatBytes(progress.TotalBytes.Value)}"
            : FormatBytes(progress.ReceivedBytes);
    }

    private void SetDownloadState(bool downloading)
    {
        ProgressPanel.Visibility = downloading || DownloadStatusText.Text.Length > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
        InstallButton.IsEnabled = !downloading && _release.CanInstallSecurely;
        ReleasePageButton.IsEnabled = !downloading && _release.ReleasePageUri is not null;
        CancelButton.Content = downloading ? "取消下载" : "稍后";
        DownloadProgressBar.IsIndeterminate = downloading;
        if (downloading)
        {
            DownloadProgressBar.Value = 0;
            DownloadSizeText.Text = "";
            DownloadStatusText.Text = "正在准备下载…";
            DownloadStatusTextLine.Kind = NoticeKind.Busy;
        }
    }

    private void ReleasePageButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_release.ReleasePageUri is null)
        {
            return;
        }

        Process.Start(new ProcessStartInfo(_release.ReleasePageUri.AbsoluteUri) { UseShellExecute = true });
    }

    private void CancelButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_isDownloading)
        {
            _downloadCancellation?.Cancel();
            return;
        }

        _allowClose = true;
        Close();
    }

    private void UpdateWindow_OnClosing(object? sender, CancelEventArgs e)
    {
        if (_isDownloading && !_allowClose)
        {
            e.Cancel = true;
            _downloadCancellation?.Cancel();
        }
    }

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        var value = Math.Max(0, bytes);
        var unit = 0;
        var display = (double)value;
        while (display >= 1024 && unit < units.Length - 1)
        {
            display /= 1024;
            unit++;
        }

        return unit == 0 ? $"{value} {units[unit]}" : $"{display:0.0} {units[unit]}";
    }
}
