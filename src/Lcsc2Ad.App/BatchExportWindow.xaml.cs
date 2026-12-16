using System.Text.RegularExpressions;
using System.Windows;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

public partial class BatchExportWindow : Window
{
    private sealed record Choice(string Id, string Label)
    {
        public bool Included { get; set; }
    }

    private readonly MainViewModel _vm;
    private Choice[] _items;
    private CancellationTokenSource? _running;
    private string[] _failed = [];
    private string _directory = "";
    private BatchOptions? _last;

    public BatchExportWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        var queued = vm.PendingParts.Count > 0;
        RemoveQueued.Visibility = queued ? Visibility.Visible : Visibility.Collapsed;
        if (queued) ListTitle.Text = "待导出";
        _items = queued ? vm.PendingParts.Select(x => new Choice(x.Key, $"{x.Key}    {x.Value}") { Included = true }).ToArray()
            : vm.Results.Where(x => x.Source == JlcEdaOnlineProvider.SourceName)
            .Select(x => new Choice(x.SourcePartId, $"{x.SourcePartId}    {x.ManufacturerPartNumber}")
            { Included = x.SourcePartId == vm.SelectedComponent?.SourcePartId }).ToArray();
        Choices.ItemsSource = _items;
        Choices.Visibility = _items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        NoResults.Visibility = _items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;

