using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.App;

public partial class FilterWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly Dictionary<string,HashSet<string>> _selected;
    public ComponentFilter Result { get; private set; } = ComponentFilter.Empty;

    public FilterWindow(MainViewModel vm)
    {
        _vm = vm;
        _selected = vm.Filter.Choices.ToDictionary(p => p.Key, p => p.Value.ToHashSet());
        InitializeComponent();
        Stock.Text = vm.Filter.Stock?.ToString() ?? "";
        Low.Text = vm.Filter.MinPrice?.ToString(CultureInfo.InvariantCulture) ?? "";
        High.Text = vm.Filter.MaxPrice?.ToString(CultureInfo.InvariantCulture) ?? "";
        Stock.TextChanged += (_, _) => RefreshCount();
        Low.TextChanged += (_, _) => RefreshCount();
        High.TextChanged += (_, _) => RefreshCount();
        Rebuild();
    }

    private void Find_Changed(object sender, TextChangedEventArgs e)
    {
        if (IsLoaded) Rebuild();
    }

    private void Rebuild()
    {
        Columns.Children.Clear();
        var query = Find.Text.Trim();
        foreach (var (key, values) in _vm.FilterValues())
        {
            var options = values.Where(v => key.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                v.Contains(query, StringComparison.OrdinalIgnoreCase)).ToList();
            if (options.Count == 0) continue;
            if (!_selected.TryGetValue(key, out var chosen)) _selected[key] = chosen = [];
            var column = new DockPanel { Width = 200, Margin = new Thickness(0,0,8,0) };
            column.SetResourceReference(BackgroundProperty, "SurfaceBrush");
            var title = new TextBlock { FontWeight = FontWeights.SemiBold, Margin = new Thickness(10),
                TextTrimming = TextTrimming.CharacterEllipsis, ToolTip = key };
            void Label() => title.Text = chosen.Count > 0 ? $"{key} · 已选 {chosen.Count}" : key;
            Label();
            DockPanel.SetDock(title, Dock.Top);
            column.Children.Add(title);
            var items = new StackPanel();
            foreach (var value in options.OrderByDescending(chosen.Contains).ThenBy(x => x))
            {
                var box = new CheckBox { Margin = new Thickness(9,5,6,5), ToolTip = value, IsChecked = chosen.Contains(value),
                    Content = new TextBlock { Text = value, Width = 144, TextTrimming = TextTrimming.CharacterEllipsis } };
                box.Click += (_, _) =>
                {
                    if (box.IsChecked == true) chosen.Add(value); else chosen.Remove(value);
                    Label();
                    RefreshCount();
                };
                items.Children.Add(box);
            }
            column.Children.Add(new ScrollViewer { Content = items, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
            Columns.Children.Add(column);
        }
        if (Columns.Children.Count == 0)
            Columns.Children.Add(new TextBlock { Text = query.Length > 0 ? "没有符合的参数或选项" : "暂无可选参数，可继续加载或调整搜索关键词。", Margin = new Thickness(10) });
        RefreshCount();
    }

    private static decimal? Price(string text) => string.IsNullOrWhiteSpace(text) ? null :
        decimal.Parse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    private void RefreshCount()
    {
        More.Visibility = _vm.MoreCandidates ? Visibility.Visible : Visibility.Collapsed;
        try
        {
            long? stock = string.IsNullOrWhiteSpace(Stock.Text) ? null : long.Parse(Stock.Text.Trim(), NumberStyles.None);
            var low = Price(Low.Text);
            var high = Price(High.Text);
            if (low > high) throw new FormatException();
            Result = new ComponentFilter(_selected.Where(p => p.Value.Count != 0).ToDictionary(p => p.Key, p => p.Value),
                stock, low, high);
            Count.Text = $"{(_vm.MoreCandidates ? "已加载" : "候选")} {_vm.Candidates.Count} · 匹配 {_vm.Candidates.Count(Result.Matches)} · {Result.Count} 项条件";
            Apply.IsEnabled = More.IsEnabled;
        }
        catch (Exception ex) when (ex is FormatException or OverflowException)
        {
            Count.Text = "请检查库存整数及价格范围";
            Apply.IsEnabled = false;
        }
    }

    private async void More_Click(object sender, RoutedEventArgs e)
    {
        More.IsEnabled = Apply.IsEnabled = false;
        Count.Text = "正在加载更多参数…";
        await _vm.LoadMoreResultsAsync();
        if (!IsVisible) return;
        More.IsEnabled = true;
        Rebuild();
    }

    private void Reset_Click(object sender, RoutedEventArgs e)
    {
        _selected.Clear();
        Stock.Clear(); Low.Clear(); High.Clear(); Find.Clear();
        Rebuild();
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        using var cancellation = new CancellationTokenSource();
        void Cancel(object? s, EventArgs args) => cancellation.Cancel();
        Closed += Cancel;
        var controls = ((Grid)Content).Children.Cast<UIElement>().Take(4).ToArray();
        foreach (var control in controls) control.IsEnabled = false;
        Apply.IsEnabled = More.IsEnabled = false;
        Count.Text = "正在查找符合条件的器件…";
        try
        {
            if (await _vm.FindMatchesAsync(Result, cancellation.Token))
            {
                if (IsVisible) DialogResult = true;
                return;
            }
            if (!IsVisible) return;
            Rebuild();
            Count.Text = _vm.MoreCandidates ? "当前未匹配，可继续加载或调整条件。" : "没有匹配项，请调整或重置条件。";
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        catch (Exception ex) { Count.Text = "筛选失败：" + ex.Message; }
        finally
        {
            Closed -= Cancel;
            foreach (var control in controls) control.IsEnabled = true;
            Apply.IsEnabled = More.IsEnabled = true;
        }
    }
}
