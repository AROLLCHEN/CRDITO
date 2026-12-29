using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Core.Models;

namespace Lcsc2Ad.App;

public partial class FilterWindow
{
    // Common starting points remain usable without fetching a catalog on startup.
    private static readonly (string Group,string[] Values)[] Common =
    [
        ("电阻 / 电容", ["贴片电阻","贴片电容","铝电解电容","钽电容","薄膜电容","采样电阻","排阻","热敏电阻","压敏电阻","可调电阻"]),
        ("电感 / 磁性器件", ["功率电感","一体成型电感","贴片电感","磁珠","共模电感","变压器"]),
        ("分立器件", ["MOS管","三极管","肖特基二极管","稳压二极管","开关二极管","整流二极管","整流桥","IGBT","氮化镓晶体管","晶闸管"]),
        ("电源管理", ["DC-DC转换器","线性稳压器","LDO","电池充电管理","电池保护芯片","电压基准","栅极驱动器","电机驱动芯片","LED驱动芯片","AC-DC控制器"]),
        ("处理器 / 存储", ["单片机","ARM微控制器","FPGA","CPLD","EEPROM","NOR FLASH","NAND FLASH","SRAM","SDRAM","实时时钟"]),
        ("模拟 / 数字", ["运算放大器","比较器","仪表放大器","电流检测放大器","模拟开关","模数转换器","数模转换器","逻辑门","电平转换器","移位寄存器"]),
        ("接口 / 通信", ["CAN收发器","RS485收发器","RS232收发器","USB转串口","以太网芯片","数字隔离器","射频开关","蓝牙模块","WiFi模块","天线"]),
        ("连接器 / 开关", ["排针","排母","接线端子","USB连接器","FPC连接器","板对板连接器","同轴连接器","轻触开关","拨码开关","继电器"]),
        ("时钟 / 保护", ["无源晶振","有源晶振","时钟发生器","保险丝","自恢复保险丝","TVS二极管","ESD保护器件"]),
        ("传感 / 光电", ["温度传感器","霍尔传感器","电流传感器","加速度传感器","光耦","发光二极管","光电二极管","数码管","液晶屏","蜂鸣器"])
    ];

    internal MainViewModel.FilterScope? Scope { get; private set; }
    private readonly CancellationTokenSource _lifetime = new();
    private CancellationTokenSource? _directoryRequest;
    private string? _dimension;
    private string[] _directoryOptions = [];
    private string? _retryValue;
    private int _directoryPage;
    private const int DirectoryPageSize = 100;
    private int DirectoryColumns => Math.Max(2,(int)(((DirectoryScroll.ActualWidth>0 ? DirectoryScroll.ActualWidth : Width-60)-170)/162));

    private void DirectorySize_Changed(object sender,SizeChangedEventArgs e)
    {
        if (!e.WidthChanged) return;
        foreach (Border row in DirectoryRows.Children)
            if (row.Child is Grid grid && grid.Children[1] is UniformGrid choices)
                choices.Columns=DirectoryColumns;
    }

    private void PickScope_Click(object sender,RoutedEventArgs e) => ShowDirectory();
    private void ReturnToFilter_Click(object sender,RoutedEventArgs e)
    {
        _directoryRequest?.Cancel();
        DirectoryPanel.Visibility=Visibility.Collapsed;
        FilterBody.Visibility=Visibility.Visible;
    }

    private void ShowDirectory()
    {
        FilterBody.Visibility=Visibility.Collapsed;
        DirectoryPanel.Visibility=Visibility.Visible;
        ReturnToFilter.Visibility=Scope!=null || !string.IsNullOrWhiteSpace(_vm?.Query) ? Visibility.Visible : Visibility.Collapsed;
        CommonTab.IsChecked=true;
        _dimension=null;
        DirectoryFind.Clear();
        RenderDirectory();
    }

    private void ClearDirectory_Click(object sender,RoutedEventArgs e)=>DirectoryFind.Clear();

    private void DirectoryFind_Changed(object sender,TextChangedEventArgs e)
    {
        if(DirectoryRows!=null && DirectoryPanel.Visibility==Visibility.Visible)
        {
            if (_directoryRequest!=null && _dimension!=null && _directoryOptions.Length==0) return;
            _directoryRequest?.Cancel();
            RenderDirectory();
        }
    }

    private async void DirectoryTab_Click(object sender,RoutedEventArgs e)
    {
        _directoryRequest?.Cancel();
        _dimension=((RadioButton)sender).Tag as string;
        _directoryOptions=[];
        DirectoryFind.Clear();
        if (_dimension==null) RenderDirectory();
        else await FetchDirectoryAsync();
    }

    private async void Retry_Click(object sender,RoutedEventArgs e)
    {
        if (_retryValue is {} value) await ChooseScopeAsync(value);
        else await FetchDirectoryAsync();
    }

    private async Task FetchDirectoryAsync()
    {
        if(_vm==null || _dimension==null) return;
        await RequestAsync(null,async token=>
        {
            var groups=await _vm.BrowseDirectoryAsync(token);
            token.ThrowIfCancellationRequested();
            _directoryOptions=groups.GetValueOrDefault(_dimension,[])
                .Where(v=>!string.IsNullOrWhiteSpace(v) && v!="-").Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            RenderDirectory();
        });
    }

