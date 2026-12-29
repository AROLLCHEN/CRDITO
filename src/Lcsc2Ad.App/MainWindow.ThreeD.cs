using System.Diagnostics;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Animation;
using System.Windows.Media.Media3D;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
using LeyLine.IO;
using Lcsc2Ad.App.Theming;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Core.Updates;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

public partial class MainWindow
{
    private ComponentRecord? _scenePart;
    private OpenGlModelPreviewHost? _sceneHost;
    private Task _sceneTask = Task.CompletedTask;

    private Task DrawThreeDPreviewAsync()
    {
        var part = _viewModel.SelectedComponent;
        var host = ActiveThreeDPreview;
        var visible = _interfaceMode == InterfaceMode.Compact
            ? CompactPreviewTabs.SelectedIndex == 3
            : IsQuadView || PreviewTabs.SelectedIndex == 2;
        if (!visible)
        {
            if (!_sceneTask.IsCompleted) _threeDPreviewCancellation?.Cancel();
            if (!_hasThreeDModel) _scenePart = null;
            if (_threeDLoading) SetThreeDLoading(false);
            return Task.CompletedTask;
        }
        if (part != null && ReferenceEquals(part, _scenePart) && ReferenceEquals(host, _sceneHost) &&
            (!_sceneTask.IsCompleted || _hasThreeDModel)) return _sceneTask;
        _scenePart = part;
        _sceneHost = host;
        return _sceneTask = LoadThreeDSceneAsync();
    }

    private async Task LoadThreeDSceneAsync()
    {
        var loadStarted = Stopwatch.GetTimestamp();
        _threeDPreviewCancellation?.Cancel();
        _threeDPreviewCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        var cancellationToken = cancellation.Token;
        _threeDPreviewCancellation = cancellation;
        var preview = ActiveThreeDPreview;

        var selected = _viewModel.SelectedComponent;
        var stepPath = selected?.ThreeDModel?.LocalPath;
        var modelPlacement = selected?.ThreeDModel?.Placement;
        try
        {
            if (string.IsNullOrWhiteSpace(stepPath) || new FileInfo(stepPath) is not { Exists: true } file)
            {
                preview.ClearScene();
                _hasThreeDModel = false;
            var pending = selected?.ModelVersion == JlcEdaOnlineProvider.GeometryVersion;
            SetThreeDLoading(pending && _viewModel.DownloadingStep);
            SetThreeDStatus(selected is null ? "请选择器件" : pending
                ? _viewModel.DownloadingStep ? "3D 模型加载中…" : "3D 模型下载失败，请重试"
                : "当前器件没有可预览的 STEP 模型");
                return;
            }

            var prepared = _sceneCache.TryGetReady(file, modelPlacement);
            if (prepared == null)
            {
                preview.ClearScene();
                _hasThreeDModel = false;
                SetThreeDLoading(true);
                SetThreeDStatus("3D 模型加载中…", "3D 模型加载中：正在解析并三角化 STEP 模型…");
                prepared = await Task.Run(() => _sceneCache.Get(stepPath, modelPlacement, cancellationToken), cancellationToken);
            }
            var preparedScene = prepared.Scene;
            cancellationToken.ThrowIfCancellationRequested();
            if (_threeDPreviewCancellation != cancellation ||
                !string.Equals(_viewModel.SelectedComponent?.SourcePartId, selected?.SourcePartId, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            preview.SetScene(preparedScene);
            _hasThreeDModel = true;
            var loadElapsed = Stopwatch.GetElapsedTime(loadStarted);
            SetThreeDLoading(false);
            SetThreeDStatus(
                "3D 模型已加载",
                $"{selected!.SourcePartId} · {preparedScene.VertexCount:N0} 顶点 · {preparedScene.TriangleCount:N0} 三角面 · {prepared.Materials} 个材质组 · {prepared.Source} · OpenGL VBO/EBO · 加载 {loadElapsed.TotalSeconds:F1}s");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // 新选择已经取代当前三角化任务。
        }
        catch (Exception exception)
        {
            if (_threeDPreviewCancellation != cancellation) return;
            _hasThreeDModel = false;
            SetThreeDLoading(false);
            SetThreeDStatus("3D 模型无法加载", $"3D 预览失败：{exception.GetBaseException().Message}");
        }
    }

    private void SetThreeDStatus(string releaseStatus, string? debugStatus = null)
    {
        _threeDReleaseStatus = releaseStatus;
        _threeDDebugStatus = debugStatus;
        UpdateThreeDStatus();
    }

    private void UpdateThreeDStatus()
    {
        ThreeDStatusText.Text = _viewModel.ShowDebugInformation && !string.IsNullOrWhiteSpace(_threeDDebugStatus)
            ? _threeDDebugStatus
            : _threeDReleaseStatus;
    }

    private void SetThreeDLoading(bool isLoading)
    {
        _threeDLoading = isLoading;
        var visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        ThreeDLoadingOverlay.Visibility = visibility;
        QuadThreeDLoadingOverlay.Visibility = visibility;
        CompactThreeDLoadingOverlay.Visibility = visibility;
        UpdateThreeDPreviewHostVisibility();
    }

    private void UpdateThreeDPreviewHostVisibility()
    {
        // WindowsFormsHost owns a native child window that always renders above
        // WPF overlays. Keep it hidden while a WPF overlay is open.
        var empty = !_threeDLoading && !_hasThreeDModel;
        QuadThreeDEmpty.Visibility = CompactThreeDEmpty.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        QuadThreeDControls.IsEnabled = CompactThreeDControls.IsEnabled = ThreeDControls.IsEnabled = _hasThreeDModel && !_threeDLoading;
        var visibility = _shortcutSettingsOpen || _shortcutCaptureAction is not null || _threeDLoading || empty
            ? Visibility.Hidden
            : Visibility.Visible;
        ThreeDPreview.Visibility = visibility;
        QuadThreeDPreview.Visibility = visibility;
        CompactThreeDPreview.Visibility = visibility;
    }

    private void ThreeDView_OnClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string view } || !_hasThreeDModel)
        {
            return;
        }

