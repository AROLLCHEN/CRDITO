using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Ipc;

namespace Lcsc2Ad.App;

public partial class NetColorsWindow
{
    private readonly DispatcherTimer _boardTimer = new() { Interval = TimeSpan.FromMilliseconds(1200) };
    private bool _updatingBoards;
    private bool _requireChoice;
    private AllegroBoard? _board;
    private string? _setupError;

    private async void StartBoards(object sender, RoutedEventArgs args)
    {
        // Loading this tool is sufficient to install/update the dedicated PCB bridge.
        // Do not change Capture or restart the user's active PCB editors.
        try { NetColorBridge.Register(NetScope.Board); }
        catch (Exception ex) { _setupError = ex.Message; }
        _boardTimer.Tick += PollBoards;
        _boardTimer.Start();
        await ReadScopeAsync();
    }

    private async void PollBoards(object? sender, EventArgs e)
    {
        if (Scope != NetScope.Board || _busy || _updatingBoards || BoardPicker.IsDropDownOpen) return;
        await RefreshBoardsAsync(false);
    }

    private Task ReadScopeAsync()
    {
        BoardSelector.Visibility = Scope == NetScope.Board ? Visibility.Visible : Visibility.Collapsed;
        Drawing.Visibility = Scope == NetScope.Board ? Visibility.Collapsed : Visibility.Visible;
        return Scope == NetScope.Board ? RefreshBoardsAsync(true) : ExchangeAsync(false);
    }

    private async Task RefreshBoardsAsync(bool force)
    {
        if (_busy || _updatingBoards) return;
        try
        {
            var (boards, editors) = NetColorBridge.Discover();
            if (!force && BoardPicker.ItemsSource is AllegroBoard[] previous &&
                boards.SequenceEqual(previous) && editors == _editorCount) return;

            _editorCount = editors;
            var read = SetBoards(boards, editors, force);
            if (read) await ExchangeAsync(false);
        }
        catch (Exception ex)
        {
            ClearSnapshot();
            Notify("无法读取 PCB 窗口：" + ex.Message, NoticeKind.Warning);
        }
    }

    private int _editorCount;

    private bool SetBoards(AllegroBoard[] boards, int editors, bool force)
    {
        var old = _board;
        var lost = old != null && !boards.Contains(old);
        if (lost || boards.Length > 1 && old == null) _requireChoice = true;
        _board = lost ? null : old;
        if (_board == null && !_requireChoice && boards.Length == 1 && editors == 1)
            _board = boards[0];

        _updatingBoards = true;
        try
        {
            BoardPicker.ItemsSource = boards;
            BoardPicker.SelectedItem = _board;
            BoardPicker.IsEnabled = boards.Length > 0;
        }
        finally { _updatingBoards = false; }

        BoardPrompt.Visibility = _board == null ? Visibility.Visible : Visibility.Collapsed;
        if (_board != null) return force || old != _board;
        ClearSnapshot();
        BoardPrompt.Text = boards.Length > 0 ? "选择要关联的 PCB" :
            editors == 0 ? "等待打开 Allegro" : "等待 PCB 自动连接";
        if (boards.Length > 0)
            Notify(lost ? "原板图已关闭或切换。" :
                editors > boards.Length ? $"已连接 {boards.Length} 个窗口。" :
                "未选择 PCB");
        else if (_setupError != null)
            Notify("自动加载设置失败：" + _setupError, NoticeKind.Warning);
        else
            Notify(editors == 0 ? "未连接 Allegro" :
                "等待板图就绪。");
        return false;
    }

    private async void BoardPicker_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _busy || _updatingBoards || BoardPicker.SelectedItem is not AllegroBoard board ||
            board == _board || Scope != NetScope.Board) return;
        _board = board;
        _requireChoice = false;
        BoardPrompt.Visibility = Visibility.Collapsed;
        SelectedMode.IsChecked = true;
        Search.Clear();
        GroupPicker.SelectedIndex = 0;
        await ExchangeAsync(false);
    }
}
