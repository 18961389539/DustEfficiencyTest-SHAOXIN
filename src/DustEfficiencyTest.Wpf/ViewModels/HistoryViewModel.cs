using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Wpf.Services;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Legends;
using OxyPlot.Series;

namespace DustEfficiencyTest.Wpf.ViewModels;

/// <summary>
/// 独立“历史数据”页面的视图模型：展示全部历史测试记录（不受主页最近 10 条限制），
/// 提供筛选、统计、趋势对比、分页明细、批量操作，并复用主视图模型的加载/导出/评定/删除流程。
/// </summary>
public sealed partial class HistoryViewModel : ObservableObject, IDisposable
{
    private const int SamplePageSize = 500;
    private static readonly UTF8Encoding CsvEncoding = new(encoderShouldEmitUTF8Identifier: true);
    private static readonly SolidColorBrush PositiveDeviationBrush = CreateFrozenBrush("#7EE787");
    private static readonly SolidColorBrush NegativeDeviationBrush = CreateFrozenBrush("#FF7B72");

    private readonly ITestDataRepository _repository;
    private readonly MainViewModel _mainViewModel;
    private readonly IDialogService _dialogService;
    private readonly IDispatcherService _dispatcher;

    private IReadOnlyList<MeasurementSample> _allSelectedSamples = [];
    private IReadOnlyList<MeasurementSample> _filteredSamples = [];
    private int _samplePageIndex;
    private int? _loadedSamplesSessionId;
    private int _sampleLoadVersion;
    private bool _refreshPending;
    private bool _refreshPendingShowStatus;
    private bool _disposed;

    public IReadOnlyList<string> DateFilterOptions { get; } = ["全部日期", "今天", "最近 7 天", "最近 30 天"];
    public IReadOnlyList<string> SortOptions { get; } =
    [
        "最新优先", "最早优先", "除尘能力高→低", "除尘能力低→高",
        "采样点多→少", "采样点少→多", "撒灰量高→低", "撒灰量低→高",
        "名称 A→Z", "名称 Z→A"
    ];
    public IReadOnlyList<string> ModeFilterOptions { get; } = ["全部模式", "地毯模式", "硬地板模式", "地板缝模式"];

    public ObservableCollection<TestSessionSummary> AllSessions { get; } = new();
    public ObservableCollection<TestSessionSummary> VisibleSessions { get; } = new();
    public ObservableCollection<TestSessionSummary> SelectedSessions { get; } = new();
    public ObservableCollection<MeasurementSample> SelectedSamples { get; } = new();

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _selectedDateFilter = "全部日期";

    [ObservableProperty]
    private string _selectedModeFilter = "全部模式";

    [ObservableProperty]
    private string _selectedSortOrder = "最新优先";

    [ObservableProperty]
    private DateTime? _customStartDate;

    [ObservableProperty]
    private DateTime? _customEndDate;

    [ObservableProperty]
    private string _minDustAbilityText = string.Empty;

    [ObservableProperty]
    private string _maxDustAbilityText = string.Empty;

