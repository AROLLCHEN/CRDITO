using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Persistence;
using Lcsc2Ad.Providers.Models;

namespace Lcsc2Ad.App;

public partial class LibraryWindow
{
    internal bool PrivateOnOpen { get; set; }
    internal bool PickFolderOnOpen { get; set; }
    private CancellationTokenSource? _transfer;
    private PrivateItem[] _privateItems=[];
    private bool _loadedDirectory;

    private void Section_Changed(object sender,RoutedEventArgs e)
    {
        var files = FilesTab.IsChecked == true;
        var cloud = CloudTab.IsChecked == true;
        LibraryBody.Visibility = ProjectExport.Visibility = LibraryTools.Visibility = cloud ? Visibility.Collapsed : Visibility.Visible;
        CloudPanel.Visibility = ConnectionButton.Visibility = cloud ? Visibility.Visible : Visibility.Collapsed;
        if (cloud)
        {
            _loadFile?.Cancel();
            _loadDetail?.Cancel();
            RefreshPrivate_Click(sender,e);
            return;
        }
        StorePrivate.Visibility = _vm.PrivateSettings == null ? Visibility.Collapsed : Visibility.Visible;
        System.Windows.Automation.AutomationProperties.SetName(Folders, FavoriteTab.IsChecked == true ? "收藏分组" : "器件分类");
        _filter = Lcsc2Ad.Core.Models.ComponentFilter.Empty;
        FacetButton.Content = "筛选";
        _updating = true;
        try
        {
            Search.Clear();
            ModelFilter.SelectedIndex = 0;
        }
        finally { _updating = false; }
        FillSources(files ? _openingSource ?? AllSources : null);
        if (!files) RebuildGroups(FavoriteTab.IsChecked == true ? MainViewModel.AllFolders : "全部器件");
        Search.Focus();
    }

    private void Target_Changed(object sender,SelectionChangedEventArgs e)
    {
        if (TargetChoice.SelectedIndex<0 || _vm.CadenceMode==(TargetChoice.SelectedIndex==1)) return;
        if (_vm.Exporting || _vm.IsPlacementInProgress)
        {
            TargetChoice.SelectedIndex=_vm.CadenceMode ? 1 : 0;
            Notices.Warning(this,"请等当前放置或导出结束再切换。","正在使用器件");
            return;
        }
        _vm.CadenceMode=TargetChoice.SelectedIndex==1;
        ProjectExport.ToolTip = LibraryTitle;
        UpdateActions();
        UpdateDetails();
    }

    private bool Configure(bool github = false)
    {
        var dialog = new PrivateLibraryWindow(_vm, github) { Owner=this };
        if (dialog.ShowDialog()!=true) return false;
        StorePrivate.Visibility = _vm.PrivateSettings == null ? Visibility.Collapsed : Visibility.Visible;
        if (CloudTab.IsChecked==true) ShowPrivateDirectory(dialog.Items);
        return true;
    }

    private void GitHubLogin_Click(object sender,RoutedEventArgs e) => Configure(github:true);

    private void Connect_Click(object sender,RoutedEventArgs e)
    {
        Configure();
    }

    private void ChoosePrivateFolder()
    {
        if (_busy || _transfer != null || _vm.PrivateSettings != null || !IsVisible || CloudTab.IsChecked!=true) return;
        if (PrivateLibraryWindow.PickFolder(this, null) is { } folder)
            Run(() => ConnectFolderAsync(folder));
    }

    private async Task ConnectFolderAsync(string folder)
    {
        EmptyDirectory("正在连接…", "");
        try
        {
            var setting = PrivateLibraryStore.FromFolder(folder);
            var items = await MainViewModel.ReadPrivateDirectoryAsync(setting, _lifetime.Token);
            await _vm.SavePrivateSettingsAsync(setting);
            ShowPrivateDirectory(items);
        }
        catch (Exception ex)
        {
            EmptyDirectory("连接失败", ex is OperationCanceledException ? "连接超时" : ex.Message, "重新选择文件夹…");
        }
    }

    private void EmptyLink_Click(object sender,RoutedEventArgs e)
    {
        if (_vm.PrivateSettings==null) ChoosePrivateFolder();
        else if (_loadedDirectory) { PrivateQuery.Clear(); AllTab.IsChecked=true; }
        else RefreshPrivate_Click(sender,e);
    }
    private void CancelCloud_Click(object sender,RoutedEventArgs e) => _transfer?.Cancel();

    private async void SyncLibrary_Click(object sender,RoutedEventArgs e)
    {
        if (_transfer!=null || _vm.PrivateSettings is not {} target) return;
        var count=_all.Count(x=>x.Available && x.Review!="已停用");
        if (!Notices.Confirm(this,$"同步位置\n{target.Address}\n\n将本机 {count} 个可用器件的当前版本补充到私有库，并取回缺少的器件版本。不同版本并存，不删除文件，不更改本机当前版本。\n\n不上传工程、原生库文件、分类和备注。",
            "同步个人总库","开始同步")) return;
        string? result=null;
        try
        {
            if (!await TransferAsync("正在对比器件版本…",async (link,token)=>
            {
                var progress=new Progress<string>(message=>{ if (_transfer!=null) PrivateStatus.Text=message; });
                result=await _vm.SynchronizeAsync(link,progress,token);
            })) return;
            RefreshPrivate_Click(sender,e);
            Notices.Success(this,result!,"同步完成");
        }
        finally
        {
            try { await ReloadAsync(); }
            catch(Exception ex) { Notices.Warning(this,ex.Message,"请刷新总库"); }
        }
    }

