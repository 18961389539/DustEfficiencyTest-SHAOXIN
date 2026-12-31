using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.Threading;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DustEfficiencyTest.Core.Models;
using DustEfficiencyTest.Core.Services;
using DustEfficiencyTest.Core.Storage;
using DustEfficiencyTest.Data.Repositories;
using DustEfficiencyTest.Wpf.Services;
using OxyPlot;
using OxyPlot.Axes;
using OxyPlot.Annotations;
using OxyPlot.Legends;
using OxyPlot.Series;

namespace DustEfficiencyTest.Wpf.ViewModels;

/// <summary>
/// 独立“历史数据”页面的视图模型：展示全部历史测试记录（不受主页最近 10 条限制），
/// 提供筛选、统计、趋势对比、分页明细、批量操作，并复用主视图模型的加载/导出/评定/删除流程。
/// </summary>
public sealed partial class HistoryViewModel : ObservableObject, IDisposable
{
    private const int DefaultSamplePageSize = 500;
    private const int MaxSampleChartPoints = 1200;
    private static readonly SolidColorBrush PositiveDeviationBrush = CreateFrozenBrush("#7EE787");
    private static readonly SolidColorBrush NegativeDeviationBrush = CreateFrozenBrush("#FF7B72");

    private readonly ITestDataRepository _repository;
    private readonly MainViewModel _mainViewModel;
    private readonly IDialogService _dialogService;
    private readonly IDispatcherService _dispatcher;
    private readonly HistorySummaryExportService _summaryExportService;
    private readonly HistoryViewStateService? _viewStateService;

    private IReadOnlyList<MeasurementSample> _allSelectedSamples = [];
    private IReadOnlyList<MeasurementSample> _filteredSamples = [];
    private int _samplePageIndex;
    private int? _loadedSamplesSessionId;
    private int _sampleLoadVersion;
    private bool _refreshPending;
    private bool _refreshPendingShowStatus;
    private bool _isRestoringViewState;
    private bool _restoredViewState;
    private bool _disposed;
    private HistoryViewState? _pendingViewState;
    private CancellationTokenSource? _viewStateSaveCts;

    public IReadOnlyList<string> DateFilterOptions { get; } = ["全部日期", "今天", "最近 7 天", "最近 30 天"];
    public IReadOnlyList<string> SortOptions { get; } =
    [
        "最新优先", "最早优先", "除尘能力高→低", "除尘能力低→高",
        "采样点多→少", "采样点少→多", "撒灰量高→低", "撒灰量低→高",
        "名称 A→Z", "名称 Z→A"
    ];
    public IReadOnlyList<string> ModeFilterOptions { get; } = ["全部模式", "地毯模式", "硬地板模式", "地板缝模式"];
    public IReadOnlyList<int> SamplePageSizeOptions { get; } = [200, 500, 1000];
    public IReadOnlyList<string> SampleMetricOptions { get; } =
        ["电子秤 (g)", "压力", "功率", "电流", "电压", "距离"];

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
    private bool _onlyOutliers;