        if (_items.FirstOrDefault(x => x.Included) is { } selected) Choices.ScrollIntoView(selected);
        Workers.ItemsSource = Enumerable.Range(1, 8);
        Workers.SelectedIndex = 3;
        Mode.SelectedIndex = vm.SelectedExportMode.Value == ManualExportMode.SeparateLibraries ? 1 : 0;
        Step.IsChecked = Mode.SelectedIndex == 1;
        Mode.SelectionChanged += (_, _) =>
        {
            Step.IsChecked = Mode.SelectedIndex == 1;
            UpdateSelection();
        };
        EdaTarget.SelectionChanged += (_, _) =>
        {
            var cadence = EdaTarget.SelectedIndex == 1;
            AdControls.Visibility = Sources.Visibility = cadence ? Visibility.Collapsed : Visibility.Visible;
            CadenceControls.Visibility = cadence ? Visibility.Visible : Visibility.Collapsed;
            Libraries.IsChecked = true;
            Step.IsChecked = cadence || Mode.SelectedIndex == 1;
            UpdateSelection();
        };
        Additional.TextChanged += (_, _) => UpdateSelection();
        void RefreshOutputs(object? sender, EventArgs args)
        {
            OlbMode.Visibility = OnlyDraPad ? Visibility.Visible : Visibility.Collapsed;
            if (EdaTarget.SelectedIndex == 1) Step.IsChecked = !OnlyDraPad;
            Keep.IsEnabled = Step.IsChecked == true;
        }
        EdaTarget.SelectionChanged += RefreshOutputs;
        CompileAllegro.Checked += RefreshOutputs;
        CompileAllegro.Unchecked += RefreshOutputs;
        DrawingOnly.Checked += RefreshOutputs;
        DrawingOnly.Unchecked += RefreshOutputs;
        Step.Checked += (_, _) => Keep.IsEnabled = true;
        Step.Unchecked += (_, _) => Keep.IsEnabled = false;
        foreach (var option in new[] { Libraries, Step, Sources })
            option.Click += Choice_Click;
        EdaTarget.SelectedIndex = vm.CadenceMode ? 1 : 0;
        CompileAllegro.IsChecked = vm.CadenceMode && AllegroLocator.Find(vm.AllegroExecutable) != null;
        UpdateSelection();
        Closing += (_, e) =>
        {
            if (_running == null) return;
            e.Cancel = true;
            _running.Cancel();
        };
    }

    private void RemoveQueued_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items.Where(x => x.Included)) _vm.PendingParts.Remove(item.Id);
        _vm.RefreshQueue();
        _items = _items.Where(x => !x.Included).ToArray();
        Choices.ItemsSource = _items;
        UpdateSelection();
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SelectItems(true);
    private void Clear_Click(object sender, RoutedEventArgs e) => SelectItems(false);
    private void SelectItems(bool value)
    {
        foreach (var item in _items) item.Included = value;
        Choices.Items.Refresh();
        UpdateSelection();
    }
    private string[] SelectedIds() => _items.Where(x => x.Included).Select(x => x.Id)
            .Concat(Regex.Split(Additional.Text, @"[\s,，;；]+").Where(x => x.Length > 0))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool IsValidId(string id) => Regex.IsMatch(id, @"\A[Cc][0-9]{1,18}\z");
    private bool HasOutput => Libraries.IsChecked == true || Step.IsChecked == true || Sources.IsChecked == true;

    private void Choice_Click(object sender, RoutedEventArgs e) => UpdateSelection();

    private void UpdateSelection(bool updateSummary = true)
    {
        var ids = SelectedIds();
        var invalid = ids.Count(id => !IsValidId(id));
        Start.IsEnabled = ids.Length > 0 && invalid == 0 && HasOutput && _running == null;
        if (!updateSummary) return;
        Summary.Text = invalid > 0 ? $"有 {invalid} 个无效编号，请按 C2040 格式输入"
            : ids.Length == 0 ? "请勾选器件或粘贴编号"
            : !HasOutput ? "请至少选择一种导出内容"
            : $"待导出 {ids.Length} 个器件";
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _running?.Cancel();

    private string? _allegro;

    private bool OnlyDraPad => EdaTarget.SelectedIndex == 1 && CompileAllegro.IsChecked == true && DrawingOnly.IsChecked == true;

    private void CompileAllegro_Checked(object sender, RoutedEventArgs e)
    {
        _allegro = AllegroLocator.Find(_vm.AllegroExecutable);
        CompileAllegro.ToolTip = _allegro ?? "未检测到 Allegro，导出时请手动指定程序。";
    }

    private async void ChooseAllegro_Click(object sender, RoutedEventArgs e) => await ChooseAllegroAsync();

    private async Task<bool> ChooseAllegroAsync()
    {
        var picker = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择本机 Allegro 程序", Filter = "Allegro|allegro.exe",
            InitialDirectory = System.IO.Path.GetDirectoryName(_allegro ?? AllegroLocator.Find(_vm.AllegroExecutable)) ?? "",
            FileName = "allegro.exe"
        };
        if (picker.ShowDialog(this) != true) return false;
        if (!AllegroLocator.IsUsable(picker.FileName))
        {
            MessageBox.Show(this, "请选择 Cadence 安装目录中的 allegro.exe。", "程序无效");
            return false;
        }
        await _vm.RememberAllegroAsync(picker.FileName);
        _allegro = picker.FileName;
        CompileAllegro.ToolTip = _allegro;
        CompileAllegro.IsChecked = true;
        return true;
    }

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0 || ids.Any(id => !IsValidId(id)) || !HasOutput) return;
        var cadence = EdaTarget.SelectedIndex == 1;
        string? allegro = null;
        if (cadence && CompileAllegro.IsChecked == true)
        {
            if (!AllegroLocator.IsUsable(_allegro)) _allegro = AllegroLocator.Find(_vm.AllegroExecutable);
            if (_allegro == null && !await ChooseAllegroAsync()) return;
            allegro = _allegro;
        }
        var count = Step.IsChecked == true ? 3 : 2;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = OnlyDraPad ? $"选择 DRA 封装保存目录（1/{count}）" : allegro == null ? "选择导出目录" : "选择英文路径（Allegro 17.4）" };
        if (dialog.ShowDialog(this) != true) return;
        string? pads = null;
        string? models = null;
        string? olb = null;
        bool merge = false;
        if (OnlyDraPad)
        {
            var padDialog = new Microsoft.Win32.OpenFolderDialog { Title = $"选择 PAD 焊盘保存目录（2/{count}）", InitialDirectory = dialog.FolderName };
            if (padDialog.ShowDialog(this) != true) return;
            pads = padDialog.FolderName;
            if (Step.IsChecked == true)
            {
                var modelDialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择 STEP 模型保存目录（3/3）", InitialDirectory = dialog.FolderName };
                if (modelDialog.ShowDialog(this) != true) return;
                models = modelDialog.FolderName;
            }
            if (OlbMode.SelectedIndex != 0)
            {
                merge = OlbMode.SelectedIndex == 2;
                Microsoft.Win32.FileDialog picker = merge
                    ? new Microsoft.Win32.OpenFileDialog { Title = "选择需合并的 OLB，请先在 Capture 关闭该库" }
                    : new Microsoft.Win32.SaveFileDialog { Title = "新建 OLB 原理图库", FileName = "CRDITO.olb", OverwritePrompt = false };
                picker.Filter = "OrCAD Capture 库|*.olb";
                picker.DefaultExt = ".olb";
                picker.InitialDirectory = dialog.FolderName;
                if (picker.ShowDialog(this) != true) return;
                olb = picker.FileName;
                if (!olb.EndsWith(".olb", StringComparison.OrdinalIgnoreCase) || (!merge && System.IO.File.Exists(olb)))
                {
                    MessageBox.Show(this, "请选择 .olb 文件；新建时请使用未占用的文件名。");
                    return;
                }
            }
        }
        _directory = dialog.FolderName;
        _last = new(Libraries.IsChecked == true, Mode.SelectedIndex == 1, Step.IsChecked == true,
            Sources.IsChecked == true, Keep.IsChecked == true, new[] { "auto", "zh", "en" }[Meta.SelectedIndex],
            Workers.SelectedIndex + 1, ids.Length > 1, cadence, allegro, pads, models, olb, merge);
        await RunAsync(ids);
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await RunAsync(_failed);

    private async Task RunAsync(string[] ids)
    {
        using var source = new CancellationTokenSource();
        _running = source;
        Bar.IsIndeterminate = _last!.Cadence;
        _failed = [];
        Start.IsEnabled = Retry.IsEnabled = Options.IsEnabled = false;
        Stop.IsEnabled = true;
        Bar.Maximum = ids.Length;
        Bar.Value = 0;
        Summary.Text = $"正在导出 0 / {ids.Length}";
        Log.Text = _directory + Environment.NewLine;
        var progress = new Progress<BatchResult>(item =>
        {
            if (_running != source) return;
            Bar.Value++;
            Summary.Text = $"正在导出 {Bar.Value} / {ids.Length}";
            Log.AppendText(item + Environment.NewLine);
            Log.ScrollToEnd();
        });
        try
        {
            var results = await _vm.ExportBatchAsync(ids, _directory, _last!, progress, source.Token);
            _failed = results.Where(x => x.Error != null).Select(x => x.Id).ToArray();
            var done = results.Where(x => x.Error == null).Select(x => x.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var id in done) _vm.PendingParts.Remove(id);
            _vm.RefreshQueue();
            if (RemoveQueued.Visibility == Visibility.Visible)
            {
                _items = _items.Where(x => !done.Contains(x.Id)).ToArray();
                Choices.ItemsSource = _items;
            }
            Bar.Value = ids.Length;
            Log.Text = _directory + Environment.NewLine + string.Join(Environment.NewLine, results.Select(x => x.ToString()));
            Summary.Text = $"完成 {ids.Length - _failed.Length} · 失败 {_failed.Length}";
        }
        catch (OperationCanceledException) { Summary.Text = "已取消，保留已完成的文件"; }
        catch (Exception ex) { _failed = ids; Summary.Text = "导出失败"; Log.AppendText(ex.Message); }
        finally
        {
            _running = null;
            Bar.IsIndeterminate = false;
            Options.IsEnabled = true;
            UpdateSelection(updateSummary: false);
            Stop.IsEnabled = false;
            Retry.IsEnabled = _failed.Length > 0;
        }
    }
}
