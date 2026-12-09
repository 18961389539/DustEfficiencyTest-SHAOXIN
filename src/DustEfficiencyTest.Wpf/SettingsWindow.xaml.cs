using System.ComponentModel;
using System.Windows;
using DustEfficiencyTest.Wpf.ViewModels;
using MahApps.Metro.Controls;

namespace DustEfficiencyTest.Wpf;

public partial class SettingsWindow : MetroWindow
{
    public SettingsWindow()
    {
        InitializeComponent();
    }

    private void OnClosing(object? sender, CancelEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            if (viewModel.IsSavingSettings)
            {
                MessageBox.Show(
                    "设置正在保存，请等待完成后再关闭窗口。",
                    "正在保存设置",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                e.Cancel = true;
                return;
            }

            if (viewModel.IsSettingsDirty)
            {
                var result = MessageBox.Show(
                    "当前修改尚未保存。关闭后这些修改将被放弃，确定要关闭吗？",
                    "放弃未保存设置",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Warning);
                if (result != MessageBoxResult.Yes)
                {
                    e.Cancel = true;
                    return;
                }
            }

            viewModel.RestoreSavedSettings();
        }
    }
}
