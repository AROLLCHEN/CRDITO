using System.IO;
using System.Windows;
using System.Windows.Controls;
using Lcsc2Ad.Persistence;

namespace Lcsc2Ad.App;

public partial class CaptureLibraryWindow : Window
{
    private readonly string? _design;
    private string? _folder;
    public CaptureLibrarySettings Settings { get; private set; }

    public CaptureLibraryWindow(CaptureLibrarySettings settings, string? design)
    {
        Settings = settings;
        _design = design;
        _folder = settings.Folder;
        InitializeComponent();
        LibraryName.Text = Path.GetFileNameWithoutExtension(settings.Name);
        Mode.SelectedIndex = settings.Separate ? 1 : 0;
        Refresh();
    }

    private void Mode_Changed(object sender, SelectionChangedEventArgs e) => Refresh();
    private void Name_Changed(object sender, TextChangedEventArgs e) => Refresh();

    private void Follow_Click(object sender, RoutedEventArgs e)
    {
        _folder = null;
        Refresh();
    }

    private void Choose_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFolderDialog { Title = "选择 Capture 本地符号库目录" };
        if (Directory.Exists(_folder)) dialog.InitialDirectory = _folder;
        if (dialog.ShowDialog(this) != true) return;
        _folder = dialog.FolderName;
        Refresh();
    }

    private bool Refresh()
    {
        if (Destination == null || Mode.SelectedIndex < 0) return false;
        var separate = Mode.SelectedIndex == 1;
        NameLabel.Visibility = NameRow.Visibility = separate ? Visibility.Collapsed : Visibility.Visible;
        Follow.IsEnabled = _folder != null;
        Location.Text = _folder ?? "跟随当前工程 · LIB";
        Location.ToolTip = _folder ?? _design;
        try
        {
            var name = separate ? Settings.Name : CaptureLibrarySettings.FileName(LibraryName.Text);
            Settings = new(separate, name, _folder);
            Destination.Text = _folder == null && _design == null
                ? @"当前工程\LIB\" + (separate ? "器件名.olb" : name)
                : Settings.Target(_design, "器件名");
            Error.Visibility = Visibility.Collapsed;
            return true;
        }
        catch (ArgumentException ex)
        {
            Destination.Text = "—";
            Problem.Text = ex.Message;
            Error.Visibility = Visibility.Visible;
            return false;
        }
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (Refresh()) DialogResult = true;
    }
}

public partial class MainWindow
{
    private async void CaptureLibraries_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var dialog = new CaptureLibraryWindow(_viewModel.CaptureLibraries, CapturePlacement.CurrentDesign())
            {
                Owner = this,
                WindowStartupLocation = WindowStartupLocation.CenterScreen
            };
            if (dialog.ShowDialog() == true)
                await _viewModel.SetCaptureLibrariesAsync(dialog.Settings);
        }
        catch (Exception ex) { Notices.Error(this, ex.Message, "Cadence 本地库"); }
    }
}
