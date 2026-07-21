using System.IO;
using System.Windows;
using Lcsc2Ad.Providers.Models;
using Microsoft.Win32;

namespace Lcsc2Ad.App;

public partial class LocalEasyEdaImportWindow : Window
{
    public LocalEasyEdaImportWindow()
    {
        InitializeComponent();
    }

    public LocalEdaImportRequest? Request { get; private set; }

    private void BrowseSymbol_OnClick(object sender, RoutedEventArgs e)
    {
        var selected = BrowseJson("选择 EasyEDA 标准版符号库 JSON");
        if (selected is not null)
        {
            SymbolPathBox.Text = selected;
            FillIdentityFromFileName(selected);
        }
    }

    private void BrowseFootprint_OnClick(object sender, RoutedEventArgs e)
    {
        var selected = BrowseJson("选择 EasyEDA 标准版封装库 JSON");
        if (selected is not null)
        {
            FootprintPathBox.Text = selected;
        }
    }

    private void Confirm_OnClick(object sender, RoutedEventArgs e)
    {
        ErrorText.Text = string.Empty;
        if (string.IsNullOrWhiteSpace(SymbolPathBox.Text) || string.IsNullOrWhiteSpace(FootprintPathBox.Text) ||
            string.IsNullOrWhiteSpace(SourcePartIdBox.Text) || string.IsNullOrWhiteSpace(MpnBox.Text) ||
            string.IsNullOrWhiteSpace(ManufacturerBox.Text))
        {
            ErrorText.Text = "符号文件、封装文件、来源编号、MPN 和厂商都是必填项。";
            return;
        }

        if (AuthorizationBox.IsChecked != true)
        {
            ErrorText.Text = "必须确认文件授权后才能读取。";
            return;
        }

        Request = new LocalEdaImportRequest
        {
            SymbolFilePath = SymbolPathBox.Text,
            FootprintFilePath = FootprintPathBox.Text,
            SourcePartId = SourcePartIdBox.Text,
            ManufacturerPartNumber = MpnBox.Text,
            Manufacturer = ManufacturerBox.Text,
            Name = NullIfWhiteSpace(NameBox.Text),
            PackageName = NullIfWhiteSpace(PackageBox.Text),
            UserConfirmedAuthorization = true
        };
        DialogResult = true;
    }

    private static string? BrowseJson(string title)
    {
        var dialog = new OpenFileDialog
        {
            Title = title,
            Filter = "EasyEDA JSON (*.json)|*.json",
            CheckFileExists = true,
            CheckPathExists = true,
            Multiselect = false
        };
        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }

    private void FillIdentityFromFileName(string path)
    {
        var stem = Path.GetFileNameWithoutExtension(path);
        if (string.IsNullOrWhiteSpace(SourcePartIdBox.Text))
        {
            SourcePartIdBox.Text = "LOCAL-" + stem;
        }

        if (string.IsNullOrWhiteSpace(MpnBox.Text))
        {
            MpnBox.Text = stem;
        }
    }

    private static string? NullIfWhiteSpace(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