    [ObservableProperty]
    private string _plcSearchText = string.Empty;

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
    [NotifyCanExecuteChangedFor(nameof(ExportSelectedExcelCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExportSelectedPdfCommand))]
    [NotifyCanExecuteChangedFor(nameof(AddSelectedTrialCommand))]
    [NotifyCanExecuteChangedFor(nameof(DeleteSelectedSessionCommand))]
    [NotifyPropertyChangedFor(nameof(IsCurrentSessionLoadedInMain))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionCyclesText))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDurationText))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDeviationText))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDeviationIsPositive))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionDeviationBrush))]
    [NotifyPropertyChangedFor(nameof(SelectedSessionIsOutlier))]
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
    [NotifyPropertyChangedFor(nameof(SampleCountText))]
    [NotifyPropertyChangedFor(nameof(SamplePageCount))]
    [NotifyPropertyChangedFor(nameof(SamplePageNumber))]
    [NotifyPropertyChangedFor(nameof(CanPreviousSamplePage))]
    [NotifyPropertyChangedFor(nameof(CanNextSamplePage))]
    private int _samplePageSize = DefaultSamplePageSize;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(CycleFilterOptions))]
    private IReadOnlyList<int> _availableSampleCycles = [];

    [ObservableProperty]
    private int? _selectedSampleCycle;

    [ObservableProperty]
    private string _samplePageInputText = "1";

    [ObservableProperty]
    private string _selectedSampleMetric = "电子秤 (g)";

    [ObservableProperty]
    private PlotModel? _sampleChartModel;

    [ObservableProperty]
    private CycleFilterOption? _selectedCycleFilterOption;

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
    [NotifyPropertyChangedFor(nameof(SelectedSessionIsOutlier))]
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
    [NotifyCanExecuteChangedFor(nameof(LocateLoadedSessionCommand))]
    private int? _loadedSessionId;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ModeStatistics))]
    [NotifyPropertyChangedFor(nameof(StandardEvaluations))]
    [NotifyPropertyChangedFor(nameof(OutlierCount))]
    [NotifyPropertyChangedFor(nameof(StatisticsText))]
    private HistoryAnalysisService.HistoryAnalysisResult _analysis = HistoryAnalysisService.HistoryAnalysisResult.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SampleQualityText))]
    private HistoryAnalysisService.HistorySampleQuality _sampleQuality =
        HistoryAnalysisService.AnalyzeSampleQuality([], 0);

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
    public bool SelectedSessionIsOutlier =>
        SelectedSession is not null && FilteredCount > 0
        && HistoryAnalysisService.IsOutlier(SelectedSession.DustAbilityPercent, AverageDustAbility);
    public sealed record CycleFilterOption(int? CycleNumber, string DisplayText);

    public IReadOnlyList<CycleFilterOption> CycleFilterOptions =>
        [new(null, "全部次数"), .. AvailableSampleCycles.Select(value => new CycleFilterOption(value, $"第 {value} 次"))];
    public IReadOnlyList<HistoryAnalysisService.HistoryModeStatistics> ModeStatistics => Analysis.ModeStatistics;
    public IReadOnlyList<HistoryAnalysisService.HistoryStandardEvaluation> StandardEvaluations => Analysis.StandardEvaluations;
    public int OutlierCount => Analysis.OutlierCount;
    public string OutlierSummaryText => OutlierCount == 0
        ? "无异常偏离记录"
        : $"异常记录 {OutlierCount} 条（较筛选均值偏差超过 ±{HistoryAnalysisService.OutlierDeviationThresholdPercent:F1} 个百分点）";
    public IReadOnlyList<HistoryAnalysisService.HistoryDailyStatistic> DailyStatistics { get; private set; } = [];
    public IReadOnlyList<HistoryAnalysisService.HistoryAbilityBucket> AbilityDistribution { get; private set; } = [];
    public string DailyStatisticsSummaryText => DailyStatistics.Count == 0
        ? "暂无日期分布数据"
        : $"覆盖 {DailyStatistics.Count} 个测试日期 · 单日最多 {DailyStatistics.Max(item => item.Count)} 条";
    public string AbilityDistributionSummaryText
    {
        get
        {
            var buckets = AbilityDistribution;
            if (buckets.Count == 0)
            {
                return "暂无除尘能力分布数据";
            }

            var peak = buckets.MaxBy(item => item.Count)!;
            return $"高频区间 {peak.RangeText}（{peak.Count} 条，占 {peak.Percentage:F0}%）";
        }
    }
    public string SampleQualityText
    {
        get
        {
            var quality = SampleQuality;
            if (quality.TotalCount == 0)
            {
                return "未加载采样点";
            }

            return $"有效点 {quality.ValidCount}/{quality.TotalCount} ({quality.ValidRatePercent:F1}%)"
                   + $" · 实测间隔 {quality.AverageIntervalMs:F0}ms"
                   + $" · 功率 {quality.PowerMin:F1}~{quality.PowerMax:F1}"
                   + $" · 压力 {quality.PressureMin:F1}~{quality.PressureMax:F1}";
        }
    }
    public string SampleChartMetricUnit => SelectedSampleMetric switch
    {
        "压力" => "压力",
        "功率" => "功率",
        "电流" => "电流",
        "电压" => "电压",
        "距离" => "距离",
        _ => "电子秤 (g)"
    };
    public string FilterSummaryText => BuildFilterSummary();
    public bool HasActiveFilters =>
        !string.IsNullOrWhiteSpace(SearchText)
        || !string.IsNullOrWhiteSpace(PlcSearchText)
        || SelectedDateFilter != DateFilterOptions[0]
        || SelectedModeFilter != ModeFilterOptions[0]
        || SelectedSortOrder != SortOptions[0]
        || CustomStartDate is not null
        || CustomEndDate is not null
        || !string.IsNullOrWhiteSpace(MinDustAbilityText)
        || !string.IsNullOrWhiteSpace(MaxDustAbilityText)
        || OnlyWithSamples
        || OnlyOutliers;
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
                ? $"共 {total} 个采样点，有效采样点 {_filteredSamples.Count} 点"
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
        : $"共 {FilteredCount} 条 · 采样点 {FilteredSampleCount} · 平均除尘能力 {AverageDustAbility:F2}% · 中位 {MedianDustAbility:F2}% · 最高 {MaxDustAbility:F2}% · 最低 {MinDustAbility:F2}%"
          + (OutlierCount > 0 ? $" · 异常 {OutlierCount} 条" : string.Empty);

    public string ModeBreakdownText => $"地毯 {CarpetCount} · 硬地板 {HardFloorCount} · 地板缝 {CreviceCount}";

    private string BuildFilterSummary()
    {
        var parts = new List<string>();
        if (!string.IsNullOrWhiteSpace(SearchText))
        {
            parts.Add($"名称/时间：{SearchText.Trim()}");
        }

        if (!string.IsNullOrWhiteSpace(PlcSearchText))
        {
            parts.Add($"PLC：{PlcSearchText.Trim()}");
        }

        if (SelectedDateFilter != DateFilterOptions[0])
        {
            parts.Add(SelectedDateFilter);
        }

        if (CustomStartDate is not null || CustomEndDate is not null)
        {
            parts.Add($"日期 {CustomStartDate?.ToString("yyyy-MM-dd") ?? "不限"} ~ {CustomEndDate?.ToString("yyyy-MM-dd") ?? "不限"}");
        }

        if (SelectedModeFilter != ModeFilterOptions[0])
        {
            parts.Add(SelectedModeFilter);
        }

        if (!string.IsNullOrWhiteSpace(MinDustAbilityText) || !string.IsNullOrWhiteSpace(MaxDustAbilityText))
        {
            parts.Add($"除尘能力 {MinDustAbilityText.Trim()}~{MaxDustAbilityText.Trim()}%");
        }

        if (OnlyWithSamples)
        {
            parts.Add("有采样点");
        }

        if (OnlyOutliers)
        {
            parts.Add($"仅异常（±{HistoryAnalysisService.OutlierDeviationThresholdPercent:F1}%）");
        }

        if (SelectedSortOrder != SortOptions[0])
        {
            parts.Add($"排序：{SelectedSortOrder}");
        }

        return parts.Count == 0 ? "全部记录 · 默认按最新优先" : string.Join(" · ", parts);
    }

    public HistoryViewModel(
        ITestDataRepository repository,
        MainViewModel mainViewModel,
        IDialogService dialogService,
        IDispatcherService dispatcher,
        HistorySummaryExportService? summaryExportService = null,
        HistoryViewStateService? viewStateService = null)
    {
        _repository = repository;
        _mainViewModel = mainViewModel;
        _dialogService = dialogService;
        _dispatcher = dispatcher;
        _summaryExportService = summaryExportService ?? new HistorySummaryExportService();
        _viewStateService = viewStateService ?? CreateDefaultViewStateService(repository);
        _loadedSessionId = _mainViewModel.LoadedHistorySessionId;
        _mainViewModel.HistoryChanged += OnMainHistoryChanged;
        _mainViewModel.PropertyChanged += OnMainPropertyChanged;
        RestoreViewState();
    }

    private static HistoryViewStateService? CreateDefaultViewStateService(ITestDataRepository repository) =>
        repository is IDataDirectoryProvider provider
            ? new HistoryViewStateService(provider.DataLayout)
            : null;

    private void RestoreViewState()
    {
        if (_viewStateService is null)
        {
            return;
        }

        var state = _viewStateService.Load();
        _isRestoringViewState = true;
        try
        {
            SearchText = CapText(state.SearchText);
            PlcSearchText = CapText(state.PlcSearchText);
            SelectedDateFilter = PickOption(state.SelectedDateFilter, DateFilterOptions);
            SelectedModeFilter = PickOption(state.SelectedModeFilter, ModeFilterOptions);
            SelectedSortOrder = PickOption(state.SelectedSortOrder, SortOptions);
            CustomStartDate = state.CustomStartDate;
            CustomEndDate = state.CustomEndDate;
            MinDustAbilityText = CapText(state.MinDustAbilityText);
            MaxDustAbilityText = CapText(state.MaxDustAbilityText);
            OnlyWithSamples = state.OnlyWithSamples;
            OnlyOutliers = state.OnlyOutliers;
            OnlyInRangeSamples = state.OnlyInRangeSamples;
            SamplePageSize = SamplePageSizeOptions.Contains(state.SamplePageSize)
                ? state.SamplePageSize
                : DefaultSamplePageSize;
            SelectedSampleMetric = PickOption(state.SelectedSampleMetric, SampleMetricOptions);
        }
        finally
        {
            _isRestoringViewState = false;
        }

        _restoredViewState = !IsDefaultViewState(state);
        RebuildVisibleSessions();
        RebuildFilteredSamples();
        _samplePageIndex = Math.Max(0, SamplePageCount - 1);
        FillSamplePage();
    }

    private HistoryViewState BuildViewState() => new()
    {
        SearchText = SearchText,
        PlcSearchText = PlcSearchText,
        SelectedDateFilter = SelectedDateFilter,
        SelectedModeFilter = SelectedModeFilter,
        SelectedSortOrder = SelectedSortOrder,
        CustomStartDate = CustomStartDate,
        CustomEndDate = CustomEndDate,
        MinDustAbilityText = MinDustAbilityText,
        MaxDustAbilityText = MaxDustAbilityText,
        OnlyWithSamples = OnlyWithSamples,
        OnlyOutliers = OnlyOutliers,
        OnlyInRangeSamples = OnlyInRangeSamples,
        SamplePageSize = SamplePageSize,
        SelectedSampleMetric = SelectedSampleMetric
    };

    /// <summary>防抖保存筛选、排序与采样视图偏好，避免逐字输入时频繁写盘。</summary>
    private void ScheduleViewStateSave()
    {
        if (_viewStateService is null || _isRestoringViewState || _disposed)
        {
            return;
        }

        Volatile.Write(ref _pendingViewState, BuildViewState());
        if (Volatile.Read(ref _viewStateSaveCts) is { } existing)
        {
            existing.Cancel();
            existing.Dispose();
        }

        var cts = new CancellationTokenSource();
        Volatile.Write(ref _viewStateSaveCts, cts);
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(300, cts.Token).ConfigureAwait(false);
                if (!cts.IsCancellationRequested)
                {
                    WritePendingViewState();
                }
            }
            catch (OperationCanceledException)
            {
                // 后续输入会重新调度保存
            }
        });
    }

    /// <summary>立即将当前筛选与排序写入本地配置；窗口关闭或重置筛选时调用。</summary>
    public void FlushViewState()
    {
        if (_viewStateService is null)
        {
            return;
        }

        if (Volatile.Read(ref _viewStateSaveCts) is { } cts)
        {
            cts.Cancel();
            cts.Dispose();
            Volatile.Write(ref _viewStateSaveCts, null);
        }

        WritePendingViewState();
    }

    private void WritePendingViewState()
    {
        var state = Interlocked.Exchange(ref _pendingViewState, null);
        if (state is not null)
        {
            _viewStateService?.Save(state);
        }
    }

    private static string CapText(string? value)
    {
        var trimmed = (value ?? string.Empty).Trim();
        return trimmed.Length <= 120 ? trimmed : trimmed[..120];
    }

    private static string PickOption(string? value, IReadOnlyList<string> options) =>
        options.Contains(value ?? string.Empty) ? value! : options[0];

    private static bool IsDefaultViewState(HistoryViewState state) =>
        state == HistoryViewState.Default;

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

    public async Task InitializeAsync()
    {
        await RefreshAsync().ConfigureAwait(false);
        if (_restoredViewState && !_disposed)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                if (!_disposed)
                {
                    SetStatus("已恢复上次保存的筛选与排序条件。");
                }
            }).ConfigureAwait(false);
        }
    }

    private void OnFilterOrSortChanged()
    {
        RebuildVisibleSessions();
        ScheduleViewStateSave();
    }

    partial void OnSearchTextChanged(string value) => OnFilterOrSortChanged();
    partial void OnPlcSearchTextChanged(string value) => OnFilterOrSortChanged();
    partial void OnSelectedDateFilterChanged(string value) => OnFilterOrSortChanged();
    partial void OnSelectedModeFilterChanged(string value) => OnFilterOrSortChanged();
    partial void OnSelectedSortOrderChanged(string value) => OnFilterOrSortChanged();
    partial void OnCustomStartDateChanged(DateTime? value) => OnFilterOrSortChanged();
    partial void OnCustomEndDateChanged(DateTime? value) => OnFilterOrSortChanged();
    partial void OnMinDustAbilityTextChanged(string value) => OnFilterOrSortChanged();
    partial void OnMaxDustAbilityTextChanged(string value) => OnFilterOrSortChanged();
    partial void OnOnlyWithSamplesChanged(bool value) => OnFilterOrSortChanged();
    partial void OnOnlyOutliersChanged(bool value) => OnFilterOrSortChanged();
    partial void OnOnlyInRangeSamplesChanged(bool value)
    {
        JumpToLastSamplePage();
        ScheduleViewStateSave();
    }
    partial void OnSelectedSampleCycleChanged(int? value)
    {
        if (SelectedCycleFilterOption?.CycleNumber != value)
        {
            SelectedCycleFilterOption = CycleFilterOptions.FirstOrDefault(option => option.CycleNumber == value);
        }

        JumpToLastSamplePage();
    }
    partial void OnSamplePageSizeChanged(int value)
    {
        JumpToLastSamplePage();
        ScheduleViewStateSave();
    }
    partial void OnSelectedCycleFilterOptionChanged(CycleFilterOption? value) =>
        SelectedSampleCycle = value?.CycleNumber;
    partial void OnShowAllSamplesChanged(bool value) => FillSamplePage();
    partial void OnSelectedSampleMetricChanged(string value)
    {
        OnPropertyChanged(nameof(SampleChartMetricUnit));
        RebuildSampleChart();
        ScheduleViewStateSave();
    }

    partial void OnSelectedSessionChanged(TestSessionSummary? value)
    {
        UpdateTrendSelectionAnnotation();
        _ = LoadSelectedSamplesAsync(value);
    }

    private void JumpToLastSamplePage()
    {
        RebuildFilteredSamples();
        _samplePageIndex = Math.Max(0, SamplePageCount - 1);
        FillSamplePage();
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
        BatchAddTrialsCommand.NotifyCanExecuteChanged();
        BatchDeleteCommand.NotifyCanExecuteChanged();
        BatchExportSelectedExcelCommand.NotifyCanExecuteChanged();
        BatchExportSelectedPdfCommand.NotifyCanExecuteChanged();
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

    /// <summary>定位当前已加载到主界面的历史记录（若仍在筛选结果中）。</summary>
    [RelayCommand(CanExecute = nameof(CanLocateLoadedSession))]
    private void LocateLoadedSession()
    {
        if (!CanLocateLoadedSession())
        {
            return;
        }

        var session = VisibleSessions.First(item => item.Id == LoadedSessionId);
        SelectedSession = session;
        SessionNavigateRequested?.Invoke(this, session.Id);
        SetStatus($"已定位到当前主界面曲线记录“{session.SessionName}”。");
    }

    private bool CanLocateLoadedSession() =>
        LoadedSessionId is int id && VisibleSessions.Any(item => item.Id == id);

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
        PlcSearchText = string.Empty;
        SelectedDateFilter = DateFilterOptions[0];
        SelectedModeFilter = ModeFilterOptions[0];
        SelectedSortOrder = SortOptions[0];
        CustomStartDate = null;
        CustomEndDate = null;
        MinDustAbilityText = string.Empty;
        MaxDustAbilityText = string.Empty;
        OnlyWithSamples = false;
        OnlyOutliers = false;
        OnlyInRangeSamples = false;
        SelectedCycleFilterOption = CycleFilterOptions[0];
        SelectedSampleCycle = null;
        SamplePageSize = DefaultSamplePageSize;
        Volatile.Write(ref _pendingViewState, BuildViewState());
        FlushViewState();
        SetStatus("已重置全部筛选条件，并清除已保存的筛选与排序。");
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

        if (!string.IsNullOrWhiteSpace(PlcSearchText))
        {
            var plcText = PlcSearchText.Trim();
            items = items.Where(item =>
                item.PlcIp.Contains(plcText, StringComparison.OrdinalIgnoreCase) ||
                item.PlcPort.ToString(CultureInfo.InvariantCulture).Contains(plcText, StringComparison.OrdinalIgnoreCase));
        }

        if (OnlyWithSamples)
        {
            items = items.Where(item => item.SampleCount > 0);
        }

        // 异常判定以「剔除异常条件前」的筛选集合均值为基准，避免自引用导致结果反复变化
        double baselineAverage = double.NaN;
        if (OnlyOutliers)
        {
            var baseline = items.ToList();
            baselineAverage = baseline.Count > 0
                ? baseline.Average(item => (double)item.DustAbilityPercent)
                : 0;
            items = baseline.Where(item =>
                HistoryAnalysisService.IsOutlier(item.DustAbilityPercent, baselineAverage));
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

        // 列表内容未变化时跳过重建，减少大数据量下重复刷新与采样明细抖动
        var sameSequence = filtered.Count == VisibleSessions.Count
            && filtered.Zip(VisibleSessions).All(pair => ReferenceEquals(pair.First, pair.Second));
        if (!sameSequence)
        {
            VisibleSessions.Clear();
            foreach (var item in filtered)
            {
                VisibleSessions.Add(item);
            }
        }

        // 仅当选中记录确已变化时才更新，避免刷新时重复读取采样明细
        var newSelection = selectedId is int id
            ? filtered.FirstOrDefault(item => item.Id == id)
            : null;
        if (!ReferenceEquals(newSelection, SelectedSession))
        {
            SelectedSession = newSelection;
        }

        var newSelected = filtered.Where(item => selectedIds.Contains(item.Id)).ToList();
        if (newSelected.Count != SelectedSessions.Count
            || !newSelected.Zip(SelectedSessions).All(pair => ReferenceEquals(pair.First, pair.Second)))
        {
            SelectedSessions.Clear();
            foreach (var item in newSelected)
            {
                SelectedSessions.Add(item);
            }
        }

        RebuildStatistics(filtered, baselineAverage);
        OnPropertyChanged(nameof(HasBatchSelection));
        OnPropertyChanged(nameof(SelectionCountText));
        OnPropertyChanged(nameof(HasNoVisibleSessions));
        OnPropertyChanged(nameof(ResultCountText));
        OnPropertyChanged(nameof(FilterSummaryText));
        OnPropertyChanged(nameof(HasActiveFilters));
        BatchAddTrialsCommand.NotifyCanExecuteChanged();
        BatchDeleteCommand.NotifyCanExecuteChanged();
        BatchExportSelectedExcelCommand.NotifyCanExecuteChanged();
        BatchExportSelectedPdfCommand.NotifyCanExecuteChanged();
        ExportFilteredSummaryCommand.NotifyCanExecuteChanged();
        if (!sameSequence)
        {
            VisibleSessionsRebuilt?.Invoke(this, EventArgs.Empty);
        }
    }

    private void RebuildStatistics(IReadOnlyList<TestSessionSummary> sessions, double baselineAverage = double.NaN)
    {
        // 单次遍历累计计数、采样点与能力总和，避免多轮 LINQ 全表扫描
        var count = sessions.Count;
        var sampleCount = 0;
        var carpet = 0;
        var hardFloor = 0;
        var crevice = 0;
        double abilitySum = 0;
        foreach (var session in sessions)
        {
            sampleCount += session.SampleCount;
            abilitySum += session.DustAbilityPercent;
            switch (session.TestMode)
            {
                case TestMode.HardFloor:
                    hardFloor++;
                    break;
                case TestMode.FloorCrevice:
                    crevice++;
                    break;
                default:
                    carpet++;
                    break;
            }
        }

        FilteredCount = count;
        FilteredSampleCount = sampleCount;
        CarpetCount = carpet;
        HardFloorCount = hardFloor;
        CreviceCount = crevice;

        if (count > 0)
        {
            var abilities = sessions.Select(item => (double)item.DustAbilityPercent).OrderBy(value => value).ToList();
            // 仅异常筛选时仍以基准集合均值作图与着色，确保异常标记与偏差提示不消失
            AverageDustAbility = double.IsNaN(baselineAverage) ? abilitySum / count : baselineAverage;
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

        Analysis = HistoryAnalysisService.Analyze(sessions, AverageDustAbility);
        DailyStatistics = HistoryAnalysisService.GetDailyStatistics(sessions, AverageDustAbility);
        AbilityDistribution = HistoryAnalysisService.GetAbilityDistribution(sessions);
        TrendPlotModel = BuildTrendPlotModel(sessions, AverageDustAbility);
        UpdateTrendSelectionAnnotation();
        OnPropertyChanged(nameof(DailyStatistics));
        OnPropertyChanged(nameof(AbilityDistribution));
        OnPropertyChanged(nameof(DailyStatisticsSummaryText));
        OnPropertyChanged(nameof(AbilityDistributionSummaryText));
        LocateLoadedSessionCommand.NotifyCanExecuteChanged();
    }

    /// <summary>在趋势图中用竖向参考线高亮当前选中记录，不新增 Series（保持系列数量与点击定位契约）。</summary>
    private void UpdateTrendSelectionAnnotation()
    {
        var model = TrendPlotModel;
        if (model is null)
        {
            return;
        }

        for (var i = model.Annotations.Count - 1; i >= 0; i--)
        {
            if (model.Annotations[i] is LineAnnotation { Tag: "SelectedSession" })
            {
                model.Annotations.RemoveAt(i);
            }
        }

        if (SelectedSession is not null && FilteredCount > 0)
        {
            model.Annotations.Add(new LineAnnotation
            {
                Type = LineAnnotationType.Vertical,
                X = DateTimeAxis.ToDouble(SelectedSession.StartTime),
                Color = OxyColor.Parse("#79C0FF"),
                StrokeThickness = 1.2,
                LineStyle = LineStyle.Dash,
                Tag = "SelectedSession"
            });
        }

        model.InvalidatePlot(false);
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
            AvailableSampleCycles = [];
            SelectedCycleFilterOption = CycleFilterOptions[0];
            SelectedSampleCycle = null;
            _samplePageIndex = 0;
            SampleQuality = HistoryAnalysisService.AnalyzeSampleQuality([], 0);
            SampleChartModel = null;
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
                AvailableSampleCycles = samples
                    .Select(sample => sample.CycleNumber)
                    .Distinct()
                    .OrderBy(value => value)
                    .ToList();
                SelectedCycleFilterOption = CycleFilterOptions[0];
                SelectedSampleCycle = null;
                SampleQuality = HistoryAnalysisService.AnalyzeSampleQuality(
                    samples, SelectedSession?.SampleIntervalMs ?? 0);
                RebuildFilteredSamples();
                // 默认定位到最后一页，即最近的采样点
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

    private void RebuildFilteredSamples()
    {
        IEnumerable<MeasurementSample> samples = _allSelectedSamples;
        if (OnlyInRangeSamples)
        {
            samples = samples.Where(sample => sample.IsInPositionRange);
        }

        if (SelectedSampleCycle is int cycle)
        {
            samples = samples.Where(sample => sample.CycleNumber == cycle);
        }

        _filteredSamples = samples as IReadOnlyList<MeasurementSample> ?? samples.ToList();
        RebuildSampleChart();
    }

    /// <summary>基于当前筛选后的采样点构建采样过程曲线（自动降采样，无效区间点以红色散点标出）。</summary>
    private void RebuildSampleChart()
    {
        var samples = _filteredSamples;
        if (samples.Count == 0)
        {
            SampleChartModel = null;
            return;
        }

        var metric = SelectedSampleMetric;
        var unit = SampleChartMetricUnit;
        var stride = Math.Max(1, (int)Math.Ceiling(samples.Count / (double)MaxSampleChartPoints));
        var shown = 0;
        var invalidShown = 0;

        var model = new PlotModel
        {
            Title = $"{metric}采样过程（{samples.Count} 点"
                    + (stride > 1 ? $"，抽样显示 1/{stride}" : "")
                    + "，红色为无效区间点）",
            TitleFont = "Microsoft YaHei",
            TitleFontSize = 9.5,
            DefaultFont = "Microsoft YaHei",
            Background = OxyColor.Parse("#0D1117"),
            PlotAreaBackground = OxyColor.Parse("#0D1117"),
            TextColor = OxyColor.Parse("#C9D1D9"),
            TitleColor = OxyColor.Parse("#C9D1D9"),
            PlotAreaBorderColor = OxyColor.Parse("#30363D"),
            Padding = new OxyThickness(4)
        };
        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Bottom,
            Title = "采样序号",
            TitleFontSize = 8,
            FontSize = 8,
            TextColor = OxyColors.LightGray,
            TitleColor = OxyColors.LightGray,
            AxislineColor = OxyColors.DimGray,
            TicklineColor = OxyColors.DimGray,
            MajorGridlineColor = OxyColor.FromArgb(35, 120, 140, 160)
        });
        model.Axes.Add(new LinearAxis
        {
            Position = AxisPosition.Left,
            FontSize = 8,
            TextColor = OxyColors.LightGray,
            AxislineColor = OxyColors.DimGray,
            TicklineColor = OxyColors.DimGray,
            MajorGridlineColor = OxyColor.FromArgb(35, 120, 140, 160),
            StringFormat = unit == "电子秤 (g)" ? "0.0" : "0.00"
        });

        var line = new LineSeries
        {
            Color = OxyColors.SkyBlue,
            StrokeThickness = 1.4,
            MarkerType = MarkerType.None,
            Tag = "SampleMetric"
        };
        var invalid = new ScatterSeries
        {
            MarkerType = MarkerType.Circle,
            MarkerSize = 2,
            MarkerFill = OxyColor.FromArgb(160, 255, 123, 114),
            MarkerStroke = OxyColors.Transparent,
            Tag = "InvalidSamples"
        };

        for (var i = 0; i < samples.Count; i += stride)
        {
            var sample = samples[i];
            var point = new DataPoint(sample.SampleIndex, GetSampleMetric(sample, metric));
            line.Points.Add(point);
            shown++;
            if (!sample.IsInPositionRange)
            {
                invalid.Points.Add(new ScatterPoint(point.X, point.Y));
                invalidShown++;
            }
        }

        model.Series.Add(line);
        if (invalidShown > 0)
        {
            model.Series.Add(invalid);
        }

        SampleChartModel = model;
    }

    private static double GetSampleMetric(MeasurementSample sample, string metric) => metric switch
    {
        "压力" => sample.Pressure,
        "功率" => sample.Power,
        "电流" => sample.Current,
        "电压" => sample.Voltage,
        "距离" => sample.Distance,
        _ => sample.ScaleWeight
    };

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

        SamplePageInputText = SamplePageNumber.ToString(CultureInfo.InvariantCulture);
        OnPropertyChanged(nameof(SampleCountText));
        OnPropertyChanged(nameof(SamplePageNumber));
        OnPropertyChanged(nameof(SamplePageCount));
        OnPropertyChanged(nameof(CanPreviousSamplePage));
        OnPropertyChanged(nameof(CanNextSamplePage));
        GoToSamplePageCommand.NotifyCanExecuteChanged();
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
    private async Task ExportSelectedExcelAsync()
    {
        if (SelectedSession is null)
        {
            return;
        }

        var session = SelectedSession;
        var exported = await _mainViewModel.ExportHistorySessionByIdAsync(session.Id).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() =>
            SetStatus(
                exported
                    ? $"已导出“{session.SessionName}”为 Excel 报表。"
                    : $"导出“{session.SessionName}”失败或无数据可导出。",
                exported ? UiMessageSeverity.Info : UiMessageSeverity.Warning)).ConfigureAwait(false);
    }

    [RelayCommand(CanExecute = nameof(HasSelectedSession))]
    private async Task ExportSelectedPdfAsync()
    {
        if (SelectedSession is null)
        {
            return;
        }

        var session = SelectedSession;
        var exported = await _mainViewModel.ExportHistorySessionByIdAsync(session.Id, isPdf: true).ConfigureAwait(false);
        await _dispatcher.InvokeAsync(() =>
            SetStatus(
                exported
                    ? $"已导出“{session.SessionName}”为 PDF 报表。"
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

    [RelayCommand(CanExecute = nameof(CanGoToSamplePage))]
    private void GoToSamplePage()
    {
        if (!CanGoToSamplePage())
        {
            return;
        }

        if (!int.TryParse(SamplePageInputText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var page)
            || page < 1
            || page > SamplePageCount)
        {
            SetStatus($"请输入 1 ~ {SamplePageCount} 之间的页码。", UiMessageSeverity.Warning);
            return;
        }

        _samplePageIndex = page - 1;
        FillSamplePage();
    }

    private bool CanGoToSamplePage() => !ShowAllSamples && _filteredSamples.Count > 0;

    [RelayCommand(CanExecute = nameof(HasFilteredSessions))]
    private async Task ExportFilteredSummaryAsync()
    {
        var sessions = VisibleSessions.ToList();
        if (sessions.Count == 0)
        {
            return;
        }

        var fileName = $"历史数据汇总_{DateTime.Now:yyyyMMdd_HHmmss}.xlsx";
        var filePath = _dialogService.ShowSaveFileDialog(
            "导出筛选汇总", "Excel 工作簿 (*.xlsx)|*.xlsx", fileName);
        if (string.IsNullOrWhiteSpace(filePath))
        {
            SetStatus("已取消导出筛选汇总。", UiMessageSeverity.Warning);
            return;
        }

        try
        {
            await _summaryExportService.ExportAsync(
                filePath, sessions, Analysis, FilterSummaryText,
                loadedSessionId: LoadedSessionId, dailyStatistics: DailyStatistics).ConfigureAwait(false);
            await _dispatcher.InvokeAsync(() =>
                SetStatus($"已导出 {sessions.Count} 条筛选汇总到 Excel：{filePath}")).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            await _dispatcher.InvokeAsync(() =>
            {
                SetStatus($"导出筛选汇总失败：{ex.Message}", UiMessageSeverity.Error);
                _dialogService.ShowError("导出筛选汇总失败", ex.Message);
            }).ConfigureAwait(false);
        }
    }

    private bool HasFilteredSessions() => VisibleSessions.Count > 0;

    [RelayCommand(CanExecute = nameof(HasBatchSelection))]
    private async Task BatchExportSelectedExcelAsync() =>
        await BatchExportSelectedAsync(isPdf: false).ConfigureAwait(false);

    [RelayCommand(CanExecute = nameof(HasBatchSelection))]
    private async Task BatchExportSelectedPdfAsync() =>
        await BatchExportSelectedAsync(isPdf: true).ConfigureAwait(false);

    private async Task BatchExportSelectedAsync(bool isPdf)
    {
        var sessions = SelectedSessions.ToList();
        if (sessions.Count == 0)
        {
            return;
        }

        var format = isPdf ? "PDF" : "Excel";
        var success = 0;
        SetStatus($"正在批量导出 {sessions.Count} 条记录的 {format} 报表...");
        foreach (var session in sessions)
        {
            if (await _mainViewModel.ExportHistorySessionByIdAsync(session.Id, isPdf).ConfigureAwait(false))
            {
                success++;
            }
        }

        await _dispatcher.InvokeAsync(() =>
            SetStatus(
                success == sessions.Count
                    ? $"已批量导出 {success} 条 {format} 报表。"
                    : $"批量导出完成：成功 {success}/{sessions.Count} 条 {format} 报表（其余记录无数据或已取消）。",
                success > 0 ? UiMessageSeverity.Info : UiMessageSeverity.Warning)).ConfigureAwait(false);
    }

    private static bool TryParsePercent(string text, out double value) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out value);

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
        FlushViewState();
        _sampleLoadVersion++;
        _mainViewModel.HistoryChanged -= OnMainHistoryChanged;
        _mainViewModel.PropertyChanged -= OnMainPropertyChanged;
    }
}
