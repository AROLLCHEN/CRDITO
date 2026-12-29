using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Lcsc2Ad.App.ViewModels;

namespace Lcsc2Ad.App;

public partial class BasicPartsWindow : Window
{
    private readonly MainViewModel? _vm;
    private readonly string[] _files;
    private readonly Dictionary<string, CheckBox> _choices = [];
    private readonly Dictionary<CheckBox, CheckBox[]> _groups = [];
    private CancellationTokenSource? _running;
    private bool _finished;
    public bool Linked { get; private set; }
    public bool ImportAttempted { get; private set; }
    public string[] Selection => Include.IsChecked == true
        ? _choices.Where(x => x.Value.IsChecked == true).Select(x => x.Key).ToArray() : [];

    // With no view model this dialog only edits the export selection.
    public BasicPartsWindow(MainViewModel? vm, string[]? files = null, string[]? selected = null)
    {
        InitializeComponent();
        _vm = vm;
        _files = files ?? [];
        var linking = _files.Length > 0;
        Heading.Text = linking ? $"添加 {_files.Length} 个库文件 · {Path.GetFileName(_files[0])}" : "基础元器件";
        if (linking) Heading.ToolTip = string.Join(Environment.NewLine, _files);
        Description.Text = vm == null ? "所选器件将随本次导出生成符号和封装，重复编号只处理一次。"
            : (linking ? "原库只读。基础元器件另存至本地库，" : "符号和封装将保存至当前本地库，") + "已有器件直接复用，缺少的器件从嘉立创下载。";
        Include.Visibility = linking ? Visibility.Visible : Visibility.Collapsed;
        Include.IsChecked = !linking;
        Confirm.Content = linking ? "添加库文件" : vm == null ? "确认选择" : "加入本地库";
        foreach (var group in MainViewModel.BasicParts.GroupBy(p => p.Group))
        {
            var header = new CheckBox { Content = group.Key, FontWeight = FontWeights.SemiBold, Margin = new Thickness(5,10,0,8) };
            var panel = new UniformGrid { Columns = 3 };
            Groups.Children.Add(header);
            Groups.Children.Add(panel);
            foreach (var part in group)
            {
                var check = new CheckBox
                {
                    Content = part.Label, ToolTip = part.Id, Margin = new Thickness(16,5,0,5),
                    IsChecked = selected == null || selected.Contains(part.Id)
                };
                check.Click += (_,_) => Refresh();
                panel.Children.Add(check);
                _choices.Add(part.Id, check);
            }
            _groups[header] = panel.Children.Cast<CheckBox>().ToArray();
            header.Click += (_,_) => Select(_groups[header], header.IsChecked == true);
        }
        Closing += (_,e) =>
        {
            if (_running == null) return;
            e.Cancel = true;
            _running.Cancel();
        };
        Refresh();
    }

    private void Refresh()
    {
        foreach (var (header, items) in _groups)
        {
            var count = items.Count(c => c.IsChecked == true);
            header.IsChecked = count == 0 ? false : count == items.Length ? true : null;
        }
        Groups.IsEnabled = All.IsEnabled = Clear.IsEnabled = Include.IsChecked == true;
        Confirm.IsEnabled = !Groups.IsEnabled || Selection.Length > 0;
        Summary.Text = Groups.IsEnabled ? $"已选 {Selection.Length} / {_choices.Count} 个器件" : "仅添加原库引用";
    }

    private void Select(IEnumerable<CheckBox> items, bool value)
    {
        foreach (var box in items) box.IsChecked = value;
        Refresh();
    }
    private void All_Click(object sender, RoutedEventArgs e) => Select(_choices.Values, true);
    private void Clear_Click(object sender, RoutedEventArgs e) => Select(_choices.Values, false);
    private void Include_Click(object sender, RoutedEventArgs e) => Refresh();
    private void Cancel_Click(object sender, RoutedEventArgs e) => _running?.Cancel();

    private async void Confirm_Click(object sender, RoutedEventArgs e)
    {
        if (_finished || _vm == null) { DialogResult = true; return; }
        var ids = Selection;
        using var cts = _running = new CancellationTokenSource();
        Include.IsEnabled = Groups.IsEnabled = All.IsEnabled = Clear.IsEnabled = Confirm.IsEnabled = false;
        try
        {
            if (_files.Length > 0)
            {
                await _vm.SetLinkedLibrariesAsync(_vm.LinkedLibraries.Concat(_files));
                Linked = true;
            }
            if (ids.Length == 0) return;
            ImportAttempted = true;
            Progress.Maximum = ids.Length;
            Progress.Visibility = Visibility.Visible;
            SummaryLine.Kind = NoticeKind.Busy;
            Summary.Text = $"正在导入 0 / {ids.Length}";
            var progress = new Progress<MainViewModel.BasicResult>(item =>
            {
                if (_running != cts) return;
                Summary.Text = $"正在导入 {++Progress.Value} / {ids.Length}    {item.Id}";
            });
            var results = await _vm.ImportBasicPartsAsync(ids, progress, cts.Token);
            Progress.Value = results.Length;
            var failures = results.Where(x => x.Error != null).ToArray();
            var reused = results.Count(x => x.Reused);
            SummaryLine.Kind = failures.Length == 0 ? NoticeKind.Success : failures.Length == results.Length ? NoticeKind.Error : NoticeKind.Warning;
            Summary.Text = $"新增 {results.Length - reused - failures.Length}    已有 {reused}    失败 {failures.Length}";
            if (failures.Length > 0)
            {
                Errors.Text = string.Join(Environment.NewLine, failures.Select(x => $"{x.Id}    {x.Error}"));
                Errors.Visibility = Visibility.Visible;
            }
        }
        catch (OperationCanceledException) { SummaryLine.Kind = NoticeKind.Info; Summary.Text = "已取消，已导入的器件保留在本地库。"; }
        catch (Exception ex) { SummaryLine.Kind = NoticeKind.Error; Summary.Text = ex.Message; }
        finally
        {
            _running = null;
            _finished = true;
            Confirm.Content = "完成";
            Confirm.IsEnabled = true;
            Cancel.Visibility = Visibility.Collapsed;
            if (ids.Length == 0 && Linked) DialogResult = true;
        }
    }
}
