using System.Windows;
using Lcsc2Ad.App.ViewModels;

namespace Lcsc2Ad.App;

public partial class SettingsWindow : Window
{
    public SettingsWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }

    private void CloseButton_OnClick(object sender, RoutedEventArgs e) => Close();
}
