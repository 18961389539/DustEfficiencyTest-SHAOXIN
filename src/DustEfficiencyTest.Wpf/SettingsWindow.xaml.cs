using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DustEfficiencyTest.Wpf.ViewModels;
using MahApps.Metro.Controls;

namespace DustEfficiencyTest.Wpf;

public partial class SettingsWindow : MetroWindow
{
    public SettingsWindow()
    {
        InitializeComponent();
    }

    private void OnLocateFirstValidationErrorClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var firstError = viewModel.GetFirstSettingsError();
        if (firstError is null)
        {
            return;
        }

        SettingsTabControl.SelectedItem = firstError.Section switch
        {
            SettingsErrorSection.Communication => CommunicationTab,
            SettingsErrorSection.PlcAddress => PlcAddressTab,
            _ => ScaleReportTab
        };

        var target = ResolveErrorTarget(viewModel, firstError);
        if (target is null)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            new Action(() => ScrollAndFocusTarget(firstError, target)),
            DispatcherPriority.ContextIdle);
    }

    private FrameworkElement? ResolveErrorTarget(
        MainViewModel viewModel,
        SettingsValidationErrorInfo error)
    {
        if (error.Section == SettingsErrorSection.PlcAddress)
        {
            if (ReferenceEquals(error.Channel, viewModel.TriggerChannel)) return TriggerChannelCard;
            if (ReferenceEquals(error.Channel, viewModel.CycleCountChannel)) return CycleCountChannelCard;
            if (ReferenceEquals(error.Channel, viewModel.DistanceChannel)) return DistanceChannelCard;
            if (ReferenceEquals(error.Channel, viewModel.PressureChannel)) return PressureChannelCard;
            if (ReferenceEquals(error.Channel, viewModel.VoltageChannel)) return VoltageChannelCard;
            if (ReferenceEquals(error.Channel, viewModel.CurrentChannel)) return CurrentChannelCard;
            if (ReferenceEquals(error.Channel, viewModel.PowerChannel)) return PowerChannelCard;
            if (ReferenceEquals(error.Channel, viewModel.StartPositionChannel)) return StartPositionChannelCard;
            if (ReferenceEquals(error.Channel, viewModel.EndPositionChannel)) return EndPositionChannelCard;
            return null;
        }

        return error.TargetKey switch
        {
            nameof(MainViewModel.IpAddress) => IpAddressTextBox,
            nameof(MainViewModel.Port) => PortNumericUpDown,
            nameof(MainViewModel.SlaveId) => SlaveIdNumericUpDown,
            nameof(MainViewModel.SampleIntervalMs) => SampleIntervalNumericUpDown,
            nameof(MainViewModel.ScaleBaudRate) => ScaleBaudRateNumericUpDown,
            nameof(MainViewModel.ScaleCaptureMilliseconds) => ScaleCaptureMillisecondsNumericUpDown,
            nameof(MainViewModel.BrushWidthMillimeters) => BrushWidthNumericUpDown,
            nameof(MainViewModel.CreviceLengthMeters) => CreviceLengthNumericUpDown,
            nameof(MainViewModel.ReportOutputDirectory) => ReportOutputDirectoryTextBox,
            nameof(MainViewModel.ReportTemplateFileName) => ReportTemplateFileNameTextBox,
            _ => null
        };
    }

    private void ScrollAndFocusTarget(
        SettingsValidationErrorInfo error,
        FrameworkElement target)
    {
        UpdateLayout();

        if (error.Section == SettingsErrorSection.PlcAddress && target is ContentControl card)
        {
            card.ApplyTemplate();
            card.UpdateLayout();
            var addressTextBox = FindVisualChild<TextBox>(card);
            if (addressTextBox is not null)
            {
                addressTextBox.BringIntoView();
                addressTextBox.Focus();
                addressTextBox.SelectAll();
                Keyboard.Focus(addressTextBox);
                return;
            }
        }

        target.BringIntoView();
        target.Focus();
        if (target is TextBox textBox)
        {
            textBox.SelectAll();
            Keyboard.Focus(textBox);
        }
        else if (target is IInputElement inputElement)
        {
            Keyboard.Focus(inputElement);
        }
    }

    private static T? FindVisualChild<T>(DependencyObject parent)
        where T : DependencyObject
    {
        var childCount = VisualTreeHelper.GetChildrenCount(parent);
        for (var i = 0; i < childCount; i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match)
            {
                return match;
            }

            var nested = FindVisualChild<T>(child);
            if (nested is not null)
            {
                return nested;
            }
        }

        return null;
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
