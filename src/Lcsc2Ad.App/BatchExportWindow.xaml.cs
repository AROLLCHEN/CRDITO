using System.Text.RegularExpressions;
using System.IO;
using System.Windows;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Ipc;
using Lcsc2Ad.Core.Models;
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
    private Dictionary<string, AdOutputNames> _names = new(StringComparer.OrdinalIgnoreCase);
    private string[] _basics = MainViewModel.BasicParts.Select(p => p.Id).ToArray();

    private readonly UnifiedAltiumLibraryPaths? _appendTo;

    public BatchExportWindow(MainViewModel vm, bool currentOnly = false, UnifiedAltiumLibraryPaths? appendTo = null)
    {
        _appendTo = appendTo;
        InitializeComponent();
        _vm = vm;
        var queued = !currentOnly && vm.PendingParts.Count > 0;
        RemoveQueued.Visibility = queued ? Visibility.Visible : Visibility.Collapsed;
        if (queued) ListTitle.Text = "待导出清单";
        var current = currentOnly ? vm.SelectedComponent : null;
        if (queued)
            _items = vm.PendingParts.Select(x => new Choice(x.Key, $"{x.Key}    {x.Value}") { Included = true }).ToArray();
        else if (currentOnly)
            _items = current is null ? [] : [new Choice(current.SourcePartId, current.ManufacturerPartNumber) { Included = true }];
        else
            _items = vm.Results.Where(x => x.Source == JlcEdaOnlineProvider.SourceName)
                .Select(x => new Choice(x.SourcePartId, $"{x.SourcePartId}    {x.ManufacturerPartNumber}")
                    { Included = x.SourcePartId == vm.SelectedComponent?.SourcePartId }).ToArray();
        Choices.ItemsSource = _items;
        ShowRemainingChoices();

        if (current != null)
        {
            Title = $"导出器件 · {current.ManufacturerPartNumber}";
            ListTitle.Text = "当前器件";
            BulkSelection.Visibility = AdditionalPicker.Visibility = Choices.Visibility = Visibility.Collapsed;
            CurrentDetails.DataContext = current;
            CurrentDetails.Visibility = Visibility.Visible;
            var fields = new Dictionary<string, string> { ["立创编号"] = current.SourcePartId };
            if (!string.IsNullOrWhiteSpace(current.PackageName)) fields["来源封装"] = current.PackageName;
            if (current.Symbol != null) fields["原理图"] = $"{current.Symbol.Pins.Count} 引脚";
            if (current.Footprint != null) fields["PCB 封装"] = $"{current.Footprint.Pads.Count} 焊盘";
            if (current.ThreeDModel != null) fields["3D 模型"] = "STEP";
            CurrentFields.ItemsSource = fields;
        }
        else if (_items.FirstOrDefault(x => x.Included) is { } selected) Choices.ScrollIntoView(selected);
        Workers.ItemsSource = Enumerable.Range(1, 8);
        Workers.SelectedIndex = 3;
        Mode.SelectedIndex = vm.SelectedExportMode.Value == ManualExportMode.SeparateLibraries ? 1 : 0;
        Step.IsChecked = Mode.SelectedIndex == 1;
        Mode.SelectionChanged += (_, _) =>
        {
            if (BothLibraries) Step.IsChecked = Mode.SelectedIndex == 1;
            UpdateSelection();
        };
        EdaTarget.SelectionChanged += (_, _) =>
        {
            var cadence = EdaTarget.SelectedIndex == 1;
            AdControls.Visibility = Sources.Visibility = cadence ? Visibility.Collapsed : Visibility.Visible;
            CadenceControls.Visibility = cadence ? Visibility.Visible : Visibility.Collapsed;
            Step.IsChecked = cadence || Mode.SelectedIndex == 1;
            UpdateSelection();
        };
        Additional.TextChanged += (_, _) => UpdateSelection();
        void RefreshOutputs(object? sender, EventArgs args)
        {
            Psm.Visibility = OlbMode.Visibility = OneFolder.Visibility = OnlyDraPad ? Visibility.Visible : Visibility.Collapsed;
            if (EdaTarget.SelectedIndex == 1) Step.IsChecked = !OnlyDraPad;
            UpdateSelection();
        }
        EdaTarget.SelectionChanged += RefreshOutputs;
        CompileAllegro.Checked += RefreshOutputs;
        CompileAllegro.Unchecked += RefreshOutputs;
        DrawingOnly.Checked += RefreshOutputs;
        DrawingOnly.Unchecked += RefreshOutputs;
        OlbMode.SelectionChanged += (_, _) => UpdateSelection();
        foreach (var option in new[] { Libraries, Pcb, Datasheet, Step, Sources, Psm, OneFolder })
            option.Click += Choice_Click;
        EdaTarget.SelectedIndex = vm.CadenceMode ? 1 : 0;
        CompileAllegro.IsChecked = vm.CadenceMode && AllegroLocator.Find(vm.AllegroExecutable) != null;
        if (appendTo!=null)
        {
            EdaTarget.SelectedIndex=0;
            Libraries.IsChecked=Pcb.IsChecked=true;
            Mode.SelectedIndex=2;
            Title="追加器件 · "+Path.GetFileName(appendTo.SchematicLibraryPath);
        }
        UpdateSelection();
        Closing += (_, e) =>
        {
            if (_running == null) return;
            e.Cancel = true;
            _running.Cancel();
        };
    }

    private void PasteBom_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var bom = BomPartSelection.Parse(Clipboard.GetText());
            var extra = bom.Ids.Except(SelectedIds(),StringComparer.OrdinalIgnoreCase).ToArray();
            if (extra.Length > 0)
                Additional.AppendText((Additional.Text.Length == 0 ? "" : Environment.NewLine) + string.Join(" ",extra));
            SummaryLine.Kind = bom.Invalid > 0 ? NoticeKind.Warning : NoticeKind.Info;
            Summary.Text = $"新增 {extra.Length} · 重复 {bom.Duplicates+bom.Ids.Length-extra.Length} · 不装 {bom.NotFitted} · 无效 {bom.Invalid}";
        }
        catch (Exception ex) when (ex is InvalidDataException or System.Runtime.InteropServices.ExternalException or
                                      Microsoft.VisualBasic.FileIO.MalformedLineException)
        {
            Notices.Warning(this,ex.Message,"未导入 BOM");
        }
    }

    private void Rename_Click(object sender, RoutedEventArgs e)
    {
        var ids = SelectedIds();
        var editor = new ExportRecordsWindow(_vm, ids, _names) { Owner = this };
        if (editor.ShowDialog() != true) return;
        foreach (var id in ids) _names.Remove(id);
        foreach (var entry in editor.Settings) _names[entry.Key] = entry.Value;
        UpdateSelection();
    }

    private void History_Click(object sender, RoutedEventArgs e)
    {
        var history = new ExportRecordsWindow(_vm) { Owner = this };
        if (history.ShowDialog() != true) return;
        foreach (var id in history.Queued)
        {
            var model = _vm.Results.FirstOrDefault(p => p.SourcePartId == id)?.ManufacturerPartNumber;
            _vm.PendingParts.TryAdd(id, model ?? "");
        }
        _vm.RefreshQueue();
        if (CurrentDetails.Visibility == Visibility.Collapsed)
        {
            var selected = history.Queued.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var row in _items.Where(row => selected.Contains(row.Id))) row.Included = true;
            _items = _items.Concat(selected.Where(id => !_items.Any(row => row.Id == id))
                .Select(id => new Choice(id, id + "    " + _vm.PendingParts[id]) { Included = true })).ToArray();
            Choices.ItemsSource = _items;
            ShowRemainingChoices();
            UpdateSelection();
        }
        else Notices.Info(this,$"已加入 {history.Queued.Length} 项。","待导出清单");
    }

    private void RemoveQueued_Click(object sender, RoutedEventArgs e)
    {
        foreach (var item in _items.Where(x => x.Included)) _vm.PendingParts.Remove(item.Id);
        _vm.RefreshQueue();
        _items = _items.Where(x => !x.Included).ToArray();
        Choices.ItemsSource = _items;
        ShowRemainingChoices();
        UpdateSelection();
    }

    private void ShowRemainingChoices()
    {
        Choices.Visibility = _items.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        NoResults.Visibility = _items.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        RemoveQueued.IsEnabled = _items.Length > 0;
    }

    private void SelectAll_Click(object sender, RoutedEventArgs e) => SelectItems(true);
    private void Clear_Click(object sender, RoutedEventArgs e) => SelectItems(false);
    private void SelectItems(bool value)
    {
        foreach (var item in _items) item.Included = value;
        Choices.Items.Refresh();
        UpdateSelection();
    }
    private bool BothLibraries => Libraries.IsChecked == true && Pcb.IsChecked == true;
    private bool CanIncludeBasics => EdaTarget.SelectedIndex == 1 || Libraries.IsChecked == true || Pcb.IsChecked == true;
    private void PickBasics_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new BasicPartsWindow(null, selected: _basics) { Owner = this };
        if (dialog.ShowDialog() != true) return;
        _basics = dialog.Selection;
        IncludeBasics.IsChecked = true;
        UpdateSelection();
    }

    private string[] SelectedIds() => _items.Where(x => x.Included).Select(x => x.Id)
            .Concat(Regex.Split(Additional.Text, @"[\s,，;；]+").Where(x => x.Length > 0))
            .Concat(CanIncludeBasics && IncludeBasics.IsChecked == true ? _basics : [])
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    private static bool IsValidId(string id) => Regex.IsMatch(id, @"\A[Cc][0-9]{1,18}\z");
    private bool HasOutput => CanIncludeBasics || Step.IsChecked == true || Sources.IsChecked == true || Datasheet.IsChecked == true;

    private void Choice_Click(object sender, RoutedEventArgs e) => UpdateSelection();

    private void UpdateSelection(bool updateSummary = true)
    {
        Mode.IsEnabled = BothLibraries;
        Mode.Visibility = BothLibraries ? Visibility.Visible : Visibility.Collapsed;
        Start.Content = EdaTarget.SelectedIndex == 0 && BothLibraries && Mode.SelectedIndex == 2
            ? "选择库并追加…" : "选择目录并导出…";
        Meta.IsEnabled = CanIncludeBasics;
        Rename.Visibility = EdaTarget.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
        StepOptions.Visibility = Step.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        IncludeBasics.IsEnabled = PickBasics.IsEnabled = CanIncludeBasics;
        if (!CanIncludeBasics) IncludeBasics.IsChecked = false;
        IncludeBasics.Content = $"加入基础元器件（{_basics.Length}）";
        var ids = SelectedIds();
        var invalid = ids.Count(id => !IsValidId(id));
        Rename.IsEnabled = ids.Length > 0 && invalid == 0 && _running == null;
        var count = _names.Keys.Intersect(ids,StringComparer.OrdinalIgnoreCase).Count();
        Rename.Content = count > 0 ? $"输出命名 ({count})…" : "输出命名…";
        Start.IsEnabled = ids.Length > 0 && invalid == 0 && HasOutput && _running == null;
        if (!updateSummary) return;
        if (_running == null)
        {
            OutputHeading.Text = "输出预览";
            Log.Text = DescribeOutputs();
        }
        SummaryLine.Kind = invalid > 0 || !HasOutput ? NoticeKind.Warning : NoticeKind.Info;
        Summary.Text = invalid > 0 ? $"有 {invalid} 个无效编号"
            : ids.Length == 0 ? "待导出 0 个器件"
            : !HasOutput ? "未选择导出内容"
            : $"待导出 {ids.Length} 个器件";
    }

    private string DescribeOutputs()
    {
        var outputs = new List<string>();
        if (OnlyDraPad)
        {
            outputs.Add("DRA + PAD");
            if (Psm.IsChecked == true) outputs.Add("PSM");
            if (OlbMode.SelectedIndex != 0)
                outputs.Add(OlbMode.SelectedIndex == 2 ? "合并 OLB（自动备份）" : "新建 OLB");
        }
        else if (EdaTarget.SelectedIndex == 1)
            outputs.Add(CompileAllegro.IsChecked == true ? "Capture XML + SKILL + 编译封装" : "Capture XML + Allegro SKILL");
        else
        {
            if (BothLibraries)
                outputs.Add(Mode.SelectedIndex switch
                {
                    0 => "合并 SchLib + PcbLib", 2 => "追加至已有 SchLib + PcbLib", _ => "独立 SchLib + PcbLib"
                });
            else if (Libraries.IsChecked == true) outputs.Add("独立 SchLib");
            else if (Pcb.IsChecked == true) outputs.Add("独立 PcbLib");
            if (Datasheet.IsChecked == true) outputs.Add("规格书 PDF");
            if (Sources.IsChecked == true) outputs.Add("原始 JSON");
        }
        if (Step.IsChecked == true) outputs.Add("STEP");
        if (outputs.Count == 0) return "尚未选择导出内容。";
        var summary=string.Join("  ·  ",outputs);
        return outputs.Any(x=>x.StartsWith("独立 ",StringComparison.Ordinal)) ? summary+"  ·  覆盖同名文件" : summary;
    }

    private void Stop_Click(object sender, RoutedEventArgs e) => _running?.Cancel();

    private string? _allegro;

    private bool OnlyDraPad => EdaTarget.SelectedIndex == 1 && CompileAllegro.IsChecked == true && DrawingOnly.IsChecked == true;

    private void CompileAllegro_Checked(object sender, RoutedEventArgs e)
    {
        _allegro = AllegroLocator.Find(_vm.AllegroExecutable);
        CompileAllegro.ToolTip = _allegro ?? "未检测到 Allegro";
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
            Notices.Warning(this, "请选择 Cadence 安装目录中的 allegro.exe。", "程序无效");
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
        var count = 2 + (Step.IsChecked == true ? 1 : 0) + (Psm.IsChecked == true ? 1 : 0);
        string? psm = null;
        var shared = OnlyDraPad && OneFolder.IsChecked == true;
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = shared ? "选择封装与模型共用目录" :
            OnlyDraPad ? $"选择 DRA 封装保存目录（1/{count}）" : "选择导出目录" };
        UnifiedAltiumLibraryPaths? target = null;
        if (!cadence && BothLibraries && Mode.SelectedIndex == 2 && _appendTo!=null)
        {
            if (!Notices.Confirm(this,$"将更新下列库，请先关闭并备份目标文件。\n{_appendTo.SchematicLibraryPath}\n{_appendTo.PcbLibraryPath}",
                "确认追加器件","追加")) return;
            target=_appendTo;
        }
        else if (!cadence && BothLibraries && Mode.SelectedIndex == 2)
        {
            var sch = new Microsoft.Win32.OpenFileDialog { Title = "选择要追加的原理图库", Filter = "原理图库|*.SchLib" };
            if (sch.ShowDialog(this) != true) return;
            var pcb = new Microsoft.Win32.OpenFileDialog { Title = "选择同一目录中的封装库", Filter = "封装库|*.PcbLib",
                InitialDirectory = Path.GetDirectoryName(sch.FileName) };
            if (pcb.ShowDialog(this) != true) return;
            if (!string.Equals(Path.GetDirectoryName(sch.FileName),Path.GetDirectoryName(pcb.FileName),StringComparison.OrdinalIgnoreCase))
            {
                Notices.Warning(this,"两个库必须位于同一目录，才能一起更新或回滚。","库目录不一致");
                return;
            }
            target = new(sch.FileName, pcb.FileName);
        }
        else if (dialog.ShowDialog(this) != true) return;
        string? pads = null;
        string? models = null;
        string? olb = null;
        bool merge = false;
        if (OnlyDraPad)
        {
            string? ChooseFolder(string title)
            {
                if (shared) return dialog.FolderName;
                var picker = new Microsoft.Win32.OpenFolderDialog { Title = title, InitialDirectory = dialog.FolderName };
                return picker.ShowDialog(this) == true ? picker.FolderName : null;
            }
            pads = ChooseFolder($"选择 PAD 焊盘保存目录（2/{count}）");
            if (pads == null) return;
            if (Psm.IsChecked == true)
            {
                psm = ChooseFolder($"选择 PSM 封装符号保存目录（3/{count}）");
                if (psm == null) return;
            }
            if (Step.IsChecked == true)
            {
                models = ChooseFolder($"选择 STEP 模型保存目录（{count}/{count}）");
                if (models == null) return;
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
                    Notices.Warning(this, "请选择 .olb 文件；新建时请使用未占用的文件名。", "文件名不可用");
                    return;
                }
            }
        }
        _directory = target == null ? dialog.FolderName : Path.GetDirectoryName(target.SchematicLibraryPath)!;
        _last = new(CanIncludeBasics, !BothLibraries || Mode.SelectedIndex == 1, Step.IsChecked == true,
            !cadence && Sources.IsChecked == true, Keep.IsChecked == true, new[] { "auto", "zh", "en" }[Meta.SelectedIndex],
            Workers.SelectedIndex + 1, ids.Length > 1, cadence, allegro, pads, models, olb, merge, psm, GeometryPolicy.SelectedIndex == 1,
            Libraries.IsChecked == true, Pcb.IsChecked == true, !cadence && Datasheet.IsChecked == true,
            cadence ? null : new Dictionary<string,AdOutputNames>(_names,StringComparer.OrdinalIgnoreCase), target);
        await RunAsync(ids);
    }

    private async void Retry_Click(object sender, RoutedEventArgs e) => await RunAsync(_failed);

    private async Task RunAsync(string[] ids)
    {
        using var source = new CancellationTokenSource();
        _running = source;
        Stop.Visibility = Bar.Visibility = Visibility.Visible;
        CloseAction.Visibility = Visibility.Collapsed;
        CloseAction.IsEnabled = false;
        Retry.Visibility = Visibility.Collapsed;
        History.IsEnabled = Rename.IsEnabled = OneFolder.IsEnabled = false;
        OutputHeading.Text = "导出记录";
        Bar.IsIndeterminate = _last!.Cadence;
        _failed = [];
        Start.IsEnabled = Retry.IsEnabled = Options.IsEnabled = false;
        Stop.IsEnabled = true;
        Bar.Maximum = ids.Length;
        Bar.Value = 0;
        SummaryLine.Kind = NoticeKind.Busy;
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
            IncludeBasics.IsChecked = false;
            if (RemoveQueued.Visibility == Visibility.Visible)
            {
                foreach (var id in done) _vm.PendingParts.Remove(id);
                _vm.RefreshQueue();
                _items = _items.Where(x => !done.Contains(x.Id)).ToArray();
                Choices.ItemsSource = _items;
                ShowRemainingChoices();
            }
            Bar.Value = ids.Length;
            Log.Text = _directory + Environment.NewLine + string.Join(Environment.NewLine, results.Select(x => x.ToString()));
            SummaryLine.Kind = _failed.Length == 0 ? NoticeKind.Success : _failed.Length == ids.Length ? NoticeKind.Error : NoticeKind.Warning;
            Summary.Text = $"完成 {ids.Length - _failed.Length} · 失败 {_failed.Length}";
        }
        catch (OperationCanceledException) { SummaryLine.Kind = NoticeKind.Info; Summary.Text = "已取消，保留已完成的文件"; }
        catch (Exception ex) { _failed = ids; SummaryLine.Kind = NoticeKind.Error; Summary.Text = "导出失败"; Log.AppendText(ex.Message); }
        finally
        {
            _running = null;
            Bar.IsIndeterminate = false;
            Options.IsEnabled = true;
            UpdateSelection(updateSummary: false);
            Stop.IsEnabled = false;
            Stop.Visibility = Visibility.Collapsed;
            CloseAction.IsEnabled = true;
            CloseAction.Visibility = Visibility.Visible;
            Bar.Visibility = Visibility.Hidden;
            History.IsEnabled = OneFolder.IsEnabled = true;
            Retry.Visibility = _failed.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
            Retry.IsEnabled = _failed.Length > 0;
        }
    }
}
