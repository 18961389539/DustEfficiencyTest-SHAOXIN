using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using DustEfficiencyTest.Core.Models;

namespace DustEfficiencyTest.Wpf.Converters;

public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : value;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is bool b ? !b : value;
}

public sealed class BoolToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? Visibility.Visible : Visibility.Collapsed;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is Visibility.Visible;
}

public sealed class AcquisitionStateToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is AcquisitionState state
            ? state switch
            {
                AcquisitionState.Disconnected => "未连接 (等待重连)",
                AcquisitionState.Connecting => "正在自动连接...",
                AcquisitionState.ConnectedIdle => "已连接 (准备监听)",
                AcquisitionState.MonitoringTrigger => "自动监听中 (等待触发)",
                AcquisitionState.Acquiring => "正在采集并绘图",
                AcquisitionState.Error => "连接中断 (自动重连中)",
                _ => state.ToString()
            }
            : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class AcquisitionStateToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush GrayBrush = CreateFrozen("#64748B");
    private static readonly SolidColorBrush BlueBrush = CreateFrozen("#0284C7");
    private static readonly SolidColorBrush AmberBrush = CreateFrozen("#D97706");
    private static readonly SolidColorBrush GreenBrush = CreateFrozen("#16A34A");
    private static readonly SolidColorBrush RedBrush = CreateFrozen("#DC2626");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is AcquisitionState state
            ? state switch
            {
                AcquisitionState.Disconnected => GrayBrush,
                AcquisitionState.Connecting => BlueBrush,
                AcquisitionState.ConnectedIdle => BlueBrush,
                AcquisitionState.MonitoringTrigger => AmberBrush,
                AcquisitionState.Acquiring => GreenBrush,
                AcquisitionState.Error => RedBrush,
                _ => GrayBrush
            }
            : GrayBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
