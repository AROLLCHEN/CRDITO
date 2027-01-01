using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using Lcsc2Ad.App.ViewModels;

namespace Lcsc2Ad.App;

public partial class LibraryLocationWindow : Window
{
    private readonly MainViewModel _vm;
    private CancellationTokenSource? _running;

    public LibraryLocationWindow(MainViewModel vm)
    {
        _vm=vm;
        InitializeComponent();
        DataContext=vm;
        Loaded+=async (_,_) =>
        {
            try
            {
                var stats=await vm.LibraryOverviewAsync();
                Contents.Text=$"{stats.Devices} 个器件    ·    {stats.Favorites} 个收藏    ·    {stats.Incomplete} 条待补齐资料";
            }
            catch(Exception ex) { Report(ex.Message,"ErrorBrush"); }
        };
        Closing+=(_,e)=>{ if (_running!=null) { e.Cancel=true; _running.Cancel(); } };
        PreviewKeyDown+=(_,e)=>{ if(e.Key==System.Windows.Input.Key.Escape) { e.Handled=true; Cancel_Click(this,e); } };
    }

    private void Open_Click(object sender,RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo(_vm.LocalLibraryPath) { UseShellExecute=true }); }
        catch(Exception ex) { Report(ex.Message,"ErrorBrush"); }
    }

    private void Browse_Click(object sender,RoutedEventArgs e)
    {
        var dialog=new Microsoft.Win32.OpenFolderDialog { Title="选择个人总库的新位置（空文件夹）" };
        if (dialog.ShowDialog(this)==true) Destination.Text=dialog.FolderName;
    }

    private void Path_Changed(object sender,TextChangedEventArgs e)
    {
        if (Migrate==null || Status==null) return;
        Status.Visibility=Visibility.Collapsed;
        var path=Destination.Text.Trim();
        Migrate.IsEnabled=_running==null && Path.IsPathFullyQualified(path) &&
            !string.Equals(Path.TrimEndingDirectorySeparator(path),_vm.LocalLibraryPath,StringComparison.OrdinalIgnoreCase);
    }

    private void Cancel_Click(object sender,RoutedEventArgs e)
    {
        if (_running==null) Close();
        else _running.Cancel();
    }

    private void Report(string text,string color)
    {
        Status.SetResourceReference(TextBlock.ForegroundProperty,color);
        Status.Text=text;
        Status.Visibility=Visibility.Visible;
    }

    private async void Migrate_Click(object sender,RoutedEventArgs e)
    {
        if (_running!=null || !Migrate.IsEnabled) return;
        using var operation=_running=new CancellationTokenSource();
        Destination.IsEnabled=Browse.IsEnabled=OpenFolder.IsEnabled=Migrate.IsEnabled=false;
        CancelButton.Content="取消迁移";
        Bar.Visibility=Visibility.Visible;
        Report("正在备份数据库并校验文件…","MutedBrush");
        try
        {
            var progress=new Progress<int>(count=>
            {
                if (_running==operation && count%10==0) Report($"已复制并校验 {count} 个模型文件…","MutedBrush");
            });
            var count=await _vm.RelocatePersonalLibraryAsync(Destination.Text.Trim(),progress,operation.Token);
            Destination.Clear();
            Report($"已切换至新位置，数据库和 {count} 个模型文件校验通过。","SuccessBrush");
        }
        catch (OperationCanceledException) { Report("已取消，仍使用原库。","MutedBrush"); }
        catch (Exception ex) { Report(ex.Message,"ErrorBrush"); }
        finally
        {
            _running=null;
            Destination.IsEnabled=Browse.IsEnabled=OpenFolder.IsEnabled=true;
            CancelButton.Content="关闭";
            Bar.Visibility=Visibility.Collapsed;
            Migrate.IsEnabled=Path.IsPathFullyQualified(Destination.Text.Trim());
        }
    }
}
