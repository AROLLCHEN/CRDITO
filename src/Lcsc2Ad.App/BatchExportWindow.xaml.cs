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
    private readonly Choice[] _items;
    private CancellationTokenSource? _running;
    private string[] _failed = [];
    private string _directory = "";
    private BatchOptions? _last;

    public BatchExportWindow(MainViewModel vm)
    {
        InitializeComponent();
        _vm = vm;
        _items = vm.Results.Where(x => x.Source == JlcEdaOnlineProvider.SourceName)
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
        Additional.TextChanged += (_, _) => UpdateSelection();
        foreach (var option in new[] { Libraries, Step, Sources })
            option.Click += Choice_Click;
        UpdateSelection();
        Closing += (_, e) =>
        {
            if (_running == null) return;
            e.Cancel = true;
            _running.Cancel();
        };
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

    private async void Start_Click(object sender, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        if (ids.Length == 0 || ids.Any(id => !IsValidId(id)) || !HasOutput) return;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择导出目录" };
        if (dialog.ShowDialog(this) != true) return;
        _directory = dialog.FolderName;
        _last = new(Libraries.IsChecked == true, Mode.SelectedIndex == 1, Step.IsChecked == true,
            Sources.IsChecked == true, Keep.IsChecked == true, new[] { "auto", "zh", "en" }[Meta.SelectedIndex],
            Workers.SelectedIndex + 1, ids.Length > 1);
        await RunAsync(ids);
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await RunAsync(_failed);

    private async Task RunAsync(string[] ids)
    {
        using var source = new CancellationTokenSource();
        _running = source;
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
            Bar.Value = ids.Length;
            Log.Text = _directory + Environment.NewLine + string.Join(Environment.NewLine, results.Select(x => x.ToString()));
            Summary.Text = $"完成 {ids.Length - _failed.Length} · 失败 {_failed.Length}";
        }
        catch (OperationCanceledException) { Summary.Text = "已取消，保留已完成的文件"; }
        catch (Exception ex) { Summary.Text = "导出失败"; Log.AppendText(ex.Message); }
        finally
        {
            _running = null;
            Options.IsEnabled = true;
            UpdateSelection(updateSummary: false);
            Stop.IsEnabled = false;
            Retry.IsEnabled = _failed.Length > 0;
        }
    }
}
