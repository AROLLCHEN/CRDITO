using System.Windows.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.App;

public partial class MainWindow
{
    private bool _compactPinnedTemporarily;
    private void Results_OnDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ItemsControl list || e.ChangedButton != MouseButton.Left || Keyboard.Modifiers != ModifierKeys.None ||
            e.OriginalSource is not DependencyObject source ||
            ItemsControl.ContainerFromElement(list, source) is not FrameworkElement row ||
            row is not (ListBoxItem { IsSelected: true } or DataGridRow { IsSelected: true }) ||
            row.DataContext is not ComponentRecord part) return;
        e.Handled = true;
        RunRowAction(part);
    }

    private void Results_OnKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled || e.Key != Key.Enter || Keyboard.Modifiers != ModifierKeys.None ||
            _viewModel.SelectedComponent is not { } part) return;
        e.Handled = true;
        if (!e.IsRepeat) RunRowAction(part);
    }

    private void RunRowAction(ComponentRecord part)
    {
        if (!IsLoaded || !IsCurrentComponent(part) || _viewModel.IsPlacementInProgress ||
            _viewModel.IsSearching || _viewModel.Exporting) return;
        var export = _viewModel.ExportFirst;
        _viewModel.RefreshBridge();
        if (export != _viewModel.ExportFirst) return;
        var command = _viewModel.PlaceInAltiumCommand;
        if (command.CanExecute(null)) command.Execute(null);
        else if (_viewModel.CompactValidationState == "Error")
            Notices.Warning(this, _viewModel.ValidationDetails, "无法放置");
    }

    private readonly SplitWorkspace _split = new();
    private readonly Func<IntPtr> _findDockTarget;
    private readonly DispatcherTimer _splitTimer = new(DispatcherPriority.Background)
        { Interval = TimeSpan.FromMilliseconds(350) };
    private bool _movingWindow, _freeDrag;
    private bool _checkLegacyCompactBounds;
    private WindowState? _stateBeforeSplit;

    private void CompactDockToggle_Click(object sender, RoutedEventArgs e)
    {
        if (CompactDockToggle.IsChecked) DockCompactWindow();
        else
        {
            _splitTimer.Stop();
            _split.Restore();
            RestoreFloatingPanel();
        }
    }

    private IntPtr WindowMoveHook(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        switch (message)
        {
            case 0x0231: // WM_ENTERSIZEMOVE
                _movingWindow = true;
                _freeDrag = false;
                break;
            case 0x0216: // WM_MOVING
                if (_movingWindow) _freeDrag = true;
                break;
            case 0x0214: // WM_SIZING: only a horizontal resize adjusts the shared divider
                if (_movingWindow && wParam.ToInt32() is not (1 or 2)) _freeDrag = true;
                break;
            case 0x0232: // WM_EXITSIZEMOVE
                _movingWindow = false;
                if (_freeDrag && _split.Attached) DetachAtCurrentBounds();
                else if (_splitTimer.IsEnabled) QueueSplit();
                break;
            case 0x007E: // WM_DISPLAYCHANGE
            case 0x001A when wParam.ToInt32() == 0x2F: // SPI_SETWORKAREA
                Dispatcher.BeginInvoke(() =>
                {
                    if (!IsLoaded || WindowState != WindowState.Normal || _movingWindow) return;
                    if (_split.Attached) UpdateSplit();
                    else if (_interfaceMode == InterfaceMode.Compact) ApplyWindowPlacement(_compactWindowPlacement, 380, 500);
                    else ApplyWindowPlacement(_standardWindowPlacement, StandardMinimumWidth, StandardMinimumHeight);
                }, DispatcherPriority.Loaded);
                break;
        }
        return IntPtr.Zero;
    }

    private void DetachAtCurrentBounds()
    {
        CompactDockToggle.IsChecked = false;
        EndSplit();
        CaptureCurrentWindowPlacement();
        ConstrainCompactResultsPaneHeight();
        ScheduleUserInterfacePreferenceSave();
    }

    private void DockCompactWindow()
    {
        if (_interfaceMode != InterfaceMode.Compact || !IsLoaded || !CompactDockToggle.IsChecked) return;
        ConstrainCompactResultsPaneHeight();
        _split.Restore();
        _splitTimer.Start();
        UpdateSplit();
    }

    private void UpdateSplit()
    {
        if (_interfaceMode != InterfaceMode.Compact || !IsLoaded ||
            _changingInterfaceMode || _movingWindow || _split.Arranging || WindowState == WindowState.Minimized) return;
        if (_stateBeforeSplit.HasValue && WindowState == WindowState.Maximized)
        {
            DetachAtCurrentBounds();
            return;
        }
        var handle = new WindowInteropHelper(this).Handle;
        if (_checkLegacyCompactBounds && WindowState == WindowState.Normal)
        {
            _checkLegacyCompactBounds = false;
            if (SplitWorkspace.IsRightTile(handle))
                Height = Math.Min(Height, 620);
        }
        if (!_split.Attached) _split.Attach(_findDockTarget());
        if (_split.Attached && !_split.CanArrange) return;
        if (_split.Attached && !_split.CanFit) _split.Restore();
        if (_split.Attached)
        {
            if (!_stateBeforeSplit.HasValue)
            {
                CaptureCurrentWindowPlacement();
                _stateBeforeSplit = WindowState;
            }
            if (WindowState == WindowState.Maximized) WindowState = WindowState.Normal;
            if (_split.Arrange(handle)) return;
            // The editor refused the required size. Never retry the same
            // resize on every tick and flicker between two illegal frames.
            _split.Restore();
            _splitTimer.Stop();
            CompactDockToggle.IsChecked = false;
        }
        RestoreFloatingPanel();
    }

    private void RestoreFloatingPanel()
    {
        if (_stateBeforeSplit is { } previousState)
        {
            var maximize = previousState == WindowState.Maximized || WindowState == WindowState.Maximized;
            ApplyWindowPlacement(_compactWindowPlacement, 380, 500);
            if (maximize) WindowState = WindowState.Maximized;
            _stateBeforeSplit = null;
            ConstrainCompactResultsPaneHeight();
            ScheduleUserInterfacePreferenceSave();
        }
    }

    private bool _splitQueued;
    private void QueueSplit()
    {
        if (_splitQueued || _movingWindow || !_splitTimer.IsEnabled || !_split.Attached || _split.Arranging) return;
        _splitQueued = true;
        Dispatcher.BeginInvoke(() =>
        {
            _splitQueued = false;
            if (_splitTimer.IsEnabled) UpdateSplit();
        }, DispatcherPriority.Render);
    }

    private void EndSplit()
    {
        _splitTimer.Stop();
        _split.Restore();
        _stateBeforeSplit = null;
    }
}
