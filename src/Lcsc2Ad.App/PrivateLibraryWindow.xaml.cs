using System.Windows;
using System.IO;
using System.Windows.Controls;
using Lcsc2Ad.App.ViewModels;
using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.App;

public partial class PrivateLibraryWindow : Window
{
    private readonly MainViewModel _vm;
    private readonly CancellationTokenSource _lifetime=new();
    private bool _saving;
    private PrivateStorage Mode => (PrivateStorage)Kind.SelectedIndex;
    internal PrivateItem[]? Items { get; private set; }
    private string? _grant;
    private bool _manual;
    private bool BrowserMode => Mode==PrivateStorage.GitHub && !_manual;

    public PrivateLibraryWindow(MainViewModel vm,bool loginWithGitHub=false)
    {
        _vm=vm;
        InitializeComponent();
        Disconnect.Visibility=vm.PrivateSettings==null ? Visibility.Collapsed : Visibility.Visible;
        Kind.SelectedIndex=(int)(loginWithGitHub ? PrivateStorage.GitHub : vm.PrivateSettings?.Kind ?? PrivateStorage.WebDav);
        if (loginWithGitHub) ContentRendered+=SignIn_Click;
        Closing+=(_,e)=>e.Cancel=_saving;
        Closed+=(_,_)=>{ _lifetime.Cancel(); _lifetime.Dispose(); _grant=null; Secret.Clear(); };
    }

    private void Kind_Changed(object sender,SelectionChangedEventArgs e)
    {
        if (Address==null) return;
        _manual=false;
        _grant=null;
        Repos.ItemsSource=null;
        DisplayMode();
    }

    private void DisplayMode()
    {
        var prior=_vm.PrivateSettings?.Kind==Mode ? _vm.PrivateSettings : null;
        Address.Text=prior?.Address ?? "";
        User.Text=prior?.User ?? "";
        Secret.Clear();
        Problem.Visibility=Visibility.Collapsed;
        ChangeLogin.Visibility=Mode==PrivateStorage.GitHub ? Visibility.Visible : Visibility.Collapsed;
        ChangeLogin.Content=_manual ? "改用网页登录" : "使用访问令牌…";
        GitHubPanel.Visibility=BrowserMode ? Visibility.Visible : Visibility.Collapsed;
        GitHubStatus.Text=prior!=null ? "当前仓库  "+prior.Address : "GitHub 网页授权";
        Repos.Visibility=RepoActions.Visibility=Visibility.Collapsed;
        SetBusy(null);
        FolderPath.Text=prior?.Address;
        FolderPath.Visibility=Mode==PrivateStorage.Folder && prior!=null ? Visibility.Visible : Visibility.Collapsed;
        Address.Visibility=AddressLabel.Visibility=Mode==PrivateStorage.Folder || BrowserMode ? Visibility.Collapsed : Visibility.Visible;
        UserRow.Visibility=Mode==PrivateStorage.WebDav ? Visibility.Visible : Visibility.Collapsed;
        PasswordRow.Visibility=Mode==PrivateStorage.Folder || BrowserMode ? Visibility.Collapsed : Visibility.Visible;
        AddressLabel.Text=Mode switch
        {
            PrivateStorage.WebDav=>"WebDAV 目录地址（HTTPS）",
            _=>"账户名/仓库名"
        };
        PasswordLabel.Text=(Mode==PrivateStorage.WebDav ? "应用密码" : "个人访问令牌")+
            (prior!=null ? "（已保存）" : "");
    }
    private void SetBusy(string? message)
    {
        Kind.IsEnabled=Address.IsEnabled=User.IsEnabled=Secret.IsEnabled=GitHubPanel.IsEnabled=
            ChangeLogin.IsEnabled=Disconnect.IsEnabled=message==null;
        SaveButton.IsEnabled=message==null && (!BrowserMode || _grant==null || Repos.SelectedItem!=null);
        SaveButton.Content=message ?? Mode switch
        {
            PrivateStorage.Folder=>_vm.PrivateSettings?.Kind==PrivateStorage.Folder ? "更换文件夹…" : "选择网盘文件夹…",
            PrivateStorage.GitHub when BrowserMode=>_grant==null ? "GitHub 登录" : "连接仓库",
            _=>"连接并保存"
        };
    }

    private void ChangeLogin_Click(object sender,RoutedEventArgs e)
    {
        _manual=!_manual;
        _grant=null;
        Repos.ItemsSource=null;
        DisplayMode();
        if (BrowserMode) SignIn_Click(this,EventArgs.Empty);
    }

    private void Repo_Changed(object sender,SelectionChangedEventArgs e)
    {
        if (Kind.IsEnabled && BrowserMode) SetBusy(null);
    }

    private async void SignIn_Click(object? sender,EventArgs e) => await LoadRepositoriesAsync(true);
    private async void RefreshRepos_Click(object sender,RoutedEventArgs e) => await LoadRepositoriesAsync(false);

