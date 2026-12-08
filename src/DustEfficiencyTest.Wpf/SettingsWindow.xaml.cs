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
                    "配置正在保存，请稍候完成后再关闭窗口。",
                    "正在保存",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
                e.Cancel = true;
                return;
            }

            if (viewModel.IsSettingsDirty)
            {
                var result = MessageBox.Show(
                    "当前有未保存的配置修改，确定放弃这些修改吗？",
                    "放弃未保存修改",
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
