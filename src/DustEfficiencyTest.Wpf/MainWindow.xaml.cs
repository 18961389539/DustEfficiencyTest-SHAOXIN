using System.Collections.Specialized;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using DustEfficiencyTest.Wpf.ViewModels;
using MahApps.Metro.Controls;
using OxyPlot.Axes;
using OxyPlot.Wpf;

namespace DustEfficiencyTest.Wpf;

public partial class MainWindow : MetroWindow
{
    private const double DefaultNormalWidth = 1320;
    private const double DefaultNormalHeight = 820;

    private ListBox? _activityLogListBox;
    private INotifyCollectionChanged? _visibleActivityLogs;
    private bool _isFullScreen;
    private WindowState _windowStateBeforeFullScreen = WindowState.Maximized;
    private Rect _normalWindowBounds = Rect.Empty;
    private bool _hasNormalWindowBounds;
    private bool _showRestoreGlyph = true;

    public MainWindow()
    {
        InitializeComponent();
        EnterFullScreen();
    }

    public bool IsFullScreen => _isFullScreen;

    public void ToggleFullScreen()
    {
        if (_isFullScreen)
        {
            ExitFullScreen(_windowStateBeforeFullScreen);
        }
        else
        {
            EnterFullScreen();
        }
    }

    public void MinimizeWindow()
    {
        WindowState = WindowState.Minimized;
    }

    public void ToggleMaximizeRestore()
    {
        if (_isFullScreen)
        {
            // 全屏（覆盖任务栏）时点“还原”先回到普通窗口，而不是仅露出任务栏
            ExitFullScreen(WindowState.Normal);
            return;
        }

        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
            return;
        }

        if (WindowState == WindowState.Maximized)
        {
            WindowState = WindowState.Normal;
            ApplyNormalWindowBoundsDeferred();
        }
        else
        {
            CaptureNormalWindowBounds();
            IgnoreTaskbarOnMaximize = false;
            WindowState = WindowState.Maximized;
        }

