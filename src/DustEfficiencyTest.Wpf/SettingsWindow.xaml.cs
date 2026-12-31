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
    private SettingsValidationErrorInfo? _lastLocatedError;

    public SettingsWindow()
    {
        InitializeComponent();
        ApplyWorkAreaConstraints();
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.SettingsSavedAndCloseRequested -= OnSettingsSavedAndCloseRequested;
            viewModel.SettingsSavedAndCloseRequested += OnSettingsSavedAndCloseRequested;
        }
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.SettingsSavedAndCloseRequested -= OnSettingsSavedAndCloseRequested;
        }
    }

    private void OnSettingsSavedAndCloseRequested(object? sender, EventArgs e)
    {
        Dispatcher.BeginInvoke(new Action(Close));
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Tab || (Keyboard.Modifiers & ModifierKeys.Control) != ModifierKeys.Control)
        {
            return;
        }

        // Ctrl+Tab / Ctrl+Shift+Tab 在设置页签之间循环切换，避免在十几个通道间用鼠标寻找。
        CycleSettingsTab((Keyboard.Modifiers & ModifierKeys.Shift) != ModifierKeys.Shift);
        e.Handled = true;
    }

    private void CycleSettingsTab(bool forward)
    {
        var count = SettingsTabControl.Items.Count;
        if (count <= 1)
        {
            return;
        }

        var index = SettingsTabControl.SelectedIndex;
        if (index < 0)
        {
            index = 0;
        }

        SettingsTabControl.SelectedIndex = (index + (forward ? 1 : count - 1)) % count;
    }

    private void ApplyWorkAreaConstraints()
    {
        var workArea = SystemParameters.WorkArea;
        var maxWidth = Math.Max(640d, workArea.Width - 24d);
        var maxHeight = Math.Max(480d, workArea.Height - 24d);
        MinWidth = Math.Min(MinWidth, maxWidth);
        MinHeight = Math.Min(MinHeight, maxHeight);
        Width = Math.Min(Width, maxWidth);
        Height = Math.Min(Height, maxHeight);
    }

    private void OnLocateFirstValidationErrorClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var errors = viewModel.GetSettingsErrors();
        if (errors.Count == 0)
        {
            _lastLocatedError = null;
            return;
        }

        // 逐个定位：如果上次定位的错误仍存在，就从它的下一项继续；已修复则从第一项重新开始。
        var lastIndex = _lastLocatedError is null
            ? -1
            : FindErrorIndex(errors, _lastLocatedError);
        var nextIndex = lastIndex < 0 ? 0 : (lastIndex + 1) % errors.Count;
        var error = errors[nextIndex];
        _lastLocatedError = error;

        SettingsTabControl.SelectedItem = error.Section switch
        {
            SettingsErrorSection.Communication => CommunicationTab,
            SettingsErrorSection.PlcAddress => PlcAddressTab,
            SettingsErrorSection.ReportInfo => ReportInfoTab,
            _ => ScaleReportTab
        };

        var target = ResolveErrorTarget(error);
        if (target is null)
        {
            return;
        }

        Dispatcher.BeginInvoke(
            new Action(() => ScrollAndFocusTarget(error, target)),
            DispatcherPriority.ContextIdle);
    }

    private static int FindErrorIndex(
        IReadOnlyList<SettingsValidationErrorInfo> errors,
        SettingsValidationErrorInfo lastError)
    {
        for (var i = 0; i < errors.Count; i++)
        {
            var candidate = errors[i];
            if (ReferenceEquals(candidate.Channel, lastError.Channel) &&
                string.Equals(candidate.TargetKey, lastError.TargetKey, StringComparison.Ordinal) &&
                string.Equals(candidate.Message, lastError.Message, StringComparison.Ordinal))
            {
                return i;
            }
        }

        return -1;
    }

    private FrameworkElement? ResolveErrorTarget(SettingsValidationErrorInfo error) =>
        error.Section switch
        {
            SettingsErrorSection.Communication => CommunicationView.ResolveErrorTarget(error),
            SettingsErrorSection.PlcAddress => PlcAddressView.ResolveErrorTarget(error),
            SettingsErrorSection.ScaleAndReport => ScaleReportView.ResolveErrorTarget(error),
            SettingsErrorSection.ReportInfo => ReportInfoView.ResolveErrorTarget(error),
            _ => null
        };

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

            if (viewModel.IsRunningScaleProbe)
            {
                MessageBox.Show(
                    "电子秤读取测试正在进行，请等待完成后再关闭窗口。",
                    "正在测试电子秤",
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
