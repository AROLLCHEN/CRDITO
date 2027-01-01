using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media.Animation;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.App;

public partial class MainWindow
{
    // The selector is the single source of truth. Slots 1–4 correspond to the
    // existing four surfaces; the inspector can also be pinned next to them.
    private enum DeckView { Quad, Photo, Symbol, Footprint, Model, Parameters }
    private DeckView CurrentView => (DeckView)Math.Max(0, ViewSelector.SelectedIndex);
    private bool IsQuadView => CurrentView == DeckView.Quad;
    private DeckView _lastDetail = DeckView.Symbol;

    // Preserve the persisted single-tab indices from earlier versions.
    private static DeckView FromPreference(int index) => index switch
    {
        1 => DeckView.Footprint, 2 => DeckView.Model, 3 => DeckView.Parameters,
        4 => DeckView.Photo, _ => DeckView.Symbol
    };

    private static int ToPreference(DeckView view) => view == DeckView.Photo ? 4 : (int)view - 2;

    private void SetQuad(bool enabled) =>
        ViewSelector.SelectedIndex = enabled ? 0 : (int)_lastDetail;

    private void PreviewMode_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!IsInitialized || !ReferenceEquals(e.Source, ViewSelector) || ViewSelector.SelectedIndex < 0) return;
        if (!IsQuadView) _lastDetail = CurrentView;
        if (CurrentView == DeckView.Parameters || PreviewDeck.ActualWidth < 824)
            InspectToggle.IsChecked = false;
        if (IsLoaded && SystemParameters.ClientAreaAnimation &&
            ViewSelector.SelectedItem is ListBoxItem tab && tab.Template?.FindName("Rule", tab) is Border rule)
            rule.BeginAnimation(OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromMilliseconds(150))
            {
                FillBehavior = FillBehavior.Stop,
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }
            });
        FocusPane(CurrentView is >= DeckView.Photo and <= DeckView.Model ? ViewSelector.SelectedIndex - 1 : null);
        ArrangeInspector();
        SyncViewMenuState();
        if (IsLoaded) _ = DrawThreeDPreviewAsync();
        ScheduleUserInterfacePreferenceSave();
    }

    private void CopyModelNumber_Click(object sender, RoutedEventArgs e)
    {
        if (_viewModel.SelectedComponent?.ManufacturerPartNumber is not { Length: > 0 } number) return;
        try { Clipboard.SetText(number); }
        catch (System.Runtime.InteropServices.COMException)
        {
            Notices.Warning(this, "剪贴板正忙，请重试。", "复制型号");
        }
    }

    private void ExpandView_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: string tag } && int.TryParse(tag, out var index))
            ViewSelector.SelectedIndex = IsQuadView ? index + 1 : 0;
    }

    // Keep the actual surfaces alive: the selected unit, zoom and camera belong
    // to the existing pane, not a second maximized copy of it.
    private void FocusPane(int? index)
    {
        foreach (var pane in QuadViewPanel.Children.OfType<Border>())
        {
            if (pane.Child is not Grid content ||
                content.Children.OfType<Button>().FirstOrDefault(b => b.Tag is string) is not { } button ||
                !int.TryParse(button.Tag as string, out var slot)) continue;
            var focused = slot == index;
            pane.Visibility = index == null || focused ? Visibility.Visible : Visibility.Collapsed;
            Grid.SetRow(pane, focused ? 0 : slot / 2);
            Grid.SetColumn(pane, focused ? 0 : slot % 2);
            Grid.SetRowSpan(pane, focused ? 2 : 1);
            Grid.SetColumnSpan(pane, focused ? 2 : 1);
            button.Content = focused ? "\uE73F" : "\uE740";
            button.ToolTip = focused ? "恢复四视图 (Esc)" : "放大此视图";
        }
        QueuePreviewRedrawAfterLayout();
    }

    private void Inspect_Changed(object sender, RoutedEventArgs e) => ArrangeInspector();

    private void PreviewDeck_Resized(object sender, SizeChangedEventArgs e) => ArrangeInspector();

    private void ArrangeInspector()
    {
        var wide = PreviewDeck.ActualWidth >= 824;
        var parameters = CurrentView == DeckView.Parameters;
        var open = parameters || InspectToggle.IsChecked == true;
        var full = parameters || open && !wide;
        InspectToggle.Visibility = !parameters && (wide || open) ? Visibility.Visible : Visibility.Collapsed;
        if ((InspectorPane.Visibility == Visibility.Visible) != open)
        {
            InspectorBody.ContentTemplate = open ? (DataTemplate)FindResource("ParameterRows") : null;
            InspectorBody.Content = open ? _viewModel : null;
            InspectorPane.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        }
        InspectorColumn.Width = new GridLength(open && !full ? 264 : 0);
        Grid.SetColumn(InspectorPane, full ? 0 : 1);
        QuadViewPanel.Visibility = full ? Visibility.Collapsed : Visibility.Visible;
        QueuePreviewRedrawAfterLayout();
    }

    private bool ClosePreviewDetail()
    {
        if (_interfaceMode == InterfaceMode.Compact) return false;
        if (InspectToggle.IsChecked == true) InspectToggle.IsChecked = false;
        else if (!IsQuadView) SetQuad(true);
        else return false;
        return true;
    }

    private void Connection_Click(object sender, RoutedEventArgs e)
    {
        _viewModel.RefreshBridge();
        var menu = new ContextMenu { PlacementTarget = (Button)sender, Placement = PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = _viewModel.ConnectionLabel, IsEnabled = false });
        var refresh = new MenuItem { Header = "重新检测连接", Icon = "\uE72C" };
        refresh.Click += (_, _) => _viewModel.RefreshBridge();
        menu.Items.Add(refresh);
        var register = new MenuItem { Header = _viewModel.CadenceMode ? "注册 Capture 放置脚本…" : "修复 AD 脚本注册…" };
        register.Click += _viewModel.CadenceMode ? RegisterCapture_Click : RepairAltiumScriptRegistration_OnClick;
        menu.Items.Add(register);
        if (_viewModel.AdMode)
        {
            var export = new MenuItem { Header = "优先导出 AD 库", IsCheckable = true, IsChecked = _viewModel.PreferExport };
            export.Click += (_, _) => _viewModel.PreferExport = export.IsChecked;
            menu.Items.Add(export);
        }
        menu.IsOpen = true;
    }

    private async void RecentPart_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ComponentRecord part })
            await _viewModel.ReopenAsync(part);
    }

    private void Recent_Click(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = (Button)sender,
            Placement = sender == RailRecent ? PlacementMode.Right : PlacementMode.Bottom };
        if (_viewModel.RecentParts.Count == 0)
            menu.Items.Add(new MenuItem { Header = "本次会话还没有查看过器件", IsEnabled = false });
        foreach (var part in _viewModel.RecentParts)
        {
            var entry = new MenuItem { Header = part.ManufacturerPartNumber.Replace("_", "__"),
                InputGestureText = part.SourcePartId, ToolTip = part.PackageName, DataContext = part };
            entry.Click += RecentPart_Click;
            menu.Items.Add(entry);
        }
        menu.IsOpen = true;
    }
}
