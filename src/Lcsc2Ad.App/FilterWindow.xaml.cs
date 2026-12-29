using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.App;

public partial class FilterWindow : Window
{
    private readonly MainViewModel? _vm;
    private IReadOnlyCollection<ComponentRecord> _parts;
    private ComponentFilter _initial;
    private readonly Dictionary<string,HashSet<string>> _selected;
    private readonly Dictionary<string,Field> _fields=new();
    private Dictionary<(string Key,string Value),int> _counts=[];
    private bool _drawing;
    private bool _resetting;
    private bool _searching;
    private int _columns=5;
    private bool MayLoad => Scope?.HasMore ?? (_vm?.MoreCandidates==true);
    public ComponentFilter Result { get; private set; }=ComponentFilter.Empty;

    private sealed class Field(string key, string[] values, string[] units)
    {
        public string Key { get; }=key;
        public string[] Values { get; }=values;
        public string[] Units { get; }=units;
        public string Query="", Low="", High="", Unit=units.FirstOrDefault() ?? "";
        public WrapPanel? List;
        public ScrollViewer? Scroll;
        public int Limit=16;
    }

    public FilterWindow(MainViewModel vm) : this(vm.Candidates,vm.Filter,true,vm) { }

    public FilterWindow(IReadOnlyCollection<ComponentRecord> parts, ComponentFilter filter, bool supply, MainViewModel? vm=null)
    {
        _vm=vm;
        _parts=parts;
        _initial=filter;
        _selected=filter.Choices.ToDictionary(p=>p.Key,p=>p.Value.ToHashSet());
        InitializeComponent();
        Width=Math.Min(Width,SystemParameters.WorkArea.Width-24);
        Height=Math.Min(Height,SystemParameters.WorkArea.Height-24);
        Supply.Visibility=supply?Visibility.Visible:Visibility.Collapsed;
        HasStock.IsChecked=filter.Stock==1;
        Stock.Text=filter.Stock==1?"":filter.Stock?.ToString() ?? "";
        HasPdf.IsChecked=filter.RequireDatasheet;
        Low.Text=filter.MinPrice?.ToString(CultureInfo.InvariantCulture) ?? "";
        High.Text=filter.MaxPrice?.ToString(CultureInfo.InvariantCulture) ?? "";
        Stock.TextChanged+=(_,_)=>RefreshCount();
        Low.TextChanged+=(_,_)=>RefreshCount();
        High.TextChanged+=(_,_)=>RefreshCount();
        HasStock.Click+=(_,_)=>RefreshCount();
        HasPdf.Click+=(_,_)=>RefreshCount();
        Closed+=(_,_)=>{ _lifetime.Cancel(); _lifetime.Dispose(); };
        if(vm is {IsLocal:false})
        {
            ChangeScope.Visibility=Visibility.Visible;
            ScopeName.Text=vm.Query.Trim()+"  ▾";
            if(string.IsNullOrWhiteSpace(vm.Query))
            {
                ShowDirectory();
                return;
            }
        }
        Rebuild();
    }

    private static int Priority(string key) => key switch
    {
        "分类"=>0, "品牌"=>1, "封装"=>2,
        "阻值" or "容值" or "电感值" or "CPU内核" or "类型" or "引脚数" or "漏源电压(Vdss)"=>3,
        "精度" or "额定电压" or "供电电压" or "程序存储容量" or "额定电流" or "功率" or "间距"=>4,
        "SMT 库" or "支持贴装" or "模型资源"=>7,
        "整包数量" or "包装方式" or "销售单位"=>8,
        _=>5
    };

    private static (decimal? Number,string Unit) ReadNumber(string value) =>
        SpecificationRange.TryScalar(value.Split(['~','～'],2)[0],out var unit,out var number)
            ? (number,unit) : (null,"");