    private async Task<bool> TransferAsync(string status,Func<PrivateLibraryStore,CancellationToken,Task> action)
    {
        if (_transfer!=null || _vm.PrivateSettings is not {} target) return false;
        using var cancel=_transfer=CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
        cancel.CancelAfter(TimeSpan.FromMinutes(30));
        ConnectionButton.IsEnabled=AllTab.IsEnabled=FavoriteTab.IsEnabled=FilesTab.IsEnabled=CloudTab.IsEnabled=false;
        SyncLibrary.IsEnabled=RefreshPrivate.IsEnabled=ImportNative.IsEnabled=UseRemote.IsEnabled=LibraryBody.IsEnabled=false;
        StopCloud.Visibility=Visibility.Visible;
        PrivateTable.IsEnabled=false;
        PrivateStatus.Text=Summary.Text=status;
        try
        {
            using var link=MainViewModel.ConnectLibrary(target);
            await action(link,cancel.Token);
            return true;
        }
        catch(Exception ex)
        {
            var message=ex is OperationCanceledException ? "操作已取消或请求超时。" : ex.Message;
            PrivateStatus.Text=Summary.Text=message;
            if (CloudTab.IsChecked==true && !_loadedDirectory) EmptyDirectory("未能读取私有库",message,"重试");
            else Notices.Warning(this,message,"私有库");
            return false;
        }
        finally
        {
            _transfer=null;
            PrivateTable.IsEnabled=true;
            ConnectionButton.IsEnabled=AllTab.IsEnabled=FavoriteTab.IsEnabled=FilesTab.IsEnabled=CloudTab.IsEnabled=true;
            LibraryBody.IsEnabled=SyncLibrary.IsEnabled=RefreshPrivate.IsEnabled=ImportNative.IsEnabled=true;
            StopCloud.Visibility=Visibility.Collapsed;
            UseRemote.IsEnabled=PrivateTable.SelectedItem!=null;
        }
    }

