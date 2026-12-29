using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace Lcsc2Ad.App;

public partial class MainWindow
{
    private static readonly (string Id, string Title)[] ShortcutActions =
    [
        ("Place", "放置 / 优先导出"), ("ExportAdLibrary", "批量导出器件"), ("ImportEasyEda", "导入 EasyEDA"),
        ("Quad", "切换四视图"), ("Symbol", "原理图"), ("Footprint", "PCB 封装"),
        ("ThreeD", "3D 模型"), ("Parameters", "参数"), ("Dimensions", "封装尺寸"),
        ("Measurement", "测量封装长度"), ("AlwaysOnTop", "窗口置顶")
    ];

    private void ShortcutSettingsMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        ShortcutList.Children.Clear();
        foreach (var (id, title) in ShortcutActions)
        {
            var row = new DockPanel { Margin = new Thickness(0, 3, 4, 3) };
            var key = new Button { Uid = id, MinWidth = 148, ToolTip = $"修改快捷键：{title}" };
            key.Click += (_, _) => BeginShortcutCapture(id);
            DockPanel.SetDock(key, Dock.Right);
            row.Children.Add(key);
            row.Children.Add(new TextBlock { Text = title, VerticalAlignment = VerticalAlignment.Center });
            ShortcutList.Children.Add(row);
        }
        _shortcutSettingsOpen = true;
        ShortcutSettingsPanel.Visibility = Visibility.Visible;
        RefreshShortcutLabels();
        UpdateThreeDPreviewHostVisibility();
        ShortcutsDone.Focus();
    }

    private void ShortcutCancelButton_OnClick(object sender, RoutedEventArgs e)
    {
        _shortcutSettingsOpen = false;
        ShortcutSettingsPanel.Visibility = Visibility.Collapsed;
        UpdateThreeDPreviewHostVisibility();
        ActiveSearchBox.Focus();
    }
    private void RefreshShortcutLabels()
    {
        TopFootprintMeasureMenuItem.InputGestureText = ShortcutDisplayText(_measurementToolShortcut);
        TopQuadViewMenuItem.InputGestureText = ShortcutDisplayText(_quadViewShortcut);
        TopSymbolViewMenuItem.InputGestureText = ShortcutDisplayText(_symbolViewShortcut);
        TopFootprintViewMenuItem.InputGestureText = ShortcutDisplayText(_footprintViewShortcut);
        TopThreeDViewMenuItem.InputGestureText = ShortcutDisplayText(_threeDViewShortcut);
        TopParametersViewMenuItem.InputGestureText = ShortcutDisplayText(_parametersViewShortcut);
        TopFootprintDimensionsMenuItem.InputGestureText = ShortcutDisplayText(_footprintDimensionsShortcut);
        TopPlaceInAltiumMenuItem.InputGestureText = ShortcutDisplayText(_placeInAltiumShortcut);
        TopPlaceInCaptureMenuItem.InputGestureText = ShortcutDisplayText(_placeInAltiumShortcut);
        TopImportEasyEdaMenuItem.InputGestureText = ShortcutDisplayText(_importEasyEdaShortcut);
        TopExportAdLibraryMenuItem.InputGestureText = ShortcutDisplayText(_exportAdLibraryShortcut);
        TopAlwaysOnTopMenuItem.InputGestureText = ShortcutDisplayText(_alwaysOnTopShortcut);
        if (_shortcutSettingsOpen)
            foreach (DockPanel row in ShortcutList.Children)
            {
                var button = (Button)row.Children[0];
                button.Content = ShortcutForAction(button.Uid) is "无" ? "设置快捷键" : ShortcutForAction(button.Uid);
            }
    }

    private static string ShortcutDisplayText(string shortcut) => shortcut == "无" ? string.Empty : shortcut;

    private void ConfigurableAction_OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control) ||
            sender is not FrameworkElement { Uid: { Length: > 0 } action })
        {
            return;
        }

        e.Handled = true;
        if (sender is MenuItem)
        {
            foreach (var menu in FunctionMenu.Items.OfType<MenuItem>()) menu.IsSubmenuOpen = false;
            Dispatcher.InvokeAsync(() => BeginShortcutCapture(action));
        }
        else BeginShortcutCapture(action);
    }

    private void BeginShortcutCapture(string action)
    {
        _shortcutCaptureAction = action;
        ShortcutCaptureActionText.Text = $"正在配置：{ShortcutActionName(action)}";
        ShortcutCaptureConflictText.Text = string.Empty;
        ShortcutCapturePanel.Visibility = Visibility.Visible;
        UpdateThreeDPreviewHostVisibility();
        Keyboard.Focus(ShortcutCapturePanel);
    }

    private void EndShortcutCapture()
    {
        _shortcutCaptureAction = null;
        ShortcutCapturePanel.Visibility = Visibility.Collapsed;
        UpdateThreeDPreviewHostVisibility();
        if (_shortcutSettingsOpen) ShortcutsDone.Focus();
        else ActiveSearchBox.Focus();
    }

    private void CaptureShortcut(KeyEventArgs e)
    {
        if (_shortcutCaptureAction is not { } action)
        {
            return;
        }

        if (e.Key == Key.Escape)
        {
            EndShortcutCapture();
            e.Handled = true;
            return;
        }

        if (Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.Delete or Key.Back)
        {
            SetShortcutForAction(action, "无");
            RefreshShortcutLabels();
            ScheduleUserInterfacePreferenceSave();
            EndShortcutCapture();
            e.Handled = true;
            return;
        }

        if (!TryFormatShortcut(e, out var shortcut))
        {
            e.Handled = true;
            return;
        }

        var previous = ShortcutForAction(action);
        SetShortcutForAction(action, shortcut);
        if (HasShortcutConflict(CurrentShortcutBindings(), out var conflict))
        {
            SetShortcutForAction(action, previous);
            ShortcutCaptureConflictText.Text = conflict;
            e.Handled = true;
            return;
        }

        RefreshShortcutLabels();
        ScheduleUserInterfacePreferenceSave();
        EndShortcutCapture();
        e.Handled = true;
    }

    private IReadOnlyList<ShortcutBinding> CurrentShortcutBindings() =>
        ShortcutActions.Select(x => new ShortcutBinding(x.Title, ShortcutForAction(x.Id))).ToArray();
    private string ShortcutForAction(string action) => action switch
    {
        "Measurement" => _measurementToolShortcut,
        "Quad" => _quadViewShortcut,
        "Symbol" => _symbolViewShortcut,
        "Footprint" => _footprintViewShortcut,
        "ThreeD" => _threeDViewShortcut,
        "Parameters" => _parametersViewShortcut,
        "Dimensions" => _footprintDimensionsShortcut,
        "Place" => _placeInAltiumShortcut,
        "ImportEasyEda" => _importEasyEdaShortcut,
        "ExportAdLibrary" => _exportAdLibraryShortcut,
        "AlwaysOnTop" => _alwaysOnTopShortcut,
        _ => "无"
    };

    private void SetShortcutForAction(string action, string shortcut)
    {
        switch (action)
        {
            case "Measurement": _measurementToolShortcut = shortcut; break;
            case "Quad": _quadViewShortcut = shortcut; break;
            case "Symbol": _symbolViewShortcut = shortcut; break;
            case "Footprint": _footprintViewShortcut = shortcut; break;
            case "ThreeD": _threeDViewShortcut = shortcut; break;
            case "Parameters": _parametersViewShortcut = shortcut; break;
            case "Dimensions": _footprintDimensionsShortcut = shortcut; break;
            case "Place": _placeInAltiumShortcut = shortcut; break;
            case "ImportEasyEda": _importEasyEdaShortcut = shortcut; break;
            case "ExportAdLibrary": _exportAdLibraryShortcut = shortcut; break;
            case "AlwaysOnTop": _alwaysOnTopShortcut = shortcut; break;
        }
    }

    private static string ShortcutActionName(string action) =>
        ShortcutActions.First(x => x.Id == action).Title;
    private void ViewMenu_OnSubmenuOpened(object sender, RoutedEventArgs e)
    {
        TopAlwaysOnTopMenuItem.IsChecked = Topmost;
        SyncViewMenuState();
        RefreshShortcutLabels();
    }

    private void TopQuadViewMenuItem_OnClick(object sender, RoutedEventArgs e)
    {
        QuadViewToggle.IsChecked = TopQuadViewMenuItem.IsChecked;
    }
}