    private void Rebuild()
    {
        var groups=Scope!=null ? MainViewModel.FilterValues(_parts,_initial,Scope.Facets)
            : _vm?.FilterValues() ?? MainViewModel.FilterValues(_parts,_initial);
        foreach(var (key,values) in groups.Where(x=>x.Value.Count>0).OrderBy(x=>Priority(x.Key)))
        {
            _selected.TryAdd(key,[]);
            var sorted=values.Select(v=>(Value:v,Parsed:ReadNumber(v))).ToArray();
            var unit=sorted.Select(v=>v.Parsed.Unit).FirstOrDefault(u=>u.Length>0);
            var units=unit==null ? [] : SpecificationRange.Options(unit);
            if (sorted.Any(x=>x.Parsed.Number!=null && !units.Contains(x.Parsed.Unit))) units=[];
            var field=new Field(key,sorted.OrderBy(x=>x.Parsed.Number??decimal.MaxValue)
                .ThenBy(x=>x.Value,StringComparer.OrdinalIgnoreCase).Select(x=>x.Value).ToArray(),units);
            if(_fields.TryGetValue(key,out var old))
            {
                field.Query=old.Query; field.Low=old.Low; field.High=old.High; field.Unit=old.Unit;
            }
            else if (_initial.Ranges.TryGetValue(key,out var range))
            {
                field.Unit=range.Unit;
                field.Low=Display(range.Low,range.Unit);
                field.High=Display(range.High,range.Unit);
            }
            else if(units.Length>0)
                field.Unit=sorted.Where(x=>x.Parsed.Number.HasValue).GroupBy(x=>x.Parsed.Unit).MaxBy(g=>g.Count())!.Key;
            _fields[key]=field;
        }
        Overview.Text=$"{_fields.Count} 项参数   /   {_fields.Values.Sum(f=>f.Values.Length):N0} 个选项";
        DrawFields();
    }

    private static string Display(decimal? value,string unit) =>
        (value/SpecificationRange.Factor(unit))?.ToString("0.##################",CultureInfo.InvariantCulture) ?? "";

    private void Area_Changed(object sender,SizeChangedEventArgs e)
    {
        if(Area==null || _fields.Count==0 || _drawing || FilterBody.Visibility!=Visibility.Visible) return;
        if(!e.WidthChanged)
        {
            if (Stacked.IsChecked!=true)
                foreach (var outer in Columns.Children.OfType<Border>())
                    if(outer.Tag is Field) outer.Height=Math.Max(180,Area.ActualHeight-(Quick.IsChecked==true ? 8:23));
            return;
        }
        Dispatcher.InvokeAsync(()=>DrawFields(),DispatcherPriority.Loaded);
    }

    private double CardWidth=>Math.Max(204,(Area.ActualWidth-15)/_columns);
    private void Mode_Click(object sender,RoutedEventArgs e) => DrawFields();
    private void Find_Changed(object sender, TextChangedEventArgs e)
    {
        if (!_resetting && _fields.Count>0) DrawFields();
    }
    private void OnlyMatching_Click(object sender,RoutedEventArgs e) => RefreshCount();
    private void Field_Changed(object sender,SelectionChangedEventArgs e)
    {
        if (!_drawing && Navigation.SelectedItem is string field) DrawFields(field);
    }

    private void DrawFields(string? focus=null)
    {
        if(_drawing) return;
        _drawing=true;
        try
        {
            var quick=Quick.IsChecked==true;
            var horizontal=Scrolling.IsChecked==true;
            _columns=Area.ActualWidth<320 ? 5 : Math.Max(2,(int)((Area.ActualWidth-15)/210));
            Columns.Children.Clear();
            Scroller.HorizontalScrollBarVisibility=horizontal?ScrollBarVisibility.Auto:ScrollBarVisibility.Disabled;
            Scroller.VerticalScrollBarVisibility=horizontal?ScrollBarVisibility.Disabled:ScrollBarVisibility.Auto;
            Scroller.ScrollToHome();
            Navigation.Visibility=quick?Visibility.Visible:Visibility.Collapsed;
            var query=Find.Text.Trim();
            var visible=new List<Field>();
            foreach(var field in _fields.Values)
            {
                field.List=null;
                field.Scroll=null;
                if(field.Key.Contains(query,StringComparison.OrdinalIgnoreCase) ||
                    field.Values.Any(v=>v.Contains(query,StringComparison.OrdinalIgnoreCase))) visible.Add(field);
            }
            if(quick)
            {
                focus??=Navigation.SelectedItem as string;
                Navigation.ItemsSource=visible.Select(f=>f.Key).ToArray();
                Navigation.SelectedItem=visible.Any(f=>f.Key==focus)?focus:visible.FirstOrDefault()?.Key;
                if(Navigation.SelectedItem!=null) Navigation.ScrollIntoView(Navigation.SelectedItem);
                visible=visible.Where(f=>f.Key==Navigation.SelectedItem as string).ToList();
            }
            foreach(var field in visible)
            {
                var width=quick?Math.Max(420,Area.ActualWidth-178):horizontal?217:CardWidth;
                var height=quick||horizontal?Math.Max(216,Area.ActualHeight-(quick?0:15)):247;
                Columns.Children.Add(new Border { Tag=field,Width=width-8,Height=height-8,Margin=new Thickness(0,0,8,8) });
            }
            if(visible.Count==0) Columns.Children.Add(new TextBlock{Text="没有符合的参数或选项",Margin=new Thickness(15)});
        }
        finally { _drawing=false; }
        RefreshCount();
    }

