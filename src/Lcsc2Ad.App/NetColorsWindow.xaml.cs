using System.ComponentModel;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Lcsc2Ad.Core.Models;
using Lcsc2Ad.Ipc;

namespace Lcsc2Ad.App;

public partial class MainWindow
{
    private NetColorsWindow? _netColors;

    private void NetColors_Click(object sender, RoutedEventArgs e)
    {
        if (_netColors == null)
        {
            _netColors = new NetColorsWindow { Owner = this };
            _netColors.Closed += (_, _) => _netColors = null;
            _netColors.Show();
            return;
        }
        if (_netColors.WindowState == WindowState.Minimized) _netColors.WindowState = WindowState.Normal;
        _netColors.Activate();
    }
}

public partial class NetColorsWindow : Window
{
    private static readonly string[] Groups = ["电源", "地线", "时钟", "复位", "差分 +", "差分 −", "数据", "其他"];
    private readonly CancellationTokenSource _lifetime = new();
    private readonly Dictionary<int, InkView> _inks = [];
    private NetSnapshot? _snapshot;
    private Row[] _rows = [];
    private Row[] _visible = [];
    private Row? _anchor;
    private readonly Dictionary<int,int> _changes = [];
    private bool _ready;
    private bool _busy;
    private NetScope Scope => (NetScope)ScopePicker.SelectedIndex;
    private NetInk[] _distinct = [];
    private bool _boardPalette = true;
    private NetColorTarget Target => Scope != NetScope.Board ? NetColorTarget.Selected :
        LayersMode.IsChecked == true ? NetColorTarget.Layers :
        WholeMode.IsChecked == true ? NetColorTarget.WholeBoard : NetColorTarget.Selected;
    private bool Selection => Target == NetColorTarget.Selected;
    private bool Automatic => Target == NetColorTarget.WholeBoard || Selection && Plan.SelectedIndex == 0;
    private NetColorPlan? Preset => Selection && Plan.SelectedIndex >= 2 && !Reset ? NetColorRules.Plans[Plan.SelectedIndex-2] : null;
    private bool Reset => Selection && Plan.SelectedIndex == Plan.Items.Count-1;

    private sealed record InkView(Brush Fill, string Label);

    private sealed class Row(ColorNet net, InkView current) : INotifyPropertyChanged
    {
        public ColorNet Net => net;
        public InkView Current => current;
        public string GroupName => Groups[(int)net.Group];
        public string Hint => net.Segments > 1 ? $"{net.Name} · {net.Segments} 段导线" : net.Name;
        public event PropertyChangedEventHandler? PropertyChanged;
        public bool Marked
        {
            get;
            set
            {
                if (field == value) return;
                field = value;
                PropertyChanged?.Invoke(this, new(nameof(Marked)));
            }
        }
        public InkView? Target
        {
            get;
            set
            {
                if (field == value) return;
                field = value;
                PropertyChanged?.Invoke(this, new(nameof(Target)));
            }
        }
    }

    public NetColorsWindow()
    {
        InitializeComponent();
        StylePicker.ItemsSource = BoardColorStyle.Styles;
        StylePicker.SelectedIndex = 0;
        GroupPicker.ItemsSource = new[] { "全部类别" }.Concat(Groups);
        GroupPicker.SelectedIndex = 0;
        Plan.Items.Add("自动分色");
        Plan.Items.Add("统一颜色");
        foreach (var preset in NetColorRules.Plans) Plan.Items.Add(preset.Name);
        Plan.Items.Add("恢复默认色");
        Plan.SelectedIndex = 0;
        _ready = true;
        UpdatePlan();
        Loaded += StartBoards;
        Closed += (_, _) =>
        {
            _boardTimer.Stop();
            _boardTimer.Tick -= PollBoards;
            _lifetime.Cancel();
            _lifetime.Dispose();
        };
    }