    private async Task LoadRepositoriesAsync(bool login)
    {
        if (!BrowserMode || !Kind.IsEnabled) return;
        var token=_lifetime.Token;
        using var timeout=CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromMinutes(3));
        Problem.Visibility=Visibility.Collapsed;
        var selected=Repos.SelectedItem as string ?? _vm.PrivateSettings?.Address;
        try
        {
            if (login || _grant==null)
            {
                SetBusy("等待授权…");
                _grant=null;
                Repos.ItemsSource=null;
                RepoActions.Visibility=Repos.Visibility=Visibility.Collapsed;
                GitHubStatus.Text="正在等待 GitHub 网页授权…";
                _grant=await GitHubBrowserLogin.SignInAsync(timeout.Token);
            }
            SetBusy("读取仓库…");
            GitHubStatus.Text="正在读取私有仓库…";
            var names=await PrivateLibraryStore.GitHubRepositoriesAsync(_grant,timeout.Token);
            if (token.IsCancellationRequested) return;
            Repos.ItemsSource=names;
            Repos.SelectedItem=names.Length==1 ? names[0] : names.FirstOrDefault(n=>n.Equals(selected,StringComparison.OrdinalIgnoreCase));
            GitHubStatus.Text=names.Length==0 ? "没有可写的私有仓库，请在 GitHub 创建后刷新。" : "选择私有仓库";
            Repos.Visibility=names.Length==0 ? Visibility.Collapsed : Visibility.Visible;
            RepoActions.Visibility=Visibility.Visible;
            Activate();
            if (Repos.SelectedItem==null && names.Length>0) Repos.IsDropDownOpen=true;
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            GitHubStatus.Text=_grant==null ? "未连接 GitHub" : "仓库列表读取失败";
            RepoActions.Visibility=_grant==null ? Visibility.Collapsed : Visibility.Visible;
            Report(ex);
        }
        catch (Exception) when (token.IsCancellationRequested) { _grant=null; }
        finally { if (!token.IsCancellationRequested) SetBusy(null); }
    }

    internal static string? PickFolder(Window owner,string? previous)
    {
        var dialog=new Microsoft.Win32.OpenFolderDialog { Title="选择私有库所在的网盘文件夹" };
        var start = new[] { previous, Environment.GetEnvironmentVariable("OneDrive"),
            Environment.GetEnvironmentVariable("OneDriveConsumer"), Environment.GetEnvironmentVariable("OneDriveCommercial") }
            .FirstOrDefault(Directory.Exists);
        if (start!=null) dialog.InitialDirectory=start;
        return dialog.ShowDialog(owner)==true ? dialog.FolderName : null;
    }

    private async void Save_Click(object sender,RoutedEventArgs e)
    {
        if (!Kind.IsEnabled) return;
        if (BrowserMode && _grant==null) { await LoadRepositoriesAsync(true); return; }
        var token=_lifetime.Token;
        try
        {
            PrivateLibrarySettings next;
            if (Mode==PrivateStorage.Folder)
            {
                if (PickFolder(this,FolderPath.Text) is not { } selected) return;
                next=PrivateLibraryStore.FromFolder(selected);
            }
            else if (BrowserMode)
            {
                if (Repos.SelectedItem is not string repo || _grant==null) return;
                next=MainViewModel.ProtectLibrary(new(PrivateStorage.GitHub,repo),_grant);
            }
            else
            {
                next=new PrivateLibrarySettings(Mode,Address.Text.Trim(),Mode==PrivateStorage.WebDav ? User.Text.Trim() : "");
                if (_vm.PrivateSettings is {} old && next==(old with { ProtectedSecret=null }) && Secret.Password.Length==0) next=old;
                else next=MainViewModel.ProtectLibrary(next,Secret.Password);
            }
            SetBusy("正在连接…");
            Items=await MainViewModel.ReadPrivateDirectoryAsync(next,token);
            if (token.IsCancellationRequested) return;
            await SaveAsync(next);
        }
        catch (Exception ex) { if (!token.IsCancellationRequested) Report(ex); }
        finally { if (!token.IsCancellationRequested) SetBusy(null); }
    }
    private async void Disconnect_Click(object sender,RoutedEventArgs e)
    {
        try { await SaveAsync(null); }
        catch (Exception ex) { Report(ex); }
    }
    private async Task SaveAsync(PrivateLibrarySettings? settings)
    {
        _saving=true;
        try { await _vm.SavePrivateSettingsAsync(settings); }
        finally { _saving=false; }
        DialogResult=true;
    }
    private void Report(Exception ex)
    {
        Problem.Text=ex is OperationCanceledException ? "连接超时，请检查网络。" : ex.Message;
        Problem.Visibility=Visibility.Visible;
    }
}
