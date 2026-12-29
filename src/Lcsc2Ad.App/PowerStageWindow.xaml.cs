using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Lcsc2Ad.Core.Power;

namespace Lcsc2Ad.App;

public partial class MainWindow
{
    private void PowerStage_Click(object sender, RoutedEventArgs e) =>
        new PowerStageWindow { Owner = this }.ShowDialog();
}

public partial class PowerStageWindow : Window
{
    private readonly string[] _labels = ["输入电压 (V)", "输出电压绝对值 (V)", "输出电流 (A)", "开关频率 (kHz)", "电感电流纹波 (%)", "输出电压纹波 (%)", "输出电容等效 ESR (mΩ)"];
    private readonly List<TextBox> _fields = [];
    private string _report = "";

    public PowerStageWindow()
    {
        InitializeComponent();
        foreach (var label in _labels)
        {
            Inputs.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,12,0,4) });
            var field = new TextBox { MinHeight = 36, FontSize = 16, VerticalContentAlignment = VerticalAlignment.Center };
            Inputs.Children.Add(field);
            _fields.Add(field);
            field.TextChanged += (_, _) => RefreshResults();
        }
        Mode.SelectionChanged += (_, _) =>
        {
            if (_fields[0].Text == "12" && _fields[1].Text == "5" && Mode.SelectedIndex == 1 ||
                _fields[0].Text == "5" && _fields[1].Text == "12" && Mode.SelectedIndex == 0)
                (_fields[0].Text, _fields[1].Text) = (_fields[1].Text, _fields[0].Text);
            Scroll.ScrollToTop();
            RefreshResults();
        };
        ResetFields();
    }

    private void Reset_Click(object sender, RoutedEventArgs e) => ResetFields();
    private void ResetFields()
    {
        string[] values = Mode.SelectedIndex == 1 ? ["5","12","2","500","30","1","5"] : ["12","5","2","500","30","1","5"];
        for (int i = 0; i < values.Length; i++) _fields[i].Text = values[i];
        Scroll.ScrollToTop();
    }

    private void RefreshResults()
    {
        Error.Text = "";
        Copy.IsEnabled = false;
        Steps.ItemsSource = null;
        Report.Visibility = Visibility.Collapsed;
        Heading.Text = "计算结果";
        var a = new double[_fields.Count];
        for (int i = 0; i < a.Length; i++)
            if (!double.TryParse(_fields[i].Text, NumberStyles.Float, CultureInfo.CurrentCulture, out a[i]))
            {
                Error.Text = $"请输入有效的{_labels[i]}";
                return;
            }
        try
        {
            var result = new PowerStage((Topology)Mode.SelectedIndex, a[0],a[1],a[2],a[3],a[4],a[5],a[6]).Calculate();
            Heading.Text = $"{a[0]} V → {(Mode.SelectedIndex == 2 ? -a[1] : a[1])} V  ·  {a[2]} A";
            Steps.ItemsSource = result;
            ShowOverview(result, a[3]);
            Report.Visibility = Visibility.Visible;
            _report = $"{((ComboBoxItem)Mode.SelectedItem).Content} · CCM 初选，ESR 与充放电纹波按峰峰值保守相加，忽略 ESL 和瞬态\n" +
                string.Join("\n", _labels.Select((s,i) => $"{s}：{a[i]}")) + "\n\n" +
                string.Join("\n", result.Select(s => $"{s.Label}：{s.Formula} = {s.Substitution} = {s.Result}"));
            Copy.IsEnabled = true;
        }
        catch (ArgumentException ex) { Error.Text = ex.Message; }
    }

    private void Help_Click(object sender, RoutedEventArgs e) =>
        Notices.Details(this, "电流纹波 = 电感电流峰峰值 / 电感平均电流。\n电压纹波 = 输出电压峰峰值 / 输出电压幅值。\n\n波形展示理想稳态连续导通模式下的三个周期，纵轴按峰谷范围缩放。公式中频率以 Hz 代入。\n\nESR 请填写工作频率和温度下整个输出电容组的等效值，单位 mΩ。填 0 忽略 ESR。ESR 与充放电纹波按峰峰值保守相加，未计 ESL、损耗和瞬态。选型请另核对偏压降容、饱和电流、耐压裕量和控制器限制。", "计算说明");

    private void ShowOverview(PowerStage.Step[] steps, double khz)
    {
        var duty = steps[2].Value;
        Metric0.Text = steps[0].Result;
        Metric1.Text = $"{100 * duty:G5} %";
        Metric2.Text = steps[6].Result;
        Metric3.Text = steps[14].Result;
        Peak.Text = $"峰值   {steps[7].Value:G5} A";
        Mean.Text = $"平均   {steps[4].Value:G5} A";
        Valley.Text = $"谷值   {steps[8].Value:G5} A";
        OnTime.Text = $"开通时间   {steps[3].Value:G5} µs";
        Period.Text = $"周期   {1000 / khz:G5} µs";
        var points = new PointCollection { new Point(0, 99) };
        var bands = new GeometryGroup();
        for (int i = 0; i < 3; i++)
        {
            double x = i * 200;
            bands.Children.Add(new RectangleGeometry(new Rect(x, 0, 200 * duty, 100)));
            points.Add(new Point(x + 200 * duty, 1));
            points.Add(new Point(x + 200, 99));
        }
        Wave.Points = points;
        OnIntervals.Data = bands;
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        try { Clipboard.SetText(_report); Notices.Success(this, "计算书已复制到剪贴板。", "开关电源计算"); }
        catch (System.Runtime.InteropServices.ExternalException) { Notices.Error(this, "剪贴板忙，请稍后重试。", "复制失败"); }
    }
}