    private void Viewport_Changed(object sender,ScrollChangedEventArgs e)
    {
        if (e.OriginalSource==Scroller && !_drawing && _fields.Count>0)
            MaterializeCards(false);
    }

    // Some brands expose over a hundred parameters. Keep lightweight slots for
    // scrolling, but only create controls for the current viewport and a small buffer.
    private void MaterializeCards(bool refresh)
    {
        var quick=Quick.IsChecked==true;
        var horizontal=Scrolling.IsChecked==true;
        var top=horizontal?Scroller.HorizontalOffset:Scroller.VerticalOffset;
        var span=horizontal?Scroller.ViewportWidth:Scroller.ViewportHeight;
        if (span<=0) span=horizontal?Width:Height;
        for(var i=0;i<Columns.Children.Count;i++)
        {
            if(Columns.Children[i] is not Border { Tag:Field field } slot) continue;
            var start=horizontal?i*217d:i/_columns*247d;
            if(!quick && (start>top+span+50 || start+300<top) && !slot.IsKeyboardFocusWithin)
            {
                if(slot.Child!=null)
                {
                    slot.Child=null;
                    field.List=null;
                    field.Scroll=null;
                }
                continue;
            }
            if (slot.Child==null)
            {
                field.Limit=quick?60:16;
                slot.Child=Card(field,quick);
                Populate(field);
            }
            else if(refresh) Populate(field);
        }
    }

    private Button Link(string text,Action action)
    {
        var button=new Button {Content=text,Style=(Style)FindResource("QuietButton"),Padding=new Thickness(6,0,6,0),MinHeight=26};
        button.SetResourceReference(ForegroundProperty,"AccentBrush");
        button.Click+=(_,_)=>action();
        return button;
    }