    private async Task RequestAsync(string? selection, Func<CancellationToken,Task> action)
    {
        _directoryRequest?.Cancel();
        using var request=_directoryRequest=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        Retry.Visibility=Visibility.Collapsed;
        DirectoryRows.IsEnabled=false;
        if(selection==null)
        {
            DirectoryRows.Children.Clear();
            Paging.Visibility=Visibility.Collapsed;
        }
        DirectoryStatusLine.Kind = NoticeKind.Busy;
        DirectoryStatus.Text=selection==null?"正在读取在线目录…":$"正在加载「{selection}」的可选参数…";
        try { await action(request.Token); }
        catch(OperationCanceledException) when (request.IsCancellationRequested) { }
        catch(Exception ex)
        {
            if(request.IsCancellationRequested) return;
            DirectoryStatusLine.Kind = NoticeKind.Error;
            DirectoryStatus.Text="加载失败："+ex.Message;
            _retryValue=selection;
            Retry.Visibility=Visibility.Visible;
        }
        finally
        {
            if (_directoryRequest==request)
            {
                DirectoryRows.IsEnabled=true;
                _directoryRequest=null;
            }
        }
    }

    private void RenderDirectory(int page=0)
    {
        _directoryPage=page;
        DirectoryRows.Children.Clear();
        DirectoryScroll.ScrollToTop();
        Retry.Visibility=Visibility.Collapsed;
        var query=DirectoryFind.Text.Trim();
        int count=0;
        void Group(string group,IEnumerable<string> options)
        {
            var results=options.Where(v=>v.Contains(query,StringComparison.OrdinalIgnoreCase) ||
                _dimension==null && group.Contains(query,StringComparison.OrdinalIgnoreCase)).ToArray();
            if (results.Length==0)return;
            count+=results.Length;
            var grid=new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition{Width=new GridLength(145)});
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            var header=new Border {Child=new TextBlock {Text=group,FontWeight=FontWeights.SemiBold,Margin=new Thickness(13,13,5,10)}};
            header.SetResourceReference(BackgroundProperty,"GridHeaderBrush");
            grid.Children.Add(header);
            var choices=new UniformGrid {Columns=DirectoryColumns,Margin=new Thickness(6,4,6,4)};
            Grid.SetColumn(choices,1);
            grid.Children.Add(choices);
            foreach(var value in results.Skip(page*DirectoryPageSize).Take(DirectoryPageSize))
            {
                var button=new Button {Content=new TextBlock{Text=value,TextTrimming=TextTrimming.CharacterEllipsis},
                    ToolTip=value,Style=(Style)FindResource("QuietButton"),Margin=new Thickness(2,1,2,1),
                    HorizontalContentAlignment=HorizontalAlignment.Left,MinHeight=33};
                button.Click+=async (_,_)=>await ChooseScopeAsync(value);
                choices.Children.Add(button);
            }
            var row=new Border {Child=grid,BorderThickness=new Thickness(0,0,0,1)};
            row.SetResourceReference(Border.BorderBrushProperty,"BorderBrush");
            DirectoryRows.Children.Add(row);
        }
        if(_dimension==null)
            foreach(var (group,values) in Common) Group(group,values);
        else Group(_dimension,_directoryOptions);
        DirectoryStatusLine.Kind = count == 0 ? NoticeKind.Warning : NoticeKind.Info;
        DirectoryStatus.Text=count==0 ? "没有找到匹配项，试试其他分类、品牌或封装。" :
            $"共 {count:N0} 项    ·    选择一项后可继续按参数筛选";
        if(_dimension!=null && count>DirectoryPageSize)
        {
            var last=(count-1)/DirectoryPageSize;
            Pages.Text=$"{page+1} / {last+1}";
            PreviousPage.IsEnabled=page>0;
            NextPage.IsEnabled=page<last;
            Paging.Visibility=Visibility.Visible;
        }
        else Paging.Visibility=Visibility.Collapsed;
    }

    private void Previous_Click(object sender,RoutedEventArgs e)=>RenderDirectory(_directoryPage-1);
    private void Next_Click(object sender,RoutedEventArgs e)=>RenderDirectory(_directoryPage+1);

    private async Task ChooseScopeAsync(string value)
    {
        if (_vm==null)return;
        await RequestAsync(value,async token=>
        {
            var draft=new MainViewModel.FilterScope(value);
            var field=_dimension;
            bool HasTarget() => draft.Parts.Values.Any(p=>field==null || ComponentFilter.Value(p,field)==value);
            for (var page=0; page<3 && draft.HasMore && !HasTarget(); page++)
                await _vm.LoadScopePageAsync(draft,token);
            token.ThrowIfCancellationRequested();
            if (!HasTarget())
            {
                DirectoryStatusLine.Kind = NoticeKind.Warning;
                DirectoryStatus.Text="当前范围没有可用器件，请更换范围或检查主界面的库存和模型选项。";
                return;
            }
            Scope=draft;
            _parts=draft.Parts.Values;
            _initial=ComponentFilter.Empty;
            _fields.Clear();
            _selected.Clear();
            _resetting=true;
            Find.Clear();
            Navigation.ItemsSource=null;
            OnlyMatching.IsChecked=true;
            HasStock.IsChecked=HasPdf.IsChecked=false;
            Stock.Clear();Low.Clear();High.Clear();
            _resetting=false;
            if (field!=null) _selected[field]=[value];
            ScopeName.Text=value+"  ▾";
            ChangeScope.ToolTip="更换筛选范围："+value;
            DirectoryPanel.Visibility=Visibility.Collapsed;
            FilterBody.Visibility=Visibility.Visible;
            Rebuild();
        });
    }
}
