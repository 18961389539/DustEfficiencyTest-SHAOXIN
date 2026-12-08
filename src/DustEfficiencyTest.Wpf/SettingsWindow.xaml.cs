using System.ComponentModel;
using System.Windows;
using DustEfficiencyTest.Wpf.ViewModels;

namespace DustEfficiencyTest.Wpf;

public partial class SettingsWindow : Window
{
    public SettingsWindow()
    {
        InitializeComponent();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.RestoreSavedSettings();
        }
    }
}
