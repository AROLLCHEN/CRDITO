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
    private readonly Dictionary<(string Id, Uri Url), BitmapImage> _decodedPhotos = new();

    private async Task LoadProductPhotoAsync(ComponentRecord? component)
    {
        _productPhotoCancellation?.Cancel();
        _productPhotoCancellation?.Dispose();
        var cancellation = new CancellationTokenSource();
        _productPhotoCancellation = cancellation;
        ProductPhoto.Source = null;
        CompactProductPhoto.Source = null;

        if (!TryGetProductPhotoUri(component, out var uri))
        {
            SetProductPhotoLoading(false);
            SetProductPhotoPlaceholder(component is null ? "请选择器件" : "当前器件没有嘉立创实物图");
            Interlocked.CompareExchange(ref _productPhotoCancellation, null, cancellation);
            cancellation.Dispose();
            return;
        }

        try
        {
            var key = (component!.SourcePartId, uri);
            if (_decodedPhotos.TryGetValue(key, out var cached))
            {
                ShowProductPhoto(cached);
                return;
            }
            SetProductPhotoLoading(true);
            SetProductPhotoPlaceholder("正在加载嘉立创实物图");
            var bytes = await ReadProductPhotoAsync(component!, uri, cancellation.Token);
            cancellation.Token.ThrowIfCancellationRequested();
            if (_productPhotoCancellation != cancellation || !IsCurrentComponent(component!))
            {
                return;
            }

            if (bytes.Length == 0)
            {
                SetProductPhotoPlaceholder("本地暂无实物图");
                return;
            }
            var bitmap = await Task.Run(() => DecodeProductPhoto(bytes), cancellation.Token);
            if (_productPhotoCancellation != cancellation || !IsCurrentComponent(component)) return;
            if (_decodedPhotos.Count >= 4) _decodedPhotos.Remove(_decodedPhotos.Keys.First());
            _decodedPhotos[key] = bitmap;
            ShowProductPhoto(bitmap);
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
        {
            // A newer selected component superseded this request.
        }
        catch
        {
            if (_productPhotoCancellation == cancellation && IsCurrentComponent(component!))
            {
                SetProductPhotoPlaceholder("嘉立创实物图加载失败");
            }
        }
        finally
        {
            if (Interlocked.CompareExchange(ref _productPhotoCancellation, null, cancellation) == cancellation)
            {
                SetProductPhotoLoading(false);
            }

            cancellation.Dispose();
        }
    }

    private static BitmapImage DecodeProductPhoto(byte[] bytes)
    {
        using var stream = new MemoryStream(bytes, writable: false);
        var bitmap = new BitmapImage();
        bitmap.BeginInit();
        bitmap.CacheOption = BitmapCacheOption.OnLoad;
        bitmap.DecodePixelWidth = 960;
        bitmap.StreamSource = stream;
        bitmap.EndInit();
        bitmap.Freeze();
        return bitmap;
    }

    private void ShowProductPhoto(BitmapImage bitmap)
    {
        ProductPhoto.Source = CompactProductPhoto.Source = bitmap;
        ProductPhotoPlaceholder.Visibility = CompactProductPhotoPlaceholder.Visibility = Visibility.Collapsed;
    }

    private void SetProductPhotoLoading(bool isLoading)
    {
        ProductPhotoContent.Effect = isLoading ? LoadingBlurEffect : null;
        CompactProductPhotoContent.Effect = isLoading ? LoadingBlurEffect : null;
        var visibility = isLoading ? Visibility.Visible : Visibility.Collapsed;
        ProductPhotoLoadingOverlay.Visibility = visibility;
        CompactProductPhotoLoadingOverlay.Visibility = visibility;
    }

    private static BlurEffect CreateLoadingBlurEffect()
    {
        var effect = new BlurEffect
        {
            Radius = 5,
            KernelType = KernelType.Gaussian,
            RenderingBias = RenderingBias.Performance,
        };
        effect.Freeze();
        return effect;
    }

    private static bool TryGetProductPhotoUri(ComponentRecord? component, out Uri uri) =>
        Uri.TryCreate(component?.ProductImageUrl, UriKind.Absolute, out uri!) &&
        (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps);

    private bool IsCurrentComponent(ComponentRecord component) =>
        string.Equals(_viewModel.SelectedComponent?.Source, component.Source, StringComparison.Ordinal) &&
        string.Equals(_viewModel.SelectedComponent?.SourcePartId, component.SourcePartId, StringComparison.Ordinal);

    private async Task<byte[]> ReadProductPhotoAsync(ComponentRecord component, Uri uri, CancellationToken cancellationToken)
    {
        var identity = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{component.Source}|{component.SourcePartId}|{uri}")))[..16];
        var cachePath = System.IO.Path.Combine(_paths.CachePreviews, $"product-{identity}.img");
        if (File.Exists(cachePath) && new FileInfo(cachePath).Length is > 0 and <= 12 * 1024 * 1024)
        {
            return await File.ReadAllBytesAsync(cachePath, cancellationToken);
        }

        if (_viewModel.IsLocal) return [];
        using var response = await _productPhotoClient.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        response.EnsureSuccessStatusCode();
        if (response.Content.Headers.ContentLength is > 12 * 1024 * 1024)
        {
            throw new InvalidDataException("嘉立创实物图超过 12 MB 限制。");
        }

        await using var input = await response.Content.ReadAsStreamAsync(cancellationToken);
        await using var output = new MemoryStream();
        await input.CopyToAsync(output, cancellationToken);
        if (output.Length == 0 || output.Length > 12 * 1024 * 1024)
        {
            throw new InvalidDataException("嘉立创实物图内容无效。");
        }

        var bytes = output.ToArray();
        await File.WriteAllBytesAsync(cachePath, bytes, cancellationToken);
        return bytes;
    }

    private void SetProductPhotoPlaceholder(string text)
    {
        ProductPhotoPlaceholder.Text = text;
        ProductPhotoPlaceholder.Visibility = Visibility.Visible;
        CompactProductPhotoPlaceholder.Text = text;
        CompactProductPhotoPlaceholder.Visibility = Visibility.Visible;
    }
}
