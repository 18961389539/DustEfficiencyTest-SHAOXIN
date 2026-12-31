using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Wpf.ViewModels;
using MahApps.Metro.Controls;
using OxyPlot;
using OxyPlot.Series;
using OxyPlot.Wpf;

namespace DustEfficiencyTest.Wpf;

public partial class HistoryWindow : MetroWindow
{
    private readonly HistoryViewModel _viewModel;
    private bool _isInitialized;
    private bool _syncingSelection;
    private bool _restoringScroll;
    private int? _firstVisibleSessionId;
    private ScrollViewer? _sessionsScrollViewer;

    public HistoryWindow(HistoryViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = viewModel;
        _viewModel.VisibleSessionsRebuilt += OnVisibleSessionsRebuilt;
        _viewModel.SessionNavigateRequested += OnSessionNavigateRequested;
        Loaded += OnLoaded;
        Closed += OnClosed;
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_isInitialized)
        {
            return;
        }

        _isInitialized = true;
        _sessionsScrollViewer = FindScrollViewer(SessionsGrid);
        if (_sessionsScrollViewer is not null)
        {
            _sessionsScrollViewer.ScrollChanged += OnSessionsScrollChanged;
        }

        await _viewModel.InitializeAsync();
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        if (_sessionsScrollViewer is not null)
        {
            _sessionsScrollViewer.ScrollChanged -= OnSessionsScrollChanged;
            _sessionsScrollViewer = null;
        }

        _viewModel.VisibleSessionsRebuilt -= OnVisibleSessionsRebuilt;
        _viewModel.SessionNavigateRequested -= OnSessionNavigateRequested;
        _viewModel.Dispose();
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();

    private void OnActivateMainClick(object sender, RoutedEventArgs e) => Owner?.Activate();

    private void OnSelectAllClick(object sender, RoutedEventArgs e) => _viewModel.SelectAllVisibleSessions();

    private void OnClearSelectionClick(object sender, RoutedEventArgs e) => _viewModel.ClearSelectedSessions();

    private void OnSessionsScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (_restoringScroll || SessionsGrid.Items.Count == 0)
        {
            return;
        }

        var rowHeight = SessionsGrid.RowHeight > 0 ? SessionsGrid.RowHeight : 28;
        var index = Math.Min(SessionsGrid.Items.Count - 1, Math.Max(0, (int)(e.VerticalOffset / rowHeight)));
        if (SessionsGrid.Items[index] is TestSessionSummary item)
        {
            _firstVisibleSessionId = item.Id;
        }
    }

    private void RestoreScrollAnchor()
    {
        if (_firstVisibleSessionId is not int id)
        {
            return;
        }

        var target = SessionsGrid.Items.OfType<TestSessionSummary>()
            .FirstOrDefault(session => session.Id == id);
        if (target is null)
        {
            _firstVisibleSessionId = null;
            _sessionsScrollViewer?.ScrollToTop();
            return;
        }

        _restoringScroll = true;
        try
        {
            SessionsGrid.ScrollIntoView(target);
            Dispatcher.BeginInvoke(new Action(() =>
            {
                _restoringScroll = true;
                try
                {
                    SessionsGrid.ScrollIntoView(target);
                }
                finally
                {
                    _restoringScroll = false;
                }
            }));
        }
        finally
        {
            _restoringScroll = false;
        }
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject element)
    {
        if (element is ScrollViewer viewer)
        {
            return viewer;
        }

        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(element); i++)
        {
            var result = FindScrollViewer(VisualTreeHelper.GetChild(element, i));
            if (result is not null)
            {
                return result;
            }
        }

        return null;
    }

    private void OnVisibleSessionsRebuilt(object? sender, EventArgs e)
    {
        _syncingSelection = true;
        try
        {
            var desired = _viewModel.SelectedSessions.ToHashSet();
            var current = SessionsGrid.SelectedItems.OfType<TestSessionSummary>().ToHashSet();
            foreach (var item in current)
            {
                if (!desired.Contains(item))
                {
                    SessionsGrid.SelectedItems.Remove(item);
                }
            }

            foreach (var item in desired)
            {
                if (!current.Contains(item))
                {
                    SessionsGrid.SelectedItems.Add(item);
                }
            }
        }
        finally
        {
            _syncingSelection = false;
        }

        RestoreScrollAnchor();
    }

    private void OnSessionNavigateRequested(object? sender, int sessionId)
    {
        _firstVisibleSessionId = sessionId;
        var item = SessionsGrid.Items.OfType<TestSessionSummary>()
            .FirstOrDefault(session => session.Id == sessionId);
        if (item is not null)
        {
            SessionsGrid.ScrollIntoView(item);
        }
    }

    private void OnSessionsSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_syncingSelection)
        {
            return;
        }

        _viewModel.SyncSelectedSessions(SessionsGrid.SelectedItems.OfType<TestSessionSummary>());
    }

    private void OnSessionsSorting(object sender, DataGridSortingEventArgs e)
    {
        e.Handled = true;
        var column = e.Column.SortMemberPath;
        if (!string.IsNullOrEmpty(column))
        {
            _viewModel.ApplyColumnSort(column);
        }
    }

    private async void OnSessionsMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source
            && ItemsControl.ContainerFromElement(SessionsGrid, source) is not DataGridRow)
        {
            return;
        }

        if (_viewModel.HasSelectedSession)
        {
            await _viewModel.LoadSelectedSessionCommand.ExecuteAsync(null);
        }
    }

    private void OnTrendMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (sender is not PlotView plotView || plotView.ActualModel is null)
        {
            return;
        }

        var position = e.GetPosition(plotView);
        var hits = plotView.ActualModel.HitTest(
            new HitTestArguments(new ScreenPoint(position.X, position.Y), 12));
        var hit = hits.FirstOrDefault(item => item.Element is LineSeries { Tag: int[] });
        if (hit?.Element is LineSeries series
            && hit.Index >= 0
            && series.Tag is int[] sessionIds
            && (int)hit.Index < sessionIds.Length)
        {
            if (_viewModel.SelectSessionById(sessionIds[(int)hit.Index]))
            {
                e.Handled = true;
            }
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape)
        {
            return;
        }

        // 搜索框/日期框中的 Esc 留给输入框自身清空文本，不直接关闭窗口
        if (Keyboard.FocusedElement is TextBox or ComboBox or DatePicker)
        {
            return;
        }

        Close();
        e.Handled = true;
    }
}