    [ObservableProperty]
    private bool _onlyWithSamples;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(RefreshButtonText))]
    [NotifyCanExecuteChangedFor(nameof(RefreshCommand))]
    private bool _isRefreshing;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelectedSession))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionSummaryText))]
    [NotifyPropertyChangedFor(nameof(SampleCountText))]
    [NotifyPropertyChangedFor(nameof(SamplePageNumber))]
    [NotifyPropertyChangedFor(nameof(SamplePageCount))]
    [NotifyPropertyChangedFor(nameof(CanPreviousSamplePage))]
    [NotifyPropertyChangedFor(nameof(CanNextSamplePage))]
    [NotifyCanExecuteChangedFor(nameof(LoadSelectedSessionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportSelectedCsvCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportSelectedExcelCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedTrialCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedSessionCommand))]
    [NotifyPropertyChangedFor(nameof(IsCurrentSessionLoadedInMain))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionCyclesText))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDurationText))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDeviationText))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDeviationIsPositive))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDeviationBrush))]
    private TestSessionSummary? _selectedSession;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ShowAllSamplesButtonText))]
    private bool _showAllSamples;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SampleCountText))]
    [NotifyPropertyChangedFor(nameof(SamplePageCount))]
    [NotifyPropertyChangedFor(nameof(SamplePageNumber))]
    [NotifyPropertyChangedFor(nameof(CanPreviousSamplePage))]
    [NotifyPropertyChangedFor(nameof(CanNextSamplePage))]
    private bool _onlyInRangeSamples;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasFilterValidationWarning))]
    private string _filterValidationText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatisticsText))]
    [NotifyPropertyChangedFor(nameof(ModeBreakdownText))]
    private int _filteredCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatisticsText))]
    private int _filteredSampleCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatisticsText))]
    [NotifyPropertyChangedFor(nameof(ModeBreakdownText))]
    private int _carpetCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatisticsText))]
    [NotifyPropertyChangedFor(nameof(ModeBreakdownText))]
    private int _hardFloorCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatisticsText))]
    [NotifyPropertyChangedFor(nameof(ModeBreakdownText))]
    private int _creviceCount;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatisticsText))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDeviationText))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDeviationIsPositive))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDeviationBrush))]
    private double _averageDustAbility;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatisticsText))]
    private double _maxDustAbility;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatisticsText))]
    private double _minDustAbility;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatisticsText))]
    private double _medianDustAbility;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCurrentSessionLoadedInMain))]
    private int? _loadedSessionId;

    [ObservableProperty]
    private PlotModel? _trendPlotModel;

    [ObservableProperty]
    private UiMessageSeverity _statusSeverity = UiMessageSeverity.Info;

    [ObservableProperty]
    private string _statusMessage = "选择一条历史记录查看采样明细，或执行加载、导出与删除操作。";

    public bool HasSelectedSession => SelectedSession is not null;
    public bool HasBatchSelection => SelectedSessions.Count > 1;
    public bool HasNoVisibleSessions => VisibleSessions.Count == 0;
    public bool HasFilterValidationWarning => !string.IsNullOrEmpty(FilterValidationText);
    public bool IsCurrentSessionLoadedInMain => SelectedSession is not null && LoadedSessionId == SelectedSession.Id;
    public bool SelectedSessionDeviationIsPositive =>
        SelectedSession is not null && SelectedSession.DustAbilityPercent >= AverageDustAbility;
    public Brush SelectedSessionDeviationBrush =>
        SelectedSessionDeviationIsPositive ? PositiveDeviationBrush : NegativeDeviationBrush;
    public string SelectedSessionDeviationText
    {
        get
        {
            if (SelectedSession is null || FilteredCount == 0)
            {
                return "—";
            }

            var delta = SelectedSession.DustAbilityPercent - AverageDustAbility;
            return $"{delta.ToString("+0.00;-0.00;0.00", CultureInfo.InvariantCulture)}% 较筛选平均";
        }
    }
    public string SelectedSessionCyclesText => SelectedSession is null
        ? "—"
        : $"{SelectedSession.CompletedCycleCount}/{SelectedSession.TargetCycleCount}";
    public string SelectedSessionDurationText
    {
        get
        {
            if (SelectedSession is null)
            {
                return "—";
            }

            if (SelectedSession.EndTime is not DateTime end)
            {
                return "未结束";
            }

            var duration = end - SelectedSession.StartTime;
            return duration.TotalSeconds < 0 ? "—" : $"{duration.TotalSeconds:F1} 秒";
        }
    }
    public string ResultCountText => $"{VisibleSessions.Count}/{AllSessions.Count} 条";
    public string RefreshButtonText => IsRefreshing ? "刷新中..." : "刷新记录";
    public string SelectionCountText => SelectedSessions.Count > 0 ? $"已选 {SelectedSessions.Count} 条" : "未多选";

    public string SelectedSessionSummaryText => SelectedSession is null
        ? "未选择历史记录"
        : $"{SelectedSession.SessionName}  ·  {SelectedSession.StartTime:yyyy-MM-dd HH:mm:ss}  ·  {FormatMode(SelectedSession.TestMode)}";

    public string SampleCountText
    {
        get
        {
            if (SelectedSession is null)
            {
                return "无采样数据";
            }

            var total = _allSelectedSamples.Count > 0 ? _allSelectedSamples.Count : SelectedSession.SampleCount;
            var prefix = OnlyInRangeSamples
                ? $"共 {total} 个采样点，有效区间内 {_filteredSamples.Count} 点"
                : $"共 {total} 个采样点";
            if (_filteredSamples.Count == 0)
            {
                return $"{prefix}，无明细可显示";
            }

            if (ShowAllSamples)
            {
                return $"{prefix}，显示全部 {SelectedSamples.Count} 点";
            }

            return $"{prefix}，第 {SamplePageNumber}/{SamplePageCount} 页（本页 {SelectedSamples.Count} 点，每页 {SamplePageSize} 点）";
        }
    }

    public string ShowAllSamplesButtonText => ShowAllSamples ? "恢复分页" : "显示全部";
    public int SamplePageCount => ShowAllSamples
        ? 1
        : Math.Max(1, (int)Math.Ceiling(_filteredSamples.Count / (double)SamplePageSize));

    public int SamplePageNumber => ShowAllSamples ? 1 : Math.Min(_samplePageIndex + 1, SamplePageCount);
    public bool CanPreviousSamplePage => !ShowAllSamples && _samplePageIndex > 0;
    public bool CanNextSamplePage => !ShowAllSamples && _filteredSamples.Count > (_samplePageIndex + 1) * SamplePageSize;

    public string StatisticsText => FilteredCount == 0
        ? "当前筛选结果为空"
        : $"共 {FilteredCount} 条 · 采样点 {FilteredSampleCount} · 平均除尘能力 {AverageDustAbility:F2}% · 中位 {MedianDustAbility:F2}% · 最高 {MaxDustAbility:F2}% · 最低 {MinDustAbility:F2}%";

    public string ModeBreakdownText => $"地毯 {CarpetCount} · 硬地板 {HardFloorCount} · 地板缝 {CreviceCount}";

    public HistoryViewModel(
        ITestDataRepository repository,
        MainViewModel mainViewModel,
        IDialogService dialogService,
        IDispatcherService dispatcher)
    {
        _repository = repository;
        _mainViewModel = mainViewModel;
        _dialogService = dialogService;
        _dispatcher = dispatcher;
        _loadedSessionId = _mainViewModel.LoadedHistorySessionId;
        _mainViewModel.HistoryChanged += OnMainHistoryChanged;
        _mainViewModel.PropertyChanged += OnMainPropertyChanged;
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.LoadedHistorySessionId))
        {
            _ = _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    LoadedSessionId = _mainViewModel.LoadedHistorySessionId;
                }
            });
        }
    }

    public async Task InitializeAsync() => await RefreshAsync().ConfigureAwait(false);

    partial void OnSearchTextChanged(string value) => RebuildVisibleSessions();
    partial void OnSelectedDateFilterChanged(string value) => RebuildVisibleSessions();
    partial void OnSelectedModeFilterChanged(string value) => RebuildVisibleSessions();
    partial void OnSelectedSortOrderChanged(string value) => RebuildVisibleSessions();
    partial void OnCustomStartDateChanged(DateTime? value) => RebuildVisibleSessions();
    partial void OnCustomEndDateChanged(DateTime? value) => RebuildVisibleSessions();
    partial void OnMinDustAbilityTextChanged(string value) => RebuildVisibleSessions();
    partial void OnMaxDustAbilityTextChanged(string value) => RebuildVisibleSessions();
    partial void OnOnlyWithSamplesChanged(bool value) => RebuildVisibleSessions();
    partial void OnOnlyInRangeSamplesChanged(bool value)
    {
        RebuildFilteredSamples();
        _samplePageIndex = Math.Max(0, SamplePageCount - 1);
        FillSamplePage();
    }
    partial void OnShowAllSamplesChanged(bool value) => FillSamplePage();

    partial void OnSelectedSessionChanged(TestSessionSummary? value)
    {
        _ = LoadSelectedSamplesAsync(value);
    }

    /// <summary>由窗口 SelectionChanged 调用，保持多选集合与 DataGrid 同步。</summary>
    public void SyncSelectedSessions(IEnumerable<TestSessionSummary> sessions)
    {
        var list = sessions.ToList();
        SelectedSessions.Clear();
        foreach (var session in list)
        {
            SelectedSessions.Add(session);
        }

        OnPropertyChanged(nameof(HasBatchSelection));
        OnPropertyChanged(nameof(SelectionCountText));
        BatchExportCsvCommand.NotifyCanExecuteChanged();
        BatchAddTrialsCommand.NotifyCanExecuteChanged();
        BatchDeleteCommand.NotifyCanExecuteChanged();
    }

    /// <summary>全选当前筛选结果，供批量操作使用。</summary>
    public void SelectAllVisibleSessions()
    {
        SyncSelectedSessions(VisibleSessions);
        VisibleSessionsRebuilt?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>清空多选。</summary>
    public void ClearSelectedSessions()
    {
        SyncSelectedSessions([]);
        VisibleSessionsRebuilt?.Invoke(this, EventArgs.Empty);
    }

    /// <summary>VisibleSessions 重建后触发，供窗口同步 DataGrid 多选高亮。</summary>
    public event EventHandler? VisibleSessionsRebuilt;

    /// <summary>从趋势图点击数据点定位记录时触发，参数为记录 Id。</summary>
    public event EventHandler<int>? SessionNavigateRequested;

    private void OnMainHistoryChanged(object? sender, EventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        _ = _dispatcher.InvokeAsync(() =>
        {
            if (!_disposed)
            {
                _ = RefreshAsync(showStatus: false);
            }
        });
    }

    /// <summary>点击 DataGrid 列头时，将排序映射到统一的下拉排序选项（再次点击同列切换升/降序）。</summary>
    public void ApplyColumnSort(string columnName)
    {
        SelectedSortOrder = (columnName, SelectedSortOrder) switch
        {
            ("StartTime", "最早优先") => "最新优先",
            ("StartTime", "最新优先") => "最早优先",
            ("StartTime", _) => "最新优先",
            ("DustAbilityPercent", "除尘能力高→低") => "除尘能力低→高",
            ("DustAbilityPercent", _) => "除尘能力高→低",
            ("SampleCount", "采样点多→少") => "采样点少→多",
            ("SampleCount", _) => "采样点多→少",
            ("InitialDustWeight", "撒灰量高→低") => "撒灰量低→高",
            ("InitialDustWeight", _) => "撒灰量高→低",
            ("SessionName", "名称 A→Z") => "名称 Z→A",
            ("SessionName", _) => "名称 A→Z",
            _ => SelectedSortOrder
        };
    }

    /// <summary>从趋势图点击数据点后选中该记录，并通知窗口滚动定位。</summary>
    public bool SelectSessionById(int sessionId)
    {
        var session = VisibleSessions.FirstOrDefault(item => item.Id == sessionId);
        if (session is null)
        {
            return false;
        }

        SelectedSession = session;
        SessionNavigateRequested?.Invoke(this, sessionId);
        return true;
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync() => await RefreshAsync(showStatus: true).ConfigureAwait(false);

    private bool CanRefresh() => !IsRefreshing;

    private async Task RefreshAsync(bool showStatus)
    {
        // 删除等外部变更会与页面主动刷新重叠，合并为一次后续刷新，避免遗漏最新数据
        if (IsRefreshing)
        {
            _refreshPending = true;
            _refreshPendingShowStatus |= showStatus;
            return;
        }

        IsRefreshing = true;
        try
        {
            var sessions = await _repository.GetRecentSessionsAsync(int.MaxValue).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
            {
                AllSessions.Clear();
                foreach (var session in sessions)
                {
                    AllSessions.Add(session);
                }

                RebuildVisibleSessions();
                if (showStatus)
                {
                    SetStatus($"已读取全部历史记录，共 {AllSessions.Count} 条。");
                }
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                SetStatus($"读取历史记录失败：{ex.Message}", UiMessageSeverity.Error);
                _dialogService.ShowError("读取历史记录失败", ex.Message);
            }).ConfigureAwait(false);
        }
        finally
        {
            await _dispatcher.InvokeAsync(() => IsRefreshing = false).ConfigureAwait(false);
            if (_refreshPending && !_disposed)
            {
                var pendingShowStatus = _refreshPendingShowStatus;
                _refreshPending = false;
                _refreshPendingShowStatus = false;
                _ = RefreshAsync(pendingShowStatus);
            }
        }
    }

    private void SetStatus(string message, UiMessageSeverity severity = UiMessageSeverity.Info)
    {
        StatusSeverity = severity;
        StatusMessage = message;
    }

    [RelayCommand]
    private void ResetFilters()
    {
        SearchText = string.Empty;
        SelectedDateFilter = DateFilterOptions[0];
        SelectedModeFilter = ModeFilterOptions[0];
        SelectedSortOrder = SortOptions[0];
        CustomStartDate = null;
        CustomEndDate = null;
        MinDustAbilityText = string.Empty;
        MaxDustAbilityText = string.Empty;
        OnlyWithSamples = false;
        OnlyInRangeSamples = false;
        SetStatus("已重置全部筛选条件。");
    }

    private void RebuildVisibleSessions()
    {
        var warnings = new List<string>();
        if (!string.IsNullOrWhiteSpace(MinDustAbilityText) && !TryParsePercent(MinDustAbilityText, out _))
        {
            warnings.Add("最小除尘能力需为数字");
        }

        if (!string.IsNullOrWhiteSpace(MaxDustAbilityText) && !TryParsePercent(MaxDustAbilityText, out _))
        {
            warnings.Add("最大除尘能力需为数字");
        }

        if (CustomStartDate is DateTime rangeStart && CustomEndDate is DateTime rangeEnd
            && rangeStart.Date > rangeEnd.Date)
        {
            warnings.Add("自定义开始日期晚于结束日期");
        }

        FilterValidationText = warnings.Count == 0 ? string.Empty : string.Join("；", warnings);

        IEnumerable<TestSessionSummary> items = AllSessions;
        var searchText = SearchText.Trim();
        if (!string.IsNullOrWhiteSpace(searchText))
        {
            items = items.Where(item =>
                item.SessionName.Contains(searchText, StringComparison.OrdinalIgnoreCase) ||
                item.StartTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                    .Contains(searchText, StringComparison.OrdinalIgnoreCase));
        }

        var today = DateTime.Now.Date;
        items = SelectedDateFilter switch
        {
            "今天" => items.Where(item => item.StartTime.Date == today),
            "最近 7 天" => items.Where(item => item.StartTime.Date >= today.AddDays(-6)),
            "最近 30 天" => items.Where(item => item.StartTime.Date >= today.AddDays(-29)),
            _ => items
        };

        if (CustomStartDate is DateTime startDate)
        {
            var startDay = startDate.Date;
            items = items.Where(item => item.StartTime.Date >= startDay);
        }

        if (CustomEndDate is DateTime endDate)
        {
            var endDay = endDate.Date;
            items = items.Where(item => item.StartTime.Date <= endDay);
        }

        items = SelectedModeFilter switch
        {
            "地毯模式" => items.Where(item => item.TestMode == TestMode.Carpet),
            "硬地板模式" => items.Where(item => item.TestMode == TestMode.HardFloor),
            "地板缝模式" => items.Where(item => item.TestMode == TestMode.FloorCrevice),
            _ => items
        };

        if (TryParsePercent(MinDustAbilityText, out var minAbility))
        {
            items = items.Where(item => item.DustAbilityPercent >= minAbility);
        }

        if (TryParsePercent(MaxDustAbilityText, out var maxAbility))
        {
            items = items.Where(item => item.DustAbilityPercent <= maxAbility);
        }

        if (OnlyWithSamples)
        {
            items = items.Where(item => item.SampleCount > 0);
        }

        items = SelectedSortOrder switch
        {
            "最早优先" => items.OrderBy(item => item.StartTime),
            "除尘能力高→低" => items.OrderByDescending(item => item.DustAbilityPercent).ThenByDescending(item => item.StartTime),
            "除尘能力低→高" => items.OrderBy(item => item.DustAbilityPercent).ThenByDescending(item => item.StartTime),
            "采样点多→少" => items.OrderByDescending(item => item.SampleCount).ThenByDescending(item => item.StartTime),
            "采样点少→多" => items.OrderBy(item => item.SampleCount).ThenByDescending(item => item.StartTime),
            "撒灰量高→低" => items.OrderByDescending(item => item.InitialDustWeight).ThenByDescending(item => item.StartTime),
            "撒灰量低→高" => items.OrderBy(item => item.InitialDustWeight).ThenByDescending(item => item.StartTime),
            "名称 A→Z" => items.OrderBy(item => item.SessionName, StringComparer.CurrentCultureIgnoreCase),
            "名称 Z→A" => items.OrderByDescending(item => item.SessionName, StringComparer.CurrentCultureIgnoreCase),
            _ => items.OrderByDescending(item => item.StartTime)
        };

        var filtered = items.ToList();
        var selectedId = SelectedSession?.Id;
        var selectedIds = SelectedSessions.Select(item => item.Id).ToHashSet();
        VisibleSessions.Clear();
        foreach (var item in filtered)
        {
            VisibleSessions.Add(item);
        }

        // 仅当选中记录确已变化时才更新，避免刷新时重复读取采样明细
        var newSelection = selectedId is int id
            ? VisibleSessions.FirstOrDefault(item => item.Id == id)
            : null;
        if (!ReferenceEquals(newSelection, SelectedSession))
        {
            SelectedSession = newSelection;
        }

        SelectedSessions.Clear();
        foreach (var item in VisibleSessions.Where(item => selectedIds.Contains(item.Id)))
        {
            SelectedSessions.Add(item);
        }

        RebuildStatistics(filtered);
        OnPropertyChanged(nameof(HasBatchSelection));
        OnPropertyChanged(nameof(SelectionCountText));
        OnPropertyChanged(nameof(HasNoVisibleSessions));
        OnPropertyChanged(nameof(ResultCountText));
        BatchExportCsvCommand.NotifyCanExecuteChanged();
        BatchAddTrialsCommand.NotifyCanExecuteChanged();
        BatchDeleteCommand.NotifyCanExecuteChanged();
        VisibleSessionsRebuilt?.Invoke(this, EventArgs.Empty);
    }

    private void RebuildStatistics(IReadOnlyList<TestSessionSummary> sessions)
    {
        FilteredCount = sessions.Count;
        FilteredSampleCount = sessions.Sum(item => item.SampleCount);
        CarpetCount = sessions.Count(item => item.TestMode == TestMode.Carpet);
        HardFloorCount = sessions.Count(item => item.TestMode == TestMode.HardFloor);
        CreviceCount = sessions.Count(item => item.TestMode == TestMode.FloorCrevice);

        if (sessions.Count > 0)
        {
            var abilities = sessions.Select(item => item.DustAbilityPercent).OrderBy(value => value).ToList();
            AverageDustAbility = abilities.Average();
            MaxDustAbility = abilities[^1];
            MinDustAbility = abilities[0];
            MedianDustAbility = abilities.Count % 2 == 0
                ? (abilities[abilities.Count / 2 - 1] + abilities[abilities.Count / 2]) / 2.0
                : abilities[abilities.Count / 2];
        }
        else
        {
            AverageDustAbility = 0;
            MaxDustAbility = 0;
            MinDustAbility = 0;
            MedianDustAbility = 0;
        }

        TrendPlotModel = BuildTrendPlotModel(sessions, AverageDustAbility);
    }

    private static PlotModel BuildTrendPlotModel(IReadOnlyList<TestSessionSummary> sessions, double averageAbility)
    {
        var model = new PlotModel
        {
            Title = "除尘能力趋势对比（按开始时间，点击数据点可定位记录）",
            TitleFont = "Microsoft YaHei",
            TitleFontSize = 11,
            DefaultFont = "Microsoft YaHei",
            Background = OxyColor.Parse("#0D1117"),
            PlotAreaBackground = OxyColor.Parse("#0D1117"),
            TextColor = OxyColor.Parse("#C9D1D9"),
            TitleColor = OxyColor.Parse("#E6EDF3"),
            PlotAreaBorderColor = OxyColor.Parse("#30363D"),
            IsLegendVisible = true,
            Legends =
            {
                new Legend
                {
                    LegendPosition = LegendPosition.BottomCenter,
                    LegendFontSize = 9,
                    LegendTextColor = OxyColor.Parse("#C9D1D9"),
                    LegendBackground = OxyColors.Transparent,
                    LegendBorder = OxyColors.Transparent
                }
            },
            Padding = new OxyThickness(6)
        };

        var timeSpan = sessions.Count > 1
            ? sessions.Max(item => item.StartTime) - sessions.Min(item => item.StartTime)
            : TimeSpan.Zero;
        var (intervalType, minorIntervalType, dateFormat) = timeSpan.TotalDays > 60
            ? (DateTimeIntervalType.Months, DateTimeIntervalType.Days, "yyyy-MM")
            : timeSpan.TotalDays > 2
                ? (DateTimeIntervalType.Days, DateTimeIntervalType.Hours, "MM-dd HH:mm")
                : (DateTimeIntervalType.Hours, DateTimeIntervalType.Minutes, "MM-dd HH:mm");

        var xAxis = new DateTimeAxis
        {
            Position = AxisPosition.Bottom,
            StringFormat = dateFormat,
            MinorIntervalType = minorIntervalType,
            IntervalType = intervalType,
            AxislineColor = OxyColors.DimGray,
            TicklineColor = OxyColors.DimGray,
            MajorGridlineColor = OxyColor.FromArgb(45, 120, 140, 160),
            MajorGridlineStyle = LineStyle.Solid,
            TextColor = OxyColors.LightGray,
            FontSize = 9
        };

        double minimum = 0;
        double maximum = 100;
        if (sessions.Count > 0)
        {
            var minAbility = sessions.Min(item => item.DustAbilityPercent);
            var maxAbility = sessions.Max(item => item.DustAbilityPercent);
            minimum = Math.Max(0, Math.Floor((minAbility - 5) / 10) * 10);
            maximum = Math.Ceiling((maxAbility + 5) / 10) * 10;
            if (maximum <= minimum + 10)
            {
                maximum = minimum + 20;
            }
        }

        var yAxis = new LinearAxis
        {
            Position = AxisPosition.Left,
            Title = "除尘能力 (%)",
            TitleFontSize = 9,
            Minimum = minimum,
            Maximum = maximum,
            AxislineColor = OxyColors.DimGray,
            TicklineColor = OxyColors.DimGray,
            MajorGridlineColor = OxyColor.FromArgb(45, 120, 140, 160),
            MajorGridlineStyle = LineStyle.Solid,
            TextColor = OxyColors.LightGray,
            FontSize = 9,
            TitleColor = OxyColors.LightGray
        };
        model.Axes.Add(xAxis);
        model.Axes.Add(yAxis);

        if (sessions.Count > 0)
        {
            var averageSeries = new LineSeries
            {
                Title = $"平均 {averageAbility:F2}%",
                Color = OxyColor.FromArgb(180, 210, 153, 34),
                StrokeThickness = 1,
                LineStyle = LineStyle.Dash,
                MarkerType = MarkerType.None
            };
            var ordered = sessions.OrderBy(item => item.StartTime).ToList();
            averageSeries.Points.Add(new DataPoint(
                DateTimeAxis.ToDouble(ordered[0].StartTime), averageAbility));
            averageSeries.Points.Add(new DataPoint(
                DateTimeAxis.ToDouble(ordered[^1].StartTime), averageAbility));
            model.Series.Add(averageSeries);
        }

        var modeSeries = new (string Title, TestMode Mode, OxyColor Color)[]
        {
            ("地毯模式", TestMode.Carpet, OxyColors.SkyBlue),
            ("硬地板模式", TestMode.HardFloor, OxyColors.LightGreen),
            ("地板缝模式", TestMode.FloorCrevice, OxyColors.SandyBrown)
        };

        foreach (var (title, mode, color) in modeSeries)
        {
            var series = new LineSeries
            {
                Title = title,
                Color = color,
                MarkerFill = color,
                MarkerType = MarkerType.Circle,
                MarkerSize = 4,
                StrokeThickness = 1.5
            };
            var modeSessions = sessions.Where(item => item.TestMode == mode)
                .OrderBy(item => item.StartTime).ToList();
            series.Tag = modeSessions.Select(item => item.Id).ToArray();
            foreach (var session in modeSessions)
            {
                series.Points.Add(new DataPoint(
                    DateTimeAxis.ToDouble(session.StartTime),
                    session.DustAbilityPercent));
            }

            model.Series.Add(series);
        }

        return model;
    }

    private async Task LoadSelectedSamplesAsync(TestSessionSummary? session)
    {
        var sessionId = session?.Id;
        // 刷新后选中记录未变时，保留已加载的采样明细，避免闪烁与重复读库
        if (sessionId is not null && sessionId == _loadedSamplesSessionId)
        {
            return;
        }

        var version = ++_sampleLoadVersion;
        await _dispatcher.InvokeAsync(() =>
        {
            _allSelectedSamples = [];
            _filteredSamples = [];
            _samplePageIndex = 0;
            FillSamplePage();
        }).ConfigureAwait(false);

        if (sessionId is null)
        {
            _loadedSamplesSessionId = null;
            return;
        }

        try
        {
            var (_, samples) = await _repository.GetSessionSamplesAsync(sessionId.Value).ConfigureAwait(false);
            if (version != _sampleLoadVersion)
            {
                return;
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (SelectedSession?.Id != sessionId)
                {
                    return;
                }

                _loadedSamplesSessionId = sessionId;
                _allSelectedSamples = samples;
                RebuildFilteredSamples();
                // 默认定位到最后一页，即最近 500 个采样点
                _samplePageIndex = Math.Max(0, SamplePageCount - 1);
                FillSamplePage();
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            if (version != _sampleLoadVersion)
            {
                return;
            }

            _loadedSamplesSessionId = null;
            await _dispatcher.InvokeAsync(() =>
                SetStatus($"读取采样明细失败：{ex.Message}", UiMessageSeverity.Error))
                .ConfigureAwait(false);
        }
    }

    private void RebuildFilteredSamples() =>
        _filteredSamples = OnlyInRangeSamples
            ? _allSelectedSamples.Where(sample => sample.IsInPositionRange).ToList()
            : _allSelectedSamples;

    private void FillSamplePage()
    {
        SelectedSamples.Clear();
        var page = ShowAllSamples
            ? _filteredSamples
            : _filteredSamples
                .Skip(_samplePageIndex * SamplePageSize)
                .Take(SamplePageSize);

        foreach (var sample in page)
        {
            SelectedSamples.Add(sample);
        }

        OnPropertyChanged(nameof(SampleCountText));
        OnPropertyChanged(nameof(SamplePageNumber));
        OnPropertyChanged(nameof(SamplePageCount));
        OnPropertyChanged(nameof(CanPreviousSamplePage));
        OnPropertyChanged(nameof(CanNextSamplePage));
        PrevSamplePageCommand.NotifyCanExecuteChanged();
        NextSamplePageCommand.NotifyCanExecuteChanged();
        FirstSamplePageCommand.NotifyCanExecuteChanged();
        LastSamplePageCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(HasSelectedSession))]
    private async Task LoadSelectedSessionAsync()
    {
        if (SelectedSession is null)
        {
            return;
        }

        var session = SelectedSession;
        var loaded = await _mainViewModel.LoadHistorySessionByIdAsync(session.Id).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() =>
            SetStatus(
                loaded
                    ? $"已将“{session.SessionName}”加载到主界面曲线。"
                    : $"加载“{session.SessionName}”失败，记录可能已被删除。",
                loaded ? UiMessageSeverity.Info : UiMessageSeverity.Warning)).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedSession))]
    private async Task ExportSelectedCsvAsync()
    {
        if (SelectedSession is null)
        {
            return;
        }

        var session = SelectedSession;
        var exported = await _mainViewModel.ExportHistorySessionByIdAsync(session.Id, isExcel: false).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() =>
            SetStatus(
                exported
                    ? $"已导出“{session.SessionName}”为 CSV。"
                    : $"已取消导出“{session.SessionName}”或无数据可导出。",
                exported ? UiMessageSeverity.Info : UiMessageSeverity.Warning)).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedSession))]
    private async Task ExportSelectedExcelAsync()
    {
        if (SelectedSession is null)
        {
            return;
        }

        var session = SelectedSession;
        var exported = await _mainViewModel.ExportHistorySessionByIdAsync(session.Id, isExcel: true).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() =>
            SetStatus(
                exported
                    ? $"已导出“{session.SessionName}”为 Excel 报表。"
                    : $"导出“{session.SessionName}”失败或无数据可导出。",
                exported ? UiMessageSeverity.Info : UiMessageSeverity.Warning)).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedSession))]
    private void AddSelectedTrial()
    {
        if (SelectedSession is null)
        {
            return;
        }

        _mainViewModel.AddHistoryTrial(SelectedSession);
        StatusMessage = $"已将“{SelectedSession.SessionName}”计入标准多轮试验汇总。";
    }

    [RelayCommand(CanExecute = nameof(HasSelectedSession))]
    private async Task DeleteSelectedSessionAsync()
    {
        if (SelectedSession is null)
        {
            return;
        }

        var session = SelectedSession;
        var deleted = await _mainViewModel.DeleteHistorySessionByIdAsync(session.Id, session.SessionName).ConfigureAwait(false);
        if (deleted)
        {
            await RefreshAsync(showStatus: false).ConfigureAwait(false);
        }

        await _dispatcher.InvokeAsync(() =>
            SetStatus(
                deleted
                    ? $"已删除“{session.SessionName}”及其全部采样点。"
                    : $"已取消删除“{session.SessionName}”。",
                deleted ? UiMessageSeverity.Info : UiMessageSeverity.Warning)).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(CanPreviousSamplePage))]
    private void PrevSamplePage()
    {
        if (_samplePageIndex > 0)
        {
            _samplePageIndex--;
            FillSamplePage();
        }
    }

    [RelayCommand(CanExecute = nameof(CanNextSamplePage))]
    private void NextSamplePage()
    {
        if (CanNextSamplePage)
        {
            _samplePageIndex++;
            FillSamplePage();
        }
    }

    [RelayCommand(CanExecute = nameof(CanPreviousSamplePage))]
    private void FirstSamplePage()
    {
        _samplePageIndex = 0;
        FillSamplePage();
    }

    [RelayCommand(CanExecute = nameof(CanNextSamplePage))]
    private void LastSamplePage()
    {
        _samplePageIndex = Math.Max(0, SamplePageCount - 1);
        FillSamplePage();
    }

    [RelayCommand]
    private void ToggleShowAllSamples() => ShowAllSamples = !ShowAllSamples;

    [RelayCommand]
    private async Task ExportFilteredSummaryCsvAsync()
    {
        var sessions = VisibleSessions.ToList();
        if (sessions.Count == 0)
        {
            SetStatus("当前没有可导出的筛选结果。", UiMessageSeverity.Warning);
            return;
        }

        var filePath = _dialogService.ShowSaveFileDialog(
            "导出历史筛选清单",
            "CSV 文件 (*.csv)|*.csv",
            $"历史筛选清单_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        if (string.IsNullOrWhiteSpace(filePath))
        {
            SetStatus("已取消导出筛选清单。", UiMessageSeverity.Warning);
            return;
        }

        var sb = new StringBuilder();
        sb.AppendLine("记录名称,开始时间,结束时间,模式,完成次数,目标次数,采样点,撒灰量(g),有效灰尘(g),除尘能力(%)");
        foreach (var s in sessions)
        {
            sb.Append(CsvEscape(s.SessionName)).Append(',')
              .Append(s.StartTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.EndTime?.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) ?? string.Empty).Append(',')
              .Append(FormatMode(s.TestMode)).Append(',')
              .Append(s.CompletedCycleCount.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.TargetCycleCount.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.SampleCount.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(s.InitialDustWeight.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.EffectiveDustWeight.ToString("F2", CultureInfo.InvariantCulture)).Append(',')
              .Append(s.DustAbilityPercent.ToString("F2", CultureInfo.InvariantCulture))
              .AppendLine();
        }

        try
        {
            await File.WriteAllTextAsync(filePath, sb.ToString(), CsvEncoding).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
                StatusMessage = $"已导出筛选清单，共 {sessions.Count} 条记录至 {filePath}。").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                SetStatus($"导出筛选清单失败：{ex.Message}", UiMessageSeverity.Error);
                _dialogService.ShowError("导出失败", ex.Message);
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(HasBatchSelection))]
    private async Task BatchExportCsvAsync()
    {
        var sessions = SelectedSessions.ToList();
        if (sessions.Count == 0)
        {
            return;
        }

        var filePath = _dialogService.ShowSaveFileDialog(
            "批量导出采样明细",
            "CSV 文件 (*.csv)|*.csv",
            $"历史采样明细_{sessions.Count}条_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
        if (string.IsNullOrWhiteSpace(filePath))
        {
            SetStatus("已取消批量导出。", UiMessageSeverity.Warning);
            return;
        }

        try
        {
            var sb = new StringBuilder();
            var defaultWeighingTitles = DataExportService.GetWeighingTitles(TestMode.Carpet);
            sb.Append("记录名称,开始时间,模式,序号,采集次数,触发,距离,起始位置,结束位置,压力,电压,电流,功率,电子秤,")
              .Append(defaultWeighingTitles.Step1Title).Append(',')
              .Append(defaultWeighingTitles.Step2Title).Append(',')
              .Append(defaultWeighingTitles.Step3Title)
              .AppendLine();
            var totalSamples = 0;
            foreach (var session in sessions)
            {
                var (_, samples) = await _repository.GetSessionSamplesAsync(session.Id).ConfigureAwait(false);
                var validSamples = samples.Where(sample => sample.IsInPositionRange).ToList();
                totalSamples += validSamples.Count;
                var weighingTexts = DataExportService.ResolveWeighingTexts(session, samples);
                foreach (var s in validSamples)
                {
                    sb.Append(CsvEscape(session.SessionName)).Append(',')
                      .Append(session.StartTime.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture)).Append(',')
                      .Append(FormatMode(session.TestMode)).Append(',')
                      .Append(s.SampleIndex.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(s.CycleNumber.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(s.TriggerValue.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(s.Distance.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(s.StartPosition.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(s.EndPosition.ToString(CultureInfo.InvariantCulture)).Append(',')
                      .Append(s.Pressure.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                      .Append(s.Voltage.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                      .Append(s.Current.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                      .Append(s.Power.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                      .Append(s.ScaleWeight.ToString("F4", CultureInfo.InvariantCulture)).Append(',')
                      .Append(weighingTexts[0]).Append(',')
                      .Append(weighingTexts[1]).Append(',')
                      .Append(weighingTexts[2])
                      .AppendLine();
                }
            }

            await File.WriteAllTextAsync(filePath, sb.ToString(), CsvEncoding).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
                StatusMessage = $"已批量导出 {sessions.Count} 条记录、共 {totalSamples} 个有效区间内采样点至 {filePath}。")
                .ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                SetStatus($"批量导出失败：{ex.Message}", UiMessageSeverity.Error);
                _dialogService.ShowError("导出失败", ex.Message);
            }).ConfigureAwait(false);
        }
    }

    [RelayCommand(CanExecute = nameof(HasBatchSelection))]
    private void BatchAddTrials()
    {
        var sessions = SelectedSessions.ToList();
        if (sessions.Count == 0)
        {
            return;
        }

        foreach (var session in sessions)
        {
            _mainViewModel.AddHistoryTrial(session);
        }

        StatusMessage = $"已将 {sessions.Count} 条历史记录计入标准多轮试验汇总。";
    }

    [RelayCommand(CanExecute = nameof(HasBatchSelection))]
    private async Task BatchDeleteAsync()
    {
        var sessions = SelectedSessions.ToList();
        if (sessions.Count == 0)
        {
            return;
        }

        var deleted = await _mainViewModel.DeleteHistorySessionsAsync(
            sessions.Select(item => item.Id).ToList()).ConfigureAwait(false);
        if (deleted > 0)
        {
            await RefreshAsync(showStatus: false).ConfigureAwait(false);
        }

        await _dispatcher.InvokeAsync(() =>
            SetStatus(
                deleted > 0
                    ? $"已批量删除 {deleted} 条历史记录及其全部采样点。"
                    : "已取消批量删除。",
                deleted > 0 ? UiMessageSeverity.Info : UiMessageSeverity.Warning)).ConfigureAwait(false);
    }

    private static bool TryParsePercent(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

    private static string CsvEscape(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? "\"" + value.Replace("\"", "\"\"") + "\""
            : value;

    private static SolidColorBrush CreateFrozenBrush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }

    private static string FormatMode(TestMode mode) => mode switch
    {
        TestMode.HardFloor => "硬地板模式",
        TestMode.FloorCrevice => "地板缝模式",
        _ => "地毯模式"
    };

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _sampleLoadVersion++;
        _mainViewModel.HistoryChanged -= OnMainHistoryChanged;
        _mainViewModel.PropertyChanged -= OnMainPropertyChanged;
    }
}
