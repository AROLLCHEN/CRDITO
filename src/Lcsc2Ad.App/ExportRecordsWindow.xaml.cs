using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.App;

public partial class ExportRecordsWindow : Window
{
    private sealed class NameRow(string id, AdOutputNames? original)
    {
        public string PartId { get; } = id;
        public string? Symbol { get; set; } = original?.Symbol;
        public string? Footprint { get; set; } = original?.Footprint;
        public string? Step { get; set; } = original?.Step;
        public string? Pdf { get; set; } = original?.Pdf;
    }

    private readonly MainViewModel _vm;
    private readonly NameRow[]? _names;
    private int _page, _revision;
    private string _query = "";
    internal Dictionary<string, AdOutputNames> Settings { get; } = new(StringComparer.OrdinalIgnoreCase);
    internal string[] Queued { get; private set; } = [];

    internal ExportRecordsWindow(MainViewModel vm, string[]? ids = null,
        IReadOnlyDictionary<string,AdOutputNames>? names = null)
    {
        InitializeComponent();
        _vm = vm;
        void Column(string label, string property, int width = 0, bool edit = false)
        {
            Rows.Columns.Add(new DataGridTextColumn
            {
                Header = label,
                Binding = new Binding(property) { Mode = edit ? BindingMode.TwoWay : BindingMode.OneWay,
                    TargetNullValue = edit ? "默认" : "" },
                ElementStyle = (Style)FindResource("RecordText"),
                IsReadOnly = !edit,
                Width = width == 0 ? new DataGridLength(1,DataGridLengthUnitType.Star) : new DataGridLength(width),
                MinWidth = width == 0 ? 128 : width
            });
        }
        Column("立创编号", "PartId", 112);
        if (ids != null)
        {
            Title = "输出命名 · Altium Designer";
            Apply.Content = "应用命名";
            Help.Text = "双击单元格编辑，留空沿用默认名称。请勿填写扩展名。统一库中使用同名封装须匹配焊盘编号。";
            CountLabel.Text = $"已选 {ids.Length} 个器件";
            Pages.Visibility = Browse.Visibility = Search.Visibility = Visibility.Collapsed;
            Column("原理图符号", "Symbol", edit:true);
            Column("PCB 封装", "Footprint", edit:true);
            Column("STEP 文件", "Step", edit:true);
            Column("PDF 文件", "Pdf", edit:true);
            _names = ids.Select(id => new NameRow(id,names?.GetValueOrDefault(id))).ToArray();
            Rows.PreparingCellForEdit += (_,e) =>
            {
                if (e.EditingElement is TextBox { Text: "默认" } input) input.Clear();
            };
            Rows.ItemsSource = _names;
            return;
        }
        Title = "导出历史";
        Help.Text = "按编号、文件名或目录查找。Ctrl / Shift 多选后可加入待导出清单。";
        CountLabel.Visibility = Visibility.Collapsed;
        Apply.Content = "加入待导出清单";
        Rows.IsReadOnly = true;
        Column("导出时间","LocalTime",156);
        Column("模式","Target",84);
        Column("结果","Status",64);
        Column("输出内容","Outputs");
        Column("输出目录","Folder");
        Column("失败原因","Error");
        Loaded += async (_,_) => await RefreshAsync(0);
    }

    private async Task RefreshAsync(int page)
    {
        var revision = ++_revision;
        Prev.IsEnabled = Next.IsEnabled = Browse.IsEnabled = Apply.IsEnabled = false;
        try
        {
            var entries = await _vm.ExportHistoryAsync(_query, page * 100);
            if (_revision != revision) return;
            _page = page;
            Rows.ItemsSource = entries.Take(100).ToArray();
            Empty.Visibility = entries.Count > 0 ? Visibility.Collapsed : Visibility.Visible;
            PageLabel.Text = $"第 {page + 1} 页";
            Prev.IsEnabled = page > 0;
            Next.IsEnabled = entries.Count > 100;
            if (entries.Count > 0) Rows.SelectedIndex = 0;
        }
        catch (Exception ex) { Notices.Error(this, ex.Message, "无法读取导出历史"); }
    }

    private async void Previous_Click(object sender, RoutedEventArgs e) => await RefreshAsync(_page-1);
    private async void Next_Click(object sender, RoutedEventArgs e) => await RefreshAsync(_page+1);
    private async void Search_Click(object sender, RoutedEventArgs e)
    {
        _query = Term.Text;
        await RefreshAsync(0);
    }
    private void Term_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter) return;
        e.Handled = true;
        Search_Click(sender,e);
    }
    private void Selection_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (Rows.IsReadOnly)
            Apply.IsEnabled = Browse.IsEnabled = Rows.SelectedItem is ExportEntry;
    }
    private void Browse_Click(object sender, RoutedEventArgs e)
    {
        if (Rows.SelectedItem is not ExportEntry item) return;
        try
        {
            if (!Directory.Exists(item.Folder)) throw new DirectoryNotFoundException("原输出目录已移动或不存在。");
            Process.Start(new ProcessStartInfo(Path.GetFullPath(item.Folder)) { UseShellExecute = true });
        }
        catch (Exception ex) { Notices.Error(this,ex.Message,"无法打开目录"); }
    }
    private void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_names == null)
            Queued = Rows.SelectedItems.OfType<ExportEntry>().Select(e=>e.PartId).Distinct().ToArray();
        else
        {
            if (!Rows.CommitEdit(DataGridEditingUnit.Cell, true) || !Rows.CommitEdit(DataGridEditingUnit.Row,true)) return;
            Settings.Clear();
            foreach (var row in _names)
            {
                try
                {
                    var names = new AdOutputNames(AdOutputNames.Check(row.Symbol),AdOutputNames.Check(row.Footprint),
                        AdOutputNames.Check(row.Step),AdOutputNames.Check(row.Pdf));
                    if (names != new AdOutputNames()) Settings.Add(row.PartId,names);
                }
                catch (InvalidDataException ex)
                {
                    Rows.SelectedItem = row;
                    Rows.ScrollIntoView(row);
                    Notices.Warning(this,ex.Message,row.PartId);
                    return;
                }
            }
        }
        DialogResult = true;
    }
}