        ActiveThreeDPreview.SetView(view);
    }

    private void QuadCamera_Resized(object sender, SizeChangedEventArgs e)
    {
        // Do not scale down hit targets when the inspector takes a column.
        var full = e.NewSize.Width >= 210;
        QuadViewPicker.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        foreach (var button in QuadThreeDControls.Children.OfType<Button>())
        {
            var common = button.Tag is "Iso" or "Top" or "Bottom";
            button.Visibility = full || (common && e.NewSize.Width >= 162)
                ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ViewPicker_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button picker) return;
        var menu = new ContextMenu { PlacementTarget = picker, Placement = PlacementMode.Bottom };
        var controls = picker == QuadViewPicker ? QuadThreeDControls : CompactThreeDControls;
        foreach (var button in controls.Children.OfType<Button>())
        {
            var entry = new MenuItem { Header = button.ToolTip, IsEnabled = _hasThreeDModel };
            entry.Click += (_, _) => ThreeDView_OnClick(button, e);
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }

    private void ConfigureThreeDControls(StackPanel panel)
    {
        panel.Children.Clear();
        var wide = panel == ThreeDControls;
        foreach (var (label, view) in new[] { ("等轴","Iso"), ("顶","Top"), ("底","Bottom"), ("前","Front"),
                                              ("后","Back"), ("左","Left"), ("右","Right") })
        {
            var button = new Button
            {
                Content = label, Tag = view, ToolTip = label + "视图",
                Padding = new Thickness(wide ? 8 : 4, 1, wide ? 8 : 4, 1),
                Width = panel == QuadThreeDControls ? (view == "Iso" ? 40 : 26) : double.NaN,
                MinHeight = wide ? 26 : 24, Margin = new Thickness(0,0,2,0)
            };
            button.Click += ThreeDView_OnClick;
            panel.Children.Add(button);
        }
    }
}