    private async void Scope_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _busy || ScopePicker.SelectedIndex < 0) return;
        ShowConnection(false);
        SelectedMode.IsChecked = true;
        Search.Clear();
        GroupPicker.SelectedIndex = 0;
        OnlyChecked.IsChecked = false;
        await ReadScopeAsync();
    }

    private async void Read_Click(object sender, RoutedEventArgs e)
    {
        ShowConnection(false);
        await ReadScopeAsync();
    }
    private async void Apply_Click(object sender, RoutedEventArgs e) => await ExchangeAsync(true);

    private async Task ExchangeAsync(bool apply)
    {
        if (_busy || apply && (_snapshot == null || _changes.Count == 0)) return;
        ShowConnection(false);
        _busy = true;
        BoardSelector.IsEnabled = BoardModes.IsEnabled = false;
        var target = apply ? Target : NetColorTarget.Selected;
        ScopePicker.IsEnabled = ReadButton.IsEnabled = ConnectButton.IsEnabled = Editor.IsEnabled = ApplyButton.IsEnabled = false;
        var changes = apply ? new Dictionary<int,int>(_changes) : null;
        var selected = apply ? _rows.Where(r => r.Marked).Select(r => r.Net.Name).ToHashSet(StringComparer.Ordinal) : [];
        if (!apply)
        {
            OnlyChecked.IsChecked = false;
            ClearSnapshot();
        }
        Notify(apply ? "正在应用颜色并回读…" : "正在读取网络与色板…", NoticeKind.Busy);
        try
        {
            var snapshot = await NetColorBridge.ExchangeAsync(Scope, apply ? _snapshot : null, changes,
                _lifetime.Token, target, Scope == NetScope.Board ? _board : null);
            if (_lifetime.IsCancellationRequested) return;
            if (snapshot.Scope == NetScope.Board && snapshot.Background == null)
            {
                ShowConnection(true);
                Notify("Allegro 仍在运行旧脚本。请保存后重启 Allegro 以自动加载新版。", NoticeKind.Warning);
                return;
            }
            ShowSnapshot(snapshot, selected);
            if (apply) Notify(target == NetColorTarget.Layers
                ? $"已核对 {changes!.Count} 个图层项，网络色未改变，尚未保存。"
                : $"已核对 {changes!.Count} 条网络的颜色，尚未保存。", NoticeKind.Success);
            else ExplainMode();
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested) { }
        catch (Exception ex)
        {
            ClearSnapshot();
            if (Scope != NetScope.Board && !apply && (ex is TimeoutException || ex is InvalidOperationException && ex.Message.StartsWith("请先打开")))
                ShowConnection(true);
            Notify(ex.Message, NoticeKind.Warning);
        }
        finally
        {
            _busy = false;
            BoardSelector.IsEnabled = BoardModes.IsEnabled = true;
            ScopePicker.IsEnabled = ReadButton.IsEnabled = ConnectButton.IsEnabled = Editor.IsEnabled = true;
            ApplyButton.IsEnabled = _changes.Count > 0;
        }
    }

    private void ClearSnapshot()
    {
        _snapshot = null;
        AvoidPanel.Visibility = Visibility.Collapsed;
        BoardModes.Visibility = Visibility.Collapsed;
        LayerTable.ItemsSource = null;
        _distinct = [];
        _rows = [];
        Drawing.Text = "未读取图纸";
        Drawing.ToolTip = null;
        ColorsPanel.Children.Clear();
        Legend.Children.Clear();
        Sample.Background = null;
        Match.Text = "未读取色板";
        Filter();
    }

    private void Notify(string message, NoticeKind kind = NoticeKind.Info)
    {
        Status.Visibility = string.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        Status.Kind = kind;
        Status.Content = Status.ToolTip = message;
    }

    private void ShowSnapshot(NetSnapshot snapshot, HashSet<string> selected)
    {
        if (_boardPalette != (snapshot.Scope == NetScope.Board))
        {
            _boardPalette = snapshot.Scope == NetScope.Board;
            CanvasTone.SelectedIndex = _boardPalette ? 0 : 1;
        }
        _snapshot = snapshot;
        BoardModes.Visibility = snapshot.Layers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (snapshot.Layers.Count == 0) SelectedMode.IsChecked = true;
        RankColors();
        Drawing.Text = snapshot.Scope == NetScope.Board ? System.IO.Path.GetFileName(snapshot.Drawing) : snapshot.Drawing;
        Drawing.ToolTip = snapshot.Drawing;
        _inks.Clear();
        _inks[0] = new(Brushes.Transparent, "默认");
        _inks[-1] = new(Brushes.Transparent, "混合");
        foreach (var ink in snapshot.Palette)
        {
            var brush = new SolidColorBrush(Color.FromRgb((byte)ink.R, (byte)ink.G, (byte)ink.B));
            brush.Freeze();
            _inks.Add(ink.Index, new(brush, ink.Hex));
        }
        var layerColors = snapshot.Layers.Select(l => l.Color).ToHashSet();
        LayerSwatches.Children.Clear();
        foreach (var color in snapshot.Palette.Where(c => layerColors.Contains(c.Index)).DistinctBy(c => c.Rgb))
        {
            var swatch = new Border { Width = 24, Height = 16, CornerRadius = new(3), Margin = new(0,0,4,4),
                BorderThickness = new(1), Background = _inks[color.Index].Fill, ToolTip = color.Hex };
            swatch.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
            LayerSwatches.Children.Add(swatch);
        }
        AvoidPanel.Visibility = layerColors.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        LayerSummary.Text = $"{snapshot.Layers.Count(l => l.Family == "ETCH")} 个铜层 · 当前 {LayerSwatches.Children.Count} 种层色";
        var order = StringComparer.Create(System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.CompareOptions.IgnoreCase | System.Globalization.CompareOptions.NumericOrdering);
        _rows = snapshot.Nets.OrderBy(n => n.Name, order).ThenBy(n => n.Name, StringComparer.Ordinal)
            .Select(n => new Row(n, _inks[n.Color]) { Marked = selected.Contains(n.Name) }).ToArray();
        ColorsPanel.Children.Clear();
        foreach (var ink in snapshot.Palette.DistinctBy(c => c.Rgb))
        {
            var swatch = new Border { Background = _inks[ink.Index].Fill, CornerRadius = new(3),
                BorderThickness = new(1), Height = 22, Margin = new(1), Child = new TextBlock
                {
                    FontFamily = new FontFamily("Segoe MDL2 Assets"), Text = "\uE73E",
                    HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
                    Foreground = 2*ink.R+4*ink.G+ink.B > 900 ? Brushes.Black : Brushes.White
                }};
            swatch.SetResourceReference(Border.BorderBrushProperty, "ControlBorderBrush");
            var button = new Button { Content = swatch, Padding = new(0), MinWidth = 0, Height = 28, MinHeight = 0,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Style = (Style)FindResource("QuietButton"), Tag = ink, ToolTip = $"{ink.Hex} · 色号 {ink.Index}" };
            AutomationProperties.SetName(button, ink.Hex);
            button.Click += (_, _) => HexInput.Text = ink.Hex;
            ColorsPanel.Children.Add(button);
        }
        Filter();
        UpdatePlan();
    }

    private void Filter()
    {
        if (!_ready) return;
        var terms = Search.Text.Split([' ', ',', ';', '，', '；', '\t'], StringSplitOptions.RemoveEmptyEntries);
        var group = GroupPicker.SelectedIndex-1;
        _visible = !Selection ? _rows : _rows.Where(r => (OnlyChecked.IsChecked != true || r.Marked) &&
            (group < 0 || (int)r.Net.Group == group) &&
            (terms.Length == 0 || terms.Any(q => r.Net.Name.Contains(q, StringComparison.OrdinalIgnoreCase)))).ToArray();
        _anchor = null;
        Table.ItemsSource = _visible;
        Empty.Visibility = _visible.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        Empty.Text = _snapshot == null ? "未读取网络" : _rows.Length == 0 ? "当前范围没有可配色的网络" : "没有匹配项";
        PreviewColors();
    }

    private void Search_Changed(object sender, TextChangedEventArgs e) => Filter();
    private void Filter_Changed(object sender, SelectionChangedEventArgs e) => Filter();
    private void ClearSearch_Click(object sender, RoutedEventArgs e) => Search.Clear();
    private void CheckedOnly_Click(object sender, RoutedEventArgs e) => Filter();
    private void All_Click(object sender, RoutedEventArgs e) => Mark(_visible, true);
    private void Clear_Click(object sender, RoutedEventArgs e) => Mark(_rows, false);
    private void Match_Click(object sender, RoutedEventArgs e) => Mark(_visible.Where(r => r.Net.Group != NetGroup.Other), true);

    private void Mark(IEnumerable<Row> rows, bool value)
    {
        foreach (var row in rows) row.Marked = value;
        if (!value && OnlyChecked.IsChecked == true) Filter();
        else PreviewColors();
    }

    private void Toggle(Row row)
    {
        if (_anchor != null && Keyboard.Modifiers.HasFlag(ModifierKeys.Shift))
        {
            var a = Array.IndexOf(_visible, _anchor);
            var b = Array.IndexOf(_visible, row);
            Mark(_visible[Math.Min(a,b)..(Math.Max(a,b)+1)], _anchor.Marked);
        }
        else
        {
            _anchor = row;
            Mark([row], !row.Marked);
        }
    }

    private void Row_Pressed(object sender, MouseButtonEventArgs e)
    {
        if (!Selection) return;
        if (e.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(Table, source) is DataGridRow { Item: Row row } container)
        {
            e.Handled = true;
            Table.SelectedItem = row;
            container.Focus();
            Toggle(row);
        }
    }

    private void Table_KeyDown(object sender, KeyEventArgs e)
    {
        if (Selection && e.Key == Key.Space && Table.SelectedItem is Row row)
        {
            Toggle(row);
            e.Handled = true;
        }
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (_busy) return;
        if (ConnectionPanel.IsVisible)
        {
            if (e.Key == Key.Escape) ShowConnection(false);
            return;
        }
        if (!Selection || Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key == Key.F) { Search.Focus(); Search.SelectAll(); e.Handled = true; }
        if (e.Key == Key.A && Keyboard.FocusedElement is not TextBox) { Mark(_visible, true); e.Handled = true; }
    }

    private void Plan_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready) UpdatePlan();
    }

    private void Hex_Changed(object sender, TextChangedEventArgs e)
    {
        if (_ready) PreviewColors();
    }

    private void CanvasTone_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!_ready || _snapshot == null) return;
        RankColors();
        PreviewColors();
    }

    private void RankColors()
    {
        if (_snapshot is not { } snapshot) return;
        var avoid = snapshot.Layers.Select(l => l.Color).ToHashSet();
        _distinct = NetColorRules.DistinctColors(snapshot.Palette, CanvasTone.SelectedIndex == 0,
            snapshot.Palette.Where(ink => avoid.Contains(ink.Index)), snapshot.Background);
    }

    private void ExplainMode() => Notify(Target switch
    {
        NetColorTarget.Layers => "",
        NetColorTarget.WholeBoard => "将重设整板所有网络色，包括已有自定义色。不改图层。",
        _ when Scope == NetScope.Design => "同名导线将一起改色。",
        _ => ""
    }, Target == NetColorTarget.WholeBoard ? NoticeKind.Warning : NoticeKind.Info);

    private void Mode_Checked(object sender, RoutedEventArgs e)
    {
        if (!_ready || _busy) return;
        Filter();
        UpdatePlan();
        ExplainMode();
    }

    private void Style_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (_ready && Target == NetColorTarget.Layers) PreviewColors();
    }

    private void UpdatePlan()
    {
        var layers = Target == NetColorTarget.Layers;
        LayerPane.Visibility = StyleInfo.Visibility = StylePicker.Visibility = layers ? Visibility.Visible : Visibility.Collapsed;
        NetworkPane.Visibility = layers ? Visibility.Collapsed : Visibility.Visible;
        Filters.Visibility = SelectionBar.Visibility = Plan.Visibility = Table.Columns[0].Visibility =
            Selection ? Visibility.Visible : Visibility.Collapsed;
        PlanTitle.Text = layers ? "图层风格" : Selection ? "配色方式" : "整板自动分色";
        ToneBar.Visibility = _snapshot?.Background != null ? Visibility.Collapsed : Visibility.Visible;
        AutoPanel.Margin = Selection ? new Thickness() : new Thickness(0,12,0,0);
        AutoPanel.Visibility = Automatic ? Visibility.Visible : Visibility.Collapsed;
        SolidPanel.Visibility = Selection && Plan.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
        TemplatePanel.Visibility = Preset != null || Reset ? Visibility.Visible : Visibility.Collapsed;
        MarkMatching.Visibility = Preset != null ? Visibility.Visible : Visibility.Collapsed;
        Legend.Children.Clear();
        if (_snapshot != null && Preset is { } preset)
        {
            var colors = preset.Match(_snapshot.Palette);
            for (var i=0; i<colors.Length; i++)
            {
                var line = new DockPanel { Height = 24 };
                line.Children.Add(new TextBlock { Text = Groups[i], Width = 96, VerticalAlignment = VerticalAlignment.Center });
                line.Children.Add(new ContentControl { Content = _inks[colors[i].Index],
                    ContentTemplate = (DataTemplate)FindResource("Ink"), VerticalAlignment = VerticalAlignment.Center });
                Legend.Children.Add(line);
            }
        }
        PreviewColors();
    }

    private void PreviewLayers()
    {
        if (_snapshot is { Layers.Count: > 0 } snapshot && StylePicker.SelectedItem is BoardColorStyle style)
        {
            var map = style.Match(snapshot.Layers,snapshot.Palette);
            foreach (var layer in snapshot.Layers)
                if (layer.Color != map[layer.Key]) _changes.Add(layer.Key, map[layer.Key]);
            LayerTable.ItemsSource = snapshot.Layers.Select(l => new
            {
                Layer = l, Current = _inks[l.Color], Target = _inks[map[l.Key]]
            }).ToArray();
            StyleSummary.Text = _changes.Count == 0 ? "当前图层已使用此配色。" :
                $"将调整 {_changes.Count} 个图层项。\n应用后，自动分色会避开新层色。";
        }
        else StyleSummary.Text = "未读取板层";
        ApplyButton.Content = "应用整板图层";
        ApplyButton.IsEnabled = !_busy && _changes.Count > 0;
    }

    private void PreviewColors()
    {
        _changes.Clear();
        if (Target == NetColorTarget.Layers)
        {
            PreviewLayers();
            return;
        }
        var palette = _snapshot?.Palette;
        int? uniform = Reset ? 0 : null;
        if (palette != null && Selection && Plan.SelectedIndex == 1)
        {
            if (NetColorRules.TryRgb(HexInput.Text, out var rgb))
            {
                var ink = NetColorRules.Nearest(palette, rgb);
                uniform = ink.Index;
                Sample.Background = _inks[ink.Index].Fill;
                Match.Text = ink.Rgb == rgb ? $"色板匹配 · {ink.Hex}" : $"使用最接近的色板颜色 {ink.Hex}";
            }
            else
            {
                Sample.Background = null;
                Match.Text = "HEX 颜色格式无效";
            }
            foreach (Button button in ColorsPanel.Children)
            {
                var swatch = (Border)button.Content;
                swatch.Child.Visibility = ((NetInk)button.Tag).Index == uniform ? Visibility.Visible : Visibility.Hidden;
            }
        }
        var mapped = palette == null ? null : Preset?.Match(palette);
        var whole = Target == NetColorTarget.WholeBoard;
        var autoRows = whole ? _rows : Automatic ? _rows.Where(row => row.Marked).ToArray() : [];
        var overflow = autoRows.Length > _distinct.Length && (!whole || _distinct.Length == 0);
        if (whole || overflow || autoRows.Length == 0) Assignments.ItemsSource = null;
        else if (Assignments.ItemsSource is not Row[] shown || !shown.SequenceEqual(autoRows))
            Assignments.ItemsSource = autoRows;
        var repeat = whole && autoRows.Length > _distinct.Length;
        AutoHintText.Text = _snapshot != null && _distinct.Length == 0 ? "缺少对比度足够的颜色。"
            : repeat ? $"共 {autoRows.Length} 条网络，可用 {_distinct.Length} 种颜色，部分颜色将重复。"
            : whole ? $"整板 {autoRows.Length} 条网络，每条使用不同颜色。"
            : overflow ? $"已选 {autoRows.Length} 条，可用颜色仅 {_distinct.Length} 种。"
            : autoRows.Length == 0 ? "" : $"{autoRows.Length} 条网络 · {autoRows.Length} 种颜色";
        AutoHintText.SetResourceReference(ForegroundProperty, overflow || repeat ? "WarningBrush" : "MutedBrush");
        var selected = 0;
        foreach (var row in _rows)
        {
            int? code = null;
            if (whole || row.Marked)
            {
                code = uniform;
                if (Automatic && !overflow) code = _distinct[selected % _distinct.Length].Index;
                else if (mapped != null && row.Net.Group != NetGroup.Other) code = mapped[(int)row.Net.Group].Index;
                selected++;
            }
            row.Target = code is int index ? _inks[index] : null;
            if (code is int target && (whole || target != row.Net.Color)) _changes.Add(row.Net.Key, target);
        }
        if (whole && _changes.Count > 0 && _rows.All(r => _changes[r.Net.Key] == r.Net.Color)) _changes.Clear();
        Counts.Text = $"{_visible.Length} 条 · 已选 {selected}";
        var hidden = _changes.Count - _visible.Count(row => _changes.ContainsKey(row.Net.Key));
        HiddenNotice.Visibility = hidden > 0 ? Visibility.Visible : Visibility.Collapsed;
        HiddenNotice.Text = $"筛选结果外还有 {hidden} 条网络将一起改色。";
        ApplyButton.Content = whole ? "应用整板网络" : _changes.Count > 0 ? $"应用到 {_changes.Count} 条网络" : "应用颜色";
        ApplyButton.IsEnabled = !_busy && _changes.Count > 0;
    }

    private void Connection_Click(object sender, RoutedEventArgs e) => ShowConnection(ConnectionPanel.Visibility != Visibility.Visible);

    private void ShowConnection(bool open)
    {
        BoardModes.Visibility = !open && _snapshot?.Layers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        ConnectionPanel.Visibility = open ? Visibility.Visible : Visibility.Collapsed;
        Editor.Visibility = ApplyButton.Visibility = open ? Visibility.Collapsed : Visibility.Visible;
        ConnectButton.Content = open ? "返回列表" : "连接设置";
        if (!open) return;
        var board = Scope == NetScope.Board;
        ConnectTitle.Text = board ? "连接 Allegro PCB Editor" : "连接 OrCAD Capture";
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(NetColorBridge.Prepare(Scope));
            Notify("命令已复制。", NoticeKind.Success);
        }
        catch (Exception ex) { Notify(ex.Message, NoticeKind.Error); }
    }

    private void Register_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            NetColorBridge.Register(Scope);
            if (Scope == NetScope.Board) _setupError = null;
            Notify("已设置自动加载，下次启动编辑器生效。", NoticeKind.Success);
        }
        catch (Exception ex) { Notify(ex.Message, NoticeKind.Error); }
    }
}