    private Border Card(Field field,bool quick)
    {
        var card=new Border {Padding=new Thickness(10,7,7,8),
            BorderThickness=new Thickness(1),CornerRadius=new CornerRadius(6)};
        card.SetResourceReference(BackgroundProperty,"SurfaceBrush");
        card.SetResourceReference(Border.BorderBrushProperty,"BorderBrush");
        var panel=new DockPanel();
        card.Child=panel;
        void Top(UIElement c) {DockPanel.SetDock(c,Dock.Top);panel.Children.Add(c);}
        var header=new DockPanel{Margin=new Thickness(0,0,0,6)};
        void Right(Button b) {DockPanel.SetDock(b,Dock.Right);header.Children.Add(b);}
        if(quick)
        {
            Right(Link("重置本项",()=>{
                _selected[field.Key].Clear();
                field.Query=field.Low=field.High="";
                DrawFields(field.Key);
            }));
            Right(Link("全选可用项",()=>{
                foreach(var v in Options(field).Where(v=>_counts.ContainsKey((field.Key,v))))
                    _selected[field.Key].Add(v);
                RefreshCount();
            }));
        }
        else Right(Link("更多",()=>{Quick.IsChecked=true;DrawFields(field.Key);}));
        var title=field.Key=="封装"?"封装 / 规格":field.Key;
        header.Children.Add(new TextBlock{Text=title,FontWeight=FontWeights.SemiBold,FontSize=14,ToolTip=title,
            VerticalAlignment=VerticalAlignment.Center,TextTrimming=TextTrimming.CharacterEllipsis});
        Top(header);
        if(quick || field.Units.Length==0)
        {
            var lookup=Input(field.Query,"搜索筛选条件",out var text);
            if(quick){ lookup.MaxWidth=350;lookup.HorizontalAlignment=HorizontalAlignment.Left;lookup.Width=320; }
            text.TextChanged+=(_,_)=>{field.Query=text.Text; field.Limit=60;field.Scroll?.ScrollToTop();Populate(field);};
            Top(lookup);
        }
        if(field.Units.Length>0)
        {
            var range=new DockPanel{Margin=new Thickness(0,0,0,6)};
            var combo=new ComboBox {Width=quick?100:field.Unit.Length>=4?84:65,Height=29,MinHeight=0,Padding=new Thickness(4,0,0,0),
                ItemsSource=field.Units,SelectedItem=field.Unit,ToolTip="数值单位"};
            DockPanel.SetDock(combo,Dock.Right);
            range.Children.Add(combo);
            var bounds=new System.Windows.Controls.Primitives.UniformGrid{Columns=2,MaxWidth=quick?310:1000};
            var low=Input(field.Low,"最小",out var a);
            var high=Input(field.High,"最大",out var b);
            low.Margin=high.Margin=new Thickness(0,0,4,0);
            bounds.Children.Add(low);bounds.Children.Add(high);range.Children.Add(bounds);
            if(quick){range.Width=410;range.HorizontalAlignment=HorizontalAlignment.Left;}
            Top(range);
            a.TextChanged+=(_,_)=>{field.Low=a.Text;RefreshCount();};
            b.TextChanged+=(_,_)=>{field.High=b.Text;RefreshCount();};
            combo.SelectionChanged+=(_,_)=>{if(combo.SelectedItem is string u){field.Unit=u;RefreshCount();}};
        }
        field.List=new WrapPanel();
        field.Scroll=new ScrollViewer {Content=field.List,HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled, VerticalScrollBarVisibility=ScrollBarVisibility.Auto};
        field.Scroll.PreviewMouseWheel+=(_,e)=>{
            if (field.Scroll is not {} list || e.Delta>0 && list.VerticalOffset>0 ||
                e.Delta<0 && list.VerticalOffset<list.ScrollableHeight) return;
            if(Scrolling.IsChecked==true) Scroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset-e.Delta);
            else Scroller.ScrollToVerticalOffset(Scroller.VerticalOffset-e.Delta);
            e.Handled=true;
        };
        field.Scroll.ScrollChanged+=(sender,e)=>{
            if(sender==field.Scroll && (e.VerticalChange>0 || e.ViewportHeight>=e.ExtentHeight) && e.VerticalOffset+e.ViewportHeight>=e.ExtentHeight-25 &&
                field.List?.Children.Count>=field.Limit && field.Limit<field.Values.Length)
            {field.Limit+=60;Populate(field);}
        };
        panel.Children.Add(field.Scroll);
        return card;
    }
    private static Grid Input(string initial,string hint,out TextBox input)
    {
        var text=new TextBox{Text=initial,Height=29,MinHeight=0,Padding=new Thickness(6,0,4,0),
            VerticalContentAlignment=VerticalAlignment.Center,ToolTip=hint};
        input=text;
        var prompt=new TextBlock {Text=hint,IsHitTestVisible=false,Margin=new Thickness(7,0,2,0),VerticalAlignment=VerticalAlignment.Center,
            TextTrimming=TextTrimming.CharacterEllipsis,Visibility=initial==""?Visibility.Visible:Visibility.Collapsed};
        prompt.SetResourceReference(ForegroundProperty,"MutedBrush");
        text.TextChanged+=(_,_)=>prompt.Visibility=text.Text==""?Visibility.Visible:Visibility.Collapsed;
        return new Grid {Children={text,prompt},Margin=new Thickness(0,0,0,6)};
    }

    private IEnumerable<string> Options(Field f)
    {
        var query=Find.Text.Trim();
        var keyMatch=f.Key.Contains(query,StringComparison.OrdinalIgnoreCase);
        return f.Values.Where(v=>(keyMatch || v.Contains(query,StringComparison.OrdinalIgnoreCase)) &&
            v.Contains(f.Query.Trim(),StringComparison.OrdinalIgnoreCase) &&
            (_selected[f.Key].Contains(v) || OnlyMatching.IsChecked!=true || MayLoad || _counts.ContainsKey((f.Key,v))));
    }

    private void Populate(Field field)
    {
        if(field.List is not {} panel || field.Scroll==null) return;
        var quick=Quick.IsChecked==true;
        var width=quick?Math.Max(370,Area.ActualWidth-222):Scrolling.IsChecked==true?172:CardWidth-50;
        var cellWidth=quick?Math.Floor(width/Math.Max(2,(int)(width/155))):width;
        var selected=_selected[field.Key];
        var offset=field.Scroll.VerticalOffset;
        panel.Children.Clear();
        foreach(var value in Options(field).OrderByDescending(v=>_counts.ContainsKey((field.Key,v))).Take(field.Limit))
        {
            var count=_counts.GetValueOrDefault((field.Key,value));
            var label=new DockPanel();
            var tally=new TextBlock{Text=count==0&&MayLoad?"…":count.ToString(),Margin=new Thickness(4,0,0,0),
                FontSize=12, VerticalAlignment=VerticalAlignment.Center};
            tally.SetResourceReference(ForegroundProperty,"MutedBrush");
            DockPanel.SetDock(tally,Dock.Right);
            label.Children.Add(tally);
            label.Children.Add(new TextBlock {Text=value,TextTrimming=TextTrimming.CharacterEllipsis});
            var box=new CheckBox{ Content=label, ToolTip=value, IsChecked=selected.Contains(value),
                Style=(Style)FindResource("FacetValue"), Width=cellWidth-10,
                IsEnabled=count>0||MayLoad||selected.Contains(value)};
            box.Click+=(_,_)=>{
                if(box.IsChecked==true)selected.Add(value);else selected.Remove(value);
                RefreshCount();
            };
            panel.Children.Add(box);
        }
        if(panel.Children.Count==0) panel.Children.Add(new TextBlock{Text="无匹配项",Margin=new Thickness(5,6,0,0)});
        field.Scroll.ScrollToVerticalOffset(offset);
    }

    private static decimal? Price(string text) => string.IsNullOrWhiteSpace(text) ? null :
        decimal.Parse(text.Trim(), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture);

    private void RefreshCount()
    {
        if (_resetting || _drawing) return;
        More.Visibility=MayLoad?Visibility.Visible:Visibility.Collapsed;
        var invalid="请检查库存整数及价格范围";
        try
        {
            long? stock=string.IsNullOrWhiteSpace(Stock.Text)?null:long.Parse(Stock.Text.Trim(),NumberStyles.None);
            if (HasStock.IsChecked==true) stock=Math.Max(stock??0,1);
            var low=Price(Low.Text);
            var high=Price(High.Text);
            if(low>high)throw new FormatException();
            var ranges=new Dictionary<string,SpecificationRange>();
            foreach(var field in _fields.Values)
            {
                if (field.Low.Length==0 && field.High.Length==0) continue;
                invalid=$"请检查「{field.Key}」的范围，最小值不能大于最大值";
                decimal? Parse(string s)=>string.IsNullOrWhiteSpace(s)?null:
                    decimal.Parse(s.Trim(),NumberStyles.AllowDecimalPoint|NumberStyles.AllowLeadingSign,CultureInfo.InvariantCulture)*SpecificationRange.Factor(field.Unit);
                var min=Parse(field.Low);
                var max=Parse(field.High);
                if(min>max)throw new FormatException();
                if(min!=null||max!=null) ranges.Add(field.Key,new(field.Unit,min,max));
            }
            Result=new ComponentFilter(_selected.Where(p=>p.Value.Count!=0).ToDictionary(p=>p.Key,p=>p.Value.ToHashSet()),stock,low,high)
                {Ranges=ranges,RequireDatasheet=HasPdf.IsChecked==true};
            var (matches,counts)=Result.CountOptions(_parts,_fields.Keys);
            _counts=counts;
            MaterializeCards(true);
            Chips.Children.Clear();
            void Chip(string label,Action remove)
            {
                var chip=Link(label+"  ×",remove);
                chip.MaxWidth=234;chip.ToolTip="移除 "+label;
                chip.Margin=new Thickness(0,6,6,0);
                chip.Content=new TextBlock{Text=label+"  ×",TextTrimming=TextTrimming.CharacterEllipsis};
                Chips.Children.Add(chip);
            }
            foreach(var (key,choices) in Result.Choices)
            {
                if(choices.Count>5)
                    Chip($"{key}：已选 {choices.Count} 项",()=>{_selected[key].Clear();RefreshCount();});
                else foreach(var v in choices) Chip($"{key}：{v}",()=>{_selected[key].Remove(v);RefreshCount();});
            }
            foreach(var key in ranges.Keys)
            {
                var f=_fields[key];
                Chip($"{key}：{f.Low} ~ {f.High} {f.Unit}",()=>{f.Low=f.High="";DrawFields();});
            }
            CountLine.Kind = matches == 0 ? NoticeKind.Warning : NoticeKind.Info;
            Count.Text=$"{(MayLoad?"已加载":"候选")} {_parts.Count}   /   匹配 {matches}   /   {Result.Count} 项条件";
            Apply.IsEnabled=!_searching && More.IsEnabled && (MayLoad || matches>0 || Result.Count==0);
        }
        catch(Exception ex) when (ex is FormatException or OverflowException)
        {
            CountLine.Kind = NoticeKind.Warning;
            Count.Text=invalid;
            Apply.IsEnabled=false;
        }
    }

    private async void More_Click(object sender,RoutedEventArgs e)
    {
        if (_vm==null) return;
        More.IsEnabled=Apply.IsEnabled=false;
        CountLine.Kind = NoticeKind.Busy;
        Count.Text="正在加载更多规格…";
        ChangeScope.IsEnabled=false;
        try
        {
            if(Scope!=null) await _vm.LoadScopePageAsync(Scope,_lifetime.Token);
            else await _vm.LoadMoreResultsAsync();
            if(!IsVisible)return;
            More.IsEnabled=true;
            Rebuild();
        }
        catch (OperationCanceledException) when (!IsVisible) { }
        catch (Exception ex)
        {
            More.IsEnabled=true;
            RefreshCount();
            CountLine.Kind = NoticeKind.Error;
            Count.Text="加载失败："+ex.Message;
        }
        finally { ChangeScope.IsEnabled=true; }
    }

    private void Reset_Click(object sender,RoutedEventArgs e)
    {
        _resetting=true;
        foreach(var choices in _selected.Values)choices.Clear();
        foreach(var f in _fields.Values){ f.Low=f.High=f.Query="";f.Limit=60; }
        HasStock.IsChecked=HasPdf.IsChecked=false;
        OnlyMatching.IsChecked=true;
        Stock.Clear();Low.Clear();High.Clear();Find.Clear();
        _resetting=false;
        DrawFields();
    }

    private async void Apply_Click(object sender, RoutedEventArgs e)
    {
        if (_vm==null) { DialogResult=true; return; }
        _searching=true;
        var controls = FilterBody.Children.Cast<UIElement>().Take(4).ToArray();
        foreach (var control in controls) control.IsEnabled = false;
        Reset.IsEnabled = Apply.IsEnabled = More.IsEnabled = false;
        CountLine.Kind = NoticeKind.Busy;
        Count.Text = "正在查找符合条件的器件…";
        try
        {
            if (await _vm.FindMatchesAsync(Result, _lifetime.Token, Scope))
            {
                if (IsVisible) DialogResult = true;
                return;
            }
            if (!IsVisible) return;
            Rebuild();
            CountLine.Kind = NoticeKind.Warning;
            Count.Text = MayLoad ? "当前未匹配，可继续加载或调整条件。" : "没有匹配项，请调整或重置条件。";
        }
        catch (OperationCanceledException) when (!IsVisible) { }
        catch (Exception ex) { CountLine.Kind = NoticeKind.Error; Count.Text = "筛选失败：" + ex.Message; }
        finally
        {
            _searching=false;
            foreach (var control in controls) control.IsEnabled = true;
            Reset.IsEnabled = Apply.IsEnabled = More.IsEnabled = true;
        }
    }
}