        UpdateWindowChromeState();
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        UpdateWindowChromeState();
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.F11)
        {
            return;
        }

        ToggleFullScreen();
        e.Handled = true;
    }

    private void OnHeaderMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && IsInsideButton(source))
        {
            return;
        }

        if (e.ClickCount == 2)
        {
            if (!_isFullScreen)
            {
                ToggleMaximizeRestore();
            }

            return;
        }

        if (_isFullScreen || WindowState != WindowState.Normal || e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            DragMove();
        }
        catch (InvalidOperationException)
        {
            // 鼠标已在拖动开始前释放，忽略
        }
    }

    private void OnMinimizeClick(object sender, RoutedEventArgs e)
    {
        MinimizeWindow();
    }

    private void OnMaximizeRestoreClick(object sender, RoutedEventArgs e)
    {
        ToggleMaximizeRestore();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        Close();
    }

    private void OnMoreActionsClick(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { ContextMenu: { } menu } button)
        {
            return;
        }

        menu.PlacementTarget = button;
        menu.Placement = PlacementMode.Bottom;
        menu.HorizontalOffset = 0;
        menu.VerticalOffset = 4;
        menu.IsOpen = true;
    }

    private void EnterFullScreen()
    {
        if (_isFullScreen)
        {
            return;
        }

        if (WindowState != WindowState.Minimized)
        {
            CaptureNormalWindowBounds();
            _windowStateBeforeFullScreen = WindowState;
        }
        else
        {
            _windowStateBeforeFullScreen = WindowState.Maximized;
        }

        _isFullScreen = true;
        IgnoreTaskbarOnMaximize = true;
        WindowState = WindowState.Normal;
        WindowState = WindowState.Maximized;
        UpdateWindowChromeState();
    }

    private void ExitFullScreen(WindowState targetState)
    {
        if (!_isFullScreen)
        {
            return;
        }

        _isFullScreen = false;

        // 全屏时窗口带有 WS_MAXIMIZE，仅改 WPF 的 WindowState 在 MahApps 下偶发不会清除该样式，
        // 先用 Win32 还原窗口，再切回正常最大化/普通窗口状态。
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero && NativeMethods.IsZoomed(hwnd))
        {
            NativeMethods.ShowWindow(hwnd, 9);
        }

        WindowState = WindowState.Normal;
        IgnoreTaskbarOnMaximize = false;

        if (targetState == WindowState.Maximized)
        {
            WindowState = WindowState.Maximized;
        }
        else
        {
            ApplyNormalWindowBoundsDeferred();
        }

        UpdateWindowChromeState();
    }

    private void CaptureNormalWindowBounds()
    {
        if (_isFullScreen || WindowState != WindowState.Normal || Width <= 0 || Height <= 0)
        {
            return;
        }

        _normalWindowBounds = new Rect(Left, Top, Width, Height);
        _hasNormalWindowBounds = true;
    }

    private void ApplyNormalWindowBoundsDeferred()
    {
        ApplyNormalWindowBounds();
        // 窗口刚退出最大化/全屏时，WPF 会在消息循环里回写一次自身保存的还原尺寸，
        // 这里在布局空闲后再应用一次，确保普通窗口尺寸与位置生效。
        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (!_isFullScreen && WindowState == WindowState.Normal)
            {
                ApplyNormalWindowBounds();
            }
        }), DispatcherPriority.ContextIdle);
    }

    private void ApplyNormalWindowBounds()
    {
        var workArea = SystemParameters.WorkArea;
        var width = Math.Min(_hasNormalWindowBounds ? _normalWindowBounds.Width : DefaultNormalWidth, workArea.Width);
        var height = Math.Min(_hasNormalWindowBounds ? _normalWindowBounds.Height : DefaultNormalHeight, workArea.Height);
        var left = _hasNormalWindowBounds
            ? _normalWindowBounds.Left
            : workArea.Left + (workArea.Width - width) / 2;
        var top = _hasNormalWindowBounds
            ? _normalWindowBounds.Top
            : workArea.Top + (workArea.Height - height) / 2;

        left = Math.Clamp(left, workArea.Left, Math.Max(workArea.Left, workArea.Right - width));
        top = Math.Clamp(top, workArea.Top, Math.Max(workArea.Top, workArea.Bottom - height));

        Width = width;
        Height = height;
        Left = left;
        Top = top;
    }

    private void UpdateWindowChromeState()
    {
        if (MaximizeRestoreButton is null)
        {
            return;
        }

        if (WindowState != WindowState.Minimized)
        {
            _showRestoreGlyph = _isFullScreen || WindowState == WindowState.Maximized;
        }

        MaximizeRestoreButton.Content = _showRestoreGlyph ? "\uE923" : "\uE922";
        var toolTip = _isFullScreen
            ? "还原窗口（退出全屏，F11 可切换全屏）"
            : _showRestoreGlyph ? "还原窗口" : "最大化窗口";
        MaximizeRestoreButton.ToolTip = toolTip;
        AutomationProperties.SetName(MaximizeRestoreButton, _showRestoreGlyph ? "还原窗口" : "最大化窗口");
    }

    private static class NativeMethods
    {
        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool IsZoomed(IntPtr hWnd);

        [System.Runtime.InteropServices.DllImport("user32.dll")]
        public static extern bool ShowWindow(IntPtr hWnd, int command);
    }

    private static bool IsInsideButton(DependencyObject? source)
    {
        while (source is not null)
        {
            if (source is ButtonBase)
            {
                return true;
            }

            source = source is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }

        return false;
    }

    private void OnPlotMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not PlotView plotView ||
            plotView.Model is null ||
            DataContext is not MainViewModel viewModel)
        {
            return;
        }

        var xAxis = plotView.Model.Axes.FirstOrDefault(axis => axis.Position == AxisPosition.Bottom);
        if (xAxis is null)
        {
            return;
        }

        var distance = xAxis.InverseTransform(e.GetPosition(plotView).X);
        viewModel.UpdateChartHover(distance);
    }

    private void OnPlotMouseLeave(object sender, MouseEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
        {
            viewModel.ClearChartHover();
        }
    }

    private void OnActivityLogListLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is not ListBox listBox || DataContext is not MainViewModel viewModel)
        {
            return;
        }

        _activityLogListBox = listBox;
        _visibleActivityLogs = viewModel.VisibleActivityLogs;
        _visibleActivityLogs.CollectionChanged += OnVisibleActivityLogsChanged;
        ScrollToNewestLog();
    }

    private void OnActivityLogListUnloaded(object sender, RoutedEventArgs e)
    {
        if (_visibleActivityLogs is not null)
        {
            _visibleActivityLogs.CollectionChanged -= OnVisibleActivityLogsChanged;
        }

        _visibleActivityLogs = null;
        _activityLogListBox = null;
    }

    private void OnVisibleActivityLogsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (DataContext is MainViewModel { AutoScrollActivityLogs: true })
        {
            Dispatcher.BeginInvoke(ScrollToNewestLog, DispatcherPriority.Background);
        }
    }

    private void ScrollToNewestLog()
    {
        if (_activityLogListBox is null ||
            DataContext is not MainViewModel viewModel ||
            viewModel.VisibleActivityLogs.Count == 0)
        {
            return;
        }

        _activityLogListBox.ScrollIntoView(viewModel.VisibleActivityLogs[0]);
    }
}