    private void EmptyDirectory(string title,string info,string? button=null)
    {
        PrivateEmpty.Visibility=Visibility.Visible;
        EmptyTitle.Text=title;
        EmptyHelp.Text=info;
        EmptyHelp.Visibility=info.Length==0 ? Visibility.Collapsed : Visibility.Visible;
        EmptyLink.Margin=new Thickness(0,info.Length==0 ? 16 : 0,0,0);
        EmptyLink.Content=button;
        EmptyLink.Visibility=button==null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void RefreshPrivate_Click(object sender,RoutedEventArgs e) => ShowPrivateDirectory();

    private async void ShowPrivateDirectory(PrivateItem[]? listed = null)
    {
        if (_transfer!=null) return;
        _loadedDirectory=false;
        _privateItems=[];
        PrivateTable.ItemsSource=null;
        UseRemote.IsEnabled=false;
        var target=_vm.PrivateSettings;
        FolderIcon.Visibility=OtherConnections.Visibility=target==null ? Visibility.Visible : Visibility.Collapsed;
        PrivateToolbar.Visibility = PrivateCommands.Visibility = PrivateTable.Visibility =
            ConnectionButton.Visibility = target == null ? Visibility.Collapsed : Visibility.Visible;
        RefreshPrivate.IsEnabled=ImportNative.IsEnabled=PrivateQuery.IsEnabled=target!=null;
        PrivateSource.Text=target?.Kind switch
        {
            PrivateStorage.Folder=>Path.GetFileName(Path.TrimEndingDirectorySeparator(target.Address)) is { Length: > 0 } name
                ? name : target.Address,
            PrivateStorage.WebDav=>"WebDAV",
            PrivateStorage.GitHub=>"GitHub · "+target.Address,
            _=>"未连接"
        };
        PrivateSource.ToolTip=target?.Address;
        if (target==null)
        {
            PrivateStatus.Text="";
            PrivateQuery.Clear();
            EmptyDirectory("连接私有库","","选择网盘文件夹…");
            return;
        }
        if (listed!=null)
        {
            PrivateQuery.Clear();
            _privateItems=listed;
        }
        else
        {
            EmptyDirectory("正在读取目录…","");
            if (!await TransferAsync("正在读取私有库…",async (link,token)=>
                _privateItems=await Task.Run(()=>link.ListAsync(token),token))) return;
        }
        _loadedDirectory=true;
        ApplyPrivateFilter();
        PrivateQuery.Focus();
    }

    private void PrivateFilter_Changed(object sender,TextChangedEventArgs e)
    {
        if (_loadedDirectory) ApplyPrivateFilter();
    }

    private void ApplyPrivateFilter()
    {
        var words=PrivateQuery.Text.Split(' ',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
        var rows=_privateItems.Where(x=>MainViewModel.MatchesWords(words,x.FileName+" "+x.Target,null)).ToArray();
        PrivateTable.ItemsSource=rows;
        PrivateStatus.Text=$"{rows.Length} / {_privateItems.Length} 项";
        if (rows.Length>0) PrivateEmpty.Visibility=Visibility.Collapsed;
        else if (_privateItems.Length==0) EmptyDirectory("暂无器件","","去选器件");
        else EmptyDirectory("没有匹配项","");
    }

    private void Private_Changed(object sender,SelectionChangedEventArgs e)
    {
        UseRemote.IsEnabled=_transfer==null && PrivateTable.SelectedItem!=null;
        UseRemote.Content=PrivateTable.SelectedItem is PrivateItem { Native:true } ? "取回并查看库" : "取回并打开";
    }

    private void Private_DoubleClick(object sender,MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject s && ItemsControl.ContainerFromElement(PrivateTable,s) is DataGridRow)
            UseRemote_Click(sender,e);
    }
    private void Private_KeyDown(object sender,KeyEventArgs e)
    {
        if (e.Key==Key.Enter) { e.Handled=true; UseRemote_Click(sender,e); }
    }

    private async void UseRemote_Click(object sender,RoutedEventArgs e)
    {
        if (_transfer!=null || PrivateTable.SelectedItem is not PrivateItem item) return;
        string? file=null;
        bool ready=false;
        if (!await TransferAsync("正在取回 "+item.Title+"…",async (link,token)=>
        {
            var bytes=await Task.Run(()=>link.ReadAsync(item,token),token);
            token.ThrowIfCancellationRequested();
            if (item.Native) file=await _vm.RestorePrivateFilesAsync(item,bytes,token);
            else ready=await _vm.RestorePrivatePartAsync(item,bytes,
                message=>Notices.Confirm(this,message,"切换器件版本","保留并切换"),token);
        })) return;
        if (file!=null)
        {
            Search.Clear();
            FillSources(file);
        }
        else if (ready)
        {
            OpenPartId=item.Id;
            DialogResult=true;
        }
        else PrivateStatus.Text="已保留当前版本。";
    }

    private async void StorePrivate_Click(object sender,RoutedEventArgs e)
    {
        var rows=Selected;
        if (_transfer!=null || rows.Length==0 || !StorePrivate.IsEnabled) return;
        if (_vm.PrivateSettings==null && !Configure() || _vm.PrivateSettings is not {} target) return;
        if (!Notices.Confirm(this,$"将所选 {rows.Length} 个器件的资料、符号、封装及已有 STEP 模型存入 {target.Address}。不会同步整个工程。",
            "存入私有库","存入")) return;
        var done=0;
        if (await TransferAsync("正在存入私有库…",async (link,token)=>
        {
            foreach (var row in rows)
            {
                Summary.Text=$"正在存入 {row.Part.SourcePartId}    {done+1} / {rows.Length}    ·    Esc 取消";
                await _vm.UploadPartAsync(link,row.Part,token);
                done++;
            }
        }))
        {
            UpdateActions();
            Notices.Success(this,$"已存入 {done} 个器件。","私有库");
        }
        else if (done>0) Summary.Text=$"已完成 {done} / {rows.Length} 项。"+Summary.Text;
    }

    private async void ImportNative_Click(object sender,RoutedEventArgs e)
    {
        if (_vm.PrivateSettings is not {} target || _transfer!=null) return;
        var dialog=new Microsoft.Win32.OpenFileDialog
        {
            Title="选择同一目录中的库文件和配套封装（可多选）", Multiselect=true,
            Filter="AD 与 Cadence 库文件|*.SchLib;*.PcbLib;*.olb;*.dra;*.psm;*.pad;*.step;*.stp"
        };
        if (dialog.ShowDialog(this)!=true) return;
        var files=dialog.FileNames;
        if (!Notices.Confirm(this,$"将所选 {files.Length} 个原始文件打包存入 {target.Address}。原生文件仅供对应软件使用。单包压缩后上限为 48 MB。",
            "保存库文件","存入")) return;
        if (!await TransferAsync("正在存入库文件…",async (link,token)=>
        {
            var bytes=await Task.Run(()=>PortableLibrary.PackFilesAsync(files,token),token);
            var types=files.Select(f=>Path.GetExtension(f).ToLowerInvariant()).ToArray();
            var ad=types.Any(x=>x is ".schlib" or ".pcblib");
            var cd=types.Any(x=>x is ".olb" or ".psm" or ".dra");
            var title=Path.GetFileName(files[0])+(files.Length==1 ? "" : $" 等 {files.Length} 个文件");
            var item=PrivateItem.Create("EDA",title,ad && cd ? "AD + Cadence" : ad ? "AD 原生库" : "Cadence 原生库",bytes);
            await Task.Run(()=>link.WriteAsync(item,bytes,token),token);
        })) return;
        PrivateQuery.Clear();
        RefreshPrivate_Click(sender,e);
    }
}
