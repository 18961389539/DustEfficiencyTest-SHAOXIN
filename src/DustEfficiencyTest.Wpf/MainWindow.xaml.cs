using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using DustEfficiencyTest.Wpf.ViewModels;
using MahApps.Metro.Controls;
using OxyPlot.Axes;
using OxyPlot.Wpf;

namespace DustEfficiencyTest.Wpf;

public partial class MainWindow : MetroWindow
{
    private ListBox? _activityLogListBox;
    private INotifyCollectionChanged? _visibleActivityLogs;
    private bool _isFullScreen;
    private WindowState _windowStateBeforeFullScreen = WindowState.Maximized;
    private WindowStyle _windowStyleBeforeFullScreen = WindowStyle.SingleBorderWindow;
    private ResizeMode _resizeModeBeforeFullScreen = ResizeMode.CanResize;
    private bool _showTitleBarBeforeFullScreen = true;
    private bool _ignoreTaskbarBeforeFullScreen;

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
            ExitFullScreen();
        }
        else
        {
            EnterFullScreen();
        }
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

    private void EnterFullScreen()
    {
        if (_isFullScreen)
        {
            return;
        }

        _windowStateBeforeFullScreen = WindowState == WindowState.Minimized
            ? WindowState.Normal
            : WindowState;
        _windowStyleBeforeFullScreen = WindowStyle;
        _resizeModeBeforeFullScreen = ResizeMode;
        _showTitleBarBeforeFullScreen = ShowTitleBar;
        _ignoreTaskbarBeforeFullScreen = IgnoreTaskbarOnMaximize;

        WindowState = WindowState.Normal;
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        ShowTitleBar = false;
        IgnoreTaskbarOnMaximize = true;
        WindowState = WindowState.Maximized;
        _isFullScreen = true;
    }

    private void ExitFullScreen()
    {
        if (!_isFullScreen)
        {
            return;
        }

        _isFullScreen = false;
        WindowState = WindowState.Normal;
        IgnoreTaskbarOnMaximize = _ignoreTaskbarBeforeFullScreen;
        WindowStyle = _windowStyleBeforeFullScreen;
        ResizeMode = _resizeModeBeforeFullScreen;
        ShowTitleBar = _showTitleBarBeforeFullScreen;
        WindowState = _windowStateBeforeFullScreen;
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
