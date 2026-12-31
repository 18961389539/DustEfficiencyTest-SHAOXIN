using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Wpf.ViewModels;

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

public sealed class PlotFillButtonTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        string.Equals(value as string, parameter as string, StringComparison.Ordinal) ? "恢复" : "填充";

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ValidationErrorToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush NormalBrush = CreateFrozen("#30363D");
    private static readonly SolidColorBrush ErrorBrush = CreateFrozen("#F85149");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is true ? ErrorBrush : NormalBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class WindowWidthToMetricColumnsConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is double width && width > 0 && width < 1400
            ? 3
            : 6;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class ValuesEqualConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length >= 2 && values[0] is not null && values[0].Equals(values[1]);

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        [Binding.DoNothing, Binding.DoNothing];
}

public sealed class ValuesEqualVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture) =>
        values.Length >= 2 && values[0] is not null && values[0].Equals(values[1])
            ? Visibility.Visible
            : Visibility.Collapsed;

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        [Binding.DoNothing, Binding.DoNothing];
}

public sealed class UiMessageSeverityToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is UiMessageSeverity severity
            ? severity switch
            {
                UiMessageSeverity.Warning => "警告",
                UiMessageSeverity.Error => "错误",
                _ => "信息"
            }
            : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

public sealed class UiMessageSeverityToBrushConverter : IValueConverter
{
    private static readonly SolidColorBrush InfoBrush = CreateFrozen("#58A6FF");
    private static readonly SolidColorBrush WarningBrush = CreateFrozen("#D29922");
    private static readonly SolidColorBrush ErrorBrush = CreateFrozen("#F85149");

    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is UiMessageSeverity severity
            ? severity switch
            {
                UiMessageSeverity.Warning => WarningBrush,
                UiMessageSeverity.Error => ErrorBrush,
                _ => InfoBrush
            }
            : InfoBrush;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

public sealed class TestModeToTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
        value is TestMode mode
            ? mode switch
            {
                TestMode.HardFloor => "硬地板模式",
                TestMode.FloorCrevice => "地板缝模式",
                _ => "地毯模式"
            }
            : string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

/// <summary>
/// 根据记录的除尘能力与筛选均值的偏差着色：高于阈值偏绿、低于阈值偏红、正常保持主文字色。
/// 参数 0 为除尘能力，参数 1 为筛选均值。
/// </summary>
public sealed class DustAbilityDeviationToBrushConverter : IMultiValueConverter
{
    private static readonly SolidColorBrush NormalBrush = CreateFrozen("#E6EDF3");
    private static readonly SolidColorBrush HighBrush = CreateFrozen("#7EE787");
    private static readonly SolidColorBrush LowBrush = CreateFrozen("#FF7B72");

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2 || !TryToDouble(values[0], out var ability) || !TryToDouble(values[1], out var average))
        {
            return NormalBrush;
        }

        var deviation = ability - average;
        if (deviation > HistoryAnalysisService.OutlierDeviationThresholdPercent)
        {
            return HighBrush;
        }

        return deviation < -HistoryAnalysisService.OutlierDeviationThresholdPercent ? LowBrush : NormalBrush;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        [Binding.DoNothing, Binding.DoNothing];

    private static bool TryToDouble(object value, out double result)
    {
        switch (value)
        {
            case double d:
                result = d;
                return true;
            case float f:
                result = f;
                return true;
            case int i:
                result = i;
                return true;
            default:
                return double.TryParse(value?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out result);
        }
    }

    private static SolidColorBrush CreateFrozen(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}

/// <summary>判断记录是否偏离筛选均值超过标准极差阈值（±3 个百分点）。</summary>
public sealed class DustAbilityOutlierToVisibilityConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2
            || !double.TryParse(values[0]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var ability)
            || !double.TryParse(values[1]?.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var average))
        {
            return Visibility.Collapsed;
        }

        return HistoryAnalysisService.IsOutlier(ability, average) ? Visibility.Visible : Visibility.Collapsed;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture) =>
        [Binding.DoNothing, Binding.DoNothing];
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
